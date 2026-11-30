using System.Text.Json;
using Jarvis.Api;
using Jarvis.Api.Voice;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Intelligence;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// The live realtime path reserves each window with the attribution the conversation wants and enforces it at dispatch.
// Fixture provider socket and test-only settings; no paid call, no live configuration.
public sealed partial class RealtimeProtocolTests
{
    private sealed record ForgeVoiceRun(JsonElement Final, ProviderSocket Provider, (string Outcome, string? Programme, decimal? ActualUsd)[] Windows, bool StillBound);

    // Whether a voice window was actually sent to the provider, whatever moment it is observed at. Settlement moves a dispatched
    // (or uncertain) voice attempt to Completed with its usage, and an undispatched Preparing one to Refused (UsageAccounting.Settle),
    // so a dispatched window is either still Dispatched (not yet settled) or Completed with settled usage. Never a sleep or race.
    internal static bool Sent(string outcome, decimal? actualUsd) =>
        outcome == ProviderAttemptOutcome.Dispatched && actualUsd is null || outcome == ProviderAttemptOutcome.Completed && actualUsd is not null;

    private static async Task<ForgeVoiceRun> RunVoiceWithForge(bool wantForge, string? allowance)
    {
        using var factory = new ProviderFactory(_ => throw new InvalidOperationException("No HTTP provider call expected."));
        var provider = new ProviderSocket();
        using var host = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Forge:Enabled", "true");
            if (allowance is not null) b.UseSetting(ConfigKeys.ForgeMonthlyAllowanceGbp, allowance);
            b.ConfigureServices(s => s.AddSingleton<IRealtimeConnectionFactory>(provider));
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var devices = host.Services.GetRequiredService<DeviceService>();
        await devices.RegisterAsync(new("test-phone", "Fixture phone", DeviceKind.AndroidCompanion, new(true, true, true, false, [])));
        await devices.VerifyAsync("test-phone"); var id = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await host.Services.GetRequiredService<ISessionStore>().AddAsync(new(id, ActivityType.Communication, "Voice fixture", SessionStatus.Active, "test-phone", null, now, now, []));
        if (wantForge)
        {
            var programme = await host.Services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
                ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
            await host.Services.GetRequiredService<ForgeRealtimeAdmission>().BindAsync(id, programme.Id);
        }
        var ticket = await host.Services.GetRequiredService<AudioOwnership>().StartAsync(new(id, "test-phone", true), timeout.Token);
        using var socket = await host.Server.CreateWebSocketClient().ConnectAsync(new("ws://localhost/voice-stream"), timeout.Token);
        await Send(socket, new { type = "authenticate", ticket = ticket.Ticket }, timeout.Token);
        // Unexpected timeouts or socket errors fail the test rather than satisfying it.
        var final = await RealtimeGateway.ReadAsync(socket, 4096, timeout.Token);
        if (final.GetProperty("type").GetString() == "ready") await Send(socket, new { type = "stop" }, timeout.Token);
        var store = host.Services.GetRequiredService<IRuntimeStore>();
        var windows = await store.ReadAsync(s => s.ProviderAttempts.Values.Select(a => (a.Outcome, s.UsageReservations[a.Id].Programme, s.UsageReservations[a.Id].ActualUsd)).ToArray());
        var bound = await store.ReadAsync(s => s.ForgeRealtimeBindings.ContainsKey(id));
        return new(final.Clone(), provider, windows, bound);
    }

    [Fact]
    public async Task A_conversation_that_wants_Forge_dispatches_a_Forge_attributed_window()
    {
        var run = await RunVoiceWithForge(wantForge: true, allowance: "5");
        Assert.Equal("ready", run.Final.GetProperty("type").GetString());
        Assert.Contains(run.Provider.Sent, x => x.GetProperty("type").ValueEquals("session.update"));
        var window = Assert.Single(run.Windows);   // exactly one window, Forge-attributed and sent
        Assert.Equal(UsageProgrammes.Forge, window.Programme);
        Assert.True(Sent(window.Outcome, window.ActualUsd), $"{window}");
        Assert.DoesNotContain(run.Windows, w => w.Programme is null);
        Assert.True(run.StillBound);
    }

    [Fact]
    public async Task When_Forge_cannot_be_admitted_the_window_falls_back_to_ordinary_voice_and_clears_the_desired_practice()
    {
        var run = await RunVoiceWithForge(wantForge: true, allowance: null);   // no Forge allowance configured
        Assert.Equal("ready", run.Final.GetProperty("type").GetString());
        var window = Assert.Single(run.Windows);   // exactly one window, ordinary and sent
        Assert.Null(window.Programme);
        Assert.True(Sent(window.Outcome, window.ActualUsd), $"{window}");
        Assert.DoesNotContain(run.Windows, w => w.Programme == UsageProgrammes.Forge);
        Assert.False(run.StillBound);   // a global window never coexists with desired Forge practice
    }

