using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0055 plan D55-I2: a no-card lab attempt is never corrected, self-assessed or given AI feedback. Each is refused with a 409 before any
// write, so no revision moves, no receipt is written and no card or baseline appears; assistance is kept; deletion still works and clears
// the payload. Through the real routes on memory and PostgreSQL. No producer exists yet, so the attempt is seeded on the canonical store.
public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Lab_attempt_guards_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString);
        using var client = host.AuthorisedClient();
        await LabAttemptGuardTests.Exercise(host.Services, client, await CreateSession(client));
    }
}

public sealed class LabAttemptGuardTests
{
    [Fact]
    public async Task Lab_attempt_guards_in_memory()
    {
        using var host = new JarvisApiFactory(); using var client = host.CreateAuthorisedClient();
        using var created = await client.PostAsJsonAsync("/api/sessions", new { activity = "General", title = "Lab", deviceId = (string?)null }, LifeScenarioTests.Json);
        created.EnsureSuccessStatusCode();
        await Exercise(host.Services, client, (await created.Content.ReadFromJsonAsync<ConversationSession>(LifeScenarioTests.Json))!);
    }

    internal static async Task Exercise(IServiceProvider services, HttpClient client, ConversationSession session)
    {
        var store = services.GetRequiredService<IRuntimeStore>();
        var exercise = LabExercises.All.First(); var payload = LabExercises.Grade(exercise, new());
        var id = Guid.NewGuid();
        await store.UpdateAsync(s =>
        {
            s.TrainingAttempts[id] = new TrainingAttempt(id, session.Id, exercise.Id, exercise.Version, TrainingMode.RapidDrill, s.NextTrainingSequence++, 1, false,
                DateTimeOffset.UtcNow, [new(1, payload.Prediction, "text_only", DateTimeOffset.UtcNow)], [], Assisted: true, Lab: payload);
            return 0;
        });
        var before = await store.ReadAsync(s => (s.TrainingAttempts[id].Revision, s.TrainingOperations.Count));

        async Task Refused(HttpResponseMessage response)
        {
            using (response)
            {
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Contains("lab", (await response.Content.ReadAsStringAsync()).ToLowerInvariant());
            }
        }
        await Refused(await client.PatchAsJsonAsync($"/api/training/attempts/{id}/answer", new CorrectTrainingAnswerRequest(Guid.NewGuid(), 1, "a different prediction"), LifeScenarioTests.Json));
        await Refused(await client.PostAsJsonAsync($"/api/training/attempts/{id}/assessments",
            new SelfAssessmentRequest(Guid.NewGuid(), 1, 1, [new(AssessmentDimension.TechnicalAccuracy, 2, null, "Self")]), LifeScenarioTests.Json));
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => services.GetRequiredService<Jarvis.Orchestrator.Training.TrainingService>()
            .AssessAiAsync(id, new(Guid.NewGuid(), 1, 1, [new(AssessmentDimension.TechnicalAccuracy, 2, null, "AI")]), "fixture-model", default))).StatusCode);   // AI feedback, through the same guard

        await store.ReadAsync(s =>
        {
            Assert.Equal(before, (s.TrainingAttempts[id].Revision, s.TrainingOperations.Count));                    // nothing written
            Assert.Equal((true, payload.Prediction), (s.TrainingAttempts[id].Assisted == true, s.TrainingAttempts[id].Lab!.Prediction));
            Assert.False(s.Learning.ContainsKey(exercise.Id)); Assert.False(s.TrainingBaselines.ContainsKey(exercise.Id));   // no card or baseline made
            return 0;
        });

        using (var deleted = await client.DeleteAsync($"/api/training/attempts/{id}?expectedRevision=1")) deleted.EnsureSuccessStatusCode();
        Assert.Null(await store.ReadAsync(s => s.TrainingAttempts[id].Lab));                                          // deletion still works
    }
}
