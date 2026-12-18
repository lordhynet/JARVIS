using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using Jarvis.Api.Voice;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Intelligence;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jarvis.Tests;

public sealed class RealtimeProviderErrorNoteTests
{
    private static string Note(object message) => RealtimeVoiceSession.ProviderErrorNote(JsonSerializer.SerializeToElement(message));
    internal const string Marker = "REVIEW_ONLY_CANARY_403";

    [Fact]
    public void Known_labels_are_reported_and_the_free_text_is_not()
    {
        var note = Note(new { type = "error", error = new { type = "invalid_request_error", code = "invalid_value", param = "session.tools[12].parameters",
            message = "Invalid schema near: the owner's private prompt text" } });
        Assert.Equal(" Provider said: type invalid_request_error, code invalid_value, param session.tools[12].parameters.", note);
        Assert.Equal(" Provider said: param session.audio.input.turn_detection.eagerness.", Note(new { error = new { param = "session.audio.input.turn_detection.eagerness" } }));
    }

    // An expired key is what a refused start looked like on 18 Dec 2026: the label must say so, or the owner sees no reason at all.
    [Fact]
    public void An_expired_key_is_named()
    {
        Assert.Equal(" Provider said: type invalid_request_error, code expired_secret_key.", Note(new { error = new { type = "invalid_request_error", code = "expired_secret_key", message = Marker } }));
    }

    // Anything not on Core's lists reads "unrecognised": a marker, a credential-shaped string, words with spaces, a near miss in case or
    // spelling, a line break, an unknown field name inside a path, or a path past the bounds. Nothing of the value survives.
    [Theory]
    [InlineData(Marker)]
    [InlineData("sk-proj-" + Marker + "0123456789abcdef")]
    [InlineData("the owner said " + Marker)]
    [InlineData("Invalid_Request_Error")]
    [InlineData("invalid_value\n")]
    [InlineData("invalid_value ")]
    [InlineData("session." + "review_only_canary")]
    [InlineData("session.tools[12]." + "review_only_canary")]
    [InlineData("session.tools[12345].parameters")]
    [InlineData("session.tools[1][2][3].parameters")]
    [InlineData("session.audio.input.turn_detection.eagerness\n")]
    [InlineData("session..audio")]
    public void Any_other_value_in_any_field_is_unrecognised(string value)
    {
        foreach (var field in new[] { "type", "code", "param" })
        {
            var error = new Dictionary<string, object?> { [field] = value, ["message"] = Marker, ["secret_" + Marker] = Marker };
            var note = Note(new { error });
            Assert.Equal($" Provider said: {field} unrecognised.", note);
        }
    }

    [Fact]
    public void Path_bounds_hold_at_and_just_past_each_limit()
    {
        string Path(int segments) => string.Join(".", Enumerable.Repeat("session", segments));
        Assert.Equal($" Provider said: param {Path(8)}.", Note(new { error = new { param = Path(8) } }));
        Assert.Equal(" Provider said: param unrecognised.", Note(new { error = new { param = Path(9) } }));
        var longest = string.Join(".", Enumerable.Repeat("instructions", 8)) + "[1111][2222]";            // 8 × 12 + 7 + 12 = 115
        var tooLong = string.Join(".", Enumerable.Repeat("max_response_output_tokens", 5));              // 5 × 26 + 4 = 134
        Assert.Equal($" Provider said: param {longest}.", Note(new { error = new { param = longest } }));
        Assert.Equal(" Provider said: param unrecognised.", Note(new { error = new { param = tooLong } }));
    }

    [Fact]
    public void Missing_null_empty_and_non_string_labels_add_nothing()
    {
        Assert.Equal("", Note(new { type = "error" }));
        Assert.Equal("", Note(new { type = "error", error = "text" }));
        Assert.Equal("", Note(new { type = "error", error = new { message = "only free text" } }));
        Assert.Equal("", Note(new { error = new { type = (string?)null, code = 7, param = new[] { "session" } } }));
        Assert.Equal("", Note(new { error = new { type = "", code = "" } }));
        Assert.Equal(" Provider said: code server_error.", Note(new { error = new { type = false, code = "server_error", param = 12 } }));
    }
}

public sealed partial class RealtimeProtocolTests
{
    // E403-1: through a fake provider, Core's own warning and the error sent to the client carry known labels and nothing else.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_provider_rejection_reaches_the_log_and_the_client_with_only_known_labels(bool known)
    {
        using var factory = new ProviderFactory(_ => throw new InvalidOperationException("No HTTP provider call expected."));
        var marker = RealtimeProviderErrorNoteTests.Marker;
        var provider = new ProviderSocket
        {
            RejectionError = known
                ? new Dictionary<string, object?> { ["type"] = "invalid_request_error", ["code"] = "invalid_value", ["param"] = "session.audio.output.voice", ["message"] = marker }
                : new Dictionary<string, object?> { ["type"] = marker, ["code"] = "sk-proj-" + marker, ["param"] = "session.tools[3]." + marker.ToLowerInvariant(),
                    ["message"] = marker, [marker] = marker }
        };
        var log = new CapturedLog();
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging(l => l.AddProvider(log));
            builder.ConfigureServices(services => services.AddSingleton<IRealtimeConnectionFactory>(provider));
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var devices = host.Services.GetRequiredService<DeviceService>();
        await devices.RegisterAsync(new("label-phone", "Label fixture", DeviceKind.AndroidCompanion, new(true, true, false, false, [])));
        await devices.VerifyAsync("label-phone");
        var id = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await host.Services.GetRequiredService<ISessionStore>().AddAsync(new(id, ActivityType.General, "Voice", SessionStatus.Active, "label-phone", null, now, now, []));
        var ticket = await host.Services.GetRequiredService<AudioOwnership>().StartAsync(new(id, "label-phone", true), timeout.Token);
        using var socket = await host.Server.CreateWebSocketClient().ConnectAsync(new("ws://localhost/voice-stream"), timeout.Token);
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "authenticate", ticket = ticket.Ticket }), WebSocketMessageType.Text, true, timeout.Token);

        var error = await RealtimeGateway.ReadAsync(socket, 4096, timeout.Token);
        Assert.Equal("error", error.GetProperty("type").GetString());
        var detail = error.GetProperty("detail").GetString()!;
        var warning = Assert.Single(log.Lines, l => l.StartsWith("Voice call ended with an error.", StringComparison.Ordinal));
        var expected = known ? "type invalid_request_error, code invalid_value, param session.audio.output.voice." : "type unrecognised, code unrecognised, param unrecognised.";
        Assert.EndsWith(" Provider said: " + expected, detail); Assert.Contains(detail, warning);
        foreach (var text in log.Lines.Append(detail).Append(error.GetRawText()))
        {
            Assert.DoesNotContain(marker, text, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("sk-proj", text);
        }
    }

    private sealed class CapturedLog : ILoggerProvider
    {
        public readonly ConcurrentQueue<string> Lines = new();
        public ILogger CreateLogger(string category) => new Logger(this);
        public void Dispose() { }
        private sealed class Logger(CapturedLog owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Lines.Enqueue(formatter(state, exception) + (exception is null ? "" : " " + exception));
        }
    }
}
