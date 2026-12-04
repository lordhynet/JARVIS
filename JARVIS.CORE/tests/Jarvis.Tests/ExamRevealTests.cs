using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Tests;

// ADR 0052 slice 2: reveal makes an exam step assisted for good, and assisted attempts never feed the canonical card. In-memory stores.
public sealed class ExamRevealTests
{
    private sealed class Clock : TimeProvider { public DateTimeOffset Now = DateTimeOffset.Parse("2026-12-04T22:00Z"); public override DateTimeOffset GetUtcNow() => Now; }
    private sealed class Fixture
    {
        public readonly InMemoryRuntimeStore Store = new(); public readonly InMemorySessionStore Sessions = new(); public readonly Clock Clock = new();
        public readonly Guid SessionId = Guid.NewGuid();
        public TrainingDrillService Drills => new(Store, Sessions, Clock);
        public TrainingService Training => new(Store, Sessions, Clock);
        public async Task Init() => await Sessions.AddAsync(new(SessionId, ActivityType.General, "Exam", SessionStatus.Active, null, null, Clock.GetUtcNow(), Clock.GetUtcNow(), []));
        public Task<TrainingDrillView> Start(bool exam) => Drills.StartAsync(new(Guid.NewGuid(), SessionId, TrainingMode.RapidDrill, Q.Id, Exam: exam ? true : null), default);
        public Task<TrainingAttempt> Answer(TrainingDrill drill) => Training.SubmitAsync(new(Guid.NewGuid(), SessionId, Q.Id, Q.Version, TrainingMode.RapidDrill,
            "await releases the thread", DrillId: drill.Id, StepIndex: 0), default);
        public Task<TrainingAttempt> Assess(TrainingAttempt a, int score) => Training.AssessAsync(a.Id, new(Guid.NewGuid(), a.Revision, a.TextRevision,
            [new(AssessmentDimension.TechnicalAccuracy, score, "await releases the thread", "Synthetic")]), default);
        public Task<LearningItem> Card() => Store.ReadAsync(s => s.Learning[Q.Id]);
    }

    private static readonly TrainingQuestion Q = QuestionBank.All.First(q => DrillCatalog.Supports(TrainingMode.RapidDrill, q));
    private static async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

    [Fact]
    public async Task Revealing_an_open_step_shows_the_reference_and_the_answer_after_it_is_assisted_and_not_counted()
    {
        var f = new Fixture(); await f.Init();
        var exam = await f.Start(exam: true);
        Assert.Equal("", exam.Drill.Steps[0].Reference);
        var revealed = await f.Drills.RevealAsync(exam.Drill.Id, 0, new(Guid.NewGuid(), exam.Drill.Revision), default);
        Assert.Equal(Q.Reference, revealed.Drill.Steps[0].Reference);
        Assert.Equal([0], revealed.Drill.Exam!.AssistedSteps); Assert.Equal([0], revealed.Drill.Exam.ClosedSteps);
        var answer = await f.Answer(revealed.Drill);                                          // reveal-first still allows the first answer
        Assert.True(answer.Assisted);
        var baseline = await f.Card();
        await f.Assess(answer, 4);
        var card = await f.Card();
        Assert.Equal((baseline.MasteryScore, baseline.StrongStreak, baseline.DueAt), (card.MasteryScore, card.StrongStreak, card.DueAt));   // not counted
    }

    [Fact]
    public async Task Revealing_after_an_assessed_answer_marks_it_assisted_and_rebuilds_the_card()
    {
        var f = new Fixture(); await f.Init();
        var exam = await f.Start(exam: true);
        var answer = await f.Answer(exam.Drill);
        var before = await f.Card();
        var assessed = await f.Assess(answer, 4);
        Assert.Equal(4, (await f.Card()).MasteryScore);                                       // an unassisted exam answer counts
        var drill = await f.Store.ReadAsync(s => s.TrainingDrills[exam.Drill.Id]);
        await f.Drills.RevealAsync(exam.Drill.Id, 0, new(Guid.NewGuid(), drill.Revision), default);
        var marked = await f.Store.ReadAsync(s => s.TrainingAttempts[answer.Id]);
        Assert.True(marked.Assisted);
        Assert.Equal(assessed.Revision, marked.Revision);                                     // the attempt's own revision is untouched
        var card = await f.Card();
        Assert.Equal((before.MasteryScore, before.StrongStreak, before.DueAt), (card.MasteryScore, card.StrongStreak, card.DueAt));   // rebuilt without it
        // Correction and a later self-assessment keep it assisted.
        var corrected = await f.Training.CorrectAsync(answer.Id, new(Guid.NewGuid(), marked.Revision, "await releases the thread to the pool"), default);
        Assert.True(corrected.Assisted);
        Assert.True((await f.Assess(corrected, 3)).Assisted);
        var after = await f.Card();
        Assert.Equal((before.MasteryScore, before.StrongStreak, before.DueAt), (after.MasteryScore, after.StrongStreak, after.DueAt));   // still not counted
    }

