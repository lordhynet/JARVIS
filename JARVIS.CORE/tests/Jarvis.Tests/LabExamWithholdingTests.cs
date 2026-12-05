using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;

namespace Jarvis.Tests;

// ADR 0055 §3 (plan slice 3, withholding): while a lab exercise is an open exam step, the catalogue and the exercise detail mark it
// withheld, and the free calculators refuse its exact inputs (409) while other inputs still compute. Answering, revealing or cancelling
// the step ends it, and the calculators answer those inputs again.
public sealed class LabExamWithholdingTests
{
    private const string Labs = LabEndpoints.Prefix + "/labs";
    private static LabExercise Ex(string key) => LabExercises.All.Single(x => x.Key == key);
    private static async Task<HttpStatusCode> Status(HttpClient c, string path, object body) { using var r = await c.PostAsJsonAsync(path, body, LifeScenarioTests.Json); return r.StatusCode; }

    private static async Task<TrainingDrillView> StartExam(HttpClient owner, Guid session, LabExercise e) =>
        await LifeScenarioTests.Post<TrainingDrillView>(owner, "/api/training/drills", new StartTrainingDrillRequest(Guid.NewGuid(), session, TrainingMode.RapidDrill, e.Id, Exam: true));
    private static async Task<Guid> Session(HttpClient owner) =>
        (await LifeScenarioTests.Post<ConversationSession>(owner, "/api/sessions", new CreateSessionRequest(ActivityType.General, "Lab exam", "test-device"))).Id;

    [Fact]
    public async Task An_open_lab_exam_task_is_withheld_in_the_catalogue_and_its_exact_inputs_are_refused()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var session = await Session(owner);
        var capacity = Ex("capacity-orders"); var sort = Ex("insertion-sort-three"); var model = Ex("order-lines-model");
        Assert.Null((await owner.GetFromJsonAsync<LabExerciseView>($"{Labs}/exercises/{sort.Key}", LifeScenarioTests.Json))!.Withheld);
        Assert.DoesNotContain("\"withheld\"", await owner.GetStringAsync($"{Labs}/exercises"), StringComparison.OrdinalIgnoreCase);   // shape unchanged

        foreach (var e in new[] { capacity, sort, model }) await StartExam(owner, session, e);
        var catalogue = (await owner.GetFromJsonAsync<LabExerciseView[]>($"{Labs}/exercises", LifeScenarioTests.Json))!;
        Assert.Equal(new[] { capacity.Key, sort.Key, model.Key }.Order(), catalogue.Where(x => x.Withheld == true).Select(x => x.Key).Order());
        Assert.True((await owner.GetFromJsonAsync<LabExerciseView>($"{Labs}/exercises/{sort.Key}", LifeScenarioTests.Json))!.Withheld);

