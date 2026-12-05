using System.Net.Http.Json;
using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0055 slice 2a: a lab attempt is a canonical TrainingAttempt with an additive Lab payload set by Core. It never feeds the card,
// survives correction, assessment, export and the PostgreSQL round trip, can't be supplied by a caller, and leaves ordinary attempts
// serialising exactly as before.
public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task A_lab_payload_round_trips_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        Guid id;
        using (var host = new PostgresApiFactory(database.ConnectionString))
        {
            using var client = host.AuthorisedClient(); var session = await CreateSession(client);
            var q = LabAttemptPayloadTests.Q;
            var attempt = await LifeScenarioTests.Post<TrainingAttempt>(client, "/api/training/attempts",
                new SubmitTrainingAnswerRequest(Guid.NewGuid(), session.Id, q.Id, q.Version, TrainingMode.RapidDrill, "workers: 100"));
            id = attempt.Id;
            await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s => s.TrainingAttempts[id] = s.TrainingAttempts[id] with { Lab = LabAttemptPayloadTests.Payload });
        }
        using var restarted = new PostgresApiFactory(database.ConnectionString); using var reader = restarted.AuthorisedClient();
        var read = (await reader.GetFromJsonAsync<TrainingAttempt>($"/api/training/attempts/{id}", LifeScenarioTests.Json))!;
        Assert.Equal(("capacity", "capacity-v1", 1, 2), (read.Lab!.Kind, read.Lab.CalculatorVersion, read.Lab.Met, read.Lab.Criteria.Count));
    }
}

