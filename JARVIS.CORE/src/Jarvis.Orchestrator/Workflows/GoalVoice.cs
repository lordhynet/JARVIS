using System.Text.RegularExpressions;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Domains;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Workflows;

/// <summary>
/// ADR 0062: pause, resume, complete or snooze a goal by voice, shaped like <c>core_runs</c>. The model passes only the action and an
/// utterance id; Core reads the goal number, the operation and the period from the owner's own captured words against fixed patterns.
/// Only cloud-consented Active or Paused goals are ever listed or changed, and a change is an ordinary goal save with a revision check.
/// </summary>
public sealed partial class GoalVoiceService(IRuntimeStore store, TimeProvider clock, AgentRuntime runtime)
{
    public static readonly TimeSpan ListLifetime = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan TurnLifetime = TimeSpan.FromSeconds(90);
    public const int MaxListed = 5;

    [GeneratedRegex(@"^(?:please )?(pause|resume|complete|snooze) (?:the )?(?:goal )?(first|second|third|fourth|fifth|one|two|three|four|five|[1-5])(?: goal| one)?(?: for (a day|one day|1 day|three days|3 days|a week|one week|1 week|seven days|7 days|two weeks|2 weeks|fourteen days|14 days))?$", RegexOptions.CultureInvariant)]
    private static partial Regex Command();

    public sealed record Change(string Operation, int Number, int? Days);

    /// <summary>Reads a spoken change, or null when it isn't one of the fixed forms. Snooze needs a period; nothing else may have one.</summary>
    public static Change? Parse(string text)
    {
        var match = Command().Match(text.Trim().TrimEnd('.', '!', '?').ToLowerInvariant());
        if (!match.Success) return null;
        var operation = match.Groups[1].Value;
        var number = match.Groups[2].Value switch
        {
            "first" or "one" or "1" => 1, "second" or "two" or "2" => 2, "third" or "three" or "3" => 3,
            "fourth" or "four" or "4" => 4, _ => 5,
        };
        int? days = match.Groups[3].Success ? match.Groups[3].Value switch
        {
            "a day" or "one day" or "1 day" => 1, "three days" or "3 days" => 3,
            "a week" or "one week" or "1 week" or "seven days" or "7 days" => 7, _ => 14,
        } : null;
        return (operation == "snooze") == days.HasValue ? new(operation, number, days) : null;
    }

