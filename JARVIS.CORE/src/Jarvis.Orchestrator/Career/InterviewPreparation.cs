using Jarvis.Contracts;
using Jarvis.Orchestrator.Cqrs.Stories;
using Jarvis.Orchestrator.Runtime;
using static Jarvis.Contracts.JobApplicationLimits;

namespace Jarvis.Orchestrator.Career;

/// <summary>
/// ADR 0090 §2–3: the nearest interview and the stories to strengthen before it. Pure: the applications, the state and the owner's date come
/// from one transaction. The stories are exactly those the readiness checklist doesn't call interview-ready, in its own order.
/// </summary>
public static class InterviewPreparation
{
    public const int WindowDays = 7, MaximumStories = 3;
    public const string Ready = "interview-ready";
    public const string ScoreMeaning =
        "The score shows how complete the written story is. It doesn't judge how well you tell it, or whether it's true.";

    /// <summary>Interviews from today to the end of the window, nearest first. Deleted and closed applications never count.</summary>
    public static UpcomingInterview[] Upcoming(IEnumerable<JobApplication> applications, DateOnly today) => applications
        .Where(a => a.DeletedAt is null && a.Status is not (Rejected or Withdrawn) && a.InterviewOn is { } on && on >= today && on <= today.AddDays(WindowDays))
        .OrderBy(a => a.InterviewOn).ThenBy(a => a.Company, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Id)
        .Select(a => new UpcomingInterview(a.Id, a.Company, a.Role, a.InterviewOn!.Value, a.InterviewOn.Value.DayNumber - today.DayNumber)).ToArray();

    public static InterviewPreparationView Build(IEnumerable<JobApplication> applications, RuntimeState state, DateOnly today)
    {
        var interviews = Upcoming(applications, today);
        if (interviews.Length == 0) return new(WindowDays, null, 0, [], 0, $"No interview in the next {WindowDays} days.", ScoreMeaning);
        var weak = StoryQueryHandlers.Readiness(state).Where(r => r.Level != Ready).ToArray();
        var message = state.Stories.Count == 0 ? "Your Story Bank is empty. Add a story before the interview."
            : weak.Length == 0 ? "Every story passes the readiness checklist."
            : weak.Length == 1 ? "1 story to strengthen before the interview." : $"{weak.Length} stories to strengthen before the interview.";
        return new(WindowDays, interviews[0], interviews.Length - 1,
            weak.Take(MaximumStories).Select(r => new StoryToStrengthen(r.StoryId, r.Title, r.Score, r.Level, r.FollowUps.FirstOrDefault())).ToArray(),
            Math.Max(0, weak.Length - MaximumStories), message, ScoreMeaning);
    }
}
