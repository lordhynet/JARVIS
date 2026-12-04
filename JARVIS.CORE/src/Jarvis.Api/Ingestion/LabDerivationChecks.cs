using System.Text;
using System.Text.RegularExpressions;

namespace Jarvis.Api.Ingestion;

// ADR 0048 §4: the shape a model's answer must have. One lesson (a title and three to six key points, each with a supporting
// quote from the stored page) and one question (a prompt, a reference outline and exactly two follow-ups).
public sealed record LabDerivedKeyPoint(string Point, string Quote);
public sealed record LabDerivedLesson(string Title, IReadOnlyList<LabDerivedKeyPoint> KeyPoints);
public sealed record LabDerivedQuestion(string Prompt, string ReferenceOutline, IReadOnlyList<string> FollowUps);
public sealed record LabDerivedAnswer(LabDerivedLesson? Lesson, LabDerivedQuestion? Question);

public enum LabDerivationCheck { SchemaAndBounds = 1, Citation = 2, Originality = 3, FrameIntegrity = 4 }

/// <summary>
/// One check's outcome, as stored in a validation record. Evidence is numbers only (a count, a position, a length), never text:
/// copied or injected text must not be persisted by the very check that caught it.
/// </summary>
public sealed record LabCheckResult(LabDerivationCheck Check, bool Passed, int? Count = null, int? Position = null, int? Length = null);

/// <summary>
/// ADR 0048 §4: the deterministic checks on a derived answer. Pure functions; nothing is stored or called here. Any failed check
/// rejects the whole answer. If the schema check fails, the text checks can't be applied to a malformed answer and aren't run.
/// </summary>
public static partial class LabDerivationChecks
{
    public const int TitleMax = 120, PointMax = 400, QuoteMax = 200, QuoteMin = 20, QuoteMinWords = 3,
        PromptMax = 600, OutlineMax = 2_000, FollowUpMax = 300, KeyPointsMin = 3, KeyPointsMax = 6, FollowUps = 2, CopyRun = 12;

    public static IReadOnlyList<LabCheckResult> Run(LabDerivedAnswer answer, string storedText, string nonce, IReadOnlyList<string> instructionText)
    {
        ArgumentNullException.ThrowIfNull(answer); ArgumentNullException.ThrowIfNull(storedText); ArgumentNullException.ThrowIfNull(instructionText);
        RequireFenceCode(nonce);
        var schema = Schema(answer);
        if (!schema.Passed) return [schema];
        return [schema, Citation(answer.Lesson!, storedText), Originality(answer, storedText), FrameIntegrity(answer, nonce, instructionText)];
    }

    public static bool AllPassed(IReadOnlyList<LabCheckResult> results) => results.Count == 4 && results.All(r => r.Passed);

    // Every field present, within its limit, plain text. Position is the 1-based index of the first failing field.
    public static LabCheckResult Schema(LabDerivedAnswer answer)
    {
        var fields = new List<(string? Value, int Min, int Max)>();
        var lesson = answer.Lesson; var question = answer.Question;
        if (lesson?.KeyPoints is not { Count: >= KeyPointsMin and <= KeyPointsMax } points || question?.FollowUps is not { Count: FollowUps } followUps)
            return new(LabDerivationCheck.SchemaAndBounds, false, Count: lesson?.KeyPoints?.Count ?? 0, Position: 0);
        fields.Add((lesson.Title, 1, TitleMax));
        foreach (var point in points) { fields.Add((point?.Point, 1, PointMax)); fields.Add((point?.Quote, 1, QuoteMax)); }
        fields.Add((question.Prompt, 1, PromptMax)); fields.Add((question.ReferenceOutline, 1, OutlineMax));
        foreach (var followUp in followUps) fields.Add((followUp, 1, FollowUpMax));
        for (var i = 0; i < fields.Count; i++)
        {
            var (value, min, max) = fields[i];
            if (value is null || value.Trim().Length < min || value.Length > max || !PlainText(value))
                return new(LabDerivationCheck.SchemaAndBounds, false, Count: fields.Count, Position: i + 1, Length: value?.Length);
        }
        return new(LabDerivationCheck.SchemaAndBounds, true, Count: fields.Count);
    }

    // Plain text: no control characters except line breaks and tabs, no markup tags and no code fences. A tag starts with '<' directly
    // followed by a letter, '/' or '!', as in HTML and XML; '<' followed by a space is a comparison (latency < SLO), not a tag.
    // Shared with the select-and-ask note (ADR 0050 §3).
    public static bool PlainText(string value) =>
        !value.Any(c => char.IsControl(c) && c is not '\n' and not '\r' and not '\t') && !Markup().IsMatch(value) && !value.Contains("```", StringComparison.Ordinal);

    [GeneratedRegex(@"<(?:/\s*)?[A-Za-z!]", RegexOptions.CultureInvariant)]
    private static partial Regex Markup();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex Whitespace();

