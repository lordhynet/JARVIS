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

// The live boundary: "Forge practice" in an ordinary continuous window records the pending request, the next completed
// response (the acknowledgement) ends the window through the existing rollover, and the successor window is reserved as Forge
// with instructions to consume the request. Fixture provider sockets and test-only settings; no paid call, no live configuration.
public sealed partial class RealtimeProtocolTests
{
    [Fact]
    public async Task Forge_practice_request_rolls_the_window_over_to_a_Forge_successor_after_the_acknowledgement()
    {
        using var factory = new ProviderFactory(_ => throw new InvalidOperationException("No HTTP provider call expected."));
        var first = new ProviderSocket { ToolScenario = true, ForgeStart = true };
        var second = new ProviderSocket();
        var providers = new WindowProviders(first, second);
        using var host = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Forge:Enabled", "true");
            b.UseSetting(ConfigKeys.ForgeMonthlyAllowanceGbp, "5");
            b.UseSetting(ConfigKeys.VoiceWindowSeconds, "300");   // no expiry during the test; the boundary comes from the request
            b.UseSetting(ConfigKeys.DailyLimitUsd, "3");
            b.ConfigureServices(s => s.AddSingleton<IRealtimeConnectionFactory>(providers));
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var devices = host.Services.GetRequiredService<DeviceService>();
        await devices.RegisterAsync(new("forge-phone", "Fixture phone", DeviceKind.AndroidCompanion, new(true, true, true, false, [])), ct);
        await devices.VerifyAsync("forge-phone", ct); var id = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await host.Services.GetRequiredService<ISessionStore>().AddAsync(new(id, ActivityType.General, "Forge fixture", SessionStatus.Active, "forge-phone", null, now, now, []), ct);
        await host.Services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone), ct);
        var store = host.Services.GetRequiredService<IRuntimeStore>();
        var ticket = await host.Services.GetRequiredService<AudioOwnership>().StartAsync(new(id, "forge-phone", true), ct);
        using var socket = await host.Server.CreateWebSocketClient().ConnectAsync(new("ws://localhost/voice-stream"), ct);
        await Send(socket, new { type = "authenticate", ticket = ticket.Ticket, continuous = true }, ct);
        Assert.Equal("ready", (await RealtimeGateway.ReadAsync(socket, 4096, ct)).GetProperty("type").GetString());

        var requested = await first.ToolOutputs.Reader.ReadAsync(ct);
        Assert.True(requested.GetProperty("ok").GetBoolean(), requested.ToString());
        Assert.Equal("forge_admission_pending", requested.GetProperty("result").GetProperty("status").GetString());

        // The acknowledgement completes, then the window rolls over without any expiry.
        var seen = new List<string>();
        while (true)
        {
            var type = (await RealtimeGateway.ReadAsync(socket, 4096, ct)).GetProperty("type").GetString()!;
            seen.Add(type);
            if (type == "window_renewing") break;
            Assert.True(seen.Count < 20, string.Join(",", seen));
        }
        var nextReady = await RealtimeGateway.ReadAsync(socket, 4096, ct);
        Assert.Equal("ready", nextReady.GetProperty("type").GetString());
        Assert.Equal(2, nextReady.GetProperty("window").GetInt32());

        // The successor is admitted as Forge and told to consume the pending request; the first window was ordinary.
        var reservations = await store.ReadAsync(s => s.UsageReservations.Values.OrderBy(r => r.At).Select(r => r.Programme).ToArray(), ct);
        Assert.Equal(2, reservations.Length);
        Assert.Null(reservations[0]);
        Assert.Equal(UsageProgrammes.Forge, reservations[1]);
        Assert.True(await store.ReadAsync(s => s.ForgePendingStarts.ContainsKey(id), ct));
        var configure = second.Sent.First(x => x.GetProperty("type").ValueEquals("session.update"));
        Assert.Contains("Forge practice request is pending", configure.GetProperty("session").GetProperty("instructions").GetString());
        Assert.Equal(0, await store.ReadAsync(s => s.TrainingDrills.Count, ct));   // nothing started before the successor consumes

        await Send(socket, new { type = "stop" }, ct);
    }
}
