using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Tests;

// ADR 0052 slice 2 on PostgreSQL with two hosts: reveal and submit in either order, and concurrently, always end in one consistent record:
// the attempt is assisted exactly when its step was revealed, and a reveal that lost the race to a submit is a stale 409 that a retry
// with the fresh revision completes.
public sealed partial class PostgresSessionTests
{
    private static readonly TrainingQuestion RevealQuestion = QuestionBank.All.First(q => DrillCatalog.Supports(TrainingMode.RapidDrill, q));

    private static async Task<(TrainingAttempt? Attempt, TrainingDrill Drill)> RevealState(HttpClient client, Guid drillId)
    {
        var view = (await client.GetFromJsonAsync<TrainingDrillView>($"/api/training/drills/{drillId}", LifeScenarioTests.Json))!;
        var attempt = view.Answers.SingleOrDefault();
        return (attempt is null ? null : (await client.GetFromJsonAsync<TrainingAttempt>($"/api/training/attempts/{attempt.Id}", LifeScenarioTests.Json))!, view.Drill);
    }

    private static void AssertConsistent((TrainingAttempt? Attempt, TrainingDrill Drill) s)
    {
        var revealed = s.Drill.Exam!.AssistedSteps?.Contains(0) == true;
        if (s.Attempt is not null) Assert.Equal(revealed, s.Attempt.Assisted == true);
    }

    [PostgresFact]
    public async Task Reveal_and_submit_on_two_hosts_end_in_one_consistent_record()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var a = new PostgresApiFactory(database.ConnectionString); using var b = new PostgresApiFactory(database.ConnectionString);
        using var x = a.AuthorisedClient(); using var y = b.AuthorisedClient();
        var session = await CreateSession(x);
        async Task<TrainingDrillView> Exam() => await LifeScenarioTests.Post<TrainingDrillView>(x, "/api/training/drills",
            new StartTrainingDrillRequest(Guid.NewGuid(), session.Id, TrainingMode.RapidDrill, RevealQuestion.Id, Exam: true));
        Task<HttpResponseMessage> Reveal(HttpClient c, TrainingDrill d) =>
            c.PostAsJsonAsync($"/api/training/drills/{d.Id}/steps/0/reveal", new RevealExamStepRequest(Guid.NewGuid(), d.Revision), LifeScenarioTests.Json);
        Task<HttpResponseMessage> Submit(HttpClient c, TrainingDrill d) => c.PostAsJsonAsync("/api/training/attempts",
            new SubmitTrainingAnswerRequest(Guid.NewGuid(), session.Id, RevealQuestion.Id, RevealQuestion.Version, TrainingMode.RapidDrill, "await releases the thread",
                DrillId: d.Id, StepIndex: 0), LifeScenarioTests.Json);

        // Reveal on A, then submit on B: the answer is saved assisted.
        var first = await Exam();
        using (var r = await Reveal(x, first.Drill)) r.EnsureSuccessStatusCode();
        using (var s = await Submit(y, first.Drill)) s.EnsureSuccessStatusCode();
        var one = await RevealState(x, first.Drill.Id);
        Assert.True(one.Attempt!.Assisted); AssertConsistent(one);

        // Submit on A, then a reveal on B with the old revision is stale; a retry with the fresh revision marks the answer assisted.
        var second = await Exam();
        using (var s = await Submit(x, second.Drill)) s.EnsureSuccessStatusCode();
        using (var stale = await Reveal(y, second.Drill)) Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        AssertConsistent(await RevealState(y, second.Drill.Id));
        using (var retry = await Reveal(y, (await RevealState(y, second.Drill.Id)).Drill)) retry.EnsureSuccessStatusCode();
        var two = await RevealState(x, second.Drill.Id);
        Assert.True(two.Attempt!.Assisted); AssertConsistent(two);

        // Concurrently on the two hosts: whichever wins, the record is consistent, and at most one of the pair is refused.
        for (var i = 0; i < 3; i++)
        {
            var exam = await Exam();
            var results = await Task.WhenAll(Reveal(x, exam.Drill), Submit(y, exam.Drill));
            try
            {
                Assert.True(results[1].IsSuccessStatusCode);                                 // the answer is always accepted
                Assert.True(results[0].IsSuccessStatusCode || results[0].StatusCode == HttpStatusCode.Conflict);
                var state = await RevealState(x, exam.Drill.Id);
                AssertConsistent(state);
                Assert.Equal(results[0].IsSuccessStatusCode, state.Attempt!.Assisted == true);
            }
            finally { foreach (var r in results) r.Dispose(); }
            var after = await RevealState(x, exam.Drill.Id);
            if (after.Drill.Status == "Active")
                await LifeScenarioTests.Post<TrainingDrillView>(x, $"/api/training/drills/{exam.Drill.Id}/cancel", new CancelTrainingDrillRequest(after.Drill.Revision));
        }
    }
}
