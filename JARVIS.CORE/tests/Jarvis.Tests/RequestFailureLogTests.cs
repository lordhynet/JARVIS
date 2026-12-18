using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Hosting;
using Jarvis.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jarvis.Tests;

// #404: one line for every refused request, through the real pipeline, holding only fixed values (E404-1 and E404-2).
public sealed class RequestFailureLogTests
{
    private const string Marker = "REVIEW_ONLY_CANARY_404";

    private static (JarvisApiFactory Root, WebApplicationFactoryHost Host, Lines Lines) Start()
    {
        var lines = new Lines(); var root = new JarvisApiFactory();
        return (root, new(root.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<ILoggerProvider>(lines)))), lines);
    }

    // E404-1: a refusal whose wording names the owner's own recipe title gives the owner that wording, and the log none of it.
    [Fact]
    public async Task A_refusal_naming_owner_data_is_logged_without_its_words()
    {
        var (root, host, lines) = Start(); using var _ = root; using var __ = host;
        using var owner = host.Factory.CreateClient(); owner.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey);
        async Task<RecipeView> Made(string title) { using var r = await owner.PostAsJsonAsync("/api/household/recipes", new CreateRecipeRequest(Guid.NewGuid(), RecipeTests.Input(title)), LifeScenarioTests.Json); Assert.True(r.IsSuccessStatusCode); return (await r.Content.ReadFromJsonAsync<RecipeView>(LifeScenarioTests.Json))!; }
        var open = await Made(Marker + " soup"); var other = await Made("Bread");
        using (var started = await owner.PostAsJsonAsync($"/api/household/recipes/{open.Id}/cooking/start", new RecipeCookingRequest(1), LifeScenarioTests.Json)) Assert.True(started.IsSuccessStatusCode);
        Assert.Empty(lines.Of(RequestFailureLog.Category));                                                        // successes are silent

        using var refused = await owner.PostAsJsonAsync($"/api/household/recipes/{other.Id}/cooking/start?note={Marker}", new RecipeCookingRequest(1), LifeScenarioTests.Json);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains(Marker, await refused.Content.ReadAsStringAsync());                                         // the owner still sees which recipe
        var line = Assert.Single(lines.Of(RequestFailureLog.Category));
        Assert.DoesNotContain(Marker, line.Values, StringComparison.OrdinalIgnoreCase);
        Assert.Equal((LogLevel.Warning, "Request refused. Status: 409. Class: conflict. Code: none. Route: POST /api/household/recipes/{id:guid}/cooking/start. Kind: DomainException."),
            (line.Level, line.Text));
        Assert.Equal(["409", "conflict", "none", "POST", "/api/household/recipes/{id:guid}/cooking/start", "DomainException"], line.Fields);
    }

    // E404-2: refusals written without an exception are logged once each: a missing or wrong key, a method no endpoint takes, and the
    // anonymous limit. A thrown refusal is logged once, not twice.
    [Fact]
    public async Task Direct_refusals_are_logged_once_each_and_nothing_private_goes_with_them()
    {
        var (root, host, lines) = Start(); using var _ = root; using var __ = host;
        using var anonymous = host.Factory.CreateClient();
        using var wrong = host.Factory.CreateClient(); wrong.DefaultRequestHeaders.Add("X-Jarvis-Key", "wrong-" + Marker);
        using var owner = host.Factory.CreateClient(); owner.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey);
        var statuses = new List<int>();
        async Task Send(HttpClient client, HttpMethod method, string path, object? body = null)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body, options: LifeScenarioTests.Json) };
            request.Headers.Add("X-Private-Note", Marker);
            using var response = await client.SendAsync(request); statuses.Add((int)response.StatusCode);
        }

        await Send(owner, HttpMethod.Get, "/api/household/recipes?x=" + Marker);                                  // 200: silent
        await Send(anonymous, HttpMethod.Get, "/api/household/recipes?x=" + Marker);                              // 401, no key
        await Send(wrong, HttpMethod.Post, "/api/household/recipes?x=" + Marker, new { title = Marker });         // 401, wrong key
        await Send(owner, HttpMethod.Patch, "/api/household/recipes?x=" + Marker, new { title = Marker });        // 403: the method has no endpoint, so authorization refuses it
        await Send(owner, HttpMethod.Post, "/api/household/recipes", new CreateRecipeRequest(Guid.Empty, RecipeTests.Input(Marker)));   // 400, thrown
        for (var i = 0; i < 20 && !statuses.Contains(429); i++) await Send(anonymous, HttpMethod.Get, "/api/household/recipes");        // the anonymous limit
        Assert.Equal([200, 401, 401, 403, 400], statuses.Take(5)); Assert.Contains(429, statuses);

        var logged = lines.Of(RequestFailureLog.Category);
        Assert.Equal(statuses.Where(s => s >= 400).ToArray(), logged.Select(l => int.Parse(l.Fields[0])).ToArray());   // one line per refusal, in order
        Assert.Equal((LogLevel.Information, "unauthenticated", "Status"), (logged[0].Level, logged[0].Fields[1], logged[0].Fields[5]));
        Assert.Equal((LogLevel.Information, "POST"), (logged[1].Level, logged[1].Fields[3]));
        Assert.Equal((LogLevel.Warning, "forbidden"), (logged[2].Level, logged[2].Fields[1]));
        Assert.Equal((LogLevel.Warning, "invalid", "DomainException"), (logged[3].Level, logged[3].Fields[1], logged[3].Fields[5]));
        var limited = logged.Single(l => l.Fields[0] == "429"); Assert.Equal((LogLevel.Warning, "rate_limited"), (limited.Level, limited.Fields[1]));
        Assert.All(logged, l => { Assert.DoesNotContain(Marker, l.Values, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("wrong-", l.Values); });
    }

    internal sealed class WebApplicationFactoryHost(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory) : IDisposable
    {
        public Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> Factory { get; } = factory;
        public void Dispose() => Factory.Dispose();
    }

    internal sealed class Lines : ILoggerProvider
    {
        private readonly ConcurrentQueue<(string Category, Line Line)> all = new();
        public IReadOnlyList<Line> Of(string category) => all.Where(x => x.Category == category).Select(x => x.Line).ToList();
        public ILogger CreateLogger(string category) => new Logger(category, all);
        public void Dispose() { }
        private sealed class Logger(string category, ConcurrentQueue<(string, Line)> all) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format)
            {
                // Both forms a log sink can keep: the formatted text and the structured values (the template's own entry left out).
                var fields = state is IReadOnlyList<KeyValuePair<string, object?>> pairs
                    ? pairs.Where(p => p.Key != "{OriginalFormat}").Select(p => Convert.ToString(p.Value, System.Globalization.CultureInfo.InvariantCulture) ?? "").ToArray() : [];
                all.Enqueue((category, new(level, format(state, error) + (error is null ? "" : " " + error), fields)));
            }
        }
    }

    internal sealed record Line(LogLevel Level, string Text, string[] Fields)
    {
        public string Values => Text + "\n" + string.Join("\n", Fields);
    }
}
