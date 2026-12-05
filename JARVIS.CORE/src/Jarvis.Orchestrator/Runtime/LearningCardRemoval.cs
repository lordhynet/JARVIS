using Jarvis.Orchestrator.Training;
using Jarvis.Orchestrator.Workflows;

namespace Jarvis.Orchestrator.Runtime;

/// <summary>
/// Removes cards and everything derived from them, in the caller's transaction: creation receipts retired, agent sources invalidated, the
/// card, its baseline and baseline reviews, its reviews and manual sequences, its voice recalls, and its (non-practice) attempts
/// tombstoned with their content, reasoning and operation fingerprints cleared. Shared by the recording purge and CV claim retirement
/// (ADR 0057 §1a); extracted from RecordedPracticePrivacy.Purge without changing it.
/// </summary>
public static class LearningCardRemoval
{
    public static void Remove(RuntimeState state, IReadOnlySet<Guid> cardIds, DateTimeOffset at)
    {
        LearningCreationReceipt.Retire(state, cardIds, at);
        foreach (var cardId in cardIds) {
            AgentRuntime.InvalidateSource(state, "learning", cardId); state.Learning.Remove(cardId);
            state.TrainingBaselines.Remove(cardId); state.TrainingBaselineReviews.Remove(cardId);
            foreach (var review in state.Reviews.Values.Where(r => r.Event.LearningItemId == cardId).ToArray()) {
                state.Reviews.Remove(review.RequestId); state.TrainingManualSequences.Remove(review.RequestId);
            }
            foreach (var recall in state.VoiceRecalls.Values.Where(r => r.CardId == cardId).ToArray()) state.VoiceRecalls.Remove(recall.Id);
        }
        var attempts = state.TrainingAttempts.Values.Where(a => a.Practice is null && cardIds.Contains(a.QuestionId)).ToArray();   // PF-04: never a practice turn
        foreach (var attempt in attempts) {
            var changed = attempt.DeletedAt is null || attempt.Answers.Count != 0 || attempt.Assessments.Count != 0 || attempt.CanonicalAssessmentId is not null || attempt.Lab is not null;
            state.TrainingAttempts[attempt.Id] = attempt with { Revision = changed ? checked(attempt.Revision + 1) : attempt.Revision,
                DeletedAt = attempt.DeletedAt ?? at, Answers = [], Assessments = [], CanonicalAssessmentId = null, Lab = null };
            ReasoningLifecycle.Retire(state, attempt.Id);
        }
        var attemptIds = attempts.Select(a => a.Id).ToHashSet();
        foreach (var operation in state.TrainingOperations.Where(x => attemptIds.Contains(x.Value.AttemptId)).ToArray())
            state.TrainingOperations[operation.Key] = operation.Value with { Fingerprint = "" };
    }
}
