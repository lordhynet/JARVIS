using System.Net;
using System.Text;
using System.Text.Json;
using Jarvis.Api.Integrations;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0052, review E201-1: the remaining answer sinks while a question is open in an exam. Voice practice's post-answer reference on an
// ordinary drill, and AI technical feedback (built from the reference) on an ordinary attempt. Fixture provider that fails if called.
public sealed class ExamSinkTests
{
    private static async Task<Guid> Session(IServiceProvider services, bool voice = false)
    {
        var id = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await services.GetRequiredService<ISessionStore>().AddAsync(new(id, ActivityType.General, "Exam sink", SessionStatus.Active, null, null, now, now, []));
        if (voice) await VoiceToolFixture.OpenAsync(services, id);
        return id;
    }

    private static async Task<Guid> Say(IServiceProvider services, Guid session, string text)
    {
        var id = Guid.NewGuid();
        await services.GetRequiredService<ISessionStore>().UpdateAsync(session, s => s with { Messages = [.. s.Messages ?? [], new(id, "user", text, DateTimeOffset.UtcNow)] });
        return id;
    }

    [Fact]
    public async Task A_voice_answer_on_an_ordinary_drill_withholds_the_reference_while_that_question_is_open_in_an_exam()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No paid calls expected."));
        var services = host.Services; var practice = services.GetRequiredService<VoicePracticeService>();
        var voice = await Session(services, voice: true);
        await practice.StartAsync(voice, await Say(services, voice, "Let's practise a rapid technical question."), TrainingMode.RapidDrill, default);
        var step = await services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.TrainingDrills.Values.Single().Steps[0]);
        var reference = QuestionBank.Get(step.QuestionId).Reference;
        // The same question opened as an exam on the screen, in another session.
        await services.GetRequiredService<TrainingDrillService>().StartAsync(
            new(Guid.NewGuid(), await Session(services), TrainingMode.RapidDrill, step.QuestionId, Exam: true), default);
        var saved = await practice.AnswerAsync(voice, await Say(services, voice, "I would check the transaction boundary first."), default);
        Assert.Equal("", saved.Reference);
        Assert.DoesNotContain(reference, JsonSerializer.Serialize(saved));
    }

    [Fact]
    public async Task Ai_feedback_on_an_ordinary_attempt_waits_while_its_question_is_open_in_an_exam_and_nothing_is_paid()
    {
        var calls = 0;
        using var host = new ProviderFactory(_ => { calls++; throw new InvalidOperationException("No paid calls expected."); });
        var services = host.Services; var drills = services.GetRequiredService<TrainingDrillService>(); var training = services.GetRequiredService<TrainingService>();
        var q = QuestionBank.All.First(x => DrillCatalog.Supports(TrainingMode.RapidDrill, x));
        var ordinary = await drills.StartAsync(new(Guid.NewGuid(), await Session(services), TrainingMode.RapidDrill, q.Id), default);
        var step = ordinary.Drill.Steps[0];
        var answer = await training.SubmitAsync(new(Guid.NewGuid(), ordinary.Drill.SessionId, step.QuestionId, step.QuestionVersion, TrainingMode.RapidDrill,
            "I would check the invariant.", DrillId: ordinary.Drill.Id, StepIndex: 0), default);
        await drills.StartAsync(new(Guid.NewGuid(), await Session(services), TrainingMode.RapidDrill, q.Id, Exam: true), default);
        var error = await Assert.ThrowsAsync<DomainException>(() =>
            services.GetRequiredService<AiCoach>().TechnicalAsync(answer.Id, new(Guid.NewGuid(), answer.Revision, answer.TextRevision, true), default));
        Assert.Equal(409, error.StatusCode);
        Assert.Equal(0, calls);
        Assert.Empty(await services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.UsageReservations.Values.ToList()));
    }

    private const string Sentinel = "SENTINEL-REFERENCE-HINT";
    private static HttpResponseMessage Feedback(string evidence) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            status = "completed", usage = new { input_tokens = 100, output_tokens = 100 },
            output = new[] { new { content = new[] { new { type = "output_text", text = JsonSerializer.Serialize(new
            {
                summary = "Make the result concrete.", followUps = new[] { "What evidence supports the outcome?" },
                scores = new[] { new { dimension = "TechnicalAccuracy", value = 4, evidence, rationale = Sentinel + ": the reference says to check the invariant." } }
            }) } } } }
        }), Encoding.UTF8, "application/json")
    };

    // Review R2 of E201-1: stored AI feedback made before the exam is not replayed while the question is open in an exam. The same
    // valid request is refused with no new call or reservation; after the exam closes it replays the stored feedback, still with no call.
    [Fact]
    public async Task A_replay_of_earlier_ai_feedback_waits_while_the_question_is_open_in_an_exam()
    {
        var calls = 0; const string text = "I would check the invariant before committing.";
        using var host = new ProviderFactory(_ => { calls++; return Task.FromResult(Feedback("I would check the invariant")); });
        var services = host.Services; var drills = services.GetRequiredService<TrainingDrillService>(); var training = services.GetRequiredService<TrainingService>();
        var coach = services.GetRequiredService<AiCoach>(); var store = services.GetRequiredService<IRuntimeStore>();
        var q = QuestionBank.All.First(x => DrillCatalog.Supports(TrainingMode.RapidDrill, x));
        var ordinary = await drills.StartAsync(new(Guid.NewGuid(), await Session(services), TrainingMode.RapidDrill, q.Id), default);
        var step = ordinary.Drill.Steps[0];
        var answer = await training.SubmitAsync(new(Guid.NewGuid(), ordinary.Drill.SessionId, step.QuestionId, step.QuestionVersion, TrainingMode.RapidDrill,
            text, DrillId: ordinary.Drill.Id, StepIndex: 0), default);
        var request = new AiAssessmentRequest(Guid.NewGuid(), answer.Revision, answer.TextRevision, true);
        var assessed = await coach.TechnicalAsync(answer.Id, request, default);
        Assert.Contains(Sentinel, JsonSerializer.Serialize(assessed));
        Assert.Equal(1, calls);
        var reservations = await store.ReadAsync(s => s.UsageReservations.Count);

        var exam = await drills.StartAsync(new(Guid.NewGuid(), await Session(services), TrainingMode.RapidDrill, q.Id, Exam: true), default);
        var refused = await Assert.ThrowsAsync<DomainException>(() => coach.TechnicalAsync(answer.Id, request, default));
        Assert.Equal(409, refused.StatusCode);
        Assert.DoesNotContain(Sentinel, refused.Message);
        Assert.Equal((1, reservations), (calls, await store.ReadAsync(s => s.UsageReservations.Count)));

        await drills.CancelAsync(exam.Drill.Id, exam.Drill.Revision, default);
        var replayed = await coach.TechnicalAsync(answer.Id, request, default);
        Assert.Equal(assessed.CanonicalAssessmentId, replayed.CanonicalAssessmentId);
        Assert.Contains(Sentinel, JsonSerializer.Serialize(replayed));
        Assert.Equal((1, reservations), (calls, await store.ReadAsync(s => s.UsageReservations.Count)));
    }

    // Review R3 of E201-1: the same stored feedback isn't exposed through ordinary history reads while the question is open in an exam:
    // the attempt detail, the old drill's detail and its start replay. Stored feedback is untouched and shows again after the exam closes.
    [Fact]
    public async Task History_reads_hide_earlier_ai_feedback_while_its_question_is_open_in_an_exam()
    {
        var calls = 0; const string text = "I would check the invariant before committing.";
        using var host = new ProviderFactory(_ => { calls++; return Task.FromResult(Feedback("I would check the invariant")); });
        using var client = host.Client();
        var services = host.Services; var drills = services.GetRequiredService<TrainingDrillService>(); var training = services.GetRequiredService<TrainingService>();
        var q = QuestionBank.All.First(x => DrillCatalog.Supports(TrainingMode.RapidDrill, x));
        var start = new StartTrainingDrillRequest(Guid.NewGuid(), await Session(services), TrainingMode.RapidDrill, q.Id);
        var ordinary = await drills.StartAsync(start, default);
        var step = ordinary.Drill.Steps[0];
        var answer = await training.SubmitAsync(new(Guid.NewGuid(), ordinary.Drill.SessionId, step.QuestionId, step.QuestionVersion, TrainingMode.RapidDrill,
            text, DrillId: ordinary.Drill.Id, StepIndex: 0), default);
        await services.GetRequiredService<AiCoach>().TechnicalAsync(answer.Id, new(Guid.NewGuid(), answer.Revision, answer.TextRevision, true), default);
        Task<string> Attempt() => client.GetStringAsync($"/api/training/attempts/{answer.Id}");
        Task<string> Drill() => client.GetStringAsync($"/api/training/drills/{ordinary.Drill.Id}");
        async Task<string> Replay() => JsonSerializer.Serialize(await drills.StartAsync(start, default));
        foreach (var read in new[] { Attempt(), Drill(), Replay() }) Assert.Contains(Sentinel, await read);   // control: shown with no exam

        var exam = await drills.StartAsync(new(Guid.NewGuid(), await Session(services), TrainingMode.RapidDrill, q.Id, Exam: true), default);
        foreach (var read in new[] { Attempt(), Drill(), Replay() })
        {
            var body = await read;
            Assert.DoesNotContain(Sentinel, body);
            Assert.Contains(text, body);                                                  // the owner's own answer stays
        }
        var stored = await services.GetRequiredService<IRuntimeStore>().ReadAsync(st => st.TrainingAttempts[answer.Id]);
        Assert.Contains(Sentinel, JsonSerializer.Serialize(stored));                     // stored history unchanged

        await drills.CancelAsync(exam.Drill.Id, exam.Drill.Revision, default);
        foreach (var read in new[] { Attempt(), Drill(), Replay() }) Assert.Contains(Sentinel, await read);
        Assert.Equal(1, calls);
    }

    // Review R4 of E201-1: an assessment already waiting on the provider when an exam opens on the same question. The response follows
    // the current withholding (no rationale), the feedback is still saved and paid once, and after the exam closes the same request
    // replays the stored feedback with no further call. A paused fixture provider sets the order; no timing sleeps.
    [Fact]
    public async Task Feedback_finishing_after_an_exam_opened_is_withheld_in_its_own_response()
    {
        var calls = 0; const string text = "I would check the invariant before committing.";
        var inside = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = new ProviderFactory(async _ => { calls++; inside.TrySetResult(); await release.Task; return Feedback("I would check the invariant"); });
        var services = host.Services; var drills = services.GetRequiredService<TrainingDrillService>(); var training = services.GetRequiredService<TrainingService>();
        var coach = services.GetRequiredService<AiCoach>(); var store = services.GetRequiredService<IRuntimeStore>();
        var q = QuestionBank.All.First(x => DrillCatalog.Supports(TrainingMode.RapidDrill, x));
        var ordinary = await drills.StartAsync(new(Guid.NewGuid(), await Session(services), TrainingMode.RapidDrill, q.Id), default);
        var step = ordinary.Drill.Steps[0];
        var answer = await training.SubmitAsync(new(Guid.NewGuid(), ordinary.Drill.SessionId, step.QuestionId, step.QuestionVersion, TrainingMode.RapidDrill,
            text, DrillId: ordinary.Drill.Id, StepIndex: 0), default);
        var request = new AiAssessmentRequest(Guid.NewGuid(), answer.Revision, answer.TextRevision, true);
        TrainingDrillView? exam = null;
        try
        {
            var pending = coach.TechnicalAsync(answer.Id, request, default);
            await inside.Task.WaitAsync(TimeSpan.FromSeconds(20));                       // the request is inside the provider
            exam = await drills.StartAsync(new(Guid.NewGuid(), await Session(services), TrainingMode.RapidDrill, q.Id, Exam: true), default);
            release.TrySetResult();
            var response = await pending.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.DoesNotContain(Sentinel, JsonSerializer.Serialize(response));
            Assert.NotNull(response.CanonicalAssessment);                                // saved and returned, without the rationale
        }
        finally { release.TrySetResult(); }
        var stored = await store.ReadAsync(st => st.TrainingAttempts[answer.Id]);
        Assert.Contains(Sentinel, JsonSerializer.Serialize(stored));
        Assert.Equal(1, calls);
        var reservations = await store.ReadAsync(st => st.UsageReservations.Count);

        await drills.CancelAsync(exam!.Drill.Id, exam.Drill.Revision, default);
        var replayed = await coach.TechnicalAsync(answer.Id, request, default);
        Assert.Equal(stored.CanonicalAssessmentId, replayed.CanonicalAssessmentId);
        Assert.Contains(Sentinel, JsonSerializer.Serialize(replayed));
        Assert.Equal((1, reservations), (calls, await store.ReadAsync(st => st.UsageReservations.Count)));
    }
}
