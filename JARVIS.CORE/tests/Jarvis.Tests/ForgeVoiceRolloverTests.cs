using System.Net.WebSockets;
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

// The live boundary on the real gateway and session, with fixture provider sockets and test-only settings (no paid call, no live
// configuration): "Forge practice" in an ordinary continuous window records the pending request; the next completed response
// (the acknowledgement) ends the window; the successor is reserved as Forge and Core itself starts the drill and asks the first
// question. Adversaries: an ordinary start in the same batch, a tool call inside the acknowledgement, and a spoken stop in the
// Forge window rolling over to an ordinary successor (VCALL1, VCALL3).
public sealed partial class RealtimeProtocolTests
{
    private sealed record ForgeRollover(IRuntimeStore Store, Guid Session, WebSocket Client, CancellationToken Ct)
    {
        public Task<string?[]> Labels() => Store.ReadAsync(s => s.UsageReservations.Values.OrderBy(r => r.At).Select(r => r.Programme).ToArray(), Ct);
        public Task<(bool Pending, bool Bound, int Drills, int ForgeDrills, int Active)> State() => Store.ReadAsync(s => (
            s.ForgePendingStarts.ContainsKey(Session), s.ForgeRealtimeBindings.ContainsKey(Session),
            s.TrainingDrills.Values.Count(d => d.SessionId == Session), s.TrainingDrills.Values.Count(d => d.SessionId == Session && d.Forge is not null),
            s.TrainingDrills.Values.Count(d => d.SessionId == Session && d.Status == "Active")), Ct);
        public async Task<JsonElement> RenewedReady()
        {
            var seen = new List<string>();
            while (true)
            {
                var type = (await RealtimeGateway.ReadAsync(Client, 4096, Ct)).GetProperty("type").GetString()!;
                seen.Add(type);
                if (type == "window_renewing") break;
                Assert.True(seen.Count < 40, string.Join(",", seen));
            }
            var ready = await RealtimeGateway.ReadAsync(Client, 4096, Ct);
            Assert.Equal("ready", ready.GetProperty("type").GetString());
            return ready;
        }
        // Core starts the drill when the Forge successor becomes ready; wait (bounded by the test timeout) for that committed state.
        public async Task Until(Func<RuntimeState, bool> condition)
        {
            while (!await Store.ReadAsync(condition, Ct)) await Task.Delay(20, Ct);
        }
    }

    private sealed class Disposables(params IDisposable[] items) : IDisposable
    {
        public void Dispose() { foreach (var item in items) item.Dispose(); }
    }

