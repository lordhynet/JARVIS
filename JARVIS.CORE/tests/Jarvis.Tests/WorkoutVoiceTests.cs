using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Shifts;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0091 §4: the core_shift_plan voice tool.</summary>
public sealed class WorkoutVoiceTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed class Fixture : IDisposable
    {
        public required JarvisApiFactory Host { get; init; }
        public IRuntimeStore Store => Host.Services.GetRequiredService<IRuntimeStore>();
        public WorkoutService Workouts => Host.Services.GetRequiredService<WorkoutService>();
        public DateTimeOffset Now => Host.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        public Guid Session { get; } = Guid.NewGuid();
        public void Dispose() => Host.Dispose();

        public static async Task<Fixture> Create(bool unlocked = true, double leaseMinutes = 5)
        {
            var f = new Fixture { Host = new JarvisApiFactory() };
            if (unlocked) await f.Store.UpdateAsync(s => { s.AudioLease = new(f.Session, "voice-fixture", 1, f.Now.AddMinutes(leaseMinutes)); return true; });
            var defaults = (await f.Workouts.GetPreferencesAsync(default)).Preferences;
            await f.Workouts.SavePreferencesAsync(new(0, defaults with { RestDaysPerWeek = 0 }), default);
            return f;
        }

        public async Task<Guid> Say(string text, bool restricted = false, Guid? session = null, double ageSeconds = 0)
        {
            var id = Guid.NewGuid(); var at = Now.AddSeconds(-ageSeconds);
            await Store.UpdateAsync(s => { s.VoiceTurns[id] = new(id, session ?? Session, ChatRoles.User, text, null, at, Restricted: restricted); return true; });
            return id;
        }

        // The calling window's own lease: the fixture's device and fence unless a test says otherwise.
        public AudioLease Window(string device = "voice-fixture", long fence = 1) => new(Session, device, fence, Now.AddMinutes(5));

        public async Task<JsonElement> Voice(string action, Guid source, string? day = null, string? activity = null, string? time = null, bool audio = true,
            InvocationOrigin origin = InvocationOrigin.Voice, AudioLease? window = null, Func<CancellationToken, Task<bool>>? check = null)
        {
            using var voice = CoreInvocationContext.Enter(origin);
            return JsonSerializer.SerializeToElement(await Workouts.VoiceAsync(action, Session, source, day, activity, time,
                check ?? (_ => Task.FromResult(audio)), window ?? Window(), default), Web);
        }

        public async Task<int> Refused(string action, Guid source, string? day = null, string? activity = null, string? time = null, bool audio = true,
            InvocationOrigin origin = InvocationOrigin.Voice) =>
            (await Assert.ThrowsAsync<DomainException>(() => Voice(action, source, day, activity, time, audio, origin))).StatusCode;
    }

    // Review E411-1: the conversation moves to another device between the audio check and the write. The old window writes nothing,
    // and a window with no lease, or another device's, is refused too.
    [Fact]
    public async Task A_window_handed_off_to_another_device_records_nothing()
    {
        using var f = await Fixture.Create();
        var said = await f.Say("I've done the gym");
        var laptop = new AudioLease(f.Session, "laptop-new", 2, f.Now.AddMinutes(5));
        async Task<bool> PassesThenMoves(CancellationToken ct) { await f.Store.UpdateAsync(s => { s.AudioLease = laptop; return true; }, ct); return true; }
        var moved = await Assert.ThrowsAsync<DomainException>(() => f.Voice("done", said, activity: "gym", check: PassesThenMoves));
        Assert.Equal(403, moved.StatusCode);
        Assert.Empty(await f.Workouts.ListEntriesAsync(default));
        Assert.Equal(403, (await Assert.ThrowsAsync<DomainException>(() => f.Voice("read", Guid.Empty, "today"))).StatusCode);   // the phone's window, laptop's audio
        var onLaptop = await f.Voice("read", Guid.Empty, "today", window: laptop);
        Assert.True(onLaptop.TryGetProperty("date", out _));
    }

    [Fact]
    public async Task Read_records_and_reads_again_without_any_place()
    {
        using var f = await Fixture.Create();
        var zone = TimeZoneInfo.FindSystemTimeZoneById(WorkoutService.DefaultTimeZone);
        var tomorrow = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(f.Now, zone).DateTime).AddDays(1);
        await f.Host.Services.GetRequiredService<ShiftService>().CreateAsync(new(Guid.NewGuid(),
            new(tomorrow.ToDateTime(new TimeOnly(15, 30)), tomorrow.ToDateTime(new TimeOnly(23, 0)), "SECRET_DEPOT", WorkoutService.DefaultTimeZone)), default);

        var read = await f.Voice("read", Guid.Empty, "tomorrow");
        Assert.Equal(tomorrow.ToString("yyyy-MM-dd"), read.GetProperty("date").GetString());
        var items = read.GetProperty("items").EnumerateArray().ToArray();
        Assert.Contains(items, i => i.GetProperty("kind").GetString() == "shift" && i.GetProperty("time").GetString() == "15:30");
        Assert.Contains(items, i => i.GetProperty("kind").GetString() == "session" && i.GetProperty("reason").GetString()!.Length > 0);
        Assert.DoesNotContain("SECRET_DEPOT", read.GetRawText());

        // "I'm going to the gym now": tied to the utterance, so the same speech again is the same entry.
        var going = await f.Say("I'm going to the gym now");
        var done = await f.Voice("done", going, activity: "gym");
        Assert.Equal(("done", "Gym"), (done.GetProperty("recorded").GetString(), done.GetProperty("activity").GetString()));
        Assert.Equal(done.GetRawText(), (await f.Voice("done", going, activity: "gym")).GetRawText());
        Assert.Single(await f.Workouts.ListEntriesAsync(default));
        Assert.Contains((await f.Voice("read", Guid.Empty, "today")).GetProperty("items").EnumerateArray(), i => i.GetProperty("status").GetString() == "done");

        // "I'm tired tomorrow" drops tomorrow's hard sessions and says why.
        var tired = await f.Say("I'm wiped, tired tomorrow");
        Assert.Equal("tired", (await f.Voice("tired", tired, "tomorrow")).GetProperty("recorded").GetString());
        var after = await f.Voice("read", Guid.Empty, "tomorrow");
        Assert.Equal("You said you're tired: no hard sessions today.", after.GetProperty("note").GetString());
        Assert.DoesNotContain(after.GetProperty("items").EnumerateArray(), i => i.GetProperty("kind").GetString() == "session");

        // A skipped session at a stated time.
        var skipped = await f.Voice("skipped", await f.Say("I skipped the gym at six"), activity: "Gym", time: "06:00");
        Assert.Equal(("skipped", "06:00"), (skipped.GetProperty("recorded").GetString(), skipped.GetProperty("time").GetString()));
    }

    [Fact]
    public async Task Bad_arguments_stale_or_foreign_speech_and_locked_or_expired_audio_are_refused()
    {
        using var f = await Fixture.Create();
        var fresh = await f.Say("I did the gym");
        Assert.Equal(400, await f.Refused("book", fresh, activity: "Gym"));
        Assert.Equal(400, await f.Refused("read", Guid.Empty));                                  // no day
        Assert.Equal(400, await f.Refused("read", Guid.Empty, "today", "Gym"));                  // an activity on read
        Assert.Equal(400, await f.Refused("read", Guid.Empty, "monday"));
        Assert.Equal(400, await f.Refused("done", fresh));                                       // no activity
        Assert.Equal(400, await f.Refused("done", fresh, "today", "Gym"));                       // a day on done
        Assert.Equal(400, await f.Refused("done", fresh, activity: "Gym", time: "6pm"));
        Assert.Equal(400, await f.Refused("tired", fresh, "today", "Gym"));
        Assert.Equal(400, await f.Refused("done", fresh, activity: "Boxing"));
        Assert.Equal(403, await f.Refused("read", Guid.Empty, "today", audio: false));
        Assert.Equal(403, await f.Refused("read", Guid.Empty, "today", origin: InvocationOrigin.ManualClient));
        Assert.Equal(409, await f.Refused("done", Guid.Empty, activity: "Gym"));
        Assert.Equal(409, await f.Refused("done", Guid.NewGuid(), activity: "Gym"));             // not recorded
        Assert.Equal(409, await f.Refused("done", await f.Say("gym", restricted: true), activity: "Gym"));
        Assert.Equal(409, await f.Refused("done", await f.Say("gym", session: Guid.NewGuid()), activity: "Gym"));
        Assert.Equal(409, await f.Refused("done", await f.Say("gym", ageSeconds: 120), activity: "Gym"));
        Assert.Empty(await f.Workouts.ListEntriesAsync(default));
        using var locked = await Fixture.Create(unlocked: false);
        Assert.Equal(403, await locked.Refused("read", Guid.Empty, "today"));
        using var expired = await Fixture.Create(leaseMinutes: -1);
        Assert.Equal(403, await expired.Refused("done", await expired.Say("gym"), activity: "Gym"));
    }

    [Fact]
    public async Task The_voice_tools_dispatch_with_the_schema_and_the_latest_utterance()
    {
        using var f = await Fixture.Create();
        var tools = f.Host.Services.GetRequiredService<Jarvis.Api.Voice.CoreVoiceTools>();
        async Task<JsonElement> Run(object args, Guid latest, params Guid[] window)
        {
            using var voice = CoreInvocationContext.Enter(InvocationOrigin.Voice);
            var json = await tools.ExecuteAsync(WorkoutService.VoiceToolName, JsonSerializer.Serialize(args), f.Session, new HashSet<Guid>([latest, .. window]),
                default, latest, _ => Task.FromResult(true), audioLease: f.Window());
            using var document = JsonDocument.Parse(json); return document.RootElement.Clone();
        }
        var read = await Run(new { action = "read", utterance_id = "", day = "today", activity = (string?)null, time = (string?)null }, Guid.NewGuid());
        Assert.True(read.GetProperty("ok").GetBoolean(), read.ToString());
        var older = await f.Say("I went to the gym"); var latest = await f.Say("thanks");
        var refused = await Run(new { action = "done", utterance_id = older, day = (string?)null, activity = "Gym", time = (string?)null }, latest, older);
        Assert.Equal("Use the latest captured spoken request.", refused.GetProperty("error").GetString());
        var missing = await Run(new { action = "done", utterance_id = latest, activity = "Gym" }, latest);
        Assert.False(missing.GetProperty("ok").GetBoolean());
        var said = await f.Say("I went to the gym");
        var ok = await Run(new { action = "done", utterance_id = said, day = (string?)null, activity = "Gym", time = (string?)null }, said);
        Assert.Equal("done", ok.GetProperty("result").GetProperty("recorded").GetString());
    }

    [Fact]
    public void The_tool_is_offered_unlocked_only_and_says_it_books_nothing()
    {
        static string[] Names(bool locked) => Jarvis.Api.Voice.CoreVoiceTools.DefinitionsFor(locked).Select(t => JsonSerializer.SerializeToElement(t).GetProperty("name").GetString()!).ToArray();
        Assert.Contains(WorkoutService.VoiceToolName, Names(false));
        Assert.DoesNotContain(WorkoutService.VoiceToolName, Names(true));
        var tool = Jarvis.Api.Voice.CoreVoiceTools.Capabilities.Single(c => c.Key == WorkoutService.VoiceToolName);
        Assert.Contains("Nothing is booked or sent", tool.Description);
        Assert.Equal(Jarvis.Orchestrator.Domains.CapabilityRisk.CoreWrite, tool.Risk);
    }

    /// <summary>ADR 0091 R1 E405-3: saying they're going is intent, not a finished session, so the model is told to record nothing.</summary>
    [Fact]
    public void Going_now_is_not_offered_as_done()
    {
        var description = Jarvis.Api.Voice.CoreVoiceTools.Capabilities.Single(c => c.Key == WorkoutService.VoiceToolName).Description;
        Assert.DoesNotContain("\"I'm going to the gym now\", \"I skipped", description);
        Assert.Contains("\"I'm going to the gym now\") is not done: record nothing", description);
        Assert.Contains("only when the owner says they finished", description);
    }
}
