using System.Text.RegularExpressions;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;

namespace Jarvis.Orchestrator.Interviews;

/// <summary>
/// ADR 0056 §3: the deterministic comparison of a remembered interview. For each typed answer: the existing text heuristics, labelled as
/// such; a pre-mark (no ownership, no specific detail, no linked story) labelled as an observation; and suggested stories and CV claims by
/// shared words, shown only. AI comparison is off and technical correctness is not checked. Pure: it reads, never writes.
/// </summary>
public static partial class InterviewComparison
{
    public const string Label = "Text heuristics and word-overlap suggestions. Observations, not a judgement of correctness.";
    public const string Typed = "typed", Voice = "voice", None = "none";
    public const string StoryKind = "story", ClaimKind = "cv-claim";
    public const int MinimumShared = 2, MaxSuggestions = 3;

    [GeneratedRegex(@"[\p{L}\p{N}]+", RegexOptions.CultureInvariant)] private static partial Regex Words();
    private static readonly HashSet<string> Stop = new(StringComparer.Ordinal)
    {
        "about", "after", "also", "because", "been", "before", "being", "could", "does", "doing", "done", "each", "from", "have", "having", "into",
        "just", "like", "made", "make", "more", "most", "much", "only", "other", "over", "really", "should", "some", "such", "than", "that", "their",
        "them", "then", "there", "these", "they", "this", "those", "through", "time", "very", "were", "what", "when", "where", "which", "while", "will",
        "with", "would", "your", "tell", "describe", "explain",
    };

    public static IReadOnlySet<string> Terms(string? text) =>
        Words().Matches(text ?? "").Select(m => m.Value.ToLowerInvariant()).Where(w => w.Length >= 4 && !Stop.Contains(w)).ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Compares the record's live questions. <paramref name="voiceAnswer"/> resolves a voice answer's captured turn to its text (null when the
    /// turn is gone or isn't the owner's unrestricted speech); such an answer is then compared exactly like a typed one (IDEB-L2).
    /// </summary>
    public static InterviewComparisonView For(InterviewRecord record, IReadOnlyList<InterviewQuestion> questions, IEnumerable<Story> stories,
        Func<Guid, string?>? voiceAnswer = null)
    {
        var storyList = stories.ToArray();
        return new(record.Id, record.Revision, questions.Where(q => q.DeletedAt is null).OrderBy(q => q.Position).ThenBy(q => q.Id)
            .Select(q => Question(q, storyList, voiceAnswer) with { Links = LinkViews(q, storyList) }).ToArray());
    }

    private static InterviewQuestionComparison Question(InterviewQuestion question, IReadOnlyList<Story> stories, Func<Guid, string?>? voiceAnswer)
    {
        var source = question.AnswerTurnId is not null ? Voice : question.AnswerText is not null ? Typed : None;
        var answer = question.AnswerTurnId is { } turn ? voiceAnswer?.Invoke(turn) : question.AnswerText;
        if (answer is null) return new(question.Id, question.Version, source, question.Weak, null, null, [], Label);
        // Confirmed story links (or their claims) count as linked stories; legacy bare story ids still count too.
        var premark = DebriefPremarks.For(answer, (question.Links?.Select(l => l.StoryId).Distinct().Count() ?? 0) + (question.StoryIds?.Count ?? 0));
        var terms = Terms(question.Text + " " + answer);
        return new(question.Id, question.Version, source, question.Weak, premark.Analysis,
            new InterviewPreMark(premark.SuggestWeak, premark.Reasons, DebriefPremarks.Version), Suggest(terms, stories), Label);
    }

    private static IReadOnlyList<InterviewLinkSuggestion> Suggest(IReadOnlySet<string> terms, IReadOnlyList<Story> stories)
    {
        var storyMatches = new List<(int Score, InterviewLinkSuggestion Suggestion)>();
        var claimMatches = new List<(int Score, InterviewLinkSuggestion Suggestion)>();
        foreach (var story in stories)
        {
            var c = story.Content;
            var shared = Shared(terms, string.Join(' ', c.Title, c.CompanyProject, c.ServiceFeature, c.Context, c.Problem, c.Constraints, c.PersonalOwnership,
                c.TechnicalDecisions, c.TradeOffs, c.Implementation, c.Collaboration, c.FailureModes, c.Result, c.Metrics, c.ChangeToday));
            if (shared.Count >= MinimumShared) storyMatches.Add((shared.Count, new(StoryKind, story.Id, story.Version, c.Title, null, shared)));
            foreach (var claim in (c.CvClaims ?? []).Distinct())
            {
                var claimShared = Shared(terms, claim);
                if (claimShared.Count >= MinimumShared) claimMatches.Add((claimShared.Count, new(ClaimKind, story.Id, story.Version, claim, CvClaims.Hash(claim), claimShared)));
            }
        }
        static IEnumerable<InterviewLinkSuggestion> Top(List<(int Score, InterviewLinkSuggestion Suggestion)> matches) =>
            matches.OrderByDescending(m => m.Score).ThenBy(m => m.Suggestion.Title, StringComparer.Ordinal).ThenBy(m => m.Suggestion.StoryId).Take(MaxSuggestions).Select(m => m.Suggestion);
        return [.. Top(storyMatches), .. Top(claimMatches)];
    }

    // A link is current while its story is at the confirmed version and (for a claim) still holds it; otherwise it's shown as stale.
    private static IReadOnlyList<InterviewLinkView>? LinkViews(InterviewQuestion question, IReadOnlyList<Story> stories) =>
        question.Links?.Select(l => new InterviewLinkView(l, IsCurrent(l, stories.FirstOrDefault(s => s.Id == l.StoryId)))).ToArray();

    /// <summary>The one currentness rule for a confirmed link: its story exists at the confirmed version and, for a claim, still holds it.</summary>
    public static bool IsCurrent(InterviewLink link, Story? story) =>
        story is not null && story.Version == link.StoryVersion && (link.ClaimHash is null || CvClaims.Hashes(story).Contains(link.ClaimHash));

    private static IReadOnlyList<string> Shared(IReadOnlySet<string> terms, string text) =>
        Terms(text).Where(terms.Contains).Order(StringComparer.Ordinal).ToArray();
}
