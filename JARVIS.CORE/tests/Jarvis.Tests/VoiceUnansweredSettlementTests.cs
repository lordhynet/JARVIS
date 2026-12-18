using System.Net.WebSockets;
using System.Text.Json;
using Jarvis.Api.Voice;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Intelligence;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>
/// 18 Dec 2026: calls that ended before anything billable reached the provider held the full window charge (£12.51 each) as
/// Uncertain, until seven of them exhausted the month. A dispatched window that forwarded no audio, and for which no response was
/// requested or created, settles at zero; any audio, or any response, still keeps the conservative hold.
/// </summary>
public sealed class VoiceUnansweredSettlementTests
{
    [Theory]
    [InlineData(true)]    // the device drops the connection
    [InlineData(false)]   // the device closes it cleanly
    public async Task A_window_that_sent_nothing_billable_settles_at_zero(bool abort)
    {
        var (outcome, actual) = await EndAsync(sendAudio: false, abort);
        Assert.Equal(0m, actual);
        Assert.NotEqual(ProviderAttemptOutcome.Uncertain, outcome);
    }

    [Fact]
    public async Task A_window_that_forwarded_audio_keeps_its_hold_when_the_device_drops()
    {
        var (outcome, actual) = await EndAsync(sendAudio: true, abort: true, providerSilent: true);
        Assert.Null(actual);
        Assert.Equal(ProviderAttemptOutcome.Uncertain, outcome);
    }

    private static async Task<(string Outcome, decimal? Actual)> EndAsync(bool sendAudio, bool abort, bool providerSilent = false)
    {
        using var factory = new ProviderFactory(_ => throw new InvalidOperationException("No HTTP provider call expected."));
        var provider = new RecipeVoiceWindowTests.ScriptedProvider { Silent = providerSilent };
        using var host = factory.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IRealtimeConnectionFactory>(provider)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var devices = host.Services.GetRequiredService<DeviceService>();
        await devices.RegisterAsync(new("quiet-laptop", "Settlement fixture", DeviceKind.AndroidCompanion, new(true, true, false, false, [])), timeout.Token);
        await devices.VerifyAsync("quiet-laptop", timeout.Token);
        var id = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await host.Services.GetRequiredService<ISessionStore>().AddAsync(new(id, ActivityType.General, "Voice", SessionStatus.Active, "quiet-laptop", null, now, now, []), timeout.Token);
        var ticket = await host.Services.GetRequiredService<AudioOwnership>().StartAsync(new(id, "quiet-laptop", true), timeout.Token);
        var socket = await host.Server.CreateWebSocketClient().ConnectAsync(new("ws://localhost/voice-stream"), timeout.Token);
        // As the Windows companion does: it greets locally, so Core asks the provider for no opening response.
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "authenticate", ticket = ticket.Ticket, localGreeting = true }), WebSocketMessageType.Text, true, timeout.Token);
        var ready = await RealtimeGateway.ReadAsync(socket, 4096, timeout.Token);
        Assert.Equal("ready", ready.GetProperty("type").GetString());
        if (sendAudio)
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "audio", window = ready.GetProperty("window").GetInt32(), audio = Convert.ToBase64String(new byte[480]) }),
                WebSocketMessageType.Text, true, timeout.Token);
        if (sendAudio) await provider.Appended.Reader.ReadAsync(timeout.Token); else await Task.Delay(200, timeout.Token);
        if (abort) socket.Abort();
        // A clean close from the device: Core may already be closing its side, so the reply is not waited for.
        else try { await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", timeout.Token); } catch (Exception error) when (error is IOException or ObjectDisposedException or WebSocketException) { }
        var store = host.Services.GetRequiredService<IRuntimeStore>();
        while (true)
        {
            var state = await store.ReadAsync(s => s.ProviderAttempts.Values.Select(a => (a.Outcome, s.UsageReservations[a.Id].ActualUsd)).Single(), timeout.Token);
            if (state.Outcome != ProviderAttemptOutcome.Dispatched && state.Outcome != ProviderAttemptOutcome.Preparing) return state;
            await Task.Delay(50, timeout.Token);
        }
    }
}
