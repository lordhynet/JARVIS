using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Hosting;
using Jarvis.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jarvis.Tests;

public sealed class RequestFailureLogTests
{
    [Fact]
    public async Task A_refused_request_leaves_one_line_with_status_code_route_and_message_but_not_the_path_or_body()
    {
        var lines = new Lines();
        using var root = new JarvisApiFactory();
        using var host = root.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton<ILoggerProvider>(lines)));
        using var owner = host.CreateClient(); owner.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey);
        var secret = "private-title-" + Guid.NewGuid().ToString("N");
        using var refused = await owner.PostAsJsonAsync("/api/household/routines?note=" + secret,
            new CreateHouseholdRoutineRequest(Guid.Empty, HouseholdRoutineTests.Input(secret)), LifeScenarioTests.Json);
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);

        var line = Assert.Single(lines.Of(RequestFailureLog.Category));
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("Status: 400", line.Text); Assert.Contains("Route: POST /api/household/routines", line.Text);
        Assert.Contains("Kind: DomainException", line.Text); Assert.Contains("Message: ", line.Text);
        Assert.DoesNotContain(secret, line.Text);

        using var ok = await owner.GetAsync("/api/household/routines");
        Assert.True(ok.IsSuccessStatusCode); Assert.Single(lines.Of(RequestFailureLog.Category));
    }

    [Theory]
    [InlineData(401, LogLevel.Information)]
    [InlineData(404, LogLevel.Information)]
    [InlineData(409, LogLevel.Warning)]
    [InlineData(429, LogLevel.Warning)]
    [InlineData(502, LogLevel.Error)]
    [InlineData(503, LogLevel.Error)]
    public void Routine_misses_are_information_refusals_are_warnings_and_server_failures_are_errors(int status, LogLevel level)
    {
        var lines = new Lines(); var context = new DefaultHttpContext(); context.Request.Method = "GET";
        RequestFailureLog.Write(lines.CreateLogger(RequestFailureLog.Category), context, status, "some_code", "DomainException", "Refused.");
        var line = Assert.Single(lines.Of(RequestFailureLog.Category));
        Assert.Equal(level, line.Level);
        Assert.Equal($"Request refused. Status: {status}. Code: some_code. Route: GET unrouted. Kind: DomainException. Message: Refused.", line.Text);
    }

    [Fact]
    public void Messages_lose_control_characters_and_are_capped()
    {
        Assert.Equal("a b c", RequestFailureLog.Shorten("a\r\n b\t c"));
        var shortened = RequestFailureLog.Shorten(new string('x', 1000));
        Assert.Equal(RequestFailureLog.MaxMessage, shortened.Length); Assert.EndsWith("…", shortened);
    }

    private sealed class Lines : ILoggerProvider
    {
        private readonly ConcurrentQueue<(string Category, LogLevel Level, string Text)> all = new();
        public IEnumerable<(LogLevel Level, string Text)> Of(string category) => all.Where(x => x.Category == category).Select(x => (x.Level, x.Text)).ToList();
        public ILogger CreateLogger(string category) => new Logger(category, all);
        public void Dispose() { }
        private sealed class Logger(string category, ConcurrentQueue<(string, LogLevel, string)> all) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel level) => true;
            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? error, Func<TState, Exception?, string> format) => all.Enqueue((category, level, format(state, error)));
        }
    }
}
