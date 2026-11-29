using System.Net.WebSockets;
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

// The live realtime path enforces attribution at dispatch: while Forge practice is wanted, an ordinary global window never
// reaches the provider. Fixture provider socket; no paid call.
public sealed partial class RealtimeProtocolTests
{
    [Fact]
    public async Task A_global_window_is_never_dispatched_while_the_conversation_wants_Forge_practice()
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
        var programme = await host.Services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone));
        await host.Services.GetRequiredService<ForgeRealtimeAdmission>().BindAsync(id, programme.Id);
        var ticket = await host.Services.GetRequiredService<AudioOwnership>().StartAsync(new(id, "test-phone", true), timeout.Token);
        using var socket = await host.Server.CreateWebSocketClient().ConnectAsync(new("ws://localhost/voice-stream"), timeout.Token);
        await Send(socket, new { type = "authenticate", ticket = ticket.Ticket }, timeout.Token);
        var types = new List<string>();
        while (socket.State == WebSocketState.Open && types.Count < 10)
        {
            JsonElement message;
            try { message = await RealtimeGateway.ReadAsync(socket, 4096, timeout.Token); } catch { break; }
            types.Add(message.GetProperty("type").GetString()!);
            if (types[^1] is "error" or "ended") break;
        }
        Assert.DoesNotContain("ready", types);
        Assert.DoesNotContain(provider.Sent, x => x.GetProperty("type").ValueEquals("session.update"));
        Assert.DoesNotContain(await host.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.ProviderAttempts.Values.Select(a => a.Outcome).ToArray()),
            outcome => outcome == ProviderAttemptOutcome.Dispatched);
    }
}
