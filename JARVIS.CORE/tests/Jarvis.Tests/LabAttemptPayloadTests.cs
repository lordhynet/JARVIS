using System.Net.Http.Json;
using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;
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

    [Fact]
    public async Task A_lab_attempt_never_feeds_the_card_and_keeps_its_payload_through_correction_and_assessment()
    {
        var store = new InMemoryRuntimeStore(); var sessions = new InMemorySessionStore(); var clock = new Clock(); var sessionId = Guid.NewGuid();
        await sessions.AddAsync(new(sessionId, ActivityType.General, "Lab", SessionStatus.Active, null, null, clock.GetUtcNow(), clock.GetUtcNow(), []));
        var training = new TrainingService(store, sessions, clock);
        var answer = await training.SubmitAsync(new(Guid.NewGuid(), sessionId, Q.Id, Q.Version, TrainingMode.RapidDrill, "workers: 100"), default);
        var baseline = await store.ReadAsync(s => s.Learning[Q.Id]);
        await store.UpdateAsync(s =>                                                                     // as Core's lab submit will set it
        {
            s.TrainingAttempts[answer.Id] = s.TrainingAttempts[answer.Id] with { Lab = Payload };
            return 0;
        });
        var marked = await store.ReadAsync(s => s.TrainingAttempts[answer.Id]);
        var assessed = await training.AssessAsync(marked.Id, new(Guid.NewGuid(), marked.Revision, marked.TextRevision,
            [new(AssessmentDimension.TechnicalAccuracy, 4, "workers: 100", "Synthetic")]), default);
        AssertPayload(assessed.Lab);
        var card = await store.ReadAsync(s => s.Learning[Q.Id]);
        Assert.Equal((baseline.MasteryScore, baseline.StrongStreak, baseline.DueAt), (card.MasteryScore, card.StrongStreak, card.DueAt));   // diagnostic only
        var corrected = await training.CorrectAsync(answer.Id, new(Guid.NewGuid(), assessed.Revision, "workers: 101"), default);
        AssertPayload(corrected.Lab);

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
        Assert.DoesNotContain(typeof(SubmitTrainingAnswerRequest).GetProperties(), p => p.Name == "Lab");
        Assert.DoesNotContain(typeof(CorrectTrainingAnswerRequest).GetProperties(), p => p.Name == "Lab");
        var json = JsonSerializer.Serialize(new TrainingAttempt(Guid.NewGuid(), Guid.NewGuid(), Q.Id, Q.Version, TrainingMode.RapidDrill, 1, 1, false,
            DateTimeOffset.UtcNow, [], [], Lab: Payload));
        var back = JsonSerializer.Deserialize<TrainingAttempt>(json)!;
        Assert.Equal(("capacity-rubric-v1", "workers: 100", 1), (back.Lab!.RubricVersion, back.Lab.Prediction, back.Lab.Met));
    }
}