    [Fact]
    public async Task Reveal_requests_are_bound_and_refused_where_they_dont_apply()
    {
        var f = new Fixture(); await f.Init();
        var exam = await f.Start(exam: true);
        var request = new RevealExamStepRequest(Guid.NewGuid(), exam.Drill.Revision);
        var first = await f.Drills.RevealAsync(exam.Drill.Id, 0, request, default);
        Assert.Equal(first.Drill.Revision, (await f.Drills.RevealAsync(exam.Drill.Id, 0, request, default)).Drill.Revision);   // replay
        Assert.Equal(409, await Status(() => f.Drills.RevealAsync(exam.Drill.Id, 1, request, default)));                      // same id, other step
        Assert.Equal(409, await Status(() => f.Drills.RevealAsync(exam.Drill.Id, 0, new(Guid.NewGuid(), exam.Drill.Revision), default)));   // stale
        var ordinary = await f.Start(exam: false);
        Assert.Equal(409, await Status(() => f.Drills.RevealAsync(ordinary.Drill.Id, 0, new(Guid.NewGuid(), ordinary.Drill.Revision), default)));
        var other = await f.Drills.StartAsync(new(Guid.NewGuid(), f.SessionId, TrainingMode.RapidDrill, QuestionBank.All.First(x => x.Id != Q.Id && DrillCatalog.Supports(TrainingMode.RapidDrill, x)).Id, Exam: true), default);
        var cancelled = await f.Drills.CancelAsync(other.Drill.Id, other.Drill.Revision, default);
        Assert.Equal(409, await Status(() => f.Drills.RevealAsync(cancelled.Drill.Id, 0, new(Guid.NewGuid(), cancelled.Drill.Revision), default)));
        Assert.Equal(404, await Status(() => f.Drills.RevealAsync(exam.Drill.Id, 5, new(Guid.NewGuid(), first.Drill.Revision), default)));
    }

    // E206-1: only the identical request replays, even after the exam moved on; the same id with a different expected revision is refused.
    // E206-2: a fresh request for an already-revealed step is refused with no change, so receipts and revisions can't grow, completed
    // drills included; old accepted requests still replay.
    [Fact]
    public async Task Reveal_receipts_bind_their_revision_and_cannot_grow_by_repetition()
    {
        var f = new Fixture(); await f.Init();
        var exam = await f.Start(exam: true);
        var original = new RevealExamStepRequest(Guid.NewGuid(), exam.Drill.Revision);
        await f.Drills.RevealAsync(exam.Drill.Id, 0, original, default);
        await f.Answer((await f.Store.ReadAsync(s => s.TrainingDrills[exam.Drill.Id])));          // the exam moves on and completes
        var after = await f.Store.ReadAsync(s => s.TrainingDrills[exam.Drill.Id]);
        Assert.Equal("Completed", after.Status);
        Assert.Equal(after.Revision, (await f.Drills.RevealAsync(exam.Drill.Id, 0, original, default)).Drill.Revision);   // identical replay
        Assert.Equal(409, await Status(() => f.Drills.RevealAsync(exam.Drill.Id, 0, original with { ExpectedRevision = 999 }, default)));
        for (var i = 0; i < 3; i++)
            Assert.Equal(409, await Status(() => f.Drills.RevealAsync(exam.Drill.Id, 0, new(Guid.NewGuid(), after.Revision), default)));
        var final = await f.Store.ReadAsync(s => s.TrainingDrills[exam.Drill.Id]);
        Assert.Equal((after.Revision, 1), (final.Revision, final.Exam!.RevealedBy!.Count));
        Assert.Equal(new ExamRevealReceipt(0, exam.Drill.Revision), final.Exam.RevealedBy[original.RequestId]);
    }

    [Fact]
    public async Task Without_an_exam_attempts_and_drills_serialise_as_before()
    {
        var f = new Fixture(); await f.Init();
        var ordinary = await f.Start(exam: false);
        var answer = await f.Answer(ordinary.Drill);
        Assert.DoesNotContain("\"Assisted\"", JsonSerializer.Serialize(answer));
        Assert.DoesNotContain("AssistedSteps", JsonSerializer.Serialize(await f.Start(exam: true)));
    }
}
