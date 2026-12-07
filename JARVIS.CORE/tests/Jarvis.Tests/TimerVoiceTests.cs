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

    private static async Task<(JarvisApiFactory Host, TimerService Timers, IRuntimeStore Store, Guid Session)> Setup(bool unlocked = true)
    {
        var host = new JarvisApiFactory(); var store = host.Services.GetRequiredService<IRuntimeStore>(); var session = Guid.NewGuid();
        var now = host.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        if (unlocked) await store.UpdateAsync(s => { s.AudioLease = new(session, "voice-fixture", 1, now.AddMinutes(5)); return true; });
        return (host, host.Services.GetRequiredService<TimerService>(), store, session);
    }

    private static async Task<JsonElement> Voice(TimerService timers, string action, Guid session, Guid source, int? seconds = null, string? label = null,
        Guid? id = null, bool audio = true)
    {
        using var voice = CoreInvocationContext.Enter(InvocationOrigin.Voice);
        return JsonSerializer.SerializeToElement(await timers.VoiceAsync(action, session, source, seconds, label, id, _ => Task.FromResult(audio), default), Web);
    }

    [Fact]
    public async Task Set_is_tied_to_the_utterance_and_list_and_cancel_work()
    {
        var (host, timers, _, session) = await Setup(); using var _h = host;
        var utterance = Guid.NewGuid();
        var set = await Voice(timers, "set", session, utterance, 600, "Pasta");
        Assert.Equal("Pasta", set.GetProperty("label").GetString());
        var again = await Voice(timers, "set", session, utterance, 600, "Pasta");   // the same speech returns the same timer
        Assert.Equal(set.GetProperty("id").GetGuid(), again.GetProperty("id").GetGuid());
        var list = await Voice(timers, "list", session, Guid.Empty);
        Assert.Single(list.GetProperty("timers").EnumerateArray());
        var cancelled = await Voice(timers, "cancel", session, Guid.NewGuid(), id: set.GetProperty("id").GetGuid());
        Assert.Equal("cancelled", cancelled.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Bad_arguments_locked_audio_and_non_voice_calls_are_refused()
    {
        var (host, timers, _, session) = await Setup(); using var _h = host;
        async Task<int> Status(Func<Task> call) => (await Assert.ThrowsAsync<DomainException>(call)).StatusCode;
        Assert.Equal(400, await Status(() => Voice(timers, "set", session, Guid.NewGuid())));                          // no duration
        Assert.Equal(400, await Status(() => Voice(timers, "set", session, Guid.NewGuid(), 60, null, Guid.NewGuid())));  // a timer_id on set
        Assert.Equal(400, await Status(() => Voice(timers, "cancel", session, Guid.NewGuid(), 60)));                     // a duration on cancel
        Assert.Equal(400, await Status(() => Voice(timers, "switch_off", session, Guid.NewGuid())));
        Assert.Equal(409, await Status(() => Voice(timers, "set", session, Guid.Empty, 60)));
        Assert.Equal(403, await Status(() => Voice(timers, "set", session, Guid.NewGuid(), 60, audio: false)));
        Assert.Equal(403, await Status(() => timers.VoiceAsync("list", session, Guid.Empty, null, null, null, _ => Task.FromResult(true), default)));
        var (locked, lockedTimers, _, lockedSession) = await Setup(unlocked: false); using var _l = locked;
        Assert.Equal(403, await Status(() => Voice(lockedTimers, "list", lockedSession, Guid.Empty)));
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
