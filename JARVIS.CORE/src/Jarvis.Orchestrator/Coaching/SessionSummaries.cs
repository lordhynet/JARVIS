using Jarvis.Contracts;

namespace Jarvis.Orchestrator.Coaching;

/// <summary>
/// ADR 0074 slice 1: the post-session summary for the paired phone, computed on read from the session review and speech delivery.
/// Nothing is stored and no model is called. A private session carries counts and pace only: no question, topic or drill text.
/// </summary>
public static class SessionSummaries
{
    public const string PacingUnavailable = "pacing unavailable";
    /// <summary>A rated domain is a weak topic when its self-rating mean is below this (of 4).</summary>
    public const double WeakBelow = 3.0;
    public const int MaximumQuestions = 10, MaximumWeakTopics = 3, MaximumQuestionLength = 160;

    public static SessionSummary Build(SessionReview review, SpeechDeliverySession? speech, bool isPrivate)
    {
        var attempted = review.TechnicalAttempts + review.CoachingAttempts;
        IReadOnlyList<string> questions = isPrivate ? [] : review.Questions.Take(MaximumQuestions).Select(Clip).ToArray();
        IReadOnlyList<string> weak = isPrivate ? [] : review.SelfRatedDomains.Where(d => d.MeanScore < WeakBelow)
            .OrderBy(d => d.MeanScore).Select(d => TopicName(d.Domain)).Distinct().Take(MaximumWeakTopics).ToArray();
        var next = isPrivate || attempted == 0 ? null : review.NextDrills.FirstOrDefault();
        var wpm = speech?.WordsPerMinute;
        var label = wpm is null ? null : speech!.PaceLabel;
        var pacing = wpm is null ? PacingUnavailable : label is null ? $"{wpm:0} words per minute" : $"{wpm:0} words per minute, {label}";
        return new(review.SessionId, isPrivate, attempted, questions, weak, wpm, label, pacing, next, Spoken(attempted, weak, pacing, next, isPrivate));
    }

    // The line the phone reads aloud with on-device speech. Built here so the phone only speaks what Core returned.
    private static string Spoken(int attempted, IReadOnlyList<string> weak, string pacing, string? next, bool isPrivate)
    {
        var parts = new List<string> { attempted == 1 ? "You attempted 1 question." : $"You attempted {attempted} questions." };
        if (weak.Count > 0) parts.Add((weak.Count == 1 ? "Weak topic: " : "Weak topics: ") + string.Join(", ", weak) + ".");
        parts.Add(char.ToUpperInvariant(pacing[0]) + pacing[1..] + ".");
        if (next is not null) parts.Add("Next: " + next.TrimEnd('.') + ".");
        if (isPrivate) parts.Add("This was a private session, so no topics are given.");
        return "Session summary. " + string.Join(" ", parts);
    }

    /// <summary>A spoken name for an authored learning domain.</summary>
    public static string TopicName(LearningDomain domain) => domain switch
    {
        LearningDomain.LeetCode => "algorithms", LearningDomain.SystemDesign => "system design", LearningDomain.French => "French",
        LearningDomain.InterviewStory => "interview stories", LearningDomain.Communication => "communication",
        LearningDomain.CSharpDotNet => "C# and .NET", LearningDomain.DistributedSystems => "distributed systems",
        LearningDomain.Databases => "databases", LearningDomain.ApiSecurity => "API security",
        LearningDomain.ProductionDevOps => "production operations", LearningDomain.PaymentsFintech => "payments",
        _ => domain.ToString()
    };

    private static string Clip(string value) => value.Length <= MaximumQuestionLength ? value : value[..(MaximumQuestionLength - 1)].TrimEnd() + "…";
}
