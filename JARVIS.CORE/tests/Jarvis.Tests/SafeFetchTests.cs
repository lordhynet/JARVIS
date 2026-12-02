using System.Net;
using System.Text;
using Jarvis.Api.Ingestion;

namespace Jarvis.Tests;

// The bounded fetch transport (Phase 0 v1.2 supplement §4): approved public destinations only, every check before any connection,
// connect only to the validated address, bounded responses. Fake resolver and recording transport; no network is used.
public sealed class SafeFetchTests
{
    private static readonly ApprovedOrigin[] Registry =
    [
        new("sre.google", 443, true),
        new("docs.example.org", 443, true),
        new("stale.example.org", 443, false),
        new("internal.example.org", 443, true),
    ];

    private sealed class Resolver(Dictionary<string, Queue<string[]>> answers) : IIngestionResolver
    {
        public int Calls;
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            Calls++;
            var queue = answers[host];
            var next = queue.Count > 1 ? queue.Dequeue() : queue.Peek();
            return Task.FromResult(next.Select(IPAddress.Parse).ToArray());
        }
    }

    private sealed class Transport(params IngestionResponse[] responses) : IIngestionTransport
    {
        private readonly Queue<IngestionResponse> queue = new(responses);
        public readonly List<(IPAddress Address, Uri Uri)> Connections = [];
        public TimeSpan Delay = TimeSpan.Zero;
        public async Task<IngestionResponse> GetAsync(IPAddress pinned, Uri uri, long maxBytes, CancellationToken ct)
        {
            Connections.Add((pinned, uri));
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            return queue.Dequeue();
        }
    }

    private static IngestionResponse Ok(string body = "<p>SRE</p>", string type = "text/html; charset=utf-8") =>
        new(200, type, null, Encoding.UTF8.GetBytes(body), false);
    private static Resolver Dns(params (string Host, string[] Addresses)[] answers) =>
        new(answers.ToDictionary(a => a.Host, a => new Queue<string[]>([a.Addresses])));

    [Fact]
    public async Task An_approved_public_source_is_fetched_from_the_validated_address()
    {
        var dns = Dns(("sre.google", ["142.250.187.206", "2a00:1450:4009:81f::200e"]));
        var transport = new Transport(Ok("<h1>Postmortem culture</h1>"));
        var doc = await new SafeFetcher(dns, transport).FetchAsync("https://sre.google/sre-book/postmortem-culture/", Registry);
        Assert.Equal("text/html", doc.ContentType);
        Assert.Equal("<h1>Postmortem culture</h1>", Encoding.UTF8.GetString(doc.Body));
        Assert.Equal(64, doc.Sha256.Length);
        var (address, uri) = Assert.Single(transport.Connections);
        Assert.Equal(IPAddress.Parse("142.250.187.206"), address);   // a validated answer, never a fresh lookup
        Assert.Equal("sre.google", uri.Host);                          // the host stays for TLS SNI and certificate checks
    }

    public static TheoryData<string> NonPublic => new()
    {
        "100.65.0.1", "::ffff:127.0.0.1", "::ffff:10.0.0.1", "fd7a:115c:a1e0::1",   // required by the approved plan
        "169.254.169.254", "10.0.0.1", "172.16.5.5", "192.168.1.1", "127.0.0.1", "0.0.0.0", "100.127.255.254",
        "192.0.0.8", "192.0.2.1", "198.18.0.1", "198.51.100.7", "203.0.113.9", "224.0.0.1", "240.0.0.1", "255.255.255.255",
        "::1", "::", "fe80::1", "fc00::1", "ff02::1", "2001:db8::1", "2002:c000:0201::1", "64:ff9b::a00:1", "2001::1", "::127.0.0.1",
    };

    [Theory]
    [MemberData(nameof(NonPublic))]
    public async Task A_non_public_answer_is_refused_before_any_connection(string address)
    {
        Assert.False(IngestionDestination.IsPublicUnicast(IPAddress.Parse(address)));
        var transport = new Transport(Ok());
        var error = await Assert.ThrowsAsync<FetchRefusedException>(() =>
            new SafeFetcher(Dns(("internal.example.org", [address])), transport).FetchAsync("https://internal.example.org/", Registry));
        Assert.Equal(FetchRefusal.NonPublicAddress, error.Reason);
        Assert.Empty(transport.Connections);
    }

    [Fact]
    public async Task Mixed_public_and_private_answers_are_refused_not_filtered()
    {
        var transport = new Transport(Ok());
        var error = await Assert.ThrowsAsync<FetchRefusedException>(() =>
            new SafeFetcher(Dns(("docs.example.org", ["93.184.216.34", "10.0.0.7"])), transport).FetchAsync("https://docs.example.org/a", Registry));
        Assert.Equal(FetchRefusal.NonPublicAddress, error.Reason);
        Assert.Empty(transport.Connections);
        Assert.True(IngestionDestination.IsPublicUnicast(IPAddress.Parse("93.184.216.34")));
        Assert.True(IngestionDestination.IsPublicUnicast(IPAddress.Parse("2a00:1450:4009:81f::200e")));
    }

    // Supplement C1: after validation, DNS may change; the connection goes only to the address that was validated.
    [Fact]
    public async Task A_later_DNS_change_never_reaches_an_unvalidated_address()
    {
        var dns = new Resolver(new() { ["docs.example.org"] = new Queue<string[]>([["93.184.216.34"], ["127.0.0.1"]]) });
        var transport = new Transport(Ok());
        await new SafeFetcher(dns, transport).FetchAsync("https://docs.example.org/a", Registry);
        Assert.Equal(1, dns.Calls);                                     // one lookup per hop
        Assert.Equal(IPAddress.Parse("93.184.216.34"), Assert.Single(transport.Connections).Address);
    }

    [Fact]
    public async Task Each_redirect_is_rechecked_from_the_start()
    {
        // A redirect to a registered host that resolves privately is refused before connecting to it.
        var dns = Dns(("docs.example.org", ["93.184.216.34"]), ("internal.example.org", ["10.1.2.3"]));
        var toPrivate = new Transport(new IngestionResponse(302, null, "https://internal.example.org/secret", [], false));
        var error = await Assert.ThrowsAsync<FetchRefusedException>(() => new SafeFetcher(dns, toPrivate).FetchAsync("https://docs.example.org/a", Registry));
        Assert.Equal(FetchRefusal.NonPublicAddress, error.Reason);
        Assert.Single(toPrivate.Connections);                           // only the first, validated hop connected
        // To an unregistered origin, or to plain http: refused.
        foreach (var (location, reason) in new[] { ("https://evil.example.com/x", FetchRefusal.NotRegistered), ("http://docs.example.org/x", FetchRefusal.NotHttps),
                     ("//evil.example.com/x", FetchRefusal.NotRegistered), ("https://user@docs.example.org/x", FetchRefusal.UserInfo) })
        {
            var transport = new Transport(new IngestionResponse(301, null, location, [], false));
            var refused = await Assert.ThrowsAsync<FetchRefusedException>(() => new SafeFetcher(dns, transport).FetchAsync("https://docs.example.org/a", Registry));
            Assert.Equal(reason, refused.Reason);
            Assert.Single(transport.Connections);
        }
        // A relative redirect on the same approved origin is followed (and re-resolved).
        var relative = new Resolver(new() { ["docs.example.org"] = new Queue<string[]>([["93.184.216.34"]]) });
        var follow = new Transport(new IngestionResponse(307, null, "/b", [], false), Ok("<p>b</p>"));
        var doc = await new SafeFetcher(relative, follow).FetchAsync("https://docs.example.org/a", Registry);
        Assert.Equal("/b", doc.FinalUri.AbsolutePath);
        Assert.Equal(2, relative.Calls);
        // More than three redirects: refused.
        var loop = new Transport(Enumerable.Range(0, 5).Select(i => new IngestionResponse(302, null, $"/r{i}", [], false)).ToArray());
        var tooMany = await Assert.ThrowsAsync<FetchRefusedException>(() => new SafeFetcher(Dns(("docs.example.org", ["93.184.216.34"])), loop)
            .FetchAsync("https://docs.example.org/a", Registry));
        Assert.Equal(FetchRefusal.TooManyRedirects, tooMany.Reason);
        Assert.Equal(SafeFetcher.MaxRedirects + 1, loop.Connections.Count);
    }

    public static TheoryData<string, FetchRefusal> BadUrls => new()
    {
        { "http://sre.google/", FetchRefusal.NotHttps },
        { "https://user:pw@sre.google/", FetchRefusal.UserInfo },
        { "https://sre.google/#top", FetchRefusal.Fragment },
        { "https://sre.google:8443/", FetchRefusal.WrongPort },
        { "https://evil.example.com/", FetchRefusal.NotRegistered },
        { "https://142.250.187.206/", FetchRefusal.IpLiteral },
        { "https://[2a00:1450:4009:81f::200e]/", FetchRefusal.IpLiteral },
        { "https://sre%2egoogle/", FetchRefusal.InvalidUrl },        // the parser rejects an encoded host outright
        { "https://sre.google./", FetchRefusal.NotRegistered },      // a trailing-dot name is not the registered origin
        { "https://sré.google/", FetchRefusal.HostEncoding },
        { "https://stale.example.org/", FetchRefusal.NotApproved },
        { "not a url", FetchRefusal.InvalidUrl },
        { "file:///C:/Windows/win.ini", FetchRefusal.NotHttps },
    };

    [Theory]
    [MemberData(nameof(BadUrls))]
    public async Task A_url_outside_the_approved_registry_form_is_refused_before_any_lookup(string url, FetchRefusal reason)
    {
        var dns = Dns(("sre.google", ["142.250.187.206"]), ("stale.example.org", ["93.184.216.34"]), ("evil.example.com", ["93.184.216.35"]));
        var transport = new Transport(Ok());
        var error = await Assert.ThrowsAsync<FetchRefusedException>(() => new SafeFetcher(dns, transport).FetchAsync(url, Registry));
        Assert.Equal(reason, error.Reason);
        Assert.Equal(0, dns.Calls);
        Assert.Empty(transport.Connections);
    }

    [Fact]
    public async Task Responses_are_bounded_by_type_size_status_and_time()
    {
        var dns = Dns(("sre.google", ["142.250.187.206"]));
        async Task<FetchRefusal> Refusal(Transport t) =>
            (await Assert.ThrowsAsync<FetchRefusedException>(() => new SafeFetcher(dns, t).FetchAsync("https://sre.google/", Registry))).Reason;
        Assert.Equal(FetchRefusal.UnsupportedContentType, await Refusal(new Transport(Ok(type: "application/pdf"))));
        Assert.Equal(FetchRefusal.UnsupportedContentType, await Refusal(new Transport(Ok(type: "application/javascript"))));
        Assert.Equal(FetchRefusal.UnsupportedContentType, await Refusal(new Transport(new IngestionResponse(200, null, null, [1], false))));
        Assert.Equal(FetchRefusal.TooLarge, await Refusal(new Transport(new IngestionResponse(200, "text/plain", null, [], true))));
        Assert.Equal(FetchRefusal.HttpError, await Refusal(new Transport(new IngestionResponse(404, "text/html", null, [], false))));
        Assert.Equal(FetchRefusal.RedirectWithoutLocation, await Refusal(new Transport(new IngestionResponse(302, null, null, [], false))));
        Assert.Equal("text/plain", (await new SafeFetcher(dns, new Transport(Ok("x", "text/plain"))).FetchAsync("https://sre.google/", Registry)).ContentType);
        var slow = new Transport(Ok()) { Delay = TimeSpan.FromSeconds(30) };
        Assert.Equal(FetchRefusal.TimedOut, await Refusal(slow));
    }

    // FETCH1: a malformed redirect location is a typed refusal, never an unhandled exception; only the first hop connected.
    [Theory]
    [InlineData("https://[bad")]
    [InlineData("https://docs.example.org:99999/x")]
    public async Task A_malformed_redirect_location_is_refused_cleanly(string location)
    {
        var transport = new Transport(new IngestionResponse(302, null, location, [], false));
        var refused = await Assert.ThrowsAsync<FetchRefusedException>(() =>
            new SafeFetcher(Dns(("docs.example.org", ["93.184.216.34"])), transport).FetchAsync("https://docs.example.org/a", Registry));
        Assert.Equal(FetchRefusal.InvalidUrl, refused.Reason);
        Assert.Single(transport.Connections);
    }

    // FETCH2: an origin is host and port; every entry for that exact origin must be approved, whatever the registry order.
    [Fact]
    public void Origins_match_on_host_and_port_and_any_revoked_duplicate_wins()
    {
        ApprovedOrigin[] twoPorts = [new("docs.example.org", 443, true), new("docs.example.org", 8443, true)];
        Assert.Equal(8443, IngestionDestination.RequireApproved("https://docs.example.org:8443/a", twoPorts).Port);
        Assert.Equal(443, IngestionDestination.RequireApproved("https://docs.example.org/a", twoPorts).Port);
        Assert.Equal(FetchRefusal.WrongPort,
            Assert.Throws<FetchRefusedException>(() => IngestionDestination.RequireApproved("https://docs.example.org:9443/a", twoPorts)).Reason);
        foreach (var registry in new ApprovedOrigin[][]
                 {
                     [new("docs.example.org", 443, true), new("docs.example.org", 443, false)],
                     [new("docs.example.org", 443, false), new("docs.example.org", 443, true)],
                 })
            Assert.Equal(FetchRefusal.NotApproved,
                Assert.Throws<FetchRefusedException>(() => IngestionDestination.RequireApproved("https://docs.example.org/a", registry)).Reason);
    }

    // FETCH3: the transport reads a body only for a 2xx answer of an allowed type.
    [Theory]
    [InlineData(200, "text/html; charset=utf-8", true)]
    [InlineData(200, "TEXT/PLAIN", true)]
    [InlineData(302, "text/html", false)]
    [InlineData(404, "text/html", false)]
    [InlineData(500, "text/plain", false)]
    [InlineData(200, "application/pdf", false)]
    [InlineData(200, null, false)]
    [InlineData(200, "not a type", false)]
    public void Only_wanted_bodies_are_downloaded(int status, string? type, bool wanted) =>
        Assert.Equal(wanted, SafeFetcher.WantsBody(status, type));

    [Fact]
    public void The_production_handler_carries_no_ambient_authority()
    {
        using var handler = PinnedIngestionTransport.CreateHandler(IPAddress.Parse("142.250.187.206"));
        Assert.False(handler.UseProxy);
        Assert.False(handler.UseCookies);
        Assert.False(handler.AllowAutoRedirect);
        Assert.Null(handler.Credentials);
        Assert.False(handler.PreAuthenticate);
        Assert.NotNull(handler.ConnectCallback);                       // connects to the pinned address; no stack DNS
        Assert.Equal(TimeSpan.Zero, handler.PooledConnectionLifetime); // never reused for another address
    }
}
