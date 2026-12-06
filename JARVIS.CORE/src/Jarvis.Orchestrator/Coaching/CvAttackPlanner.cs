using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Coaching;

/// <summary>
/// ADR 0057 §1: which saved CV claims a CV Attack session asks, and in what order. Claims not yet marked come first, then those marked
/// "needs work", then defended ones; within each, the least recently marked (marking is how an attack ends) first, then by story and text.
/// At most five. Each carries the fixed challenge ladder built from its own words. Read-only and deterministic: no model.
/// </summary>
public static class CvAttackPlanner
{
    public const int MaxClaims = 5;
    public const string Exercise = "cv-defence";

    public static CvAttackPlan Plan(RuntimeState state, int limit = MaxClaims)
    {
        Guard.Require(limit is >= 1 and <= MaxClaims, 400, $"A CV Attack session asks 1 to {MaxClaims} claims.");
        var items = state.Stories.Values
            .SelectMany(story => (story.Content.CvClaims ?? []).Where(c => !string.IsNullOrWhiteSpace(c) && c.Length <= CvAttackLadder.MaxClaimLength)
                .Select(text => (Story: story, Text: text, Hash: CvClaims.Hash(text))).DistinctBy(x => x.Hash))
            .Select(x => (x.Story, x.Text, x.Hash, Status: state.CvClaimStatuses.GetValueOrDefault(CvClaims.Key(x.Story.Id, x.Hash))))
            .OrderBy(x => x.Status is null ? 0 : x.Status.Mark == CvClaims.NeedsWork ? 1 : 2)
            .ThenBy(x => x.Status?.MarkedAt ?? DateTimeOffset.MinValue)
            .ThenBy(x => x.Story.Content.Title, StringComparer.Ordinal).ThenBy(x => x.Story.Id).ThenBy(x => x.Hash, StringComparer.Ordinal)
            .Take(limit)
            .Select(x => new CvAttackItem(x.Story.Id, x.Story.Version, x.Story.Content.Title, x.Hash, x.Text, x.Status?.Mark, x.Status?.Revision ?? 0,
                CvAttackLadder.For(x.Text).Select(c => new CvAttackChallenge(c.Rung, c.Question)).ToArray()))
            .ToArray();
        return new CvAttackPlan(CvAttackLadder.Version, Exercise, items);
    }
}