public sealed class LabAttemptPayloadTests
{
    internal static readonly TrainingQuestion Q = QuestionBank.All.First(q => DrillCatalog.Supports(TrainingMode.RapidDrill, q));
    internal static readonly LabAttemptPayload Payload = new("capacity", "capacity-v1", "capacity-rubric-v1", "workers: 100",
        [new("Workers", true), new("Bandwidth", false)]);
    private static void AssertPayload(LabAttemptPayload? lab)
    {
        Assert.Equal((Payload.Kind, Payload.CalculatorVersion, Payload.RubricVersion, Payload.Prediction), (lab!.Kind, lab.CalculatorVersion, lab.RubricVersion, lab.Prediction));
        Assert.Equal(Payload.Criteria, lab.Criteria.ToArray());
    }
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse("2026-12-05T00:30Z"); }

    // E222-1: under the approved policy a lab answer is never assessed or corrected (both refused before any write), and a lab payload
    // never folds into the card even when an assessment is present: that historical input is seeded directly to test the defensive fold.
    [Fact]
    public async Task A_lab_attempt_never_feeds_the_card_and_is_never_assessed_or_corrected()
    {
        var store = new InMemoryRuntimeStore(); var sessions = new InMemorySessionStore(); var clock = new Clock(); var sessionId = Guid.NewGuid();
        await sessions.AddAsync(new(sessionId, ActivityType.General, "Lab", SessionStatus.Active, null, null, clock.GetUtcNow(), clock.GetUtcNow(), []));
        var training = new TrainingService(store, sessions, clock);
        var answer = await training.SubmitAsync(new(Guid.NewGuid(), sessionId, Q.Id, Q.Version, TrainingMode.RapidDrill, "workers: 100"), default);
        var baseline = await store.ReadAsync(s => s.Learning[Q.Id]);
        await store.UpdateAsync(s =>                                                                     // as Core's lab submit will set it
        {
            var a = s.TrainingAttempts[answer.Id];
            var assessment = new TrainingAssessment(Guid.NewGuid(), 1, a.TextRevision, "self", "self-rubric-v1",
                [new(AssessmentDimension.TechnicalAccuracy, 4, "workers: 100", "Synthetic")], 4, "Europe/London", clock.GetUtcNow());
            s.TrainingAttempts[answer.Id] = a with { Lab = Payload, Assessments = [assessment], CanonicalAssessmentId = assessment.Id, Revision = a.Revision + 1 };
            Jarvis.Orchestrator.Training.TrainingProjection.Rebuild(s, Q.Id);
            return 0;
        });
        var card = await store.ReadAsync(s => s.Learning[Q.Id]);
        Assert.Equal((baseline.MasteryScore, baseline.StrongStreak, baseline.DueAt), (card.MasteryScore, card.StrongStreak, card.DueAt));   // diagnostic only

        var marked = await store.ReadAsync(s => s.TrainingAttempts[answer.Id]); var operations = await store.ReadAsync(s => s.TrainingOperations.Count);
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => training.AssessAsync(marked.Id, new(Guid.NewGuid(), marked.Revision, marked.TextRevision,
            [new(AssessmentDimension.TechnicalAccuracy, 4, "workers: 100", "Synthetic")]), default))).StatusCode);
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => training.CorrectAsync(answer.Id, new(Guid.NewGuid(), marked.Revision, "workers: 101"), default))).StatusCode);
        var after = await store.ReadAsync(s => s.TrainingAttempts[answer.Id]);
        Assert.Equal((marked.Revision, marked.CurrentAnswer, operations), (after.Revision, after.CurrentAnswer, await store.ReadAsync(s => s.TrainingOperations.Count)));
        AssertPayload(after.Lab);
        Assert.Equal(card.MasteryScore, (await store.ReadAsync(s => s.Learning[Q.Id])).MasteryScore);

        // An ordinary attempt on the same question still counts, and still serialises without a Lab field.
        var ordinary = await training.SubmitAsync(new(Guid.NewGuid(), sessionId, Q.Id, Q.Version, TrainingMode.RapidDrill, "await releases the thread"), default);
        Assert.DoesNotContain("\"Lab\"", JsonSerializer.Serialize(ordinary));
        await training.AssessAsync(ordinary.Id, new(Guid.NewGuid(), ordinary.Revision, ordinary.TextRevision,
            [new(AssessmentDimension.TechnicalAccuracy, 4, "await releases the thread", "Synthetic")]), default);
        Assert.Equal(4, (await store.ReadAsync(s => s.Learning[Q.Id])).MasteryScore);
    }

    [Fact]
    public void A_caller_cannot_supply_a_lab_payload_and_the_export_carries_it()
    {
        // A request can carry the owner's typed prediction (slice 3), never a grade: only Core writes a LabAttemptPayload.
        Assert.DoesNotContain(typeof(SubmitTrainingAnswerRequest).GetProperties(), p => p.Name == "Lab" || p.PropertyType == typeof(LabAttemptPayload));
        Assert.DoesNotContain(typeof(CorrectTrainingAnswerRequest).GetProperties(), p => p.Name == "Lab" || p.PropertyType == typeof(LabAttemptPayload));
        var json = JsonSerializer.Serialize(new TrainingAttempt(Guid.NewGuid(), Guid.NewGuid(), Q.Id, Q.Version, TrainingMode.RapidDrill, 1, 1, false,
            DateTimeOffset.UtcNow, [], [], Lab: Payload));
        var back = JsonSerializer.Deserialize<TrainingAttempt>(json)!;
        Assert.Equal(("capacity-rubric-v1", "workers: 100", 1), (back.Lab!.RubricVersion, back.Lab.Prediction, back.Lab.Met));
    }
}

