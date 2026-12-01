using System.Text.Json;
using Jarvis.Api.Voice;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// core_practice_start choosing generated practice only after authored questions are exhausted. Fixture route; no provider.
public sealed class GeneratedPracticeStartTests
{
    private static readonly ModelRoute Route = new("openai", "realtime-fixture", "Realtime", "policy-1", "rates-1", new DateOnly(2026, 11, 1), 0, 0, 100);

    private static async Task<(IServiceProvider Services, Guid Session)> Ready(ProviderFactory host, bool exhausted)
    {
        var services = host.WithWebHostBuilder(b => b.UseSetting(PracticeGenerationOptions.ConfigKey, "true")).Services;
        var session = (await services.GetRequiredService<SessionService>().CreateAsync(new(ActivityType.General, "Practice fixture", null))).Id;
        await VoiceToolFixture.OpenAsync(services, session);
        var story = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await services.GetRequiredService<IRuntimeStore>().UpdateAsync(s =>
        {
            s.Stories[story] = new(story, new("Payments", "Bank", "Transfers"), 1, now, now);
            PracticeLineage.Record(s, session, [new(PracticeLineage.Story, story, "1")], now);
            if (exhausted)
                foreach (var q in QuestionBank.All.Where(q => q.Domain == LearningDomain.SystemDesign))
                {
                    var a = Guid.NewGuid();
                    s.TrainingAttempts[a] = new(a, Guid.NewGuid(), q.Id, q.Version, TrainingMode.RapidDrill, 1, 1, false, now.AddDays(-1), [new(1, "answer", "voice", now)], []);
                }
            return true;
        });
        return (services, session);
    }

    private static async Task<Guid> Say(IServiceProvider services, Guid session, string text)
    {
        var id = Guid.NewGuid();
        await services.GetRequiredService<VoiceTranscriptService>().RecordAsync(session, id, ChatRoles.User, text, 30, default,
            restricted: false, timing: new(30, 6, SpeechDelivery.PcmQuietMethod));
        return id;
    }

    private static Task<string> Tool(IServiceProvider services, Guid session, string name, object args, Guid utterance, ModelRoute? route)
    {
        using var scope = PrivacyContext.Enter(0);
        return services.GetRequiredService<CoreVoiceTools>().ExecuteAsync(name, JsonSerializer.Serialize(args), session,
            new HashSet<Guid> { utterance }, CancellationToken.None, utterance, VoiceToolFixture.CurrentAudio, generationRoute: route,
            generationLease: route is null ? null : VoiceToolFixture.Lease(services));
    }

    private static async Task<(Guid Utterance, JsonElement Result)> Start(IServiceProvider services, Guid session, ModelRoute? route,
        string mode = "RapidDrill", string topic = "SystemDesign")
    {
        var utterance = await Say(services, session, "Can we practise " + topic + "?");
        var json = await Tool(services, session, "core_practice_start", new { utterance_id = utterance, mode, topic, forge = false }, utterance, route);
        var root = JsonDocument.Parse(json).RootElement;
        return (utterance, root.GetProperty("ok").GetBoolean() ? root.GetProperty("result").Clone() : root.Clone());
    }

