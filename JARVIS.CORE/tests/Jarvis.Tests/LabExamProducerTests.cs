using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Cqrs.Training;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0055 plan slice 3: a lab exercise starts only as an exam rapid drill, its worked solution withheld while the step is open; the
// owner's typed prediction is graded by Core with the pinned calculator into the attempt's Lab payload, and no card or baseline is made.
public sealed class LabExamProducerTests
{
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse("2026-12-05T12:00Z"); }
    private sealed class Fixture
    {
        public readonly InMemoryRuntimeStore Store = new(); public readonly InMemorySessionStore Sessions = new(); public readonly Clock Clock = new();
        public readonly Guid SessionId = Guid.NewGuid();
        public TrainingDrillService Drills => new(Store, Sessions, Clock);
        public TrainingService Training => new(Store, Sessions, Clock);
        public async Task<Fixture> Init()
        {
            await Sessions.AddAsync(new(SessionId, ActivityType.General, "Lab", SessionStatus.Active, null, null, Clock.GetUtcNow(), Clock.GetUtcNow(), []));
            return this;
        }
        public Task<TrainingDrillView> Start(LabExercise e, bool? exam = true, TrainingMode mode = TrainingMode.RapidDrill, LearningDomain? topic = null) =>
            Drills.StartAsync(new(Guid.NewGuid(), SessionId, mode, e.Id, topic, exam), default);
        public SubmitTrainingAnswerRequest Answer(LabExercise e, Guid? drill, LabPrediction? lab, Guid? request = null, string? text = null, bool skipped = false) =>
            new(request ?? Guid.NewGuid(), SessionId, e.Id, e.Version, TrainingMode.RapidDrill, text, skipped, drill, drill is null ? null : 0, Prediction: lab);
    }

    private static readonly LabExercise Sort = LabExercises.All.Single(x => x.Key == "insertion-sort-three");
    private static readonly TrainingQuestion Ordinary = QuestionBank.All.First(q => DrillCatalog.Supports(TrainingMode.RapidDrill, q));
    private static async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

    [Fact]
    public void Every_exercise_has_a_worked_solution_that_meets_every_criterion()
    {
        foreach (var exercise in LabExercises.All)
        {
            Assert.All(LabExercises.Grade(exercise, LabExercises.Solution(exercise)).Criteria, c => Assert.True(c.Met, $"{exercise.Key}: {c.Criterion}"));
            var question = LabExercises.AsQuestion(exercise);
            Assert.Equal((exercise.Id, exercise.Version, exercise.Task), (question.Id, question.Version, question.Prompt));
            Assert.Equal("", question.Reference);                                                         // E224-3: never carried
            Assert.StartsWith("Worked solution: ", LabExercises.WorkedSolution(exercise.Id, exercise.Version));
        }
        Assert.Equal("Worked solution: Result: [1, 2, 3]; Comparisons: 3; Swaps: 2", LabExercises.WorkedSolution(Sort.Id, Sort.Version));
        Assert.Equal(LabExercises.ReplayUnavailable, LabExercises.WorkedSolution(Sort.Id, 99));
    }

    [Fact]
    public async Task A_lab_exercise_starts_only_as_an_exam_rapid_drill_with_its_solution_withheld()
    {
        var f = await new Fixture().Init();
        Assert.Equal(400, await Status(() => f.Start(Sort, exam: null)));                                       // not an ordinary drill
        Assert.Equal(400, await Status(() => f.Start(Sort, mode: TrainingMode.DeepDive)));
        Assert.Equal(400, await Status(() => f.Start(Sort, topic: LearningDomain.CSharpDotNet)));
        Assert.Equal(0, await f.Store.ReadAsync(s => s.TrainingDrills.Count));

        var exam = await f.Start(Sort);
        var step = Assert.Single(exam.Drill.Steps);
        Assert.Equal((Sort.Id, Sort.Version, Sort.Task, "", true), (step.QuestionId, step.QuestionVersion, step.Prompt, step.Reference, step.Withheld));
        Assert.Equal(409, await Status(() => f.Start(Sort)));                                                   // one open exam step per version
    }

    [Fact]
    public async Task A_prediction_is_graded_by_core_with_no_card_and_replays_only_unchanged()
    {
        var f = await new Fixture().Init(); var exam = await f.Start(Sort); var request = Guid.NewGuid();
        var right = new LabPrediction(Result: [1, 2, 3], Comparisons: 3, Swaps: 2);
        var attempt = await f.Training.SubmitAsync(f.Answer(Sort, exam.Drill.Id, right, request), default);
        Assert.Equal((LabExercises.Algorithm, AlgorithmLab.Version, LabExercises.AlgorithmRubric), (attempt.Lab!.Kind, attempt.Lab.CalculatorVersion, attempt.Lab.RubricVersion));
        Assert.All(attempt.Lab.Criteria, c => Assert.True(c.Met));
        Assert.Equal("Result: [1, 2, 3]; Comparisons: 3; Swaps: 2", attempt.CurrentAnswer);
        Assert.False(await f.Store.ReadAsync(s => s.Learning.ContainsKey(Sort.Id)));                            // diagnostic: no card
        Assert.False(await f.Store.ReadAsync(s => s.TrainingBaselines.ContainsKey(Sort.Id)));
        var view = await f.Store.ReadAsync(s => TrainingDrillService.View(s, s.TrainingDrills[exam.Drill.Id]));
        Assert.Equal(("Completed", LabExercises.WorkedSolution(Sort.Id, Sort.Version)), (view.Drill.Status, view.Drill.Steps[0].Reference));   // closed: computed
        Assert.Equal("", await f.Store.ReadAsync(s => s.TrainingDrills[exam.Drill.Id].Steps[0].Reference));                  // E224-3: never stored

        var replay = await f.Training.SubmitAsync(f.Answer(Sort, exam.Drill.Id, right, request), default);                     // replay
        Assert.Equal((attempt.Id, attempt.Revision, attempt.CurrentAnswer), (replay.Id, replay.Revision, replay.CurrentAnswer));
        Assert.Equal(attempt.Lab.Criteria, replay.Lab!.Criteria.ToArray());
        Assert.Equal(409, await Status(() => f.Training.SubmitAsync(f.Answer(Sort, exam.Drill.Id, right with { Swaps = 1 }, request), default)));
        Assert.Equal(1, await f.Store.ReadAsync(s => s.TrainingAttempts.Count));

        var wrong = await f.Training.SubmitAsync(f.Answer(Sort, (await f.Start(Sort)).Drill.Id, right with { Swaps = 1 }), default);
        Assert.Equal([true, true, false], wrong.Lab!.Criteria.Select(c => c.Met).ToArray());
    }

    [Fact]
    public async Task The_typed_prediction_is_required_for_a_lab_step_and_refused_anywhere_else()
    {
        var f = await new Fixture().Init(); var exam = await f.Start(Sort); var right = new LabPrediction(Result: [1, 2, 3], Comparisons: 3, Swaps: 2);
        Assert.Equal(400, await Status(() => f.Training.SubmitAsync(f.Answer(Sort, exam.Drill.Id, null), default)));             // no prediction
        Assert.Equal(400, await Status(() => f.Training.SubmitAsync(f.Answer(Sort, exam.Drill.Id, right, text: "[1,2,3]"), default)));
        Assert.Equal(400, await Status(() => f.Training.SubmitAsync(f.Answer(Sort, null, right), default)));                      // not in its exam
        Assert.Equal(400, await Status(() => f.Training.SubmitAsync(new(Guid.NewGuid(), f.SessionId, Ordinary.Id, Ordinary.Version,
            TrainingMode.RapidDrill, "await releases the thread", Prediction: right), default)));                                         // not a lab question
        var ordinaryDrill = await f.Drills.StartAsync(new(Guid.NewGuid(), f.SessionId, TrainingMode.RapidDrill, Ordinary.Id), default);
        Assert.Equal(409, await Status(() => f.Training.SubmitAsync(new(Guid.NewGuid(), f.SessionId, Sort.Id, Sort.Version, TrainingMode.RapidDrill,
            null, DrillId: ordinaryDrill.Drill.Id, StepIndex: 0, Prediction: right), default)));                                         // not that drill's step
        Assert.Equal(0, await f.Store.ReadAsync(s => s.TrainingAttempts.Count));
    }

    [Fact]
    public async Task Reveal_first_is_assisted_and_a_skip_closes_the_step_without_interview_evidence()
    {
        var f = await new Fixture().Init(); var right = new LabPrediction(Result: [1, 2, 3], Comparisons: 3, Swaps: 2);
        var revealed = await f.Start(Sort);
        await f.Drills.RevealAsync(revealed.Drill.Id, 0, new(Guid.NewGuid(), revealed.Drill.Revision), default);
        Assert.True((await f.Training.SubmitAsync(f.Answer(Sort, revealed.Drill.Id, right), default)).Assisted);

        var skipped = await f.Start(Sort);
        var skip = await f.Training.SubmitAsync(f.Answer(Sort, skipped.Drill.Id, null, skipped: true), default);
        Assert.True(skip.Skipped); Assert.Null(skip.Lab);
        var third = await f.Start(Sort);
        Assert.Equal(400, await Status(() => f.Training.SubmitAsync(f.Answer(Sort, third.Drill.Id, right, skipped: true), default)));
        Assert.False(TrainingProjection.InterviewEvidence(skip));
        var dashboard = await new TrainingQueryHandlers(f.Store, f.Clock).HandleAsync(new GetTrainingDashboard("Europe/London"));
        Assert.Equal((0, 0), (dashboard.CompletedAttempts, dashboard.SkippedAttempts));
        Assert.False(await f.Store.ReadAsync(s => s.Learning.ContainsKey(Sort.Id)));
    }

    // E224-1: a null finding is a 400 before grading, with nothing written; valid and wrong predictions still grade.
    [Fact]
    public async Task A_null_finding_is_refused_before_grading()
    {
        var f = await new Fixture().Init(); var model = LabExercises.All.Single(x => x.Key == "order-lines-model"); var exam = await f.Start(model);
        var drill = await f.Store.ReadAsync(s => s.TrainingDrills[exam.Drill.Id]);
        Assert.Equal(400, await Status(() => f.Training.SubmitAsync(f.Answer(model, exam.Drill.Id, new(Findings: [null!])), default)));
        Assert.Equal(0, await f.Store.ReadAsync(s => s.TrainingAttempts.Count));
        Assert.Equal(drill.Revision, await f.Store.ReadAsync(s => s.TrainingDrills[exam.Drill.Id].Revision));
        var wrong = await f.Training.SubmitAsync(f.Answer(model, exam.Drill.Id, new(Findings: ["primary-key@Customer"])), default);
        Assert.Equal(0, wrong.Lab!.Met);
    }

    [Theory]
    [InlineData("""{"findings":[null]}""")]
    [InlineData("""{"findings":["primary-key@Customer",null]}""")]
    public async Task A_null_finding_through_the_route_is_a_400_with_nothing_written(string prediction)
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var model = LabExercises.All.Single(x => x.Key == "order-lines-model");
        var session = (await LifeScenarioTests.Post<ConversationSession>(owner, "/api/sessions", new CreateSessionRequest(ActivityType.General, "Lab", "test-device"))).Id;
        var exam = await LifeScenarioTests.Post<TrainingDrillView>(owner, "/api/training/drills", new StartTrainingDrillRequest(Guid.NewGuid(), session, TrainingMode.RapidDrill, model.Id, Exam: true));
        var json = $$"""{"requestId":"{{Guid.NewGuid()}}","sessionId":"{{session}}","questionId":"{{model.Id}}","questionVersion":{{model.Version}},"mode":"RapidDrill","drillId":"{{exam.Drill.Id}}","stepIndex":0,"prediction":{{prediction}}}""";
        using var response = await owner.PostAsync("/api/training/attempts", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, response.StatusCode);
        var store = host.Services.GetRequiredService<IRuntimeStore>();
        Assert.Equal(0, await store.ReadAsync(s => s.TrainingAttempts.Count));
        Assert.Equal((exam.Drill.Revision, "Active"), await store.ReadAsync(s => (s.TrainingDrills[exam.Drill.Id].Revision, s.TrainingDrills[exam.Drill.Id].Status)));
    }

    // E224-2: the three correct findings and one finding spelling out their join render alike but grade differently; under one request id
    // each is a 409 after the other, leaving the first attempt as it was. The same set in another order replays.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Predictions_that_render_alike_but_grade_differently_never_share_a_request(bool correctFirst)
    {
        var f = await new Fixture().Init(); var model = LabExercises.All.Single(x => x.Key == "order-lines-model"); var exam = await f.Start(model);
        var correct = LabExercises.Solution(model).Findings!.Order(StringComparer.Ordinal).ToArray();
        var joined = new[] { string.Join(", ", correct) };
        Assert.Equal(LabExercises.Canonical(model, new(Findings: correct)), LabExercises.Canonical(model, new(Findings: joined)));   // alike on display
        var (first, second) = correctFirst ? (correct, joined) : (joined, correct);
        var request = Guid.NewGuid();
        var saved = await f.Training.SubmitAsync(f.Answer(model, exam.Drill.Id, new(Findings: first), request), default);
        Assert.Equal(correctFirst ? 1 : 0, saved.Lab!.Met);
        var operations = await f.Store.ReadAsync(s => s.TrainingOperations[request]);
        Assert.Equal(409, await Status(() => f.Training.SubmitAsync(f.Answer(model, exam.Drill.Id, new(Findings: second), request), default)));
        var after = await f.Store.ReadAsync(s => s.TrainingAttempts[saved.Id]);
        Assert.Equal((saved.Revision, saved.CurrentAnswer, correctFirst ? 1 : 0), (after.Revision, after.CurrentAnswer, after.Lab!.Met));
        Assert.Equal(operations, await f.Store.ReadAsync(s => s.TrainingOperations[request]));
        Assert.Equal(1, await f.Store.ReadAsync(s => s.TrainingAttempts.Count));
        var reordered = await f.Training.SubmitAsync(f.Answer(model, exam.Drill.Id, new(Findings: first.Reverse().ToArray()), request), default);
        Assert.Equal(saved.Id, reordered.Id);                                                            // the same set replays
    }

    // E224-3: a lab step whose pinned exercise version is gone shows the replay notice, never another version's solution.
    [Fact]
    public async Task A_lab_step_whose_version_is_gone_shows_the_notice()
    {
        var f = await new Fixture().Init(); var exam = await f.Start(Sort);
        await f.Store.UpdateAsync(s =>
        {
            var d = s.TrainingDrills[exam.Drill.Id];
            s.TrainingDrills[d.Id] = d with { Status = "Cancelled", Steps = [d.Steps[0] with { QuestionVersion = 99 }] };
            return 0;
        });
        var view = await f.Store.ReadAsync(s => TrainingDrillService.View(s, s.TrainingDrills[exam.Drill.Id]));
        Assert.Equal(LabExercises.ReplayUnavailable, view.Drill.Steps[0].Reference);
    }

    [Fact]
    public void Lab_exercises_stay_out_of_every_bank_consumer()
    {
        Assert.DoesNotContain(QuestionBank.All, q => LabExercises.Contains(q.Id));
        Assert.Equal(QuestionBank.All.Select(q => q.Domain).ToHashSet(), TrainingDrillService.Topics);
        Assert.Equal(Ordinary, AuthoredQuestions.Get(Ordinary.Id));
    }
}

