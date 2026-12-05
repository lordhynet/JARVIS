using System.Text.RegularExpressions;
using Jarvis.Contracts;

namespace Jarvis.Orchestrator.Coaching;

/// <summary>Why an interview answer is pre-marked as possibly weak. Each reason is a text heuristic the owner confirms or clears.</summary>
public sealed record DebriefPremark(bool SuggestWeak, IReadOnlyList<string> Reasons, CoachingAnalysis Analysis);

/// <summary>
/// ADR 0056 §3: deterministic pre-marks on a remembered interview answer. An answer is suggested as weak when it has no first-person
/// ownership, no specific detail (a number or a named system), or no linked story. They are suggestions only: the owner confirms or
/// clears them, and nothing here judges correctness. Builds on the existing text heuristics (<see cref="TextCoach"/>).
/// </summary>
public static partial class DebriefPremarks
{
    public const string Version = "debrief-premarks-v1";
    public const string NoOwnership = "no-first-person-ownership", NoDetail = "no-specific-detail", NoStory = "no-linked-story", NoAnswer = "no-answer";

    // A specific detail: any digit, an acronym of two or more capitals (API, SQS), or a name with an inner capital (RabbitMQ, PostgreSQL).
    [GeneratedRegex(@"\d|\b[A-Z]{2,}\b|\b[A-Za-z]+[a-z][A-Z][A-Za-z]*\b", RegexOptions.CultureInvariant)] private static partial Regex Detail();

    public static DebriefPremark For(string? answer, int linkedStories)
    {
        var text = answer ?? "";
        var analysis = TextCoach.Analyse(text, null);
        if (analysis.WordCount == 0) return new(true, [NoAnswer], analysis);
        var reasons = new List<string>();
        if (analysis.FirstPersonSingularCount == 0) reasons.Add(NoOwnership);
        if (!Detail().IsMatch(text)) reasons.Add(NoDetail);
        if (linkedStories <= 0) reasons.Add(NoStory);
        return new(reasons.Count > 0, reasons, analysis);
    }
}
