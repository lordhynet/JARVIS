using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Training;

/// <summary>
/// Decides whether a captured voice answer may be replayed. A voice answer's operation ID is derived from the conversation and the
/// capture, so the same capture always names the same attempt. Finding that attempt isn't enough to return it: the replay is decided
/// from the operation's receipt, exactly as <c>TrainingService</c> decides any other replay.
/// <list type="bullet">
/// <item>A missing receipt refuses. A receipt whose fingerprint was cleared by a purge refuses with <see cref="Purged"/>, checked
/// before anything else about the answer.</item>
/// <item>A removed answer is never replayed.</item>
/// <item>The receipt must belong to this attempt, be an answer receipt, and its fingerprint must equal the one this capture's text
/// produces for the attempt's own question, drill and step. Anything else is different input.</item>
/// </list>
/// Pure: it reads the state it is given and writes nothing.
/// </summary>
public static class CapturedAnswerReplay
{
    public const string Purged = "training_operation_purged";

    public static TrainingAttempt Require(RuntimeState state, Guid operation, TrainingAttempt previous, string? capturedText)
    {
        // The receipt comes first, as in TrainingService.Replay: every purge both removes the answer and clears the fingerprint, and
        // the caller must be told it was purged, not merely that it is gone.
        Guard.Require(state.TrainingOperations.TryGetValue(operation, out var receipt), 409, "That saved answer has no replay record; it cannot be replayed.");
        Guard.Require(!string.IsNullOrEmpty(receipt.Fingerprint), 409, "This training operation was purged; start a new practice request.", Purged);
        Guard.Require(previous.DeletedAt is null, 409, "That saved answer was removed; it cannot be replayed.");
        var text = capturedText?.Trim() ?? "";
        var expected = receipt.Kind switch
        {
            "submit" => TrainingService.SubmitFingerprint(previous.SessionId, previous.QuestionId, previous.QuestionVersion, previous.Mode, text, previous.Skipped,
                previous.DrillId, previous.StepIndex, previous.Confidence),
            GeneratedPracticeService.SubmitKind when previous is { DrillId: { } drill, StepIndex: { } step } =>
                GeneratedPracticeService.SubmitFingerprint(previous.SessionId, drill, step, text),
            _ => null,
        };
        Guard.Require(expected is not null && receipt.AttemptId == previous.Id && receipt.Fingerprint == expected, 409,
            "That saved answer belongs to different practice input; it cannot be replayed.");
        return previous;
    }
}
