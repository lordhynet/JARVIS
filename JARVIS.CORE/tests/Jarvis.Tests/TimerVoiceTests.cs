using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0072 slice 2a: the core_timer voice tool.</summary>
public sealed class TimerVoiceTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class Fixture : IDisposable
    {
        public required JarvisApiFactory Host { get; init; }
        public IRuntimeStore Store => Host.Services.GetRequiredService<IRuntimeStore>();
        public TimerService Timers => Host.Services.GetRequiredService<TimerService>();
        public DateTimeOffset Now => Host.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        public Guid Session { get; } = Guid.NewGuid();
        public void Dispose() => Host.Dispose();

        public static async Task<Fixture> Create(bool unlocked = true, double leaseMinutes = 5)
        {
            var f = new Fixture { Host = new JarvisApiFactory() };
            if (unlocked) await f.Store.UpdateAsync(s => { s.AudioLease = new(f.Session, "voice-fixture", 1, f.Now.AddMinutes(leaseMinutes)); return true; });
            return f;
        }

        public async Task<Guid> Say(string text, bool restricted = false, Guid? session = null, double ageSeconds = 0)
        {
            var id = Guid.NewGuid(); var at = Now.AddSeconds(-ageSeconds);
            await Store.UpdateAsync(s => { s.VoiceTurns[id] = new(id, session ?? Session, ChatRoles.User, text, null, at, Restricted: restricted); return true; });
            return id;
        }

        public async Task<JsonElement> Voice(string action, Guid source, int? seconds = null, string? label = null, Guid? id = null, bool audio = true)
        {
            using var voice = CoreInvocationContext.Enter(InvocationOrigin.Voice);
            return JsonSerializer.SerializeToElement(await Timers.VoiceAsync(action, Session, source, seconds, label, id, _ => Task.FromResult(audio), default), Web);
        }

        public async Task<int> Refused(string action, Guid source, int? seconds = null, Guid? id = null, bool audio = true) =>
            (await Assert.ThrowsAsync<DomainException>(() => Voice(action, source, seconds, null, id, audio))).StatusCode;
    }

    [Fact]
    public async Task Set_is_tied_to_the_utterance_and_list_and_cancel_work()
    {
        using var f = await Fixture.Create();
        var utterance = await f.Say("Set a ten minute timer for pasta");
        var set = await f.Voice("set", utterance, 600, "Pasta");
        Assert.Equal("Pasta", set.GetProperty("label").GetString());
        Assert.Equal(set.GetProperty("id").GetGuid(), (await f.Voice("set", utterance, 600, "Pasta")).GetProperty("id").GetGuid());   // same speech, same timer
        Assert.Single((await f.Voice("list", Guid.Empty)).GetProperty("timers").EnumerateArray());
        var cancel = await f.Say("Cancel that timer");
        Assert.Equal("cancelled", (await f.Voice("cancel", cancel, id: set.GetProperty("id").GetGuid())).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Bad_arguments_stale_or_foreign_speech_and_locked_or_expired_audio_are_refused()
    {
        using var f = await Fixture.Create();
        var fresh = await f.Say("Set a timer");
        Assert.Equal(400, await f.Refused("set", fresh));                                   // no duration
        Assert.Equal(400, await f.Refused("set", fresh, 60, Guid.NewGuid()));                // a timer_id on set
        Assert.Equal(400, await f.Refused("cancel", fresh, 60));                             // a duration on cancel
        Assert.Equal(400, await f.Refused("switch_off", fresh));
        Assert.Equal(403, await f.Refused("set", fresh, 60, audio: false));
        Assert.Equal(409, await f.Refused("set", Guid.Empty, 60));
        Assert.Equal(409, await f.Refused("set", Guid.NewGuid(), 60));                       // not recorded
        Assert.Equal(409, await f.Refused("set", await f.Say("Set a timer", restricted: true), 60));
        Assert.Equal(409, await f.Refused("set", await f.Say("Set a timer", session: Guid.NewGuid()), 60));
        Assert.Equal(409, await f.Refused("set", await f.Say("Set a timer", ageSeconds: 120), 60));
        Assert.Equal(403, (await Assert.ThrowsAsync<DomainException>(() =>
            f.Timers.VoiceAsync("list", f.Session, Guid.Empty, null, null, null, _ => Task.FromResult(true), default))).StatusCode);   // not a voice call
        Assert.Empty(await f.Store.ReadAsync(s => s.AgentOutbox.Values.ToArray()));
        using var locked = await Fixture.Create(unlocked: false);
        Assert.Equal(403, await locked.Refused("list", Guid.Empty));
        using var expired = await Fixture.Create(leaseMinutes: -1);
        Assert.Equal(403, await expired.Refused("set", await expired.Say("Set a timer"), 60));
    }

    // TVT-M2: through CoreVoiceTools, with the schema, the latest-utterance rule and DI.
    [Fact]
    public async Task The_voice_tools_dispatch_set_list_and_cancel_only_with_the_latest_captured_utterance()
    {
        using var f = await Fixture.Create();
        var tools = f.Host.Services.GetRequiredService<Jarvis.Api.Voice.CoreVoiceTools>();
        async Task<JsonElement> Run(object args, Guid latest, params Guid[] window)
        {
            using var voice = CoreInvocationContext.Enter(InvocationOrigin.Voice);
            var json = await tools.ExecuteAsync(TimerService.VoiceToolName, JsonSerializer.Serialize(args), f.Session, new HashSet<Guid>([latest, .. window]),
                default, latest, _ => Task.FromResult(true));
            using var document = JsonDocument.Parse(json); return document.RootElement.Clone();
        }
        var said = await f.Say("Set a five minute timer for tea");
        var set = await Run(new { action = "set", utterance_id = said, seconds = 300, label = "Tea", timer_id = (Guid?)null }, said);
        Assert.True(set.GetProperty("ok").GetBoolean(), set.ToString());
        var id = set.GetProperty("result").GetProperty("id").GetGuid();
        var listed = await Run(new { action = "list", utterance_id = "", seconds = (int?)null, label = (string?)null, timer_id = (Guid?)null }, Guid.NewGuid());
        Assert.Contains("Tea", listed.GetRawText());
        var older = await f.Say("Cancel the tea timer"); var latest = await f.Say("thanks");
        var refused = await Run(new { action = "cancel", utterance_id = older, seconds = (int?)null, label = (string?)null, timer_id = id }, latest, older);
        Assert.False(refused.GetProperty("ok").GetBoolean());
        Assert.Equal("Use the latest captured spoken request.", refused.GetProperty("error").GetString());
        var missing = await Run(new { action = "set", utterance_id = said, seconds = 300 }, said);   // schema mismatch
        Assert.False(missing.GetProperty("ok").GetBoolean());
        var cancel = await f.Say("Cancel the tea timer");
        var done = await Run(new { action = "cancel", utterance_id = cancel, seconds = (int?)null, label = (string?)null, timer_id = id }, cancel);
        Assert.Contains("cancelled", done.GetRawText());
    }

    [Fact]
    public void The_tool_is_offered_unlocked_with_no_device_wording_and_hidden_when_locked()
    {
        static string[] Names(bool locked) => Jarvis.Api.Voice.CoreVoiceTools.DefinitionsFor(locked).Select(t => JsonSerializer.SerializeToElement(t).GetProperty("name").GetString()!).ToArray();
        Assert.Contains(TimerService.VoiceToolName, Names(false));
        Assert.DoesNotContain(TimerService.VoiceToolName, Names(true));
        var tool = Jarvis.Api.Voice.CoreVoiceTools.DefinitionsFor(false).Select(t => JsonSerializer.SerializeToElement(t))
            .Single(t => t.GetProperty("name").GetString() == TimerService.VoiceToolName);
        Assert.Contains("never turns anything on or off", tool.GetProperty("description").GetString());
    }
}
