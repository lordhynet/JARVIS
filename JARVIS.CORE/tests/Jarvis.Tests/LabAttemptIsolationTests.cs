using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Cqrs.Coaching;
using Jarvis.Orchestrator.Cqrs.Training;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Tests;

// ADR 0055 plan D55-I1: lab attempts are diagnostic Lab activity. Adding a normal, an assisted and a skipped lab attempt leaves every
// interview-facing reader exactly as it was: the dashboard's counts, practice days, recent rows and provenance, the session list, the
// card assistance list and the session review. No producer exists yet, so the lab attempts are seeded on the canonical store.
public sealed class LabAttemptIsolationTests
{
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse("2026-12-05T08:30Z"); }

    [Fact]
    public async Task Lab_attempts_leave_interview_statistics_unchanged()
    {
        var store = new InMemoryRuntimeStore(); var sessions = new InMemorySessionStore(); var clock = new Clock(); var sessionId = Guid.NewGuid();
        await sessions.AddAsync(new(sessionId, ActivityType.General, "Practice", SessionStatus.Active, null, null, clock.GetUtcNow(), clock.GetUtcNow(), []));
        var training = new TrainingService(store, sessions, clock); var q = QuestionBank.All.First(x => DrillCatalog.Supports(TrainingMode.RapidDrill, x));
        await training.SubmitAsync(new(Guid.NewGuid(), sessionId, q.Id, q.Version, TrainingMode.RapidDrill, "await releases the thread"), default);
        await training.SubmitAsync(new(Guid.NewGuid(), sessionId, q.Id, q.Version, TrainingMode.RapidDrill, null, Skipped: true), default);

        var trainingQueries = new TrainingQueryHandlers(store, clock); var coachingQueries = new CoachingQueryHandlers(store, sessions, clock);
        async Task<string> Snapshot() => JsonSerializer.Serialize(new
        {
            Dashboard = await trainingQueries.HandleAsync(new GetTrainingDashboard("Europe/London")),
            List = await trainingQueries.HandleAsync(new ListTraining(sessionId)),
            Assistance = await trainingQueries.HandleAsync(new ListCardAssistance()),
            Review = await coachingQueries.HandleAsync(new GetSessionReview(sessionId)),
        });
        var before = await Snapshot();

        var exercise = LabExercises.All.First(); var payload = LabExercises.Grade(exercise, new());
        await store.UpdateAsync(s =>
        {
            TrainingAttempt Lab(bool skipped, bool? assisted, LabAttemptPayload? lab) => new(Guid.NewGuid(), sessionId, exercise.Id, exercise.Version, TrainingMode.RapidDrill,
                s.NextTrainingSequence++, 1, skipped, clock.GetUtcNow().AddMinutes(1), skipped ? [] : [new(1, payload.Prediction, "text_only", clock.GetUtcNow())], [],
                Assisted: assisted, Lab: lab);
            foreach (var a in new[] { Lab(false, null, payload), Lab(false, true, payload), Lab(true, null, null) }) s.TrainingAttempts[a.Id] = a;
            return 0;
        });
        Assert.Equal(5, await store.ReadAsync(s => s.TrainingAttempts.Count));                               // the lab attempts are stored
        Assert.Equal(before, await Snapshot());                                                              // and every interview reader is unchanged
    }

    [Fact]
    public void The_rule_covers_payload_and_lab_question_ids()
    {
        var exercise = LabExercises.All.First(); var q = QuestionBank.All.First();
        TrainingAttempt A(Guid question, LabAttemptPayload? lab) => new(Guid.NewGuid(), Guid.NewGuid(), question, 1, TrainingMode.RapidDrill, 1, 1, lab is null, DateTimeOffset.UtcNow, [], [], Lab: lab);
        Assert.True(TrainingProjection.InterviewEvidence(A(q.Id, null)));
        Assert.False(TrainingProjection.InterviewEvidence(A(exercise.Id, null)));                            // a skipped lab answer
        Assert.False(TrainingProjection.InterviewEvidence(A(exercise.Id, LabExercises.Grade(exercise, new()))));
    }
}
