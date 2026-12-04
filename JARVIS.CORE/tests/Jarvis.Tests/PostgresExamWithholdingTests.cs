using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0052 slice 1b: on PostgreSQL, the narrow withheld read (a JSONB query over stored drills) agrees with ExamPolicy.Withheld over the
// whole state, through open, closed and cancelled exam steps; and the learning list withholds the card's answer.
public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task The_narrow_exam_withheld_read_agrees_with_the_policy_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString); using var client = host.AuthorisedClient();
        var session = await CreateSession(client);
        var questions = QuestionBank.All.Where(q => DrillCatalog.Supports(TrainingMode.RapidDrill, q)).Take(3).ToArray();
        var store = host.Services.GetRequiredService<IRuntimeStore>();
        async Task Agree(int expected)
        {
            var narrow = await store.ReadExamWithheldAsync();
            var whole = await store.ReadAsync(ExamPolicy.Withheld);
            Assert.Equal(whole.OrderBy(x => x.QuestionId), narrow.OrderBy(x => x.QuestionId));
            Assert.Equal(expected, narrow.Count);
        }
        await Agree(0);
        Task<TrainingDrillView> Start(TrainingQuestion q, bool exam) => LifeScenarioTests.Post<TrainingDrillView>(client, "/api/training/drills",
            new StartTrainingDrillRequest(Guid.NewGuid(), session.Id, TrainingMode.RapidDrill, q.Id, Exam: exam ? true : null));
        await Start(questions[0], exam: false);                                                   // ordinary drills don't count
        var open = await Start(questions[0], exam: true);
        var answered = await Start(questions[1], exam: true);
        var cancelled = await Start(questions[2], exam: true);
        await Agree(3);
        var step = answered.Drill.Steps[0];
        await LifeScenarioTests.Post<TrainingAttempt>(client, "/api/training/attempts", new SubmitTrainingAnswerRequest(Guid.NewGuid(), session.Id,
            step.QuestionId, step.QuestionVersion, TrainingMode.RapidDrill, "I would check the invariant.", DrillId: answered.Drill.Id, StepIndex: 0));
        await Agree(2);
        await LifeScenarioTests.Post<TrainingDrillView>(client, $"/api/training/drills/{cancelled.Drill.Id}/cancel", new CancelTrainingDrillRequest(cancelled.Drill.Revision));
        await Agree(1);
        Assert.Equal((questions[0].Id, questions[0].Version), Assert.Single(await store.ReadExamWithheldAsync()));
        // The learning list withholds the open question's card answer, read through the narrow ports.
        var now = DateTimeOffset.UtcNow; var q0 = questions[0];
        await store.UpdateAsync(s => { s.Learning[q0.Id] = new(q0.Id, q0.Domain, q0.Prompt, q0.Reference, 1, 5, now, now); return true; });
        Assert.DoesNotContain(q0.Reference, await client.GetStringAsync("/api/learning"));
        _ = open;
    }

    // A step closed inside a still-active exam: a mixed interview exam has three steps on three different questions. Answering the
    // first closes only its question, so the narrow read must apply ClosedSteps, not just the drill status.
    [PostgresFact]
    public async Task The_narrow_exam_withheld_read_applies_closed_steps_inside_an_active_exam()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString); using var client = host.AuthorisedClient();
        var session = await CreateSession(client);
        var store = host.Services.GetRequiredService<IRuntimeStore>();
        var exam = await LifeScenarioTests.Post<TrainingDrillView>(client, "/api/training/drills",
            new StartTrainingDrillRequest(Guid.NewGuid(), session.Id, TrainingMode.RandomMixedInterview, Exam: true));
        Assert.Equal(3, exam.Drill.Steps.Select(st => st.QuestionId).Distinct().Count());
        Assert.Equal(3, (await store.ReadExamWithheldAsync()).Count);
        var step = exam.Drill.Steps[0];
        await LifeScenarioTests.Post<TrainingAttempt>(client, "/api/training/attempts", new SubmitTrainingAnswerRequest(Guid.NewGuid(), session.Id,
            step.QuestionId, step.QuestionVersion, TrainingMode.RandomMixedInterview, "I would check the invariant.", DrillId: exam.Drill.Id, StepIndex: 0));
        var narrow = await store.ReadExamWithheldAsync();
        Assert.Equal((await store.ReadAsync(ExamPolicy.Withheld)).OrderBy(x => x.QuestionId), narrow.OrderBy(x => x.QuestionId));
        Assert.Equal(2, narrow.Count);
        Assert.DoesNotContain((step.QuestionId, step.QuestionVersion), narrow);
        Assert.Equal("Active", (await store.ReadAsync(s => s.TrainingDrills[exam.Drill.Id])).Status);
    }
}