// E209-1: the Lab payload is an answer copy, so every content-clearing transition removes it with the answers: deletion (repeated too),
// answer retention, and on PostgreSQL the persisted tombstone after a restart. Other live lab attempts keep theirs.
public sealed class LabAttemptPurgeTests
{
    internal const string Sentinel = "SENTINEL-PREDICTION-W9";
    internal static readonly LabAttemptPayload Secret = new("capacity", "capacity-v1", "capacity-rubric-v1", Sentinel, [new("Workers " + Sentinel, true)]);
    private sealed class Clock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }

    [Fact]
    public async Task Deletion_and_retention_clear_the_lab_payload()
    {
        var at = DateTimeOffset.Parse("2026-12-05T05:30Z"); var clock = new Clock(at);
        var store = new InMemoryRuntimeStore(); var sessions = new InMemorySessionStore(); var sessionId = Guid.NewGuid();
        await sessions.AddAsync(new(sessionId, ActivityType.General, "Lab", SessionStatus.Active, null, null, at, at, []));
        var training = new TrainingService(store, sessions, clock); var q = LabAttemptPayloadTests.Q;
        async Task<TrainingAttempt> LabAttempt()
        {
            var a = await training.SubmitAsync(new(Guid.NewGuid(), sessionId, q.Id, q.Version, TrainingMode.RapidDrill, "workers: 100"), default);
            await store.UpdateAsync(s => { s.TrainingAttempts[a.Id] = s.TrainingAttempts[a.Id] with { Lab = Secret }; return 0; });
            return await store.ReadAsync(s => s.TrainingAttempts[a.Id]);
        }
        var deleted = await LabAttempt(); var kept = await LabAttempt(); var aged = await LabAttempt();

        Assert.True(await ((IRuntimeStore)store).DeleteTrainingAttemptAsync(deleted.Id, deleted.Revision, clock));
        Assert.False(await ((IRuntimeStore)store).DeleteTrainingAttemptAsync(deleted.Id, deleted.Revision, clock));                // repeated: idempotent
        var tombstone = await store.ReadAsync(s => s.TrainingAttempts[deleted.Id]);
        Assert.Null(tombstone.Lab); Assert.NotNull(tombstone.DeletedAt);

        var later = at.AddDays(2);
        await store.UpdateAsync(s =>
        {
            s.TrainingAttempts[kept.Id] = s.TrainingAttempts[kept.Id] with { Answers = [s.TrainingAttempts[kept.Id].Answers[0] with { At = later }] };
            var policy = new RetentionPolicy(AnswerDays: 1); var selection = PrivacyData.Select(s, [], [], policy, later);
            Assert.Contains(aged.Id, selection.Training); Assert.DoesNotContain(kept.Id, selection.Training);
            PrivacyData.RetainRuntime(s, policy, later, selection); return 0;
        });
        Assert.Null(await store.ReadAsync(s => s.TrainingAttempts[aged.Id].Lab));
        Assert.Equal(Sentinel, await store.ReadAsync(s => s.TrainingAttempts[kept.Id].Lab!.Prediction));        // a live lab attempt keeps it
        Assert.DoesNotContain(Sentinel, await store.ReadAsync(s => JsonSerializer.Serialize(s.TrainingAttempts.Values.Where(a => a.DeletedAt is not null))));
    }
}

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task A_deleted_lab_attempt_keeps_no_payload_in_its_stored_row()
    {
        await using var database = await TestDatabase.CreateAsync();
        Guid id;
        using (var host = new PostgresApiFactory(database.ConnectionString))
        {
            using var client = host.AuthorisedClient(); var session = await CreateSession(client); var q = LabAttemptPayloadTests.Q;
            var attempt = await LifeScenarioTests.Post<TrainingAttempt>(client, "/api/training/attempts",
                new SubmitTrainingAnswerRequest(Guid.NewGuid(), session.Id, q.Id, q.Version, TrainingMode.RapidDrill, "workers: 100"));
            id = attempt.Id;
            await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s => s.TrainingAttempts[id] = s.TrainingAttempts[id] with { Lab = LabAttemptPurgeTests.Secret });
            using var deleted = await client.DeleteAsync($"/api/training/attempts/{id}?expectedRevision={attempt.Revision}");
            deleted.EnsureSuccessStatusCode();
        }
        using (var restarted = new PostgresApiFactory(database.ConnectionString))
            Assert.Null(await restarted.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.TrainingAttempts[id].Lab));
        await using var db = SchemaContext(database.ConnectionString);
        Assert.DoesNotContain(await db.RuntimeTrainingRows.AsNoTracking().Select(r => r.Json).ToListAsync(), json => json.Contains(LabAttemptPurgeTests.Sentinel));
    }
}