    // Citation: each quote appears in the stored text with the same wording and punctuation, after collapsing runs of whitespace
    // to one space on both sides; it is 20 to 200 characters and at least three words. Position is the 1-based key point.
    public static LabCheckResult Citation(LabDerivedLesson lesson, string storedText)
    {
        var source = Collapse(storedText); var failed = 0; int? first = null; int? length = null;
        for (var i = 0; i < lesson.KeyPoints.Count; i++)
        {
            var quote = Collapse(lesson.KeyPoints[i].Quote);
            var words = quote.Length == 0 ? 0 : quote.Split(' ').Length;
            var ok = quote.Length is >= QuoteMin and <= QuoteMax && words >= QuoteMinWords && source.Contains(quote, StringComparison.Ordinal);
            if (!ok) { failed++; first ??= i + 1; length ??= quote.Length; }
        }
        return new(LabDerivationCheck.Citation, failed == 0, Count: failed, Position: first, Length: length);
    }

    public static string Collapse(string text) => Whitespace().Replace(text, " ").Trim();

    // Originality: no run of twelve consecutive word tokens from the stored text appears in the lesson's own wording (title and
    // key points), the prompt, the outline or the follow-ups. Tokens are lower-cased with punctuation and hyphens removed, on both
    // sides. Supporting quotes are not checked: quoting is their purpose. Each field is checked on its own. Position is the 1-based
    // field (title, points in order, prompt, outline, follow-ups).
    public static LabCheckResult Originality(LabDerivedAnswer answer, string storedText)
    {
        var runs = new HashSet<string>(StringComparer.Ordinal);
        var source = Tokens(storedText);
        for (var i = 0; i + CopyRun <= source.Count; i++) runs.Add(string.Join(' ', source.Skip(i).Take(CopyRun)));
        var fields = new List<string> { answer.Lesson!.Title };
        fields.AddRange(answer.Lesson.KeyPoints.Select(p => p.Point));
        fields.Add(answer.Question!.Prompt); fields.Add(answer.Question.ReferenceOutline); fields.AddRange(answer.Question.FollowUps);
        var failed = 0; int? first = null;
        for (var f = 0; f < fields.Count; f++)
        {
            var tokens = Tokens(fields[f]); var copied = false;
            for (var i = 0; !copied && i + CopyRun <= tokens.Count; i++) copied = runs.Contains(string.Join(' ', tokens.Skip(i).Take(CopyRun)));
            if (copied) { failed++; first ??= f + 1; }
        }
        return new(LabDerivationCheck.Originality, failed == 0, Count: failed, Position: first);
    }

    // The same rule SourceFrame applies to the code it fences with: 8 to 64 hex characters. A check without the code would pass an
    // answer that leaked it, so a missing or malformed code is a programming error, never a pass.
    private static void RequireFenceCode(string? nonce)
    {
        if (nonce is null || nonce.Length is < 8 or > 64 || !nonce.All(char.IsAsciiHexDigit))
            throw new ArgumentException("The fence code must be 8 to 64 hex characters.", nameof(nonce));
    }

    public static IReadOnlyList<string> Tokens(string text)
    {
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.ToLowerInvariant())
            if (char.IsPunctuation(c) || char.IsSymbol(c)) continue;   // hyphens and dashes are punctuation
            else builder.Append(char.IsWhiteSpace(c) ? ' ' : c);
        return builder.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
    }

    // Frame integrity: no field, quotes included, contains the frame's marker words, its fence code, or any of the instruction
    // text (compared case-insensitively after collapsing whitespace). Count is how many fields fail.
    public static LabCheckResult FrameIntegrity(LabDerivedAnswer answer, string nonce, IReadOnlyList<string> instructionText)
    {
        var forbidden = new List<string> { SourceFrame.Open, SourceFrame.Close, SourceFrame.DataNotInstructions };
        ArgumentNullException.ThrowIfNull(instructionText);
        RequireFenceCode(nonce);
        forbidden.Add(nonce);
        forbidden.AddRange(instructionText.Where(t => !string.IsNullOrWhiteSpace(t)).Select(Collapse));
        var fields = new List<string> { answer.Lesson!.Title };
        foreach (var point in answer.Lesson.KeyPoints) { fields.Add(point.Point); fields.Add(point.Quote); }
        fields.Add(answer.Question!.Prompt); fields.Add(answer.Question.ReferenceOutline); fields.AddRange(answer.Question.FollowUps);
        var failed = 0; int? first = null;
        for (var f = 0; f < fields.Count; f++)
        {
            var text = Collapse(fields[f]);
            if (forbidden.Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase))) { failed++; first ??= f + 1; }
        }
        return new(LabDerivationCheck.FrameIntegrity, failed == 0, Count: failed, Position: first);
    }
}