public sealed partial class PostgresSessionTests
{
    // E224-2 on PostgreSQL: a joined-text prediction under the request id of the correct one is a 409 after a restart, and the saved
    // attempt is unchanged.
    [PostgresFact]
    public async Task A_lab_prediction_that_renders_alike_but_grades_differently_conflicts_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        var model = LabExercises.All.Single(x => x.Key == "order-lines-model"); var request = Guid.NewGuid();
        var correct = LabExercises.Solution(model).Findings!.ToArray(); Guid session, drill; TrainingAttempt saved;
        SubmitTrainingAnswerRequest Submit(string[] findings) => new(request, session, model.Id, model.Version, TrainingMode.RapidDrill, null,
            DrillId: drill, StepIndex: 0, Prediction: new(Findings: findings));
        using (var host = new PostgresApiFactory(database.ConnectionString))
        {
            using var client = host.AuthorisedClient(); session = (await CreateSession(client)).Id;
            drill = (await LifeScenarioTests.Post<TrainingDrillView>(client, "/api/training/drills",
                new StartTrainingDrillRequest(Guid.NewGuid(), session, TrainingMode.RapidDrill, model.Id, Exam: true))).Drill.Id;
            saved = await LifeScenarioTests.Post<TrainingAttempt>(client, "/api/training/attempts", Submit(correct));
        }
        using var restarted = new PostgresApiFactory(database.ConnectionString); using var again = restarted.AuthorisedClient();
        using (var conflict = await again.PostAsJsonAsync("/api/training/attempts", Submit([string.Join(", ", correct.Order(StringComparer.Ordinal))]), LifeScenarioTests.Json))
            Assert.Equal(System.Net.HttpStatusCode.Conflict, conflict.StatusCode);
        var replay = await LifeScenarioTests.Post<TrainingAttempt>(again, "/api/training/attempts", Submit(correct.Reverse().ToArray()));
        Assert.Equal((saved.Id, saved.Revision, 1), (replay.Id, replay.Revision, replay.Lab!.Met));
    }

    [PostgresFact]
    public async Task A_graded_lab_exam_answer_round_trips_on_postgres_with_no_card()
    {
        await using var database = await TestDatabase.CreateAsync();
        var sort = LabExercises.All.Single(x => x.Key == "insertion-sort-three"); Guid id, sessionId;
        using (var host = new PostgresApiFactory(database.ConnectionString))
        {
            using var client = host.AuthorisedClient(); var session = await CreateSession(client); sessionId = session.Id;
            var exam = await LifeScenarioTests.Post<TrainingDrillView>(client, "/api/training/drills",
                new StartTrainingDrillRequest(Guid.NewGuid(), session.Id, TrainingMode.RapidDrill, sort.Id, Exam: true));
            Assert.True(exam.Drill.Steps[0].Withheld);
            var attempt = await LifeScenarioTests.Post<TrainingAttempt>(client, "/api/training/attempts", new SubmitTrainingAnswerRequest(Guid.NewGuid(), session.Id,
                sort.Id, sort.Version, TrainingMode.RapidDrill, null, DrillId: exam.Drill.Id, StepIndex: 0, Prediction: new(Result: [1, 2, 3], Comparisons: 3, Swaps: 1)));
            id = attempt.Id;
        }
        using var restarted = new PostgresApiFactory(database.ConnectionString); using var reader = restarted.AuthorisedClient();
        var read = (await reader.GetFromJsonAsync<TrainingAttempt>($"/api/training/attempts/{id}", LifeScenarioTests.Json))!;
        Assert.Equal([true, true, false], read.Lab!.Criteria.Select(c => c.Met).ToArray());
        var store = restarted.Services.GetRequiredService<IRuntimeStore>();
        Assert.False(await store.ReadAsync(s => s.Learning.ContainsKey(sort.Id)));
        Assert.Equal("", await store.ReadAsync(s => s.TrainingDrills.Values.Single(d => d.RequestedQuestionId == sort.Id).Steps[0].Reference));   // E224-3: not stored
        var drill = (await reader.GetFromJsonAsync<TrainingDrillView[]>($"/api/training/sessions/{sessionId}/drills", LifeScenarioTests.Json))!.Single();
        Assert.Equal(LabExercises.WorkedSolution(sort.Id, sort.Version), drill.Drill.Steps[0].Reference);                                 // computed when shown
    }
}
