using System.Net;
using System.Text;
using Jarvis.Api.Ingestion;

namespace Jarvis.Tests;

// One ingestion request end to end (supplement §3, §4): registry clearance, root containment, politeness, robots.txt, bounded
// fetch, text and frame. Fake resolver and transport; no network and no model.
public sealed class IngestionPipelineTests
{
    private sealed class Clock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Resolver : IIngestionResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Task.FromResult(new[] { IPAddress.Parse("142.250.187.206") });
    }

    private sealed class Transport(Dictionary<string, IngestionResponse> pages) : IIngestionTransport
    {
        public readonly List<string> Requests = [];
        public Task<IngestionResponse> GetAsync(IPAddress pinned, Uri uri, long maxBytes, CancellationToken ct)
        {
            Requests.Add(uri.AbsoluteUri);
            return Task.FromResult(pages.TryGetValue(uri.AbsoluteUri, out var page) ? page : new IngestionResponse(404, "text/html", null, [], false));
        }
    }

    private static IngestionResponse Html(string body) => new(200, "text/html; charset=utf-8", null, Encoding.UTF8.GetBytes(body), false);
    private static IngestionResponse Text(string body) => new(200, "text/plain", null, Encoding.UTF8.GetBytes(body), false);
    private const string Robots = "https://sre.google/robots.txt";
    private const string Chapter = "https://sre.google/sre-book/postmortem-culture/";

    private static readonly SourceEntry Book = SourceRegistrySeed.Entries.Single(e => e.Key == "google-sre-book") with { State = SourceState.Approved };
    private static readonly SourceEntry[] Registry = [Book];

    private static (IngestionPipeline Pipeline, Transport Transport, Clock Clock) Make(Dictionary<string, IngestionResponse> pages)
    {
        var clock = new Clock(new DateTimeOffset(2026, 12, 2, 10, 0, 0, TimeSpan.Zero));
        var transport = new Transport(pages);
        return (new IngestionPipeline(new SafeFetcher(new Resolver(), transport), new HostPoliteness(clock), clock), transport, clock);
    }

    [Fact]
    public async Task An_approved_page_is_fetched_converted_and_framed_with_its_provenance()
    {
        var (pipeline, transport, _) = Make(new()
        {
            [Robots] = Text("User-agent: *\nDisallow: /*authuser*\n"),
            [Chapter] = Html("<html><head><title>Postmortem Culture</title></head><body><p>Blameless postmortems.</p></body></html>"),
        });
        var result = await pipeline.IngestAsync(Book, Registry, Chapter);
        Assert.Equal(IngestionOutcome.Ingested, result.Outcome);
        Assert.Equal([Robots, Chapter], transport.Requests);
        Assert.Equal("Postmortem Culture", result.Text!.Title);
        Assert.Equal("Blameless postmortems.", result.Text.Text);
        Assert.Contains("Source: " + Chapter, result.Framed!.Text);
        Assert.Contains("Licence: CC BY-NC-ND 4.0", result.Framed.Text);
        Assert.Contains("Retrieved: 2026-12-02T10:00:00Z", result.Framed.Text);
        Assert.Contains($"<UNTRUSTED-SOURCE-BEGIN {result.Framed.Nonce}>\nBlameless postmortems.\n", result.Framed.Text);
    }

    [Fact]
    public async Task A_source_not_cleared_for_fetching_is_never_contacted()
    {
        var (pipeline, transport, _) = Make(new());
        foreach (var entry in new[]
                 {
                     Book with { State = SourceState.Proposed }, Book with { State = SourceState.Paused }, Book with { Terms = null },
                     Book with { NeverFetch = true }, Book with { Requested = SourceOperation.Link },
                 })
            Assert.Equal(IngestionOutcome.NotPermitted, (await pipeline.IngestAsync(entry, [entry], Chapter)).Outcome);
        Assert.Empty(transport.Requests);
    }

    [Theory]
    [InlineData("https://sre.google/workbook/chapter/")]           // another book on the same host
    [InlineData("https://sre.google/sre-bookish/")]                 // a prefix that isn't the root folder
    [InlineData("http://sre.google/sre-book/x/")]                    // not https
    [InlineData("https://evil.example.com/sre-book/x/")]
    [InlineData("https://sre.google:8443/sre-book/x/")]
    [InlineData("https://sre.google/sre-book/..%2fworkbook/")]      // encoded traversal
    [InlineData("https://user@sre.google/sre-book/x/")]
    [InlineData("/sre-book/x/")]
    public async Task An_address_outside_the_registered_root_is_refused_before_any_request(string url)
    {
        var (pipeline, transport, _) = Make(new());
        Assert.Equal(IngestionOutcome.OutsideSource, (await pipeline.IngestAsync(Book, Registry, url)).Outcome);
        Assert.Empty(transport.Requests);
    }

    [Fact]
    public void Root_containment_accepts_the_root_itself_and_pages_below_it()
    {
        var root = new Uri("https://sre.google/sre-book/");
        Assert.True(IngestionPipeline.Within(root, new Uri("https://sre.google/sre-book/")));
        Assert.True(IngestionPipeline.Within(root, new Uri("https://sre.google/sre-book")));
        Assert.True(IngestionPipeline.Within(root, new Uri("https://SRE.google/sre-book/a/b?x=1")));
        Assert.False(IngestionPipeline.Within(root, new Uri("https://sre.google/sre-book/../workbook/")));   // dot segments resolve outside
    }

    [Fact]
    public async Task Robots_rules_are_honoured_and_a_disallowed_page_is_never_requested()
    {
        var (pipeline, transport, _) = Make(new() { [Robots] = Text("User-agent: *\nDisallow: /sre-book/postmortem\n") });
        var result = await pipeline.IngestAsync(Book, Registry, Chapter);
        Assert.Equal(IngestionOutcome.DisallowedByRobots, result.Outcome);
        Assert.Equal([Robots], transport.Requests);
    }

    [Fact]
    public async Task A_missing_robots_file_allows_and_is_cached_but_a_server_error_fails_closed_and_is_retried()
    {
        // 404: nothing disallowed; cached for a day.
        var (pipeline, transport, clock) = Make(new() { [Chapter] = Html("<p>a</p>") });
        Assert.Equal(IngestionOutcome.Ingested, (await pipeline.IngestAsync(Book, Registry, Chapter)).Outcome);
        clock.Now += HostPoliteness.MinimumGap;
        Assert.Equal(IngestionOutcome.Ingested, (await pipeline.IngestAsync(Book, Registry, Chapter)).Outcome);
        Assert.Equal([Robots, Chapter, Chapter], transport.Requests);                  // robots.txt asked once
        clock.Now += IngestionPipeline.RobotsCacheLifetime;
        await pipeline.IngestAsync(Book, Registry, Chapter);
        Assert.Equal(Robots, transport.Requests[3]);                                    // asked again after a day

        // 503: everything disallowed, and not cached.
        var (failing, failingTransport, failingClock) = Make(new()
        {
            [Robots] = new IngestionResponse(503, "text/plain", null, [], false), [Chapter] = Html("<p>a</p>"),
        });
        Assert.Equal(IngestionOutcome.DisallowedByRobots, (await failing.IngestAsync(Book, Registry, Chapter)).Outcome);
        failingClock.Now += HostPoliteness.MinimumGap;
        Assert.Equal(IngestionOutcome.DisallowedByRobots, (await failing.IngestAsync(Book, Registry, Chapter)).Outcome);
        Assert.Equal([Robots, Robots], failingTransport.Requests);

        // A robots.txt served as HTML (an unexpected type) also fails closed.
        var (html, _, _) = Make(new() { [Robots] = Html("<p>robots</p>"), [Chapter] = Html("<p>a</p>") });
        Assert.Equal(IngestionOutcome.DisallowedByRobots, (await html.IngestAsync(Book, Registry, Chapter)).Outcome);
    }

    [Fact]
    public async Task A_busy_host_defers_instead_of_waiting()
    {
        var (pipeline, transport, clock) = Make(new() { [Chapter] = Html("<p>a</p>") });
        await pipeline.IngestAsync(Book, Registry, Chapter);
        var second = await pipeline.IngestAsync(Book, Registry, Chapter);
        Assert.Equal(IngestionOutcome.Deferred, second.Outcome);
        Assert.Equal(clock.Now + HostPoliteness.MinimumGap, second.RetryAt);
        Assert.Equal(2, transport.Requests.Count);                                      // the deferred request sent nothing
    }

    [Fact]
    public async Task A_redirect_out_of_the_root_or_into_a_disallowed_path_is_discarded()
    {
        var (outside, _, _) = Make(new()
        {
            [Chapter] = new IngestionResponse(302, null, "/workbook/chapter/", [], false),
            ["https://sre.google/workbook/chapter/"] = Html("<p>other book</p>"),
        });
        var result = await outside.IngestAsync(Book, Registry, Chapter);
        Assert.Equal(IngestionOutcome.OutsideSource, result.Outcome);
        Assert.Equal("/workbook/chapter/", result.FinalUri!.AbsolutePath);
        Assert.Null(result.Framed);

        var (disallowed, _, _) = Make(new()
        {
            [Robots] = Text("User-agent: *\nDisallow: /sre-book/private\n"),
            [Chapter] = new IngestionResponse(302, null, "/sre-book/private/x", [], false),
            ["https://sre.google/sre-book/private/x"] = Html("<p>private</p>"),
        });
        Assert.Equal(IngestionOutcome.DisallowedByRobots, (await disallowed.IngestAsync(Book, Registry, Chapter)).Outcome);
    }

    [Fact]
    public async Task Fetcher_refusals_are_reported_with_their_reason_and_status()
    {
        var (pipeline, _, _) = Make(new() { [Chapter] = new IngestionResponse(410, "text/html", null, [], false) });
        var result = await pipeline.IngestAsync(Book, Registry, Chapter);
        Assert.Equal(IngestionOutcome.Refused, result.Outcome);
        Assert.Equal(FetchRefusal.HttpError, result.Refusal);
        // The refusal carries the status for HTTP errors only.
        var refused = await Assert.ThrowsAsync<FetchRefusedException>(() =>
            new SafeFetcher(new Resolver(), new Transport(new())).FetchAsync(Chapter, [new ApprovedOrigin("sre.google", 443, true)]));
        Assert.Equal(404, refused.Status);
        var notRegistered = await Assert.ThrowsAsync<FetchRefusedException>(() =>
            new SafeFetcher(new Resolver(), new Transport(new())).FetchAsync("https://other.example.org/", [new ApprovedOrigin("sre.google", 443, true)]));
        Assert.Null(notRegistered.Status);
    }
}