    private static Task<TrainingDrill[]> Drills(IServiceProvider services, Guid session) =>
        services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.TrainingDrills.Values.Where(d => d.SessionId == session).ToArray());

    [Fact]
    public async Task Once_authored_questions_are_exhausted_a_named_topic_starts_generated_practice_awaiting_a_question()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session) = await Ready(host, exhausted: true);
        var (utterance, result) = await Start(services, session, Route);
        Assert.Equal("requirements", result.GetProperty("awaitingOutline").GetString());
        var drill = Assert.Single(await Drills(services, session));
        Assert.NotNull(drill.Generated); Assert.Equal(VoicePracticeService.Operation("start", session, utterance), drill.Id);
        Assert.Equal(utterance, drill.Generated.Pending!.TriggerUtteranceId);
    }

    [Theory]
    [InlineData(false, true)]   // authored questions remain
    [InlineData(true, false)]   // no live route
    public async Task Otherwise_the_authored_start_runs_unchanged(bool exhausted, bool withRoute)
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session) = await Ready(host, exhausted);
        var (_, result) = await Start(services, session, withRoute ? Route : null);
        Assert.False(string.IsNullOrEmpty(result.GetProperty("prompt").GetString()));
        Assert.Null(Assert.Single(await Drills(services, session)).Generated);
    }

    [Fact]
    public async Task Resuming_while_awaiting_rebinds_the_need_so_an_older_generator_response_is_refused()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session) = await Ready(host, exhausted: true);
        var (first, _) = await Start(services, session, Route);
        var (second, _) = await Start(services, session, Route);
        var drill = Assert.Single(await Drills(services, session));
        Assert.Equal(second, drill.Generated!.Pending!.TriggerUtteranceId);
        var stale = await Tool(services, session, CoreVoiceTools.GenerateName, new { utterance_id = first, outline_key = "requirements", title = "t",
            prompt = "Old prompt", reference = "Old reference", follow_ups = Array.Empty<string>() }, first, Route);
        Assert.Contains("\"ok\":false", stale); Assert.Contains("Newer speech was captured", stale);   // stale trigger refused at commit
        var current = await Tool(services, session, CoreVoiceTools.GenerateName, new { utterance_id = second, outline_key = "requirements", title = "t",
            prompt = "Current prompt", reference = "Current reference", follow_ups = Array.Empty<string>() }, second, Route);
        Assert.Contains("\"ok\":true", current);
    }

    [Fact]
    public async Task A_different_practice_while_generated_practice_is_active_is_refused()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session) = await Ready(host, exhausted: true);
        await Start(services, session, Route);
        var (_, other) = await Start(services, session, Route, mode: "DeepDive");
        Assert.Contains("different practice", other.GetProperty("error").GetString());
        Assert.Single(await Drills(services, session));
    }

    [Fact]
    public async Task An_active_authored_drill_is_resumed_by_the_authored_path_not_replaced()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session) = await Ready(host, exhausted: true);
        var (_, authored) = await Start(services, session, route: null);
        var (_, resumed) = await Start(services, session, Route);
        Assert.Equal(authored.GetProperty("drillId").GetGuid(), resumed.GetProperty("drillId").GetGuid());
        Assert.Null(Assert.Single(await Drills(services, session)).Generated);
    }

    private static Task<string> StartWith(IServiceProvider services, Guid session, Guid utterance, string mode = "RapidDrill") =>
        Tool(services, session, "core_practice_start", new { utterance_id = utterance, mode, topic = "SystemDesign", forge = false }, utterance, Route);

    [Fact]
    public async Task Replaying_a_start_request_with_a_different_style_is_a_conflict()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session) = await Ready(host, exhausted: true);
        var (first, _) = await Start(services, session, Route);
        var changed = await StartWith(services, session, first, mode: "DeepDive");
        Assert.Contains("different input", changed);
        Assert.Single(await Drills(services, session));
    }

    [Fact]
    public async Task Retrying_a_successful_resume_after_the_drill_stopped_creates_no_new_work()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session) = await Ready(host, exhausted: true);
        await Start(services, session, Route);
        var (resume, resumed) = await Start(services, session, Route);
        var drill = Assert.Single(await Drills(services, session));
        await services.GetRequiredService<TrainingDrillService>().CancelAsync(drill.Id, drill.Revision, default);
        var retry = JsonDocument.Parse(await StartWith(services, session, resume)).RootElement;
        Assert.True(retry.GetProperty("ok").GetBoolean(), retry.ToString());
        Assert.Equal(resumed.GetProperty("drillId").GetGuid(), retry.GetProperty("result").GetProperty("drillId").GetGuid());
        Assert.Equal("Cancelled", retry.GetProperty("result").GetProperty("status").GetString());
        Assert.Single(await Drills(services, session));
    }

    [Fact]
    public async Task Replaying_a_generation_resolves_its_own_drill_after_a_newer_drill_started()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session) = await Ready(host, exhausted: true);
        var (trigger, _) = await Start(services, session, Route);
        var args = new { utterance_id = trigger, outline_key = "requirements", title = "t", prompt = "First prompt", reference = "First reference", follow_ups = Array.Empty<string>() };
        var first = JsonDocument.Parse(await Tool(services, session, CoreVoiceTools.GenerateName, args, trigger, Route)).RootElement.GetProperty("result");
        var a = first.GetProperty("drillId").GetGuid();
        var stop = await Say(services, session, "Stop.");
        await Tool(services, session, "core_practice_stop", new { utterance_id = stop }, stop, Route);
        await Start(services, session, Route);   // a newer drill B
        var replay = JsonDocument.Parse(await Tool(services, session, CoreVoiceTools.GenerateName, args, trigger, Route)).RootElement;
        Assert.True(replay.GetProperty("ok").GetBoolean(), replay.ToString());
        Assert.True(replay.GetProperty("result").GetProperty("replayed").GetBoolean());
        Assert.Equal(a, replay.GetProperty("result").GetProperty("drillId").GetGuid());
        Assert.Equal(first.GetProperty("questionId").GetGuid(), replay.GetProperty("result").GetProperty("questionId").GetGuid());
    }

    private static Task<string> Generate(IServiceProvider services, Guid session, Guid utterance, string[]? followUps = null) =>
        Tool(services, session, CoreVoiceTools.GenerateName, new { utterance_id = utterance, outline_key = "requirements", title = "t",
            prompt = "What do you clarify first?", reference = "Scale and latency.", follow_ups = followUps ?? Array.Empty<string>() }, utterance, Route);
    private static async Task<string> Answer(IServiceProvider services, Guid session, Guid utterance) =>
        await Tool(services, session, "core_practice_answer", new { utterance_id = utterance }, utterance, Route);
    private static Task<TrainingAttempt[]> Attempts(IServiceProvider services, Guid session) =>
        services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.TrainingAttempts.Values.Where(a => a.SessionId == session).ToArray());

    [Fact]
    public async Task A_resume_instruction_used_to_generate_is_never_saved_as_its_answer()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session) = await Ready(host, exhausted: true);
        await Start(services, session, Route);
        var (resume, _) = await Start(services, session, Route);   // "Continue this practice" on U2
        Assert.Contains("\"ok\":true", await Generate(services, session, resume));
        Assert.Contains("came before this practice question", await Answer(services, session, resume));
        Assert.Empty(await Attempts(services, session));
        var genuine = await Say(services, session, "I would clarify read and write ratios first.");
        Assert.Contains("\"ok\":true", await Answer(services, session, genuine));
        Assert.Single(await Attempts(services, session));
    }

    [Fact]
    public async Task The_first_start_instruction_is_never_saved_as_the_answer()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session) = await Ready(host, exhausted: true);
        var (start, _) = await Start(services, session, Route);
        Assert.Contains("\"ok\":true", await Generate(services, session, start));
        Assert.False(JsonDocument.Parse(await Answer(services, session, start)).RootElement.GetProperty("ok").GetBoolean());
        Assert.Empty(await Attempts(services, session));
    }

    [Fact]
    public async Task Every_deep_dive_stage_needs_its_own_later_answer_and_the_trigger_never_counts()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session) = await Ready(host, exhausted: true);
        var (start, _) = await Start(services, session, Route, mode: "DeepDive");
        Assert.Contains("\"ok\":true", await Generate(services, session, start, ["What if writes spike?", "What fails first?"]));
        Assert.False(JsonDocument.Parse(await Answer(services, session, start)).RootElement.GetProperty("ok").GetBoolean());
        for (var stage = 0; stage < 3; stage++)
        {
            var said = await Say(services, session, $"Stage {stage + 1} answer.");
            Assert.Contains("\"ok\":true", await Answer(services, session, said));
        }
        var attempts = await Attempts(services, session);
        Assert.Equal(3, attempts.Length); Assert.Equal(new int?[] { 0, 1, 2 }, attempts.OrderBy(a => a.StepIndex).Select(a => a.StepIndex).ToArray());
    }

    [Fact]
    public async Task After_newer_speech_only_the_latest_capture_can_generate_and_it_is_not_stuck_behind_the_old_need()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session) = await Ready(host, exhausted: true);
        var (u1, _) = await Start(services, session, Route);
        var u2 = await Say(services, session, "Make it about a URL shortener.");
        Assert.Contains("Newer speech was captured", await Generate(services, session, u1));
        Assert.Contains("\"ok\":true", await Generate(services, session, u2));
        var drill = Assert.Single(await Drills(services, session));
        Assert.Single(drill.Steps); Assert.Equal(u2, drill.Generated!.PreparedBy);
    }

    [Fact]
    public async Task A_false_current_audio_check_allows_no_generated_write()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session) = await Ready(host, exhausted: true);
        var (start, _) = await Start(services, session, Route);
        using var scope = PrivacyContext.Enter(0);
        var json = await services.GetRequiredService<CoreVoiceTools>().ExecuteAsync(CoreVoiceTools.GenerateName, JsonSerializer.Serialize(new
            { utterance_id = start, outline_key = "requirements", title = "t", prompt = "p", reference = "r", follow_ups = Array.Empty<string>() }),
            session, new HashSet<Guid> { start }, CancellationToken.None, start, _ => Task.FromResult(false), generationRoute: Route,
            generationLease: VoiceToolFixture.Lease(services));
        Assert.Contains("Audio ownership changed", json);
        Assert.Empty(services.GetRequiredService<InMemoryRuntimeStore>().GeneratedQuestionsSnapshot());
    }

    public static TheoryData<string> FailedLiveAuthority => new() { "no-route", "false-callback", "expired", "fence" };

    [Theory]
    [MemberData(nameof(FailedLiveAuthority))]
    public async Task Without_valid_live_authority_a_generated_drill_is_not_resumed_through_the_authored_fallback(string failure)
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session) = await Ready(host, exhausted: true);
        var (start, _) = await Start(services, session, Route);
        Assert.Contains("\"ok\":true", await Generate(services, session, start));
        var held = VoiceToolFixture.Lease(services); var store = services.GetRequiredService<IRuntimeStore>();
        var before = Assert.Single(await Drills(services, session));
        var u2 = await Say(services, session, "Continue this system design practice.");
        if (failure == "expired") await store.UpdateAsync(s => { s.AudioLease = s.AudioLease! with { ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1) }; return true; });
        if (failure == "fence") await store.UpdateAsync(s => { s.AudioLease = s.AudioLease! with { Fence = s.AudioLease.Fence + 1 }; return true; });
        // The held window's own live check: false when its lease is no longer current.
        Func<CancellationToken, Task<bool>> current = failure is "false-callback" or "expired" or "fence" ? _ => Task.FromResult(false) : VoiceToolFixture.CurrentAudio;
        using var scope = PrivacyContext.Enter(0);
        var json = await services.GetRequiredService<CoreVoiceTools>().ExecuteAsync("core_practice_start",
            JsonSerializer.Serialize(new { utterance_id = u2, mode = "RapidDrill", topic = "SystemDesign", forge = false }), session, new HashSet<Guid> { u2 },
            CancellationToken.None, u2, current, generationRoute: failure == "no-route" ? null : Route, generationLease: held);
        Assert.Contains("only continue from the current live voice session", json);
        var after = Assert.Single(await Drills(services, session));
        Assert.False(after.ResumedBy?.ContainsKey(VoicePracticeService.Operation("start", session, u2)) ?? false);
        Assert.Equal(before.Revision, after.Revision); Assert.Equal(before.Steps.Count, after.Steps.Count);
        Assert.Equal(before.Generated, after.Generated);
    }

    [Fact]
    public async Task With_valid_live_authority_a_generated_drill_resumes_and_records_the_receipt()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var (services, session) = await Ready(host, exhausted: true);
        var (start, _) = await Start(services, session, Route);
        Assert.Contains("\"ok\":true", await Generate(services, session, start));
        var (u2, resumed) = await Start(services, session, Route);
        Assert.True(resumed.GetProperty("aiGenerated").GetBoolean());
        var drill = Assert.Single(await Drills(services, session));
        Assert.True(drill.ResumedBy!.ContainsKey(VoicePracticeService.Operation("start", session, u2)));
    }
}