        Assert.Equal(HttpStatusCode.Conflict, await Status(owner, $"{Labs}/capacity", capacity.Capacity!));
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner, $"{Labs}/algorithm", new LabAlgorithmRequest(sort.Algorithm!.Algorithm, sort.Algorithm.Values)));
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner, $"{Labs}/data-model", model.Model!));
        // Any other inputs compute as usual.
        Assert.Equal(HttpStatusCode.OK, await Status(owner, $"{Labs}/capacity", capacity.Capacity! with { PeakRequestsPerSecond = 1_201 }));
        Assert.Equal(HttpStatusCode.OK, await Status(owner, $"{Labs}/algorithm", new LabAlgorithmRequest(sort.Algorithm.Algorithm, [3, 2, 1])));
        Assert.Equal(HttpStatusCode.OK, await Status(owner, $"{Labs}/algorithm", new LabAlgorithmRequest("merge-sort", sort.Algorithm.Values)));
        Assert.Equal(HttpStatusCode.OK, await Status(owner, $"{Labs}/data-model", model.Model! with { Dependencies = [] }));
        Assert.Equal(HttpStatusCode.OK, await Status(owner, $"{Labs}/algorithm", new LabAlgorithmRequest("binary-search", [1, 3, 5, 7, 9], Target: 9)));   // not open
    }

    // E225-1: with the sort exam open, a stray target (or any field the sort ignores) is refused as bad input, never answered with the
    // trace; omitted and null targets are the exact task (409). Binary search still takes its target, and after the exam ends the sort computes.
    [Theory]
    [InlineData("""{"algorithm":"insertion-sort","values":[3,1,2],"target":0}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"algorithm":"insertion-sort","values":[3,1,2],"target":9}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"algorithm":"insertion-sort","values":[3,1,2],"nodes":3}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"algorithm":"insertion-sort","values":[3,1,2],"start":0}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"algorithm":"insertion-sort","values":[3,1,2],"edges":[]}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"algorithm":"insertion-sort","values":[3,1,2]}""", HttpStatusCode.Conflict)]
    [InlineData("""{"algorithm":"insertion-sort","values":[3,1,2],"target":null}""", HttpStatusCode.Conflict)]
    [InlineData("""{"algorithm":"bfs","nodes":2,"values":[1]}""", HttpStatusCode.BadRequest)]
    [InlineData("""{"algorithm":"binary-search","values":[1,3,5],"target":5}""", HttpStatusCode.OK)]
    public async Task Fields_a_sort_ignores_never_get_past_an_open_task(string json, HttpStatusCode expected)
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var session = await Session(owner); var sort = Ex("insertion-sort-three");
        var exam = await StartExam(owner, session, sort);
        HttpRequestMessage Post() => new(HttpMethod.Post, $"{Labs}/algorithm") { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        using (var response = await owner.SendAsync(Post()))
        {
            Assert.Equal(expected, response.StatusCode);
            if (expected != HttpStatusCode.OK) Assert.DoesNotContain("\"steps\"", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }
        await LifeScenarioTests.Post<TrainingDrillView>(owner, $"/api/training/drills/{exam.Drill.Id}/cancel", new CancelTrainingDrillRequest(exam.Drill.Revision));
        using var after = await owner.SendAsync(Post());
        Assert.Equal(expected == HttpStatusCode.Conflict ? HttpStatusCode.OK : expected, after.StatusCode);           // released once the exam ends
    }

    [Fact]
    public async Task Answering_revealing_or_cancelling_ends_the_withholding()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var session = await Session(owner); var sort = Ex("insertion-sort-three"); var search = Ex("binary-search-nine"); var events = Ex("capacity-events");
        var request = new LabAlgorithmRequest(sort.Algorithm!.Algorithm, sort.Algorithm.Values);

        var answered = await StartExam(owner, session, sort);
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner, $"{Labs}/algorithm", request));
        await LifeScenarioTests.Post<TrainingAttempt>(owner, "/api/training/attempts", new SubmitTrainingAnswerRequest(Guid.NewGuid(), session, sort.Id, sort.Version,
            TrainingMode.RapidDrill, null, DrillId: answered.Drill.Id, StepIndex: 0, Prediction: new(Result: [1, 2, 3], Comparisons: 3, Swaps: 2)));
        Assert.Equal(HttpStatusCode.OK, await Status(owner, $"{Labs}/algorithm", request));
        Assert.Null((await owner.GetFromJsonAsync<LabExerciseView>($"{Labs}/exercises/{sort.Key}", LifeScenarioTests.Json))!.Withheld);

        var revealed = await StartExam(owner, session, search);
        var searchRequest = new LabAlgorithmRequest("binary-search", search.Algorithm!.Values, Target: search.Algorithm.Target);
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner, $"{Labs}/algorithm", searchRequest));
        await LifeScenarioTests.Post<TrainingDrillView>(owner, $"/api/training/drills/{revealed.Drill.Id}/steps/0/reveal", new RevealExamStepRequest(Guid.NewGuid(), revealed.Drill.Revision));
        Assert.Equal(HttpStatusCode.OK, await Status(owner, $"{Labs}/algorithm", searchRequest));

        var cancelled = await StartExam(owner, session, events);
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner, $"{Labs}/capacity", events.Capacity!));
        await LifeScenarioTests.Post<TrainingDrillView>(owner, $"/api/training/drills/{cancelled.Drill.Id}/cancel", new CancelTrainingDrillRequest(cancelled.Drill.Revision));
        Assert.Equal(HttpStatusCode.OK, await Status(owner, $"{Labs}/capacity", events.Capacity!));
    }
}