    public async Task<object> VoiceAsync(string action, Guid session, Guid source, Func<CancellationToken, Task<bool>>? audio, CancellationToken ct)
    {
        Guard.Require(CoreInvocationContext.Origin == InvocationOrigin.Voice && audio is not null && await audio(ct), 403, "A live audio window is required.");
        if (action == "list") return await store.UpdateAsync<object>(s =>
        {
            var now = clock.GetUtcNow();
            Guard.Require(!VoiceAccessRules.ToolRestricted(s, session) && s.AudioLease!.ExpiresAt > now && !s.RetiredSessions.Contains(session), 403, "Goals by voice need current unlocked audio.");
            foreach (var id in s.GoalVoiceReviews.Where(p => p.Value.At < now - ListLifetime || s.RetiredSessions.Contains(p.Key)).Select(p => p.Key).ToArray())
                if (id != session) s.GoalVoiceReviews.Remove(id);
            var prior = s.GoalVoiceReviews.GetValueOrDefault(session);
            var goals = s.Goals.Values.Where(g => g.AllowCloudProcessing && g.Status is GoalStatus.Active or GoalStatus.Paused)
                .OrderBy(g => g.NextReviewAt).ThenBy(g => g.Id).Take(MaxListed).ToArray();
            // ADR62-L2: a re-list keeps the utterances already used, so a reused one stays refused.
            var used = prior is not null && prior.At >= now - ListLifetime ? prior.Used : [];
            s.GoalVoiceReviews[session] = new(goals.Select(g => g.Id).ToArray(), goals.Select(g => g.Revision).ToArray(), now, used);
            return new
            {
                goals = goals.Select((g, i) => new { number = i + 1, g.Title, g.Status, nextReview = g.NextReviewAt }),
                nextStep = "Ask the owner to say the change themselves, for example: pause goal two, resume the first goal, complete goal three, or snooze goal one for a week.",
            };
        }, ct);
        Guard.Require(action == "change", 400, "Unknown goal voice action.");

        // Validate the captured request and spend it in one write, so the same utterance can never change a goal twice.
        var plan = await store.UpdateAsync(s =>
        {
            var now = clock.GetUtcNow();
            var turn = s.VoiceTurns.GetValueOrDefault(source); var review = s.GoalVoiceReviews.GetValueOrDefault(session);
            Guard.Require(!VoiceAccessRules.ToolRestricted(s, session) && s.AudioLease!.ExpiresAt > now && !s.RetiredSessions.Contains(session) &&
                turn is not null && turn.SessionId == session && turn.Role == ChatRoles.User && !turn.Restricted && turn.At >= now - TurnLifetime &&
                review is not null && review.At >= now - ListLifetime && turn.At >= review.At, 403, "List the goals first, then say the change as a separate request.");
            Guard.Require(!review.Used.Contains(source), 409, "That request was already used. Say the change again.");
            var change = Parse(turn.Text);
            Guard.Require(change is not null, 400, "Say the change explicitly, for example: pause goal two, or snooze goal one for a week. Edit anything else in the browser.");
            Guard.Require(change.Number <= review.Goals.Count, 409, "That numbered goal is not in the last spoken list.");
            var id = review.Goals[change.Number - 1];
            var goal = s.Goals.GetValueOrDefault(id);
            Guard.Require(goal is not null && goal.Revision == review.Revisions[change.Number - 1] && goal.AllowCloudProcessing &&
                goal.Status is GoalStatus.Active or GoalStatus.Paused, 409, "That goal changed since the list. List the goals again.");
            var (status, review2) = change.Operation switch
            {
                "pause" when goal.Status == GoalStatus.Active => (GoalStatus.Paused, goal.NextReviewAt),
                "resume" when goal.Status == GoalStatus.Paused => (GoalStatus.Active, goal.NextReviewAt),
                "complete" => (GoalStatus.Completed, goal.NextReviewAt),
                "snooze" when goal.Status == GoalStatus.Active => (GoalStatus.Active, (goal.NextReviewAt > now ? goal.NextReviewAt : now).AddDays(change.Days!.Value)),
                _ => throw new DomainException(409, $"That goal is {goal.Status.ToLowerInvariant()}, so it can't be {Past(change.Operation)} by voice."),
            };
            // ADR 0062 §3: a snooze never reaches the deadline, which voice never changes.
            if (change.Operation == "snooze") Guard.Require(goal.Deadline > now && review2 < goal.Deadline, 409, "That would reach the goal's deadline. Change the deadline in the browser.");
            s.GoalVoiceReviews[session] = review with { Used = [.. review.Used, source] };
            return (Goal: goal, Status: status, Review: review2, change.Operation, Now: now);
        }, ct);
        Guard.Require(await audio(ct), 403, "The voice window changed.");
        var g = plan.Goal;
        var saved = await runtime.SaveGoalAsync(new SaveGoalRequest(g.Id, g.Revision, g.Title, g.Brief, g.Workflow, g.AllowCloudProcessing,
            plan.Review, g.Deadline, plan.Status, g.DivisionKey), ct);
        return new
        {
            status = Past(plan.Operation), goal = saved.Title, goalStatus = saved.Status, nextReview = saved.NextReviewAt,
            note = plan.Operation == "resume" && saved.NextReviewAt <= plan.Now
                ? "Its review date has passed, so its workflow can run on the next planning pass." : null,
        };
    }

    private static string Past(string operation) => operation switch
    {
        "pause" => "paused", "resume" => "resumed", "complete" => "completed", _ => "snoozed",
    };
}
