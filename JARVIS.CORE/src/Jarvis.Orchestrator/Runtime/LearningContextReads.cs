using Jarvis.Contracts;

namespace Jarvis.Orchestrator.Runtime;

/// <summary>ADR 0063 slice 2: learning reads for the voice model's context, through the narrow ports only.</summary>
public static class LearningContextReads
{
    public const int ContextDueCount = 3, DuePageSize = 50;

    /// <summary>
    /// Pages the due cards in due order until <paramref name="count"/> general cards (not Lab, not private) are collected or the
    /// pages end. One page alone could miss general cards behind earlier Lab or private ones. Pages come in index order (DueAt,
    /// then id), so the first <paramref name="count"/> general cards found are the earliest due.
    /// </summary>
    public static async Task<IReadOnlyList<LearningItem>> DueGeneralAsync(IRuntimeReader runtime, DateTimeOffset now, int count, CancellationToken ct = default)
    {
        Guard.Require(count is >= 1 and <= LearningReadProjection.MaximumPageSize, 400, "Invalid due card count.");
        var found = new List<LearningItem>(); LearningDueCursor? after = null;
        do
        {
            var page = await runtime.ReadDueLearningPageAsync(now, DuePageSize, after, ct);
            found.AddRange(page.Items.Where(LearningOverviewBuilder.General));
            after = page.Next;
        } while (found.Count < count && after is not null);
        return found.OrderBy(c => c.DueAt).ThenBy(c => c.Id).Take(count).ToArray();
    }
}
