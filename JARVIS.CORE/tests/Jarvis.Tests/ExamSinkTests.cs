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
}
