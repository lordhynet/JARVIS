using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;

namespace Jarvis.Orchestrator.Lab;

/// <summary>
/// ADR 0049 §6 (ADR49-2): removing a Lab card removes every durable copy of it, modelled on <c>GeneratedPracticePrivacy.Purge</c>
/// and found through <see cref="LabProvenance.ItemId"/>: the live card, its projection baseline and baseline reviews, every review
/// (whose result is a full card snapshot) and manual sequence, its voice recalls, and its creation receipt, which is retired so a
/// replayed publish is refused and never re-created. Agent sources for it are invalidated. Owner answer 3: review history is
/// always deleted, whether the card was retired, quarantined or withdrawn. Runs inside the caller's Core transaction.
/// </summary>
public static class LabPracticeRemoval
{
    /// <summary>Reasons recorded on a lesson taken out of practice (ADR 0049 §5). Fixed codes, never text from a source.</summary>
    public const string OwnerRetired = "owner-retired", SourcePaused = "source-paused", SourceNotApproved = "source-not-approved",
        PermissionRemoved = "permission-removed", TermsChanged = "terms-changed";

    /// <summary>Removes every copy of the cards made from <paramref name="itemIds"/>; returns the card IDs removed.</summary>
    public static IReadOnlySet<Guid> RemoveCards(RuntimeState state, IReadOnlySet<Guid> itemIds, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(itemIds);
        if (itemIds.Count == 0) return new HashSet<Guid>();
        bool Lab(LearningItem? card) => card?.LabProvenance is { } p && itemIds.Contains(p.ItemId);

        var evidence = state.Learning.Values.Concat(state.TrainingBaselines.Values).Concat(state.Reviews.Values.Select(r => r.Result)).ToArray();
        var cardIds = evidence.Where(Lab).Select(c => c.Id)
            .Concat(state.CreationReceipts.Values.Where(r => Lab(r.Result)).Select(r => r.Result!.Id))
            .ToHashSet();
        LearningCreationReceipt.Retire(state, cardIds, at);
        foreach (var cardId in cardIds)
        {
            AgentRuntime.InvalidateSource(state, "learning", cardId);
            state.Learning.Remove(cardId); state.TrainingBaselines.Remove(cardId); state.TrainingBaselineReviews.Remove(cardId);
            foreach (var review in state.Reviews.Values.Where(r => r.Event.LearningItemId == cardId || Lab(r.Result)).ToArray())
            {
                state.Reviews.Remove(review.RequestId); state.TrainingManualSequences.Remove(review.RequestId);
            }
            foreach (var recall in state.VoiceRecalls.Values.Where(r => r.CardId == cardId).ToArray()) state.VoiceRecalls.Remove(recall.Id);
        }
        return cardIds;
    }

    /// <summary>
    /// ADR 0049 §5: after a source action, if the source no longer allows lessons (not approved, or not permitted to derive
    /// exercises), every published lesson from it is quarantined and its cards removed, in the same transaction. Exclusion is
    /// handled by <see cref="WithdrawAsync"/> instead. Returns how many lessons were quarantined.
    /// </summary>
    public static async Task<int> QuarantineAsync(ICoreTransactionWrites writes, string ownerScope, string sourceKey, string reason, DateTimeOffset at)
    {
        var published = await writes.ListPublishedLabItemsAsync(ownerScope, sourceKey);
        RemoveCards(writes.Runtime, published.Select(x => x.Id).ToHashSet(), at);
        foreach (var item in published)
            await writes.SaveLabDerivedItemAsync(item with { Status = LabDerivedItemStatus.Quarantined, Revision = item.Revision + 1, PromptHash = null, RemovedReason = reason });
        return published.Count;
    }

    /// <summary>Exclusion (ADR 0048 §9): the cards of the source's published lessons are removed before the lessons are withdrawn.</summary>
    public static async Task WithdrawAsync(ICoreTransactionWrites writes, string ownerScope, string sourceKey, DateTimeOffset at)
    {
        var published = await writes.ListPublishedLabItemsAsync(ownerScope, sourceKey);
        RemoveCards(writes.Runtime, published.Select(x => x.Id).ToHashSet(), at);
        await writes.WithdrawLabDerivedItemsAsync(ownerScope, sourceKey, at);
    }

    /// <summary>The quarantine reason for an action that leaves a source unable to give lessons.</summary>
    public static string ReasonFor(LabSourceAction action) => action switch
    {
        LabSourceAction.Pause => SourcePaused,
        LabSourceAction.SetRequested or LabSourceAction.SetNeverFetch => PermissionRemoved,
        // LREM-L1: a terms check only quarantines when it is material (it returns the source to proposed).
        LabSourceAction.RecordTerms => TermsChanged,
        _ => SourceNotApproved,
    };
}
