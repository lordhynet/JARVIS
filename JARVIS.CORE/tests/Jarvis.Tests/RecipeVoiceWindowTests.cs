using System.Net.WebSockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Jarvis.Api.Voice;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Household;
using Jarvis.Orchestrator.Intelligence;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>
/// Review E401-1: a provider that repeats a recipe call_id in the same live window gets an answer made now, under consent as it is now,
/// never the serialized answer from the first time. Runs through the real realtime session and its result cache.
/// </summary>
public sealed class RecipeVoiceWindowTests
{
    private const string Marker = "MARKER";

    [Theory]
    [InlineData(true)]    // the same call_id and the same arguments
    [InlineData(false)]   // the same call_id with other arguments
    public async Task A_repeated_recipe_read_says_nothing_of_the_recipe_after_consent_is_taken_back(bool identical)
    {
        await using var window = await Window.OpenAsync();
        var recipe = await window.AddAsync();
        var first = await window.CallAsync("call-read", new { action = "step", utterance_id = "", recipe_id = recipe.Id, number = 1 }, speak: "Read the first step");
        Assert.True(first.GetProperty("ok").GetBoolean(), first.ToString()); Assert.Contains(Marker, first.GetRawText());

        await window.Recipes.UpdateAsync(recipe.Id, new(recipe.Revision, Words(recipe) with { VoiceAllowed = false }), default);
        var sent = window.Provider.SentCount;
        var repeat = await window.RepeatAsync("call-read", new { action = "step", utterance_id = "", recipe_id = recipe.Id, number = identical ? 1 : 2 });

        Assert.False(repeat.GetProperty("ok").GetBoolean(), repeat.ToString());
        Assert.DoesNotContain(Marker, repeat.GetRawText());
        Assert.All(window.Provider.SentSince(sent), frame => Assert.DoesNotContain(Marker, frame));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_repeated_recipe_change_gives_the_place_as_it_is_now_and_changes_nothing(bool identical)
    {
        await using var window = await Window.OpenAsync();
        var recipe = await window.AddAsync();
        var started = await window.CallAsync("call-start", new { action = "start", utterance_id = Window.Latest, recipe_id = recipe.Id, number = (int?)null }, speak: "Start cooking it");
        Assert.True(started.GetProperty("ok").GetBoolean(), started.ToString());
        Assert.Equal(1, started.GetProperty("result").GetProperty("place").GetProperty("number").GetInt32());

        // The browser moves on before the provider repeats the call.
        var moved = await window.Recipes.MoveAsync(recipe.Id, new((await window.Recipes.GetAsync(recipe.Id, default)).Revision, 3), default);
        var repeat = await window.RepeatAsync("call-start", identical
            ? new { action = "start", utterance_id = window.Captured, recipe_id = recipe.Id, number = (int?)null }
            : new { action = "go", utterance_id = window.Captured, recipe_id = recipe.Id, number = (int?)2 });

        var now = await window.Recipes.GetAsync(recipe.Id, default);
        Assert.Equal((moved.Revision, moved.Cooking), (now.Revision, now.Cooking));        // no second change, nothing extended
        if (identical)
        {
            Assert.True(repeat.GetProperty("ok").GetBoolean(), repeat.ToString());
            var result = repeat.GetProperty("result");
            Assert.Equal("already done", result.GetProperty("status").GetString());
            Assert.Equal(3, result.GetProperty("place").GetProperty("number").GetInt32());
        }
        else Assert.False(repeat.GetProperty("ok").GetBoolean(), repeat.ToString());
    }

    private static RecipeInput Words(RecipeView r) => new(r.Title, r.Makes, r.Ingredients, r.Steps, r.VoiceAllowed);

    private sealed class Window : IAsyncDisposable
    {
        public const string Latest = "LATEST-UTTERANCE";
        private readonly ProviderFactory factory;
        private readonly Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> host;
        private readonly WebSocket socket;
        private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(30));
        public ScriptedProvider Provider { get; }
        public RecipeService Recipes => host.Services.GetRequiredService<RecipeService>();
        public string Captured => Provider.Captured.ToString();
        private int spoken;

        private Window(ProviderFactory factory, Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> host, WebSocket socket, ScriptedProvider provider) =>
            (this.factory, this.host, this.socket, Provider) = (factory, host, socket, provider);

        public static async Task<Window> OpenAsync()
        {
            var factory = new ProviderFactory(_ => throw new InvalidOperationException("No HTTP provider call expected."));
            var provider = new ScriptedProvider();
            var host = factory.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<IRealtimeConnectionFactory>(provider)));
            using var setup = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var devices = host.Services.GetRequiredService<DeviceService>();
            await devices.RegisterAsync(new("recipe-phone", "Recipe fixture", DeviceKind.AndroidCompanion, new(true, true, false, false, [])), setup.Token);
            await devices.VerifyAsync("recipe-phone", setup.Token);
            var id = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
            await host.Services.GetRequiredService<ISessionStore>().AddAsync(new(id, ActivityType.General, "Voice", SessionStatus.Active, "recipe-phone", null, now, now, []), setup.Token);
            var ticket = await host.Services.GetRequiredService<AudioOwnership>().StartAsync(new(id, "recipe-phone", true), setup.Token);
            var socket = await host.Server.CreateWebSocketClient().ConnectAsync(new("ws://localhost/voice-stream"), setup.Token);
            await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "authenticate", ticket = ticket.Ticket }), WebSocketMessageType.Text, true, setup.Token);
            Assert.Equal("ready", (await RealtimeGateway.ReadAsync(socket, 4096, setup.Token)).GetProperty("type").GetString());
            var window = new Window(factory, host, socket, provider);
            await provider.RespondAsync([], window.timeout.Token);   // the opening response
            _ = Task.Run(async () => { try { while (true) await RealtimeGateway.ReadAsync(socket, 65536, window.timeout.Token); } catch (Exception) { } });
            return window;
        }

        public Task<RecipeView> AddAsync() => Recipes.CreateAsync(new(Guid.NewGuid(), new($"{Marker} soup", "Serves 2", [$"{Marker} line"],
            [new($"{Marker} first step"), new($"{Marker} second step", 5), new($"{Marker} third step")], true)), default);

        /// <summary>The owner speaks, the provider answers with one call; its output, then the follow-up response stays open for a repeat.</summary>
        public async Task<JsonElement> CallAsync(string callId, object args, string speak)
        {
            Provider.Say(speak, "user-" + ++spoken);
            await Provider.CapturedNext.Reader.ReadAsync(timeout.Token);
            await Provider.RespondAsync([Call(callId, args)], timeout.Token);
            return await Provider.ToolOutputs.Reader.ReadAsync(timeout.Token);
        }

        /// <summary>The provider repeats a call in the response Core asked for after the first output.</summary>
        public async Task<JsonElement> RepeatAsync(string callId, object args)
        {
            await Provider.RespondAsync([Call(callId, args)], timeout.Token);
            return await Provider.ToolOutputs.Reader.ReadAsync(timeout.Token);
        }

        private object Call(string callId, object args)
        {
            var json = JsonSerializer.Serialize(args).Replace(Latest, Captured);
            return new { type = "function_call", call_id = callId, name = RecipeService.VoiceToolName, arguments = json };
        }

        public async ValueTask DisposeAsync()
        {
            try { await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { type = "stop" }), WebSocketMessageType.Text, true, CancellationToken.None); } catch (Exception) { }
            timeout.Cancel(); socket.Dispose(); host.Dispose(); factory.Dispose(); timeout.Dispose();
        }
    }

    /// <summary>A provider the test drives: each response Core asks for is answered only when the test says what it holds.</summary>
    internal sealed class ScriptedProvider : WebSocket, IRealtimeConnectionFactory
    {
        private readonly Channel<byte[]> incoming = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<bool> creates = Channel.CreateUnbounded<bool>();
        private readonly List<string> sent = [];
        private WebSocketState state = WebSocketState.Open;
        private int responses;
        /// <summary>When set, the provider no longer acknowledges a buffer clear, like a connection that has gone away.</summary>
        public bool Silent { get; init; }
        public readonly Channel<bool> Appended = Channel.CreateUnbounded<bool>();
        public Guid Captured;
        public readonly Channel<Guid> CapturedNext = Channel.CreateUnbounded<Guid>();
        public readonly Channel<JsonElement> ToolOutputs = Channel.CreateUnbounded<JsonElement>();
        public int SentCount { get { lock (sent) return sent.Count; } }
        public string[] SentSince(int index) { lock (sent) return sent.Skip(index).ToArray(); }
        public Task<WebSocket> ConnectAsync(string model, CancellationToken ct) => Task.FromResult<WebSocket>(this);
        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => state;
        public override string? SubProtocol => null;
        public override void Abort() { state = WebSocketState.Aborted; incoming.Writer.TryComplete(); }
        public override void Dispose() => Abort();
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) { Abort(); return Task.CompletedTask; }
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) => CloseAsync(status, description, ct);
        private void Queue(object value) => incoming.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(value));

        public void Say(string text, string item)
        {
            Queue(new { type = "conversation.item.input_audio_transcription.completed", item_id = item, transcript = text });
            Queue(new { type = "input_audio_buffer.speech_stopped", item_id = item, audio_end_ms = 1500 });
        }

        /// <summary>Waits until Core asks for a response, then completes it with these calls.</summary>
        public async Task RespondAsync(object[] calls, CancellationToken ct)
        {
            await creates.Reader.ReadAsync(ct);
            var id = "response-" + Interlocked.Increment(ref responses);
            Queue(new { type = "response.created", response = new { id } });
            Queue(new { type = "response.done", response = new { id, status = "completed", output = calls, usage = new { input_tokens = 10, output_tokens = 10 } } });
        }

        public override Task SendAsync(ArraySegment<byte> bytes, WebSocketMessageType type, bool end, CancellationToken ct)
        {
            var text = System.Text.Encoding.UTF8.GetString(bytes); lock (sent) sent.Add(text);
            var message = JsonSerializer.Deserialize<JsonElement>(text);
            switch (message.GetProperty("type").GetString())
            {
                case "session.update": Queue(new { type = "session.updated" }); break;
                case "response.create": creates.Writer.TryWrite(true); break;
                case "input_audio_buffer.clear": if (!Silent) Queue(new { type = "input_audio_buffer.cleared" }); break;
                case "input_audio_buffer.append": Appended.Writer.TryWrite(true); break;
                case "conversation.item.create":
                    var item = message.GetProperty("item");
                    if (item.GetProperty("type").GetString() == "function_call_output")
                        ToolOutputs.Writer.TryWrite(JsonSerializer.Deserialize<JsonElement>(item.GetProperty("output").GetString()!));
                    else if (Regex.Match(item.GetProperty("content")[0].GetProperty("text").GetString()!, "utterance_id is ([0-9a-f-]{36})") is { Success: true } m)
                    {
                        Captured = Guid.Parse(m.Groups[1].Value); CapturedNext.Writer.TryWrite(Captured);
                    }
                    break;
            }
            return Task.CompletedTask;
        }

        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
        {
            var bytes = await incoming.Reader.ReadAsync(ct);
            bytes.AsSpan().CopyTo(buffer.AsSpan());
            return new(bytes.Length, WebSocketMessageType.Text, true);
        }
    }
}
