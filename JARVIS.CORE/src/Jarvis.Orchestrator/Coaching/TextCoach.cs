using System.Text.RegularExpressions;
using Jarvis.Contracts;

namespace Jarvis.Orchestrator.Coaching;

public static partial class TextCoach
{
    [GeneratedRegex(@"\b[\p{L}\p{N}]+(?:['’][\p{L}\p{N}]+)*\b", RegexOptions.CultureInvariant)] private static partial Regex Words();
    [GeneratedRegex(@"\b(?:um|uh|erm|basically|kind\s+of|sort\s+of)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)] private static partial Regex Fillers();
    // ADR 0069: the process-only (generic answer) flag. New patterns carry an explicit 200 ms match timeout; the ones above are unchanged.
    public const string RuleVersion = "text-coach-v2";
    [GeneratedRegex(@"\b(?:(?<requirements>(?:gathered|collected)\s+(?:the\s+)?requirements)|(?<designed>designed)|(?<built>coded|implemented|built|developed)|(?<tested>tested)|(?<worked>worked\s+with\s+(?:QA|the\s+team))|(?<reviewed>reviewed)|(?<deployed>deployed|released|shipped)|(?<documented>documented)|(?<meetings>(?:attended|held)\s+meetings))\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex ProcessPhrases();
    [GeneratedRegex(@"\b(?:instead|rather|alternative|trade-?off|tradeoff|because|versus|vs\.?|chose|rejected|decided)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex DecisionWords();
    [GeneratedRegex(@"\b(?:reduced|increased|improved|cut|saved|fixed|prevented|so\s+that|which\s+meant|as\s+a\s+result)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex OutcomeWords();
    [GeneratedRegex(@"\b(?:problem|issue|bug|outage|incident|slow|failing|customers|users)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 200)]
    private static partial Regex ProblemWords();
    [GeneratedRegex(@"\d", RegexOptions.CultureInvariant, 200)]
    private static partial Regex Digits();
    private static readonly string[] ProcessGroups = ["requirements", "designed", "built", "tested", "worked", "reviewed", "deployed", "documented", "meetings"];
    public const string FeatureQuestion = "What exact feature or service, and what problem did it solve?";
    public const string DecisionQuestion = "What decision did you make, and what trade-off did you accept?";
    public const string ChangeQuestion = "What changed because of your work?";
    public const string OwnedQuestion = "What did you personally own?";

    public static CoachingAnalysis Analyse(string text, double? seconds)
    {
        var words = Words().Matches(text).Select(m => m.Value).ToArray();
        var sentences = Regex.Split(text, @"[.!?\r\n]+").Where(x => !string.IsNullOrWhiteSpace(x)).ToArray();
        var fillers = Fillers().Matches(text).Select(m => m.Value).ToArray();
        var singular = words.Count(x => x.Equals("I", StringComparison.OrdinalIgnoreCase) || x.StartsWith("I'", StringComparison.OrdinalIgnoreCase) || x.StartsWith("I’", StringComparison.OrdinalIgnoreCase));
        var plural = words.Count(x => x.Equals("we", StringComparison.OrdinalIgnoreCase) || x.StartsWith("we'", StringComparison.OrdinalIgnoreCase) || x.StartsWith("we’", StringComparison.OrdinalIgnoreCase));
        var observations = new List<TextObservation>(); var next = new List<string>();
        if (fillers.Length > 0) { observations.Add(new("filler-candidates", "Possible filler phrases in the text; context may make them meaningful.", fillers.Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList())); next.Add("Repeat the opening without unnecessary filler phrases."); }
        var longSentences = sentences.Where(x => Words().Matches(x).Count > 35).Take(3).Select(x => Excerpt(x.Trim())).ToList();
        if (longSentences.Count > 0) { observations.Add(new("long-sentence", "A sentence exceeds 35 words. Consider splitting it; this is a text heuristic, not a speech diagnosis.", longSentences)); next.Add("Practise a point-first update with shorter sentences."); }
        if (plural > 0 && singular == 0) { observations.Add(new("ownership-language", "The answer uses 'we' without 'I'. For an ownership question, explain your own action while retaining team credit.", ["we"])); next.Add("Retell the story with your contribution and the team's contribution clearly separated."); }
        if (words.Length > 180) { observations.Add(new("long-answer", "The text exceeds 180 words. Check whether every detail answers the question; no elapsed speaking time is inferred.", [])); next.Add("Retell the answer using Frame → Problem → Ownership → Action → Outcome → Stop."); }
        if (words.Length < 12) observations.Add(new("limited-evidence", "This short answer supplies limited material for text observations. Its correctness and confidence are unknown.", []));
        if (next.Count == 0) next.Add("Compare your opening with the question, then practise one follow-up using a concrete example.");
        // ADR 0069: at least three distinct process steps and no specificity signal. Its push questions lead next, and the cap rises to 5.
        var steps = ProcessPhrases().Matches(text);
        var groups = ProcessGroups.Where(g => steps.Any(m => m.Groups[g].Success)).ToArray();
        bool hasProblem = ProblemWords().IsMatch(text), hasDecision = DecisionWords().IsMatch(text), hasOutcome = OutcomeWords().IsMatch(text),
            hasNumber = Digits().IsMatch(text);
        var cap = 4;
        if (groups.Length >= 3 && !hasProblem && !hasDecision && !hasOutcome && !hasNumber)
        {
            observations.Add(new("process-only", "This answer mostly lists process steps. Add what you specifically did and why it mattered.",
                steps.Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList()));
            var push = new List<string> { FeatureQuestion, DecisionQuestion, ChangeQuestion };   // each signal is missing here
            if (plural > 0 && singular == 0) push.Add(OwnedQuestion);
            next = push.Concat(next).ToList(); cap = 5;
        }
        return new(words.Length, sentences.Length, fillers.Length, singular, plural, seconds,
            seconds is > 0 ? Math.Round(words.Length * 60d / seconds.Value, 1) : null,
            seconds is null ? "unavailable" : "user_reported_elapsed", observations, next.Distinct().Take(cap).ToList(), RuleVersion);
    }
    private static string Excerpt(string value) => value.Length <= 240 ? value : value[..240];
}
