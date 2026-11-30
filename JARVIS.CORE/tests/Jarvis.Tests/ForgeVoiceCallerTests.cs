using System.Text.Json;
using Jarvis.Api;
using Jarvis.Api.Voice;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Training;
using Jarvis.Orchestrator.Workflows;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// The Forge voice caller: "Forge practice" through core_practice_start records a pending request and asks for the window
// boundary; the admitted Forge successor window consumes it; answers on a Forge drill go through the fenced Forge write; stop
// clears a pending-only request. Ordinary practice is unchanged. Fixture route; no provider.
public sealed class ForgeVoiceCallerTests
{
    private static readonly ModelRoute Route = new("openai", "realtime-fixture", "Realtime", "policy-1", "rates-1", new DateOnly(2026, 11, 1), 1, 1, 100);

    private sealed record World(IServiceProvider Services, VoiceTicket Ticket)
    {
        public Guid Session => Ticket.Lease.SessionId;
        public IRuntimeStore Store => Services.GetRequiredService<IRuntimeStore>();
        public CoreVoiceTools Tools => Services.GetRequiredService<CoreVoiceTools>();
        public async Task<UsageReservation> Window(long window) =>
            (await Services.GetRequiredService<VoiceWindowReservation>().ReserveAsync(new(Guid.NewGuid(), Session, Route.Model, 0.01m,
                new(5, 5, 5, 5, 5, ForgeMonthlyGbp: 5), UsageLane.Voice, Route.Provider, VoiceMode.Everyday, Route, null, null), default,
                Ticket.Lease, window)).Reservation;
        public async Task<Guid> Say(string text)
        {
            var id = Guid.NewGuid();
            await Services.GetRequiredService<ISessionStore>().UpdateAsync(Session, s => s with
                { Messages = [.. s.Messages ?? [], new(id, ChatRoles.User, text, DateTimeOffset.UtcNow)] });
            return id;
        }
        public async Task<JsonElement> Call(string name, object args, Guid? captured, ForgeTurn? turn)
        {
            var ids = captured is { } c ? new HashSet<Guid> { c } : new HashSet<Guid>();
            using var doc = JsonDocument.Parse(await Tools.ExecuteAsync(name, JsonSerializer.Serialize(args), Session, ids, default,
                captured ?? Guid.Empty, forgeTurn: turn));
            return doc.RootElement.Clone();
        }
        public Task<(bool Pending, int Drills, int ForgeDrills)> State() => Store.ReadAsync(s => (s.ForgePendingStarts.ContainsKey(Session),
            s.TrainingDrills.Values.Count(d => d.SessionId == Session), s.TrainingDrills.Values.Count(d => d.SessionId == Session && d.Forge is not null)));
    }

    private static async Task<World> Build(ProviderFactory root)
    {
        var services = root.WithWebHostBuilder(b => b.UseSetting(ConfigKeys.ForgeEnabled, "true")).Services;
        var ticket = await LockedVoiceBoundaryTests.StartAsync(services, locked: false);
        await services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
        return new World(services, ticket);
    }

    private static ProviderFactory Root() => new(_ => throw new InvalidOperationException("No provider call"));
    private static object Start(Guid utterance, bool forge) => new { utterance_id = utterance, mode = "RapidDrill", topic = "SystemDesign", forge };

    [Fact]
    public async Task Forge_practice_is_requested_then_consumed_by_the_successor_window_then_answered_through_the_fence()
    {
        using var root = Root();
        var w = await Build(root);
        var first = await w.Window(3);
        Assert.NotEqual(UsageProgrammes.Forge, first.Programme);
        var request = await w.Say("Forge practice system design");
        var turn = new ForgeTurn(w.Ticket.Lease, 3, true, first.Id);

        var pending = await w.Call("core_practice_start", Start(request, forge: true), request, turn);
        Assert.True(pending.GetProperty("ok").GetBoolean(), pending.ToString());
        Assert.Equal("forge_admission_pending", pending.GetProperty("result").GetProperty("status").GetString());
        Assert.True(turn.BoundaryRequested);                                  // the session ends this window after the acknowledgement
        Assert.Equal((true, 0, 0), await w.State());                          // pending only; no drill yet
        // A second request in the same window waits for the rollover.
        var again = await w.Call("core_practice_start", Start(request, forge: true), request, turn);
        Assert.False(again.GetProperty("ok").GetBoolean());

        // The successor window is admitted as Forge and consumes the request (no capture from this window needed).
        var successor = await w.Window(4);
        Assert.Equal(UsageProgrammes.Forge, successor.Programme);
        var next = new ForgeTurn(w.Ticket.Lease, 4, true, successor.Id);
        var started = await w.Call("core_practice_start", Start(Guid.NewGuid(), forge: true), null, next);
        Assert.True(started.GetProperty("ok").GetBoolean(), started.ToString());
        Assert.Equal("forge_practice_started", started.GetProperty("result").GetProperty("status").GetString());
        Assert.Equal((false, 1, 1), await w.State());
        Assert.False(next.BoundaryRequested);

        // The answer is saved through the fenced Forge write, from the current capture.
        var spoken = await w.Say("I would shard by tenant and add a write-ahead log.");
        var answered = await w.Call("core_practice_answer", new { utterance_id = spoken }, spoken, next);
        Assert.True(answered.GetProperty("ok").GetBoolean(), answered.ToString());
        var attempts = await w.Store.ReadAsync(s => s.TrainingAttempts.Values.Where(a => a.SessionId == w.Session && a.DrillId is not null).ToList());
        Assert.Contains(attempts, a => a.Answers.Any(x => x.Text.Contains("write-ahead log")));

        // Without the live Forge window context, a Forge drill cannot be answered through the ordinary path.
        var later = await w.Say("Another answer.");
        var refused = await w.Call("core_practice_answer", new { utterance_id = later }, later, null);
        Assert.False(refused.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task Forge_practice_without_the_live_window_context_is_refused_and_records_nothing()
    {
        using var root = Root();
        var w = await Build(root);
        var request = await w.Say("Forge practice system design");
        var refused = await w.Call("core_practice_start", Start(request, forge: true), request, null);
        Assert.False(refused.GetProperty("ok").GetBoolean());
        Assert.Equal((false, 0, 0), await w.State());
    }

    [Fact]
    public async Task Stop_clears_a_pending_only_request_and_ordinary_practice_is_unchanged()
    {
        using var root = Root();
        var w = await Build(root);
        var first = await w.Window(3);
        var request = await w.Say("Forge practice system design");
        var turn = new ForgeTurn(w.Ticket.Lease, 3, true, first.Id);
        Assert.True((await w.Call("core_practice_start", Start(request, forge: true), request, turn)).GetProperty("ok").GetBoolean());

        var stop = await w.Say("Stop practice.");
        var stopped = await w.Call("core_practice_stop", new { utterance_id = stop }, stop, turn);
        Assert.True(stopped.GetProperty("ok").GetBoolean(), stopped.ToString());
        Assert.Equal("forge_practice_stopped", stopped.GetProperty("result").GetProperty("status").GetString());
        Assert.Equal((false, 0, 0), await w.State());

        // forge = false is the unchanged ordinary start: a non-Forge drill, no pending request, no boundary.
        var plain = await w.Say("Practise system design.");
        var ordinary = new ForgeTurn(w.Ticket.Lease, 3, true, first.Id);
        Assert.True((await w.Call("core_practice_start", Start(plain, forge: false), plain, ordinary)).GetProperty("ok").GetBoolean());
        Assert.Equal((false, 1, 0), await w.State());
        Assert.False(ordinary.BoundaryRequested);
    }
}