    [Fact]
    public async Task Ordinary_global_voice_without_Forge_reaches_ready_and_configures_the_provider()
    {
        var run = await RunVoiceWithForge(wantForge: false, allowance: null);
        Assert.Equal("ready", run.Final.GetProperty("type").GetString());
        Assert.Contains(run.Provider.Sent, x => x.GetProperty("type").ValueEquals("session.update"));
        var window = Assert.Single(run.Windows);   // exactly one window, ordinary and sent
        Assert.Null(window.Programme);
        Assert.True(Sent(window.Outcome, window.ActualUsd), $"{window}");
    }


    // QA1: the Sent classification against the real accounting transitions, in each observation order, deterministically:
    // a window settled while still Preparing is Refused (never sent); a dispatched window is Sent whether observed before
    // settlement (Dispatched) or after it (Completed with its usage).
    [Fact]
    public async Task The_sent_classification_holds_whether_a_window_is_observed_before_or_after_settlement()
    {
        using var factory = new ProviderFactory(_ => throw new InvalidOperationException("No provider call"));
        var route = new ModelRoute("openai", "realtime-fixture", "Realtime", "policy-1", "rates-1", new DateOnly(2026, 11, 1), 1, 1, 100);
        var services = factory.Services; var store = services.GetRequiredService<IRuntimeStore>();
        async Task<Guid> Reserve() => (await services.GetRequiredService<VoiceWindowReservation>().ReserveAsync(new(Guid.NewGuid(), Guid.NewGuid(),
            route.Model, 0.01m, new(5, 5, 5, 5, 5), UsageLane.Voice, route.Provider, VoiceMode.Everyday, route, null, null), default)).Reservation.Id;
        Task<(string, decimal?)> Observe(Guid id) => store.ReadAsync(s => (s.ProviderAttempts[id].Outcome, s.UsageReservations[id].ActualUsd));

        var undispatched = await Reserve();
        await store.UpdateAsync(s => { Jarvis.Orchestrator.Workflows.UsageAccounting.Settle(s, undispatched, 0m, 0, 0); return true; });
        var (refused, zero) = await Observe(undispatched);
        Assert.Equal(ProviderAttemptOutcome.Refused, refused);
        Assert.False(Sent(refused, zero));

        var dispatched = await Reserve();
        await store.UpdateAsync(s => { Jarvis.Orchestrator.Workflows.UsageBudget.MarkVoiceDispatched(s, dispatched); return true; });
        var (before, none) = await Observe(dispatched);
        Assert.Equal(ProviderAttemptOutcome.Dispatched, before);
        Assert.True(Sent(before, none));   // observed before completion
        await store.UpdateAsync(s => { Jarvis.Orchestrator.Workflows.UsageAccounting.Settle(s, dispatched, 0.00002m, 10, 10); return true; });
        var (after, usage) = await Observe(dispatched);
        Assert.Equal(ProviderAttemptOutcome.Completed, after);
        Assert.True(Sent(after, usage));    // observed after completion
    }

    // Pauses the bound programme on the first provider connect: after the Forge window was reserved, before its dispatch.
    private sealed class PauseOnConnect(IRealtimeConnectionFactory inner, Func<Task> pause) : IRealtimeConnectionFactory
    {
        private int connected;
        public async Task<System.Net.WebSockets.WebSocket> ConnectAsync(string model, CancellationToken ct)
        {
            if (Interlocked.Exchange(ref connected, 1) == 0) await pause();
            return await inner.ConnectAsync(model, ct);
        }
    }

