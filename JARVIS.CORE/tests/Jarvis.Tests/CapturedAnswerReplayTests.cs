using System.Security.Cryptography;
using System.Text;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Tests;

// A captured voice answer is replayed only when its receipt says so: same attempt, an answer receipt, a matching fingerprint,
// not purged and not removed. Also pins the stored fingerprint formats, which receipts written by earlier builds depend on.
public sealed class CapturedAnswerReplayTests
{
    private static readonly Guid Session = Guid.Parse("11111111-1111-1111-1111-111111111111"), Question = Guid.Parse("22222222-2222-2222-2222-222222222222"),
        Drill = Guid.Parse("33333333-3333-3333-3333-333333333333"), Operation = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly DateTimeOffset At = new(2026, 12, 3, 5, 0, 0, TimeSpan.Zero);
    private const string Text = "Use an idempotency key at the ledger.";

    private static string Sha(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    private static TrainingAttempt Attempt(DateTimeOffset? deletedAt = null) => new(Operation, Session, Question, 3, TrainingMode.DeepDive, 7, 1, false, At,
        [new(1, Text, "voice", At)], [], DeletedAt: deletedAt, DrillId: Drill, StepIndex: 2);

    private static RuntimeState State(string kind, string fingerprint, Guid? attemptId = null, TrainingAttempt? attempt = null)
    {
        var state = new RuntimeState();
        var saved = attempt ?? Attempt();
        state.TrainingAttempts[saved.Id] = saved;
        state.TrainingOperations[Operation] = new(kind, attemptId ?? saved.Id, fingerprint);
        return state;
    }

    private static string Authored(string text = Text) => TrainingService.SubmitFingerprint(Session, Question, 3, TrainingMode.DeepDive, text, false, Drill, 2);
    private static string Generated(string text = Text) => GeneratedPracticeService.SubmitFingerprint(Session, Drill, 2, text);

    private static DomainException Refused(RuntimeState state, string? text = Text, TrainingAttempt? attempt = null) =>
        Assert.Throws<DomainException>(() => CapturedAnswerReplay.Require(state, Operation, attempt ?? state.TrainingAttempts[Operation], text));

    [Fact]
    public void The_stored_fingerprint_formats_are_unchanged()
    {
        Assert.Equal(Sha("{\"SessionId\":\"11111111-1111-1111-1111-111111111111\",\"Id\":\"22222222-2222-2222-2222-222222222222\",\"Version\":3,\"Mode\":3," +
            "\"text\":\"Use an idempotency key at the ledger.\",\"Skipped\":false,\"DrillId\":\"33333333-3333-3333-3333-333333333333\",\"StepIndex\":2}"), Authored());
        Assert.Equal(Sha("{\"SessionId\":\"11111111-1111-1111-1111-111111111111\",\"Id\":\"22222222-2222-2222-2222-222222222222\",\"Version\":3,\"Mode\":0," +
            "\"text\":\"abc\",\"Skipped\":true}"), TrainingService.SubmitFingerprint(Session, Question, 3, TrainingMode.RapidDrill, "abc", true, null, null));
        Assert.Equal(Sha("{\"Version\":1,\"SessionId\":\"11111111-1111-1111-1111-111111111111\",\"drillId\":\"33333333-3333-3333-3333-333333333333\",\"stepIndex\":2," +
            "\"text\":\"Use an idempotency key at the ledger.\"}"), Generated());
    }

    [Fact]
    public void The_same_capture_replays_an_authored_or_a_generated_answer()
    {
        var authored = State("submit", Authored());
        Assert.Same(authored.TrainingAttempts[Operation], CapturedAnswerReplay.Require(authored, Operation, authored.TrainingAttempts[Operation], Text));
        // Surrounding space is ignored, as it is when the answer is first saved.
        Assert.Same(authored.TrainingAttempts[Operation], CapturedAnswerReplay.Require(authored, Operation, authored.TrainingAttempts[Operation], "  " + Text + " "));
        var generated = State(GeneratedPracticeService.SubmitKind, Generated());
        Assert.Same(generated.TrainingAttempts[Operation], CapturedAnswerReplay.Require(generated, Operation, generated.TrainingAttempts[Operation], Text));
    }

    [Fact]
    public void A_purged_receipt_refuses_with_its_own_code()
    {
        var refusal = Refused(State("submit", ""));
        Assert.Equal((409, CapturedAnswerReplay.Purged), (refusal.StatusCode, refusal.Code));
        Assert.Equal("training_operation_purged", CapturedAnswerReplay.Purged);
    }

    [Fact]
    public void A_missing_receipt_or_a_removed_answer_refuses()
    {
        var none = new RuntimeState(); none.TrainingAttempts[Operation] = Attempt();
        Assert.Equal(409, Refused(none).StatusCode);
        // Removed but not purged: the receipt still has its fingerprint, so the refusal is the plain one.
        var removed = Refused(State("submit", Authored(), attempt: Attempt(deletedAt: At)));
        Assert.Equal((409, null, "That saved answer was removed; it cannot be replayed."), (removed.StatusCode, removed.Code, removed.Message));
    }

    // REPLAY1: every real purge removes the answer AND clears the fingerprint. The caller must be told it was purged.
    [Fact]
    public void A_purged_answer_refuses_as_purged_although_it_is_also_removed()
    {
        foreach (var kind in new[] { "submit", GeneratedPracticeService.SubmitKind })
        {
            var purged = Refused(State(kind, "", attempt: Attempt(deletedAt: At) with { Answers = [] }));
            Assert.Equal((409, CapturedAnswerReplay.Purged), (purged.StatusCode, purged.Code));
        }
    }

    [Fact]
    public void Different_input_refuses()
    {
        Assert.Equal(409, Refused(State("submit", Authored()), "A different answer.").StatusCode);                  // other text
        Assert.Equal(409, Refused(State("submit", Authored()), null).StatusCode);                                   // the capture is gone
        Assert.Equal(409, Refused(State("submit", Authored("something else"))).StatusCode);                          // other stored fingerprint
        Assert.Equal(409, Refused(State("submit", Authored(), attemptId: Guid.NewGuid())).StatusCode);               // a receipt for another attempt
        Assert.Equal(409, Refused(State("assess", Authored())).StatusCode);                                          // not an answer receipt
        Assert.Equal(409, Refused(State("submit", Generated())).StatusCode);                                         // the other kind's fingerprint
        Assert.Equal(409, Refused(State(GeneratedPracticeService.SubmitKind, Authored())).StatusCode);
        // A generated receipt for an attempt with no drill step can't be matched.
        var loose = State(GeneratedPracticeService.SubmitKind, Generated(), attempt: Attempt() with { DrillId = null, StepIndex = null });
        Assert.Equal(409, Refused(loose).StatusCode);
        // Nothing is written by a refusal or a replay.
        var state = State("submit", Authored());
        var before = System.Text.Json.JsonSerializer.Serialize(new { state.TrainingAttempts, state.TrainingOperations });
        Refused(state, "A different answer."); CapturedAnswerReplay.Require(state, Operation, state.TrainingAttempts[Operation], Text);
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(new { state.TrainingAttempts, state.TrainingOperations }));
    }
}