    private static async Task<(ForgeRollover Run, IDisposable Owned)> StartForgeRollover(ProviderFactory factory, params ProviderSocket[] sockets)
    {
        var providers = new WindowProviders(sockets);
        var host = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Forge:Enabled", "true");
            b.UseSetting(ConfigKeys.ForgeMonthlyAllowanceGbp, "5");
            b.UseSetting(ConfigKeys.VoiceWindowSeconds, "300");   // no expiry during the test; the boundary comes from the request
            b.UseSetting(ConfigKeys.DailyLimitUsd, "3");
            b.ConfigureServices(s => s.AddSingleton<IRealtimeConnectionFactory>(providers));
        });
        var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        var devices = host.Services.GetRequiredService<DeviceService>();
        await devices.RegisterAsync(new("forge-phone", "Fixture phone", DeviceKind.AndroidCompanion, new(true, true, true, false, [])), ct);
        await devices.VerifyAsync("forge-phone", ct); var id = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await host.Services.GetRequiredService<ISessionStore>().AddAsync(new(id, ActivityType.General, "Forge fixture", SessionStatus.Active, "forge-phone", null, now, now, []), ct);
        await host.Services.GetRequiredService<ForgeProgrammeService>().CreateAsync(new(Guid.NewGuid(),
            ForgeCalendar.DefaultStart.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultGraduation.ToString("yyyy-MM-dd"), ForgeCalendar.DefaultTimeZone), ct);
        var ticket = await host.Services.GetRequiredService<AudioOwnership>().StartAsync(new(id, "forge-phone", true), ct);
        var socket = await host.Server.CreateWebSocketClient().ConnectAsync(new("ws://localhost/voice-stream"), ct);
        await Send(socket, new { type = "authenticate", ticket = ticket.Ticket, continuous = true }, ct);
        Assert.Equal("ready", (await RealtimeGateway.ReadAsync(socket, 4096, ct)).GetProperty("type").GetString());
        return (new ForgeRollover(host.Services.GetRequiredService<IRuntimeStore>(), id, socket, ct), new Disposables(socket, timeout, host));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]    // VCALL1: an ordinary start in the same batch as the Forge request
    [InlineData(false, true)]    // VCALL1: a tool call inside the acknowledgement
    public async Task Forge_practice_rolls_over_after_the_acknowledgement_and_Core_starts_the_Forge_drill(bool sameBatch, bool ackCallsTool)
    {
        using var factory = new ProviderFactory(_ => throw new InvalidOperationException("No HTTP provider call expected."));
        var first = new ProviderSocket { ToolScenario = true, ForgeStart = true, SameBatchOrdinary = sameBatch, AckCallsTool = ackCallsTool };
        var second = new ProviderSocket { StopScenario = true };
        var (run, owned) = await StartForgeRollover(factory, first, second);
        using var _ = owned;

        var requested = await first.ToolOutputs.Reader.ReadAsync(run.Ct);
        Assert.True(requested.GetProperty("ok").GetBoolean(), requested.ToString());
        Assert.Equal("forge_admission_pending", requested.GetProperty("result").GetProperty("status").GetString());
        if (sameBatch)
        {
            var ordinary = await first.ToolOutputs.Reader.ReadAsync(run.Ct);
            Assert.False(ordinary.GetProperty("ok").GetBoolean(), ordinary.ToString());   // refused while draining; nothing written
        }

        var next = await run.RenewedReady();
        Assert.Equal(2, next.GetProperty("window").GetInt32());
        // The acknowledgement was the last response of window 1, and none of its tool calls ran.
        Assert.Equal(2, first.ResponseCreates);
        Assert.False(first.ToolOutputs.Reader.TryRead(out var extra), extra.ToString());

        // The successor is admitted as Forge; Core consumed the request into exactly one Forge drill and asked the question.
        await run.Until(s => s.TrainingDrills.Values.Any(d => d.SessionId == run.Session));
        Assert.Equal(new string?[] { null, UsageProgrammes.Forge }, await run.Labels());
        Assert.Equal((false, true, 1, 1, 1), await run.State());
        // The note is sent just after the drill commits, so wait for it (bounded by the test timeout) rather than racing it.
        while (true)
        {
            lock (second.SystemNotes) if (second.SystemNotes.Any(n => n.StartsWith("Forge practice has started", StringComparison.Ordinal))) break;
            await Task.Delay(20, run.Ct);
        }

        await Send(run.Client, new { type = "stop" }, run.Ct);
    }

    // VCALL4: an acknowledgement that ends cancelled, failed or incomplete isn't permission to start. The request ends, the
    // window carries on without renewing, and no Forge drill or Forge window is created.
    [Theory]
    [InlineData("cancelled")]
    [InlineData("failed")]
    [InlineData("incomplete")]
    public async Task An_unsuccessful_acknowledgement_ends_the_request_without_a_rollover_or_Forge_drill(string status)
    {
        using var factory = new ProviderFactory(_ => throw new InvalidOperationException("No HTTP provider call expected."));
        var first = new ProviderSocket { ToolScenario = true, ForgeStart = true, AckStatus = status };
        var second = new ProviderSocket { StopScenario = true };
        var (run, owned) = await StartForgeRollover(factory, first, second);
        using var _ = owned;
        Assert.Equal("forge_admission_pending", (await first.ToolOutputs.Reader.ReadAsync(run.Ct)).GetProperty("result").GetProperty("status").GetString());

        // The request this window recorded is ended (not consumed) once the acknowledgement fails.
        await run.Until(s => !s.ForgePendingStarts.ContainsKey(run.Session) && s.ForgeEndedStarts.ContainsKey(run.Session));
        await Send(run.Client, new { type = "stop" }, run.Ct);
        var seen = new List<string>();
        while (true)
        {
            var message = await RealtimeGateway.ReadAsync(run.Client, 4096, run.Ct);
            var type = message.GetProperty("type").GetString()!;
            seen.Add(type);
            if (type is "ended" or "stopped" || message.TryGetProperty("reason", out var _reason)) break;
            Assert.True(seen.Count < 40, string.Join(",", seen));
        }
        Assert.DoesNotContain("window_renewing", seen);
        Assert.Equal(new string?[] { null }, await run.Labels());          // only the ordinary first window was reserved
        Assert.Equal((false, false, 0, 0, 0), await run.State());           // no pending, no binding, no drill
        Assert.Equal(0, second.ResponseCreates);
    }

    // VCALL3: a spoken stop in the Forge window clears the binding, cancels the drill, and after its acknowledgement rolls over to
    // an ordinary successor; the Forge window keeps its frozen label and nothing restarts automatically.
    [Fact]
    public async Task Stopping_in_the_Forge_window_rolls_over_to_an_ordinary_successor()
    {
        using var factory = new ProviderFactory(_ => throw new InvalidOperationException("No HTTP provider call expected."));
        var first = new ProviderSocket { ToolScenario = true, ForgeStart = true };
        var second = new ProviderSocket { StopScenario = true };
        var third = new ProviderSocket { StopScenario = true };
        var (run, owned) = await StartForgeRollover(factory, first, second, third);
        using var _ = owned;
        Assert.True((await first.ToolOutputs.Reader.ReadAsync(run.Ct)).GetProperty("ok").GetBoolean());
        Assert.Equal(2, (await run.RenewedReady()).GetProperty("window").GetInt32());
        await run.Until(s => s.TrainingDrills.Values.Any(d => d.SessionId == run.Session));

        second.Say("Stop practice.", "user-stop");
        var stopped = await second.ToolOutputs.Reader.ReadAsync(run.Ct);
        Assert.True(stopped.GetProperty("ok").GetBoolean(), stopped.ToString());
        Assert.Equal("forge_practice_stopped", stopped.GetProperty("result").GetProperty("status").GetString());

        Assert.Equal(3, (await run.RenewedReady()).GetProperty("window").GetInt32());
        Assert.Equal(new string?[] { null, UsageProgrammes.Forge, null }, await run.Labels());
        Assert.Equal((false, false, 1, 1, 0), await run.State());   // binding gone, drill cancelled, no restart
        Assert.Equal(0, third.ResponseCreates);                      // the ordinary successor doesn't start anything by itself

        await Send(run.Client, new { type = "stop" }, run.Ct);
    }
}
