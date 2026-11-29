using System.Text.Json;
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

// The live realtime path enforces attribution at dispatch: while Forge practice is wanted, an ordinary global window reaches the
// dispatch guard and stops there, before any provider configuration. Fixture provider socket; no paid call.
public sealed partial class RealtimeProtocolTests
{
    private sealed record ForgeVoiceRun(JsonElement Final, ProviderSocket Provider, string[] Outcomes);

    private static async Task<ForgeVoiceRun> RunVoiceWithForge(bool wantForge)
    {
        using var factory = new ProviderFactory(_ => throw new InvalidOperationException("No HTTP provider call expected."));
        var provider = new ProviderSocket();
        using var host = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Forge:Enabled", "true");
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
        var outcomes = await host.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.ProviderAttempts.Values.Select(a => a.Outcome).ToArray());
        return new(final.Clone(), provider, outcomes);
    }

    [Fact]
    public async Task A_global_window_stops_at_the_dispatch_guard_while_the_conversation_wants_Forge_practice()
    {
        var run = await RunVoiceWithForge(wantForge: true);
        Assert.Equal("error", run.Final.GetProperty("type").GetString());
        Assert.Equal(ForgeRealtimeAdmission.WindowMismatch, run.Final.GetProperty("code").GetString());
        Assert.True(run.Provider.Connections >= 1);   // the window reached the provider connect immediately before dispatch
        Assert.DoesNotContain(run.Provider.Sent, x => x.GetProperty("type").ValueEquals("session.update"));
        Assert.NotEmpty(run.Outcomes);                // a reserved attempt exists and was never dispatched
        Assert.DoesNotContain(ProviderAttemptOutcome.Dispatched, run.Outcomes);
    }

    [Fact]
    public async Task Ordinary_global_voice_without_Forge_reaches_ready_and_configures_the_provider()
    {
        var run = await RunVoiceWithForge(wantForge: false);
        Assert.Equal("ready", run.Final.GetProperty("type").GetString());
        Assert.Contains(run.Provider.Sent, x => x.GetProperty("type").ValueEquals("session.update"));
        Assert.Contains(ProviderAttemptOutcome.Dispatched, run.Outcomes);
    }
}
