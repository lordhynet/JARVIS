using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jarvis.Api.Integrations;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Intelligence;
using Jarvis.Orchestrator.Runtime;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0066 slice 1: the Gemini adapter against fixture HTTP only. No real provider is called.</summary>
public sealed class GeminiAdapterTests
{
    private const string Model = "gemini-2.5-pro";
    private const string Key = "fixture-gemini-key";
    private static TextReasoningTask Request(TextCapability capability = TextCapability.Conversation, Guid? operation = null) =>
        new(operation ?? Guid.NewGuid(), Guid.NewGuid(), "Chat", capability, ReasoningDataClass.Personal, true, "Stable instructions.",
            [new("user", "first question"), new("assistant", "earlier reply"), new("user", "follow-up")], UsageLane.Interactive);
    private static void Configure(IWebHostBuilder b, bool dataClasses = true)
    {
        b.UseSetting("Providers:gemini:ApiKey", Key);
        b.UseSetting("AI:Chat:Provider", "gemini"); b.UseSetting("AI:Chat:Model", Model); b.UseSetting("AI:Chat:RateCardModel", Model);
        b.UseSetting("AI:Chat:RateCardDate", DateTime.UtcNow.ToString("yyyy-MM-dd"));
        b.UseSetting("AI:Chat:InputUsdPerMillion", "2"); b.UseSetting("AI:Chat:OutputUsdPerMillion", "4");
        b.UseSetting("AI:Chat:MaxOutputTokens", "4096");
        if (dataClasses) b.UseSetting("AI:Chat:AllowedDataClasses:0", "Personal");
    }
    private static HttpResponseMessage Ok(object value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    private static object Reply(string finish = "STOP", object? usage = null, object? feedback = null, string? model = Model) => new {
        modelVersion = model,
        candidates = new[] { new { finishReason = finish, content = new { role = "model", parts = new object[] {
            new { text = "PRIVATE_THOUGHT_SUMMARY", thought = true }, new { text = "the answer" } } } } },
        usageMetadata = usage ?? new { promptTokenCount = 100, candidatesTokenCount = 50, thoughtsTokenCount = 200 },
        promptFeedback = feedback };

    private sealed record Run(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Host, IRuntimeStore Store, Func<int> Calls) : IDisposable
    {
        public ITextReasoningProvider Provider => Host.Services.GetRequiredService<ITextReasoningProvider>();
        public void Dispose() => Host.Dispose();
    }
    private static Run Start(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond, bool dataClasses = true)
    {
        var calls = 0;
        var root = new ProviderFactory(async request => { Interlocked.Increment(ref calls); return await respond(request); });
        var host = root.WithWebHostBuilder(b => Configure(b, dataClasses));
        return new(host, host.Services.GetRequiredService<IRuntimeStore>(), () => calls);
    }

    [Fact]
    public async Task Request_shape_keeps_the_key_out_of_the_url_and_returns_only_the_answer()
    {
        JsonElement body = default; HttpRequestMessage? seen = null;
        using var run = Start(async request => { seen = request; body = await request.Content!.ReadFromJsonAsync<JsonElement>(); return Ok(Reply()); });
        var result = await run.Provider.ReasonAsync(Request(TextCapability.JsonReasoning), default);
        Assert.Equal("the answer", result.Text);
        Assert.Equal(GeminiGenerateContentAdapter.Endpoint + Model + ":generateContent", seen!.RequestUri!.ToString());
        Assert.DoesNotContain(Key, seen.RequestUri!.ToString());
        Assert.Equal(Key, Assert.Single(seen.Headers.GetValues("x-goog-api-key")));
        Assert.Equal("Stable instructions.", body.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal(["user", "model", "user"], body.GetProperty("contents").EnumerateArray().Select(c => c.GetProperty("role").GetString()));
        var generation = body.GetProperty("generationConfig");
        Assert.Equal(4096, generation.GetProperty("maxOutputTokens").GetInt32());
        Assert.Equal("application/json", generation.GetProperty("responseMimeType").GetString());
        Assert.False(generation.TryGetProperty("thinkingConfig", out _));
        Assert.False(body.TryGetProperty("tools", out _));
        // Thinking is charged as output: (100 * 2 + (50 + 200) * 4) / 1,000,000.
        var charge = Assert.Single(await run.Store.ReadAsync(s => s.UsageReservations.Values.ToArray()));
        Assert.Equal(.0012m, charge.ActualUsd); Assert.Equal(250, charge.OutputTokens); Assert.False(charge.ReconciliationRequired);
    }

    [Fact]
    public async Task Conversation_has_no_json_mime_and_a_repeated_operation_does_not_call_again()
    {
        JsonElement body = default;
        using var run = Start(async request => { body = await request.Content!.ReadFromJsonAsync<JsonElement>(); return Ok(Reply()); });
        var task = Request();
        Assert.Equal("the answer", (await run.Provider.ReasonAsync(task, default)).Text);
        Assert.False(body.GetProperty("generationConfig").TryGetProperty("responseMimeType", out _));
        Assert.Equal("the answer", (await run.Provider.ReasonAsync(task, default)).Text);
        Assert.Equal(1, run.Calls());
    }

    public static TheoryData<string, object?> Refusals => new() {
        { "MAX_TOKENS", null }, { "SAFETY", null }, { "RECITATION", null }, { "BLOCKLIST", null }, { "PROHIBITED_CONTENT", null },
        { "OTHER", null }, { "STOP", new { blockReason = "SAFETY" } } };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Anything_but_a_stop_answer_is_charged_then_refused_and_never_stored(string finish, object? feedback)
    {
        using var run = Start(_ => Task.FromResult(Ok(Reply(finish, feedback: feedback))));
        var error = await Assert.ThrowsAsync<DomainException>(() => run.Provider.ReasonAsync(Request(), default));
        Assert.Equal(502, error.StatusCode);
        var charge = Assert.Single(await run.Store.ReadAsync(s => s.UsageReservations.Values.ToArray()));
        Assert.Equal(.0012m, charge.ActualUsd); Assert.False(charge.ReconciliationRequired);
        Assert.Empty(await run.Store.ReadAsync(s => s.ProviderResults.Values.ToArray()));
    }

    public static TheoryData<string> BadUsage => new() { "missing", "negative", "tools", "model" };

    [Theory]
    [MemberData(nameof(BadUsage))]
    public async Task Missing_or_invalid_usage_or_an_unreviewed_model_requires_reconciliation(string kind)
    {
        object reply = kind switch {
            "missing" => new { modelVersion = Model, candidates = new[] { new { finishReason = "STOP", content = new { parts = new[] { new { text = "a" } } } } } },
            "negative" => Reply(usage: new { promptTokenCount = -1, candidatesTokenCount = 5 }),
            "tools" => Reply(usage: new { promptTokenCount = 10, candidatesTokenCount = 5, toolUsePromptTokenCount = 3 }),
            _ => Reply(model: "gemini-other-model") };
        using var run = Start(_ => Task.FromResult(Ok(reply)));
        var error = await Assert.ThrowsAsync<DomainException>(() => run.Provider.ReasonAsync(Request(), default));
        Assert.Equal(502, error.StatusCode);
        Assert.True(Assert.Single(await run.Store.ReadAsync(s => s.UsageReservations.Values.ToArray())).ReconciliationRequired);
        Assert.Empty(await run.Store.ReadAsync(s => s.ProviderResults.Values.ToArray()));
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests, 429)]
    [InlineData(HttpStatusCode.BadRequest, 502)]
    [InlineData(HttpStatusCode.Forbidden, 502)]
    public async Task Http_errors_fail_closed_without_echoing_the_body_or_retrying(HttpStatusCode status, int expected)
    {
        using var run = Start(_ => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("PRIVATE_PROVIDER_BODY " + Key) }));
        var error = await Assert.ThrowsAsync<DomainException>(() => run.Provider.ReasonAsync(Request(), default));
        Assert.Equal(expected, error.StatusCode);
        Assert.DoesNotContain("PRIVATE_PROVIDER_BODY", error.Message); Assert.DoesNotContain(Key, error.Message);
        Assert.Equal(1, run.Calls());
    }

    [Fact]
    public async Task A_route_without_approved_data_classes_never_sends()
    {
        using var run = Start(_ => throw new InvalidOperationException("No dispatch expected"), dataClasses: false);
        Assert.Equal(503, (await Assert.ThrowsAsync<DomainException>(() => run.Provider.ReasonAsync(Request(), default))).StatusCode);
        Assert.Equal(0, run.Calls());
    }

    [Fact]
    public async Task Images_and_grounded_search_are_refused_before_sending()
    {
        using var run = Start(_ => throw new InvalidOperationException("No dispatch expected"));
        var adapter = run.Host.Services.GetServices<ITextReasoningAdapter>().Single(a => a.Provider == ProviderIds.Gemini);
        Assert.False(adapter.AcceptsImages);
        Assert.DoesNotContain(TextCapability.GroundedPublicSearch, adapter.Capabilities);
        var image = Request() with { Images = [new ReasoningImage(ReasoningImages.Png, new byte[64])], DoNotCacheResult = true };
        await Assert.ThrowsAsync<DomainException>(() => run.Provider.ReasonAsync(image, default));
        Assert.Equal(0, run.Calls());
    }

    // GA-L1: malformed candidates or parts are a clean 502, never an unhandled exception.
    [Theory]
    [InlineData("{\"candidates\":[null]}")]
    [InlineData("{\"candidates\":[{\"finishReason\":\"STOP\",\"content\":null}]}")]
    [InlineData("{\"candidates\":[{\"finishReason\":\"STOP\",\"content\":{\"parts\":[null,{\"text\":5}]}}]}")]
    [InlineData("{\"candidates\":[{\"finishReason\":7}]}")]
    public void Malformed_candidates_fail_with_502(string json) =>
        Assert.Equal(502, Assert.Throws<DomainException>(() => GeminiGenerateContentAdapter.Answer(JsonSerializer.Deserialize<JsonElement>(json))).StatusCode);

    [Theory]
    [InlineData("gemini-2.5-pro", true)]
    [InlineData("gemini-3-pro-preview", true)]
    [InlineData("../secret", false)]
    [InlineData("gemini..pro", false)]
    [InlineData("Gemini-Pro", false)]
    [InlineData("gemini/pro", false)]
    public void Model_identifiers_are_validated(string model, bool valid) => Assert.Equal(valid, GeminiGenerateContentAdapter.ValidModel(model));
}
