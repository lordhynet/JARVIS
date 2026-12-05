using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Cqrs.Training;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Tests;

// ADR 0052 slice 3: provenance counts on the dashboard (exam, assisted, ordinary; legacy stays ordinary and serialises as before), and
// an optional 1–5 confidence stored with the attempt and shown beside the score, bound into the request identity only when given.
public sealed class ExamProvenanceTests
{
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse("2026-12-05T02:30Z"); }
    private sealed class Fixture
    {
        public readonly InMemoryRuntimeStore Store = new(); public readonly InMemorySessionStore Sessions = new(); public readonly Clock Clock = new();
        public readonly Guid SessionId = Guid.NewGuid();
        public TrainingDrillService Drills => new(Store, Sessions, Clock);
        public TrainingService Training => new(Store, Sessions, Clock);
        public Task<TrainingDashboard> Dashboard() => new TrainingQueryHandlers(Store, Clock).HandleAsync(new GetTrainingDashboard("Europe/London"));
        public async Task Init() => await Sessions.AddAsync(new(SessionId, ActivityType.General, "Exam", SessionStatus.Active, null, null, Clock.GetUtcNow(), Clock.GetUtcNow(), []));
        public Task<TrainingDrillView> Start(TrainingQuestion q, bool exam) => Drills.StartAsync(new(Guid.NewGuid(), SessionId, TrainingMode.RapidDrill, q.Id, Exam: exam ? true : null), default);
        public Task<TrainingAttempt> Answer(TrainingQuestion q, Guid? drill = null, int? confidence = null, Guid? request = null) =>
            Training.SubmitAsync(new(request ?? Guid.NewGuid(), SessionId, q.Id, q.Version, TrainingMode.RapidDrill, "await releases the thread",
                DrillId: drill, StepIndex: drill is null ? null : 0, Confidence: confidence), default);
    }

    private static readonly TrainingQuestion[] Qs = QuestionBank.All.Where(q => DrillCatalog.Supports(TrainingMode.RapidDrill, q)).Take(3).ToArray();

    [Fact]
    public async Task The_dashboard_counts_exam_assisted_and_ordinary_attempts_and_says_nothing_without_exams()
    {
        var f = new Fixture(); await f.Init();
        await f.Answer(Qs[0]);                                                              // ordinary, no drill
        var legacy = await f.Dashboard();
        Assert.Null(legacy.Provenance);
        Assert.DoesNotContain("Provenance", JsonSerializer.Serialize(legacy));            // no exams: byte-for-byte as before

        var exam = await f.Start(Qs[1], exam: true);
        await f.Answer(Qs[1], exam.Drill.Id);                                               // an unassisted exam answer
        var revealed = await f.Start(Qs[2], exam: true);
        await f.Drills.RevealAsync(revealed.Drill.Id, 0, new(Guid.NewGuid(), revealed.Drill.Revision), default);
        await f.Answer(Qs[2], revealed.Drill.Id);                                           // assisted
        var ordinaryDrill = await f.Start(Qs[0], exam: false);
        await f.Answer(Qs[0], ordinaryDrill.Drill.Id);                                      // an ordinary drill answer
        Assert.Equal(new TrainingProvenanceCounts(Exam: 1, Assisted: 1, Ordinary: 2), (await f.Dashboard()).Provenance);
    }

    // A card shows how many of its attempts were assisted and left out; a reveal after an answer counts too; ordinary cards have no entry.
    [Fact]
    public async Task Each_card_reports_its_assisted_attempts_not_counted()
    {
        var f = new Fixture(); await f.Init();
        var first = await f.Start(Qs[0], exam: true);
        await f.Drills.RevealAsync(first.Drill.Id, 0, new(Guid.NewGuid(), first.Drill.Revision), default);
        await f.Answer(Qs[0], first.Drill.Id);                                              // reveal, then answer
        var second = await f.Start(Qs[0], exam: true);
        await f.Answer(Qs[0], second.Drill.Id);
        var drill = await f.Store.ReadAsync(s => s.TrainingDrills[second.Drill.Id]);
        await f.Drills.RevealAsync(second.Drill.Id, 0, new(Guid.NewGuid(), drill.Revision), default);   // answer, then reveal
        await f.Answer(Qs[1]);                                                               // an ordinary card
        var counts = await new TrainingQueryHandlers(f.Store, f.Clock).HandleAsync(new ListCardAssistance());
        Assert.Equal(new CardAssistance(Qs[0].Id, 2), Assert.Single(counts));
    }

    // E211-1: every summary row says what kind of evidence it is, from the same classifier as the counts; ordinary rows carry nothing new.
    [Fact]
    public async Task Each_summary_row_carries_its_provenance()
    {
        var f = new Fixture(); await f.Init();
        var ordinary = await f.Answer(Qs[0]);
        var exam = await f.Start(Qs[1], exam: true); var independent = await f.Answer(Qs[1], exam.Drill.Id);
        var first = await f.Start(Qs[2], exam: true);
        await f.Drills.RevealAsync(first.Drill.Id, 0, new(Guid.NewGuid(), first.Drill.Revision), default);
        var revealFirst = await f.Answer(Qs[2], first.Drill.Id);                                            // reveal, then answer
        var second = await f.Start(Qs[0], exam: true); var answerFirst = await f.Answer(Qs[0], second.Drill.Id);
        var drill = await f.Store.ReadAsync(s => s.TrainingDrills[second.Drill.Id]);
        await f.Drills.RevealAsync(second.Drill.Id, 0, new(Guid.NewGuid(), drill.Revision), default);   // answer, then reveal
        var expected = new Dictionary<Guid, string?> { [ordinary.Id] = null, [independent.Id] = "exam", [revealFirst.Id] = "assisted", [answerFirst.Id] = "assisted" };
        var queries = new TrainingQueryHandlers(f.Store, f.Clock);
        foreach (var rows in new[] { await queries.HandleAsync(new ListTraining(f.SessionId)), (await f.Dashboard()).RecentAttempts })
        {
            Assert.Equal(expected.Count, rows.Count);
            Assert.All(rows, row => Assert.Equal(expected[row.Id], row.Provenance));
        }
        Assert.DoesNotContain("Provenance", JsonSerializer.Serialize((await f.Dashboard()).RecentAttempts.Single(r => r.Id == ordinary.Id)));
        Assert.Equal(new TrainingProvenanceCounts(1, 2, 1), (await f.Dashboard()).Provenance);              // the same classifier
    }

    [Fact]
    public async Task Confidence_is_stored_shown_bounded_and_bound_into_the_request()
    {
        var f = new Fixture(); await f.Init();
        var request = Guid.NewGuid();
        var attempt = await f.Answer(Qs[0], confidence: 4, request: request);
        Assert.Equal(4, attempt.Confidence);
        Assert.Equal(4, (await f.Dashboard()).RecentAttempts.Single().Confidence);
        Assert.Equal(attempt.Id, (await f.Answer(Qs[0], confidence: 4, request: request)).Id);                          // replay
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => f.Answer(Qs[0], confidence: 2, request: request))).StatusCode);
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => f.Answer(Qs[0], request: request))).StatusCode);
        foreach (var bad in new[] { 0, 6 })
            Assert.Equal(400, (await Assert.ThrowsAsync<DomainException>(() => f.Answer(Qs[0], confidence: bad))).StatusCode);
        var plain = await f.Answer(Qs[1]);
        Assert.DoesNotContain("Confidence", JsonSerializer.Serialize(plain));
        Assert.Equal(TrainingService.SubmitFingerprint(f.SessionId, Qs[1].Id, Qs[1].Version, TrainingMode.RapidDrill, "await releases the thread", false, null, null),
            TrainingService.SubmitFingerprint(f.SessionId, Qs[1].Id, Qs[1].Version, TrainingMode.RapidDrill, "await releases the thread", false, null, null, null));
    }
}
