using Jarvis.Contracts;

namespace Jarvis.Orchestrator.Runtime;

/// <summary>
/// VRRS-M1: inside a one-card write, the whole learning store on the runtime state is unavailable (any access fails closed), so the
/// store's learning diff can never overwrite the card, review or sequence the unit writes.
/// </summary>
public static class LearningCardGuard
{
    public const string Message = "Use the learning card unit; the whole learning store is not available in this write.";
    public static void Close(RuntimeState state) => state.DeferLearningProperties(() => throw new InvalidOperationException(Message));
}

/// <summary>
/// ADR 0063 §3: one card's learning rows, locked for a single write: the card, the review already recorded for this request (a
/// replay), and the training sequence when the card has a training baseline. The callback decides at most one review through the
/// shared <see cref="LearningService.DecideReview"/>; the store writes the card, the review and any manual sequence in the same
/// transaction as the runtime change, without loading any other card or review.
/// </summary>
public sealed class LearningCardUnit(Guid cardId, Guid reviewRequestId, LearningItem? card, LearningReview? replay, long? nextSequence)
{
    public Guid CardId { get; } = cardId;
    /// <summary>VRRS-M2: the one review request this write locked; a review under any other request id is refused.</summary>
    public Guid ReviewRequestId { get; } = reviewRequestId;
    public LearningItem? Card { get; } = card;
    public LearningReview? Replay { get; } = replay;
    public long? NextSequence { get; } = nextSequence;
    /// <summary>The review to write, set by <see cref="Review"/> when it adds one (never for a replay).</summary>
    public LearningReviewChange? Change { get; private set; }

    public LearningItem Review(ReviewLearningRequest request, DateTimeOffset now, string timingSource)
    {
        Guard.Require(Change is null, 409, "This card was already reviewed in this write.");
        LearningService.ValidateReview(request);
        Guard.Require(request.RequestId == ReviewRequestId, 409, "This write is bound to another review request.");
        Guard.Require(Replay is null || Replay.RequestId == request.RequestId, 409, "RequestId was used for a different review.");
        var change = LearningService.DecideReview(CardId, request, now, Replay, Replay is null ? Card : null, Replay is null ? NextSequence : null, timingSource);
        if (change.AddedReview is not null) Change = change;
        return change.Result;
    }
}
