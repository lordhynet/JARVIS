using System.Text.Json;

namespace Jarvis.Api.Ingestion;

/// <summary>
/// ADR 0048 §3: what the model receives. A fixed instruction, the same for every request, and only the stored text of one version
/// inside <see cref="SourceFrame"/>, cut to a fixed bound. Nothing from a notebook, a conversation, memory or another source, and no
/// tools. Pure: nothing is called here.
/// </summary>
public static class LabDerivationPrompt
{
    // The page is cut well below the frame's own bound, to keep the worst-case reservation of one request small.
    public const int MaxPageChars = 20_000;

    // The fixed instruction. Its sentences are also given to the frame-integrity check, so an answer that repeats them fails.
    public static IReadOnlyList<string> Instruction { get; } = Array.AsReadOnly(new[]
    {
        "Write one short lesson and one original practice question from the page in the block below.",
        "The lesson has a title and three to six key points in your own words, each with a supporting quote copied exactly from the page, with the same wording and punctuation, of at least 20 characters and three words, and at most 200 characters.",
        "Never copy twelve or more consecutive words from the page outside the supporting quotes.",
        "The question has a prompt, a reference outline of a good answer, and exactly two follow-up questions, all in your own words.",
        "Use plain text only: no markup, no code fences and no tags.",
        "Answer with one JSON object and nothing else, in exactly this shape: {\"lesson\":{\"title\":\"\",\"keyPoints\":[{\"point\":\"\",\"quote\":\"\"}]},\"question\":{\"prompt\":\"\",\"referenceOutline\":\"\",\"followUps\":[\"\",\"\"]}}",
    });

    public sealed record Request(string Instruction, string FramedPage, string Nonce, bool PageCut);

    /// <summary>Builds the request for one stored version. The nonce is random unless given (for tests).</summary>
    public static Request Build(SourceProvenance provenance, string storedText, string? nonce = null)
    {
        ArgumentNullException.ThrowIfNull(provenance); ArgumentNullException.ThrowIfNull(storedText);
        var cut = storedText.Length > MaxPageChars;
        var framed = SourceFrame.Build(provenance, cut ? storedText[..MaxPageChars] : storedText, nonce);
        return new(string.Join(" ", Instruction), framed.Text, framed.Nonce, cut || framed.Truncated);
    }

    /// <summary>
    /// Reads the model's reply strictly: one JSON object with exactly the expected properties and types, nothing before or after it.
    /// Anything else becomes an empty answer, which the schema check rejects. The reply text itself is never kept.
    /// </summary>
    public static LabDerivedAnswer Parse(string? reply)
    {
        if (string.IsNullOrWhiteSpace(reply)) return Malformed;
        try
        {
            using var document = JsonDocument.Parse(reply, new JsonDocumentOptions { AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 8 });
            var root = document.RootElement;
            if (!Exactly(root, "lesson", "question")) return Malformed;
            var lesson = root.GetProperty("lesson"); var question = root.GetProperty("question");
            if (!Exactly(lesson, "title", "keyPoints") || !Exactly(question, "prompt", "referenceOutline", "followUps")) return Malformed;
            var points = lesson.GetProperty("keyPoints"); var followUps = question.GetProperty("followUps");
            if (points.ValueKind != JsonValueKind.Array || followUps.ValueKind != JsonValueKind.Array) return Malformed;
            var keyPoints = new List<LabDerivedKeyPoint>();
            foreach (var point in points.EnumerateArray())
            {
                if (!Exactly(point, "point", "quote") || Text(point, "point") is not { } said || Text(point, "quote") is not { } quote) return Malformed;
                keyPoints.Add(new(said, quote));
            }
            var asked = new List<string>();
            foreach (var followUp in followUps.EnumerateArray())
            {
                if (followUp.ValueKind != JsonValueKind.String) return Malformed;
                asked.Add(followUp.GetString()!);
            }
            if (Text(lesson, "title") is not { } title || Text(question, "prompt") is not { } prompt || Text(question, "referenceOutline") is not { } outline)
                return Malformed;
            return new(new(title, keyPoints), new(prompt, outline, asked));
        }
        catch (JsonException) { return Malformed; }
    }

    private static readonly LabDerivedAnswer Malformed = new(null, null);

    // An object with exactly these property names (case-sensitive), each once.
    private static bool Exactly(JsonElement element, params string[] names)
    {
        if (element.ValueKind != JsonValueKind.Object) return false;
        var seen = element.EnumerateObject().Select(p => p.Name).ToList();
        return seen.Count == names.Length && names.All(n => seen.Count(s => s == n) == 1);
    }

    private static string? Text(JsonElement element, string name) =>
        element.GetProperty(name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
