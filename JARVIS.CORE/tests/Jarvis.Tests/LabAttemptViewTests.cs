using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0055 plan D55-I1: the Lab attempt list and replay read the same canonical attempts the interview readers leave out. Lab attempts
// (graded, assisted, skipped) appear, newest first; ordinary and deleted attempts never do. A replay shows the exercise version it
// answered and the worked solution from its pinned calculator, withheld while that version is an open exam step, and a notice (never a
// recomputation) when the calculator that graded it is gone.
public sealed class LabAttemptViewTests
{
    private const string Attempts = LabEndpoints.Prefix + "/labs/attempts";
    private static readonly LabExercise Sort = LabExercises.All.Single(x => x.Key == "insertion-sort-three");
    private static readonly LabPrediction Right = new(Result: [1, 2, 3], Comparisons: 3, Swaps: 2);

    private static async Task<TrainingDrillView> StartExam(HttpClient owner, Guid session) =>
        await LifeScenarioTests.Post<TrainingDrillView>(owner, "/api/training/drills", new StartTrainingDrillRequest(Guid.NewGuid(), session, TrainingMode.RapidDrill, Sort.Id, Exam: true));
    private static Task<TrainingAttempt> Answer(HttpClient owner, Guid session, TrainingDrillView exam, LabPrediction? prediction) =>
        LifeScenarioTests.Post<TrainingAttempt>(owner, "/api/training/attempts", new SubmitTrainingAnswerRequest(Guid.NewGuid(), session, Sort.Id, Sort.Version,
            TrainingMode.RapidDrill, null, prediction is null, exam.Drill.Id, 0, Prediction: prediction));

    [Fact]
    public async Task The_list_shows_lab_attempts_only_newest_first_and_replays_them_against_their_version()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var session = (await LifeScenarioTests.Post<ConversationSession>(owner, "/api/sessions", new CreateSessionRequest(ActivityType.General, "Lab", "test-device"))).Id;
        var q = Jarvis.Orchestrator.Training.QuestionBank.All.First(x => Jarvis.Orchestrator.Training.DrillCatalog.Supports(TrainingMode.RapidDrill, x));
        var ordinary = await LifeScenarioTests.Post<TrainingAttempt>(owner, "/api/training/attempts",
            new SubmitTrainingAnswerRequest(Guid.NewGuid(), session, q.Id, q.Version, TrainingMode.RapidDrill, "await releases the thread"));

        var graded = await Answer(owner, session, await StartExam(owner, session), Right);
        var revealed = await StartExam(owner, session);
        await LifeScenarioTests.Post<TrainingDrillView>(owner, $"/api/training/drills/{revealed.Drill.Id}/steps/0/reveal", new RevealExamStepRequest(Guid.NewGuid(), revealed.Drill.Revision));
        var assisted = await Answer(owner, session, revealed, Right with { Swaps = 1 });
        var skipped = await Answer(owner, session, await StartExam(owner, session), null);

        var list = (await owner.GetFromJsonAsync<LabAttemptView[]>(Attempts, LifeScenarioTests.Json))!;
        Assert.Equal([skipped.Id, assisted.Id, graded.Id], list.Select(x => x.Id).ToArray());
        Assert.DoesNotContain(list, x => x.Id == ordinary.Id);
        Assert.Equal((Sort.Key, Sort.Title, false, 3), (list[2].Key, list[2].Title, list[2].Assisted, list[2].Lab!.Met));
        Assert.Equal((true, 2), (list[1].Assisted, list[1].Lab!.Met));
        Assert.Equal((true, (LabAttemptPayload?)null), (list[0].Skipped, list[0].Lab));

        var replay = (await owner.GetFromJsonAsync<LabAttemptReplay>($"{Attempts}/{graded.Id}", LifeScenarioTests.Json))!;
        Assert.Equal((Sort.Task, "Result: [1, 2, 3]; Comparisons: 3; Swaps: 2"), (replay.Task, replay.Solution));
        Assert.Null(replay.Withheld); Assert.Null(replay.Notice);
        Assert.Equal("Result: [1, 2, 3]; Comparisons: 3; Swaps: 2", replay.Attempt.Lab!.Prediction);

        using (var notLab = await owner.GetAsync($"{Attempts}/{ordinary.Id}")) Assert.Equal(HttpStatusCode.NotFound, notLab.StatusCode);
        using (var missing = await owner.GetAsync($"{Attempts}/{Guid.NewGuid()}")) Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task A_replay_is_withheld_during_an_open_exam_and_never_recomputed_with_another_calculator()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient(); var store = host.Services.GetRequiredService<IRuntimeStore>();
        var session = (await LifeScenarioTests.Post<ConversationSession>(owner, "/api/sessions", new CreateSessionRequest(ActivityType.General, "Lab", "test-device"))).Id;
        var graded = await Answer(owner, session, await StartExam(owner, session), Right);

        var open = await StartExam(owner, session);                                                  // the same version, open again
        var withheld = (await owner.GetFromJsonAsync<LabAttemptReplay>($"{Attempts}/{graded.Id}", LifeScenarioTests.Json))!;
        Assert.Equal((Sort.Task, (string?)null, (bool?)true), (withheld.Task, withheld.Solution, withheld.Withheld));
        await LifeScenarioTests.Post<TrainingDrillView>(owner, $"/api/training/drills/{open.Drill.Id}/cancel", new CancelTrainingDrillRequest(open.Drill.Revision));
        Assert.NotNull((await owner.GetFromJsonAsync<LabAttemptReplay>($"{Attempts}/{graded.Id}", LifeScenarioTests.Json))!.Solution);

        // An attempt graded by a calculator version that's no longer pinned: a notice, never a recomputation with the current one.
        await store.UpdateAsync(s => { s.TrainingAttempts[graded.Id] = s.TrainingAttempts[graded.Id] with { Lab = graded.Lab! with { CalculatorVersion = "algorithms-v0" } }; return 0; });
        var stale = (await owner.GetFromJsonAsync<LabAttemptReplay>($"{Attempts}/{graded.Id}", LifeScenarioTests.Json))!;
        Assert.Equal(((string?)null, LabExercises.ReplayUnavailable), (stale.Solution, stale.Notice));

        // A deleted lab attempt is gone from both views.
        await store.UpdateAsync(s => { s.TrainingAttempts[graded.Id] = s.TrainingAttempts[graded.Id] with { DeletedAt = DateTimeOffset.UtcNow }; return 0; });
        Assert.Empty((await owner.GetFromJsonAsync<LabAttemptView[]>(Attempts, LifeScenarioTests.Json))!);
        using var gone = await owner.GetAsync($"{Attempts}/{graded.Id}");
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }
}
