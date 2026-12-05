using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Cqrs.Training;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Tests;

// ADR 0052 slice 1a: exam drills, one owner-scoped withholding rule by question version on every drill view, overlap refusal, closing
// on submit, skip and cancel, voice refusal, and legacy byte controls. In-memory stores; no model.
public sealed class ExamModeTests
{
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse("2026-12-04T19:00Z"); }
    private sealed class Fixture
    {
        public readonly InMemoryRuntimeStore Store = new(); public readonly InMemorySessionStore Sessions = new(); public readonly Clock Clock = new();
        public readonly Guid SessionId = Guid.NewGuid();
        public TrainingDrillService Drills => new(Store, Sessions, Clock);
        public TrainingService Training => new(Store, Sessions, Clock);
        public DrillQueryHandlers Queries => new(Store);
        public async Task Init() => await Sessions.AddAsync(new(SessionId, ActivityType.General, "Exam", SessionStatus.Active, null, null, Clock.GetUtcNow(), Clock.GetUtcNow(), []));
        public StartTrainingDrillRequest Start(bool exam, Guid? question = null) =>
            new(Guid.NewGuid(), SessionId, TrainingMode.RapidDrill, question ?? Q.Id, Exam: exam ? true : null);
        public SubmitTrainingAnswerRequest Answer(TrainingDrill drill, bool skip = false)
        {
            var step = drill.Steps[drill.AttemptIds.Count];
            return new(Guid.NewGuid(), SessionId, step.QuestionId, step.QuestionVersion, drill.Mode, skip ? null : "I would check the invariant.",
                Skipped: skip, DrillId: drill.Id, StepIndex: step.Index);
        }
    }

    private static readonly TrainingQuestion Q = QuestionBank.All.First(q => DrillCatalog.Supports(TrainingMode.RapidDrill, q));
    private static string Json(object o) => JsonSerializer.Serialize(o);
    private static async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

    [Fact]
    public async Task An_open_exam_withholds_the_reference_in_every_drill_view_for_that_question_version()
    {
        var f = new Fixture(); await f.Init();
        var before = await f.Drills.StartAsync(f.Start(exam: false), default);                // an ordinary drill on Q from before
        Assert.Contains(Q.Reference, Json(before));
        var exam = await f.Drills.StartAsync(f.Start(exam: true), default);
        var after = await f.Drills.StartAsync(f.Start(exam: false), default);                 // a new ordinary drill on Q
        var get = await f.Queries.HandleAsync(new GetTrainingDrill(before.Drill.Id));
        var list = await f.Queries.HandleAsync(new ListTrainingDrills(f.SessionId));
        foreach (var payload in new object[] { exam, after, get, list, await f.Drills.StartAsync(f.Start(exam: false) with { RequestId = after.Drill.Id }, default) })
            Assert.DoesNotContain(Q.Reference, Json(payload));                               // byte-level: nowhere in the serialised response
        Assert.True(exam.Drill.Steps[0].Withheld); Assert.Equal("", exam.Drill.Steps[0].Reference);
        // Stored state is untouched: only responses are projected.
        Assert.Equal(Q.Reference, await f.Store.ReadAsync(s => s.TrainingDrills[before.Drill.Id].Steps[0].Reference));
    }

    [Fact]
    public async Task Submitting_skipping_or_cancelling_closes_the_step_and_lifts_withholding_and_deleting_never_reopens_it()
    {
        var f = new Fixture(); await f.Init();
        var other = await f.Drills.StartAsync(f.Start(exam: false), default);
        var exam = await f.Drills.StartAsync(f.Start(exam: true), default);
        var saved = await f.Training.SubmitAsync(f.Answer(exam.Drill), default);
        var shown = await f.Queries.HandleAsync(new GetTrainingDrill(exam.Drill.Id));
        Assert.Equal(Q.Reference, shown.Drill.Steps[0].Reference); Assert.Null(shown.Drill.Steps[0].Withheld);
        Assert.Contains(Q.Reference, Json(await f.Queries.HandleAsync(new GetTrainingDrill(other.Drill.Id))));
        Assert.Equal([0], shown.Drill.Exam!.ClosedSteps);
        await f.Training.DeleteAsync(saved.Id, saved.Revision, default);                       // deleting the answer doesn't reopen the step
        Assert.Equal(Q.Reference, (await f.Queries.HandleAsync(new GetTrainingDrill(exam.Drill.Id))).Drill.Steps[0].Reference);

        var skipped = await f.Drills.StartAsync(f.Start(exam: true), default);
        Assert.Equal("", skipped.Drill.Steps[0].Reference);
        await f.Training.SubmitAsync(f.Answer(skipped.Drill, skip: true), default);
        Assert.Equal(Q.Reference, (await f.Queries.HandleAsync(new GetTrainingDrill(skipped.Drill.Id))).Drill.Steps[0].Reference);

        var cancelled = await f.Drills.StartAsync(f.Start(exam: true), default);
        var view = await f.Drills.CancelAsync(cancelled.Drill.Id, cancelled.Drill.Revision, default);
        Assert.Equal(("Cancelled", Q.Reference), (view.Drill.Status, view.Drill.Steps[0].Reference));
        Assert.Equal([0], view.Drill.Exam!.ClosedSteps);
        Assert.Empty(await f.Store.ReadAsync(s => s.TrainingAttempts.Values.Where(a => a.DrillId == cancelled.Drill.Id).ToList()));
        Assert.Empty(await f.Store.ReadAsync(ExamPolicy.Withheld));                           // nothing left withheld
    }

    [Fact]
    public async Task A_second_exam_on_the_same_question_is_refused_with_no_write()
    {
        var f = new Fixture(); await f.Init();
        await f.Drills.StartAsync(f.Start(exam: true), default);
        var count = await f.Store.ReadAsync(s => s.TrainingDrills.Count);
        Assert.Equal(409, await Status(() => f.Drills.StartAsync(f.Start(exam: true), default)));
        Assert.Equal(count, await f.Store.ReadAsync(s => s.TrainingDrills.Count));
    }

    [Fact]
    public async Task Voice_cannot_start_or_resume_an_exam()
    {
        var f = new Fixture(); await f.Init();
        Assert.Equal(409, await Status(() => f.Drills.StartAsync(f.Start(exam: true), default, resumeActiveInSession: true)));
        Assert.Empty(await f.Store.ReadAsync(s => s.TrainingDrills.Values.ToList()));
        await f.Drills.StartAsync(f.Start(exam: true), default);
        // The voice path resumes the session's active drill: an exam there is refused, not resumed.
        Assert.Equal(409, await Status(() => f.Drills.StartAsync(f.Start(exam: false), default, resumeActiveInSession: true)));
    }

    [Fact]
    public async Task The_exam_flag_is_part_of_the_request_identity_only_when_set()
    {
        var f = new Fixture(); await f.Init();
        var request = f.Start(exam: true);
        var exam = await f.Drills.StartAsync(request, default);
        Assert.Equal(exam.Drill.Id, (await f.Drills.StartAsync(request, default)).Drill.Id);                 // replay
        Assert.Equal("", (await f.Drills.StartAsync(request, default)).Drill.Steps[0].Reference);           // replay is projected
        Assert.Equal(409, await Status(() => f.Drills.StartAsync(request with { Exam = null }, default)));  // same id, different input
        Assert.Equal(400, await Status(() => f.Drills.StartAsync(f.Start(exam: false) with { Exam = false }, default)));
    }

    [Fact]
    public async Task With_no_exam_every_drill_and_request_serialises_as_before()
    {
        var f = new Fixture(); await f.Init();
        var view = await f.Drills.StartAsync(f.Start(exam: false), default);
        var json = Json(view);
        Assert.DoesNotContain("\"Exam\"", json); Assert.DoesNotContain("\"Withheld\"", json);
        Assert.Contains(Q.Reference, json);
        Assert.DoesNotContain("\"Exam\"", Json(f.Start(exam: false)));
        Assert.Same(view.Drill.Steps, ExamPolicy.Project(view.Drill, new HashSet<(Guid, int)>()).Steps);      // no exam: untouched
    }
}