    [Fact]
    public async Task A_programme_paused_after_preparation_is_replaced_by_an_ordinary_window_before_dispatch()
    {
        using var factory = new ProviderFactory(_ => throw new InvalidOperationException("No HTTP provider call expected."));
        var provider = new ProviderSocket(); IServiceProvider? services = null; ForgeProgramme? programme = null;
        using var host = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Forge:Enabled", "true");
            b.UseSetting(ConfigKeys.ForgeMonthlyAllowanceGbp, "5");
            b.ConfigureServices(s => s.AddSingleton<IRealtimeConnectionFactory>(new PauseOnConnect(provider, async () =>
                await services!.GetRequiredService<ForgeProgrammeService>().PauseAsync(programme!.Id, new(programme.Revision, true)))));
        });
        services = host.Services;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var devices = services.GetRequiredService<DeviceService>();
        await devices.RegisterAsync(new("test-phone", "Fixture phone", DeviceKind.AndroidCompanion, new(true, true, true, false, [])));
        await devices.VerifyAsync("test-phone"); var id = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await services.GetRequiredService<ISessionStore>().AddAsync(new(id, ActivityType.Communication, "Voice fixture", SessionStatus.Active, "test-phone", null, now, now, []));
        programme = await services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
        await services.GetRequiredService<ForgeRealtimeAdmission>().BindAsync(id, programme.Id);
        var ticket = await services.GetRequiredService<AudioOwnership>().StartAsync(new(id, "test-phone", true), timeout.Token);
        using var socket = await host.Server.CreateWebSocketClient().ConnectAsync(new("ws://localhost/voice-stream"), timeout.Token);
        await Send(socket, new { type = "authenticate", ticket = ticket.Ticket }, timeout.Token);
        var final = await RealtimeGateway.ReadAsync(socket, 4096, timeout.Token);
        Assert.Equal("ready", final.GetProperty("type").GetString());
        await Send(socket, new { type = "stop" }, timeout.Token);
        var store = services.GetRequiredService<IRuntimeStore>();
        var windows = await store.ReadAsync(s => s.ProviderAttempts.Values.Select(a => (a.Outcome, s.UsageReservations[a.Id].Programme, s.UsageReservations[a.Id].ActualUsd)).ToArray());
        // The Forge window prepared before the pause was discarded at zero and never dispatched; the replacement is ordinary.
        Assert.Equal(2, windows.Length);   // the discarded Forge candidate and exactly one ordinary replacement
        Assert.Contains(windows, w => w.Programme == UsageProgrammes.Forge && w.Outcome == ProviderAttemptOutcome.Refused && w.ActualUsd == 0);
        Assert.Contains(windows, w => w.Programme is null && Sent(w.Outcome, w.ActualUsd));
        Assert.DoesNotContain(windows, w => w.Programme == UsageProgrammes.Forge && Sent(w.Outcome, w.ActualUsd));
        Assert.False(await store.ReadAsync(s => s.ForgeRealtimeBindings.ContainsKey(id)));
        Assert.Contains(provider.Sent, x => x.GetProperty("type").ValueEquals("session.update"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_window_already_dispatched_or_uncertain_is_never_refunded_or_replaced_when_Forge_refuses(bool uncertain)
    {
        using var factory = new ProviderFactory(_ => throw new InvalidOperationException("No HTTP provider call expected."));
        var provider = new ProviderSocket(); IServiceProvider? services = null; ForgeProgramme? programme = null;
        using var host = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Forge:Enabled", "true");
            b.UseSetting(ConfigKeys.ForgeMonthlyAllowanceGbp, "5");
            b.ConfigureServices(s => s.AddSingleton<IRealtimeConnectionFactory>(new PauseOnConnect(provider, async () =>
            {
                // Another host already dispatched this window (and possibly lost its outcome), then the programme is paused.
                var budget = services!.GetRequiredService<Jarvis.Orchestrator.Workflows.UsageBudget>();
                var id = await services!.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.ProviderAttempts.Keys.Single());
                await budget.MarkVoiceDispatchedAsync(id, default);
                if (uncertain) await budget.MarkVoiceUncertainAsync(id, default);
                await services!.GetRequiredService<ForgeProgrammeService>().PauseAsync(programme!.Id, new(programme.Revision, true));
            })));
        });
        services = host.Services;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var devices = services.GetRequiredService<DeviceService>();
        await devices.RegisterAsync(new("test-phone", "Fixture phone", DeviceKind.AndroidCompanion, new(true, true, true, false, [])));
        await devices.VerifyAsync("test-phone"); var id = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await services.GetRequiredService<ISessionStore>().AddAsync(new(id, ActivityType.Communication, "Voice fixture", SessionStatus.Active, "test-phone", null, now, now, []));
        programme = await services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
        await services.GetRequiredService<ForgeRealtimeAdmission>().BindAsync(id, programme.Id);
        var ticket = await services.GetRequiredService<AudioOwnership>().StartAsync(new(id, "test-phone", true), timeout.Token);
        using var socket = await host.Server.CreateWebSocketClient().ConnectAsync(new("ws://localhost/voice-stream"), timeout.Token);
        await Send(socket, new { type = "authenticate", ticket = ticket.Ticket }, timeout.Token);
        var final = await RealtimeGateway.ReadAsync(socket, 4096, timeout.Token);
        Assert.Equal("error", final.GetProperty("type").GetString());
        var store = services.GetRequiredService<IRuntimeStore>();
        var windows = await store.ReadAsync(s => s.UsageReservations.Values.Select(r => (r.Programme, r.ActualUsd, Outcome: s.ProviderAttempts[r.Id].Outcome)).ToArray());
        var only = Assert.Single(windows);   // no replacement reservation was created
        Assert.Equal(UsageProgrammes.Forge, only.Programme);
        Assert.Null(only.ActualUsd);         // never refunded: the maximum hold stands
        Assert.Equal(uncertain ? ProviderAttemptOutcome.Uncertain : ProviderAttemptOutcome.Dispatched, only.Outcome);
        Assert.DoesNotContain(provider.Sent, x => x.GetProperty("type").ValueEquals("session.update"));
    }
}
