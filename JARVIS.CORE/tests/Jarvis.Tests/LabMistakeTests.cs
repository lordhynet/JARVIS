using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0087 slice 1: criteria still to put right, derived from the canonical lab attempts.</summary>
public sealed class LabMistakeTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly LabExercise Sort = LabExercises.All.Single(x => x.Key == "insertion-sort-three");
    private static readonly LabExercise Search = LabExercises.All.Single(x => x.Key == "binary-search-nine");
    private static readonly LabPrediction Right = new(Result: [1, 2, 3], Comparisons: 3, Swaps: 2);
    private static readonly LabPrediction WrongSwaps = Right with { Swaps = 1 };
    private readonly RuntimeState state = new();
    private long sequence;

    private TrainingAttempt Attempt(LabExercise exercise, LabPrediction? prediction, bool assisted = false)
    {
        var at = Start.AddMinutes(++sequence); var lab = prediction is null ? null : LabExercises.Grade(exercise, prediction);
        var attempt = new TrainingAttempt(Guid.NewGuid(), Guid.NewGuid(), exercise.Id, exercise.Version, TrainingMode.RapidDrill, sequence, 1, lab is null, at,
            [], [], Assisted: assisted ? true : null, Lab: lab);
        state.TrainingAttempts[attempt.Id] = attempt; return attempt;
    }
    private LabOpenMistake[] Open(LabExercise exercise) => LabMistakes.List(state).SingleOrDefault(e => e.ExerciseId == exercise.Id)?.Open.ToArray() ?? [];

    [Fact]
    public void A_miss_opens_a_criterion_and_only_an_unassisted_pass_closes_it()
    {
        Assert.Empty(LabMistakes.List(state));
        Attempt(Sort, WrongSwaps); var last = Attempt(Sort, WrongSwaps, assisted: true);
        Assert.Equal(new LabOpenMistake("Swaps", 2, last.SubmittedAt, last.Id), Assert.Single(Open(Sort)));
        Attempt(Sort, Right, assisted: true); Attempt(Sort, null);
        Assert.Equal(last.Id, Assert.Single(Open(Sort)).LastMissedAttemptId);
        Attempt(Sort, Right); Assert.Empty(LabMistakes.List(state));
        var again = Attempt(Sort, WrongSwaps);
        Assert.Equal(new LabOpenMistake("Swaps", 3, again.SubmittedAt, again.Id), Assert.Single(Open(Sort)));
    }

    [Fact]
    public void A_pass_closes_only_the_criteria_it_meets()
    {
        Attempt(Sort, new(Result: [3, 2, 1], Comparisons: 9, Swaps: 9));
        Assert.Equal(["Result", "Comparisons", "Swaps"], Open(Sort).Select(m => m.Criterion));
        Attempt(Sort, Right with { Comparisons = 9 });
        var left = Assert.Single(Open(Sort)); Assert.Equal(("Comparisons", 2), (left.Criterion, left.TimesMissed));
    }

    [Fact]
    public void Entries_are_ordered_by_the_latest_miss_and_carry_the_exercise()
    {
        Attempt(Sort, WrongSwaps); Attempt(Search, new(Result: [0], Comparisons: 0));
        Assert.Equal([Search.Key, Sort.Key], LabMistakes.List(state).Select(e => e.Key));
        Attempt(Sort, WrongSwaps);
        var first = LabMistakes.List(state)[0]; Assert.Equal((Sort.Id, Sort.Version, Sort.Key, Sort.Title), (first.ExerciseId, first.ExerciseVersion, first.Key, first.Title));
    }

    [Fact]
    public void Deleted_attempts_neither_open_nor_close_a_mistake()
    {
        var miss = Attempt(Sort, WrongSwaps); var pass = Attempt(Sort, Right); Assert.Empty(Open(Sort));
        state.TrainingAttempts[pass.Id] = pass with { DeletedAt = Start }; Assert.Single(Open(Sort));
        state.TrainingAttempts[miss.Id] = miss with { DeletedAt = Start }; Assert.Empty(Open(Sort));
    }

    // E389-1. Both kinds of private interview, and the session is marked after its attempts exist.
    private static void MakePrivate(RuntimeState s, Guid session, bool recording)
    {
        var practice = new VoiceCoaching(Guid.NewGuid(), session, "interview-debrief", null, null, null, Guid.Empty, Start,
            SourceRecordingId: recording ? Guid.NewGuid() : null, InterviewRecordId: recording ? null : Guid.NewGuid());
        s.VoiceCoachings[practice.Id] = practice;
    }

    [Theory, InlineData(true), InlineData(false)]
    public void Private_attempts_neither_open_nor_close_a_mistake(bool recording)
    {
        var first = Attempt(Sort, WrongSwaps); var latest = Attempt(Sort, WrongSwaps); var pass = Attempt(Sort, Right); var other = Attempt(Search, new(Result: [0], Comparisons: 0));
        Assert.Empty(Open(Sort)); Assert.NotEmpty(Open(Search));
        MakePrivate(state, pass.SessionId, recording);                                                    // the pass no longer closes the ordinary misses
        Assert.Equal(new LabOpenMistake("Swaps", 2, latest.SubmittedAt, latest.Id), Assert.Single(Open(Sort)));
        MakePrivate(state, latest.SessionId, recording);                                                  // nor does the private miss count or date them
        Assert.Equal(new LabOpenMistake("Swaps", 1, first.SubmittedAt, first.Id), Assert.Single(Open(Sort)));
        MakePrivate(state, first.SessionId, recording); Assert.Empty(Open(Sort));
        Assert.Equal(other.Id, Open(Search)[0].LastMissedAttemptId);
        // An ordinary practice in the session doesn't make it private.
        var ordinary = new VoiceCoaching(Guid.NewGuid(), other.SessionId, "practice", null, null, null, Guid.Empty, Start); state.VoiceCoachings[ordinary.Id] = ordinary;
        Assert.Equal(other.Id, Open(Search)[0].LastMissedAttemptId);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task The_route_leaves_private_attempts_out(bool recording)
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient(); var store = host.Services.GetRequiredService<IRuntimeStore>();
        async Task<LabMistakeEntry[]> List() => (await owner.GetFromJsonAsync<LabMistakeEntry[]>(LabEndpoints.Prefix + "/labs/mistakes", LifeScenarioTests.Json))!;
        var miss = Attempt(Sort, WrongSwaps); var privateMiss = Attempt(Sort, WrongSwaps); var privatePass = Attempt(Sort, Right); var only = Attempt(Search, new(Result: [0], Comparisons: 0));
        await store.UpdateAsync(s =>
        {
            foreach (var a in new[] { miss, privateMiss, privatePass, only }) s.TrainingAttempts[a.Id] = a;
            foreach (var a in new[] { privateMiss, privatePass, only }) MakePrivate(s, a.SessionId, recording);
            return 0;
        });
        var entry = Assert.Single(await List()); Assert.Equal(Sort.Key, entry.Key);
        var open = Assert.Single(entry.Open); Assert.Equal((1, miss.SubmittedAt, miss.Id), (open.TimesMissed, open.LastMissedAt, open.LastMissedAttemptId));
    }

    [Fact]
    public void Other_exercise_rubric_and_calculator_versions_are_ignored()
    {
        var miss = Attempt(Sort, WrongSwaps);
        foreach (var other in new[] { miss with { QuestionVersion = Sort.Version + 1 }, miss with { Lab = miss.Lab! with { CalculatorVersion = "algorithms-v0" } },
                     miss with { Lab = miss.Lab! with { RubricVersion = "algorithms-rubric-v0" } } })
        {
            state.TrainingAttempts[miss.Id] = other; Assert.Empty(LabMistakes.List(state));
        }
        state.TrainingAttempts[miss.Id] = miss; Assert.Single(Open(Sort));
    }

    [Fact]
    public async Task The_route_hides_an_open_exam_exercise_returns_no_solution_and_needs_lab_access()
    {
        const string route = LabEndpoints.Prefix + "/labs/mistakes";
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient(); using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(route)).StatusCode);
        var session = (await LifeScenarioTests.Post<ConversationSession>(owner, "/api/sessions", new CreateSessionRequest(ActivityType.General, "Lab", "test-device"))).Id;
        Task<TrainingDrillView> Exam(LabExercise exercise) => LifeScenarioTests.Post<TrainingDrillView>(owner, "/api/training/drills",
            new StartTrainingDrillRequest(Guid.NewGuid(), session, TrainingMode.RapidDrill, exercise.Id, Exam: true));
        async Task Answer(LabExercise exercise, LabPrediction prediction) => await LifeScenarioTests.Post<TrainingAttempt>(owner, "/api/training/attempts",
            new SubmitTrainingAnswerRequest(Guid.NewGuid(), session, exercise.Id, exercise.Version, TrainingMode.RapidDrill, null, false, (await Exam(exercise)).Drill.Id, 0, Prediction: prediction));
        async Task<LabMistakeEntry[]> List() => (await owner.GetFromJsonAsync<LabMistakeEntry[]>(route, LifeScenarioTests.Json))!;

        await Answer(Sort, WrongSwaps); await Answer(Search, new(Result: [0], Comparisons: 0));
        Assert.Equal(2, (await List()).Length);
        // The same authority as the attempt list: a granted phone reads it, and loses it as soon as the grant is revoked.
        using (var phone = await LabNotesHandoffTests.Granted(host, owner, "lab-mistakes-phone"))
        {
            Assert.Equal(2, (await phone.Client.GetFromJsonAsync<LabMistakeEntry[]>(route, LifeScenarioTests.Json))!.Length);
            var grant = (await owner.GetFromJsonAsync<DeviceCapabilityGrantView[]>("/api/device-grants", LifeScenarioTests.Json))!.Single(g => g.DeviceId == phone.DeviceId);
            using (var revoked = await owner.DeleteAsync($"/api/device-grants/{grant.Id}")) revoked.EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Forbidden, (await phone.Client.GetAsync(route)).StatusCode);
        }
        var body = await owner.GetStringAsync(route);
        Assert.DoesNotContain("prediction", body, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("solution", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Sort.Task, body);

        var open = await Exam(Sort);
        Assert.Equal(Search.Key, Assert.Single(await List()).Key);
        await LifeScenarioTests.Post<TrainingDrillView>(owner, $"/api/training/drills/{open.Drill.Id}/cancel", new CancelTrainingDrillRequest(open.Drill.Revision));
        Assert.Equal(2, (await List()).Length);
        await Answer(Sort, Right);
        Assert.Equal(Search.Key, Assert.Single(await List()).Key);
    }
}
