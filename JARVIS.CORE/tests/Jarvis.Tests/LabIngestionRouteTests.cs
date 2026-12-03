using System.Net;
using System.Net.Http.Json;
using System.Text;
using Jarvis.Api.Endpoints;
using Jarvis.Api.Ingestion;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0047 route: POST /api/lab/v1/sources/{key}/fetch needs owner step-up and the data epoch; fetching is off unless the operator
// switched it on. The app's real wiring is used with a fixture resolver and transport; no network.
public sealed class LabIngestionRouteTests
{
    private const string Chapter = "https://sre.google/sre-book/postmortem-culture/";
    private const string Fetch = LabEndpoints.Prefix + "/sources/google-sre-book/fetch";
    private const string Actions = LabEndpoints.Prefix + "/sources/google-sre-book/actions";

    private sealed class Resolver : IIngestionResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Task.FromResult(new[] { IPAddress.Parse("142.250.187.206") });
    }

    private sealed class Transport : IIngestionTransport
    {
        public readonly List<string> Requests = [];
        public Task<IngestionResponse> GetAsync(IPAddress pinned, Uri uri, long maxBytes, CancellationToken ct)
        {
            Requests.Add(uri.AbsoluteUri);
            return Task.FromResult(uri.AbsoluteUri == Chapter
                ? new IngestionResponse(200, "text/html; charset=utf-8", null, Encoding.UTF8.GetBytes("<title>Postmortem Culture</title><p>Blameless postmortems.</p>"), false)
                : new IngestionResponse(404, "text/html", null, [], false));
        }
    }

    private static WebApplicationFactory<Program> Host(JarvisApiFactory root, Transport transport, bool enabled) => root.WithWebHostBuilder(b =>
    {
        if (enabled) b.UseSetting(LabIngestionService.EnabledKey, "true");
        b.ConfigureTestServices(s => { s.AddSingleton<IIngestionResolver>(new Resolver()); s.AddSingleton<IIngestionTransport>(transport); });
    });

    private static async Task<HttpClient> Owner(WebApplicationFactory<Program> host, bool stepUp = true)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey);
        if (stepUp) TestOwnerManagement.Authorize(client);
        var status = await host.Services.GetRequiredService<IPrivacyReader>().StatusAsync();
        client.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return client;
    }

    private static async Task Approve(HttpClient owner)
    {
        (await owner.GetAsync(LabEndpoints.Prefix + "/sources")).EnsureSuccessStatusCode();
        (await owner.PostAsJsonAsync(Actions, new LabSourceCommand(LabSourceAction.Approve, 1), LifeScenarioTests.Json)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task With_step_up_and_the_switch_on_a_page_is_fetched_and_stored_once()
    {
        using var root = new JarvisApiFactory(); var transport = new Transport(); using var host = Host(root, transport, enabled: true);
        using var owner = await Owner(host); await Approve(owner);
        var id = Guid.NewGuid();
        using var response = await owner.PostAsJsonAsync(Fetch, new LabEndpoints.FetchLabSourceRequest(id, Chapter), LifeScenarioTests.Json);
        response.EnsureSuccessStatusCode();
        var request = (await response.Content.ReadFromJsonAsync<LabIngestionRequestRecord>(LifeScenarioTests.Json))!;
        Assert.Equal((LabIngestionState.Stored, id), (request.State, request.RequestId));
        Assert.Equal(["https://sre.google/robots.txt", Chapter], transport.Requests);
        var export = await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow);
        Assert.Equal("Postmortem Culture", Assert.Single(export.LabSourceVersions!).Title);
        // The same request again returns its outcome without another fetch.
        using var replay = await owner.PostAsJsonAsync(Fetch, new LabEndpoints.FetchLabSourceRequest(id, Chapter), LifeScenarioTests.Json);
        replay.EnsureSuccessStatusCode();
        Assert.Equal(2, transport.Requests.Count);
        using var missing = await owner.PostAsJsonAsync(Fetch, new LabEndpoints.FetchLabSourceRequest(Guid.NewGuid(), null), LifeScenarioTests.Json);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        // The owner sees what was stored: where, when, under which terms and its status, but never the page text.
        using var versions = await owner.GetAsync(LabEndpoints.Prefix + "/sources/google-sre-book/versions");
        var body = await versions.Content.ReadAsStringAsync();
        var view = System.Text.Json.JsonSerializer.Deserialize<LabSourceVersionsView>(body, LifeScenarioTests.Json)!;
        Assert.Equal((HttpStatusCode.OK, "google-sre-book", 1), (versions.StatusCode, view.Key, view.Total));
        var stored = Assert.Single(view.Newest);
        Assert.Equal((1, Chapter, "Postmortem Culture", LabSourceVersionStatus.Stored, "CC BY-NC-ND 4.0", true),
            (stored.Sequence, stored.Url, stored.Title, stored.Status, stored.Licence, stored.PrivateUseOnly));
        Assert.True(stored.TextBytes > 0); Assert.Equal(64, stored.ContentHash.Length);
        Assert.DoesNotContain("Blameless", body); Assert.DoesNotContain("\"text\"", body, StringComparison.OrdinalIgnoreCase);
        // The summary counts it, and says fetching is on for this Core.
        var summary = (await owner.GetFromJsonAsync<LabEndpoints.LabIngestionSummaryView>(LabEndpoints.Prefix + "/sources/summary", LifeScenarioTests.Json))!;
        Assert.True(summary.FetchingEnabled);
        var counted = Assert.Single(summary.Sources);
        Assert.Equal(("google-sre-book", 1, 0, 0, 0), (counted.SourceKey, counted.Stored, counted.Quarantined, counted.Refused, counted.Unfinished));
        Assert.Equal(1, counted.Requests);   // the replay reused its request, and the malformed one was refused before being recorded
        Assert.True(counted.StoredBytes > 0 && counted.LastRetrievedAt is not null && counted.LastRequestAt is not null);
        // No step-up is needed to read the list, a source with nothing stored has an empty list, and an unknown key is not found.
        using var plain = await Owner(host, stepUp: false);
        (await plain.GetAsync(LabEndpoints.Prefix + "/sources/google-sre-book/versions")).EnsureSuccessStatusCode();
        var none = (await owner.GetFromJsonAsync<LabSourceVersionsView>(LabEndpoints.Prefix + "/sources/google-sre-workbook/versions", LifeScenarioTests.Json))!;
        Assert.Equal((0, 0), (none.Total, none.Newest.Count));
        using var unknown = await owner.GetAsync(LabEndpoints.Prefix + "/sources/no-such-source/versions");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        using var stranger = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync(LabEndpoints.Prefix + "/sources/google-sre-book/versions")).StatusCode);
    }

    [Fact]
    public async Task Fetching_is_off_by_default_and_needs_step_up_and_the_epoch()
    {
        // Default configuration: the switch is off, so even a fully authorised owner gets 503 and nothing is requested.
        using var root = new JarvisApiFactory(); var transport = new Transport(); using var host = Host(root, transport, enabled: false);
        using var owner = await Owner(host); await Approve(owner);
        using var off = await owner.PostAsJsonAsync(Fetch, new LabEndpoints.FetchLabSourceRequest(Guid.NewGuid(), Chapter), LifeScenarioTests.Json);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, off.StatusCode);

        using var onRoot = new JarvisApiFactory(); using var on = Host(onRoot, transport, enabled: true);
        using var full = await Owner(on); await Approve(full);
        // The ordinary owner key without step-up is refused, even with the switch on.
        using var plain = await Owner(on, stepUp: false);
        using var noStepUp = await plain.PostAsJsonAsync(Fetch, new LabEndpoints.FetchLabSourceRequest(Guid.NewGuid(), Chapter), LifeScenarioTests.Json);
        Assert.Equal(HttpStatusCode.Forbidden, noStepUp.StatusCode);
        // Step-up without the data epoch is refused.
        using var noEpoch = on.CreateClient(); noEpoch.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey); TestOwnerManagement.Authorize(noEpoch);
        using var bare = await noEpoch.PostAsJsonAsync(Fetch, new LabEndpoints.FetchLabSourceRequest(Guid.NewGuid(), Chapter), LifeScenarioTests.Json);
        Assert.Equal((HttpStatusCode)428, bare.StatusCode);
        using var stranger = on.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.PostAsJsonAsync(Fetch, new LabEndpoints.FetchLabSourceRequest(Guid.NewGuid(), Chapter))).StatusCode);
        Assert.Empty(transport.Requests);
        Assert.Null((await on.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow)).LabIngestionRequests);
        // With the switch off the summary says so, and has nothing to count.
        var offSummary = (await owner.GetFromJsonAsync<LabEndpoints.LabIngestionSummaryView>(LabEndpoints.Prefix + "/sources/summary", LifeScenarioTests.Json))!;
        Assert.False(offSummary.FetchingEnabled); Assert.Empty(offSummary.Sources);
    }

    // ROUTE1: the web app elevates with every installed scope at once, so that must keep working however many scopes exist,
    // and the fetch route must accept exactly an elevation that includes its scope.
    [Fact]
    public async Task An_enrolled_browser_elevates_with_every_scope_and_fetches_only_with_the_fetch_scope()
    {
        using var root = new JarvisApiFactory(); var transport = new Transport(); using var host = Host(root, transport, enabled: true);
        using (var owner = await Owner(host)) await Approve(owner);
        var credential = await BrowserEnrollmentTests.Enrol(host);
        var epoch = (await host.Services.GetRequiredService<IPrivacyReader>().StatusAsync()).Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture);

        using var browser = BrowserEnrollmentTests.Browser(host, credential); browser.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", epoch);
        var all = await BrowserEnrollmentTests.Elevate(browser, [.. Jarvis.Api.Security.BrowserOwnerAccess.AllowedScopes]);
        Assert.Equal(Jarvis.Api.Security.BrowserOwnerAccess.AllowedScopes.Count, all.Scopes.Count);
        Assert.True(all.Scopes.Count > 10);                                                              // the case that used to be refused
        browser.DefaultRequestHeaders.Add(Jarvis.Api.Security.BrowserOwnerAccess.ElevationHeader, all.Token);
        using var fetched = await browser.PostAsJsonAsync(Fetch, new LabEndpoints.FetchLabSourceRequest(Guid.NewGuid(), Chapter), LifeScenarioTests.Json);
        fetched.EnsureSuccessStatusCode();
        Assert.Equal(LabIngestionState.Stored, (await fetched.Content.ReadFromJsonAsync<LabIngestionRequestRecord>(LifeScenarioTests.Json))!.State);

        // An elevation without the fetch scope is refused for this route.
        var other = await BrowserEnrollmentTests.Enrol(host);
        using var narrow = BrowserEnrollmentTests.Browser(host, other); narrow.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", epoch);
        var without = await BrowserEnrollmentTests.Elevate(narrow, [.. Jarvis.Api.Security.BrowserOwnerAccess.AllowedScopes.Where(s => s != LabIngestionService.FetchScope)]);
        narrow.DefaultRequestHeaders.Add(Jarvis.Api.Security.BrowserOwnerAccess.ElevationHeader, without.Token);
        using var refused = await narrow.PostAsJsonAsync(Fetch, new LabEndpoints.FetchLabSourceRequest(Guid.NewGuid(), Chapter), LifeScenarioTests.Json);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        // One more than the installed scopes is still refused.
        using var tooMany = new HttpRequestMessage(HttpMethod.Post, Jarvis.Api.Security.BrowserOwnerAccess.ElevationRoute)
            { Content = JsonContent.Create(new Jarvis.Api.Security.OwnerElevationRequest([.. Jarvis.Api.Security.BrowserOwnerAccess.AllowedScopes, "privacy.manage"])) };
        tooMany.Headers.Add("X-Jarvis-Owner-Key", TestOwnerManagement.Key);
        using var tooManyResponse = await narrow.SendAsync(tooMany);
        Assert.Equal(HttpStatusCode.BadRequest, tooManyResponse.StatusCode);
    }

    [Fact]
    public void The_fetch_scope_can_be_elevated_in_the_browser_and_real_fetching_is_wired_but_off()
    {
        Assert.Contains(LabIngestionService.FetchScope, Jarvis.Api.Security.BrowserOwnerAccess.AllowedScopes);
        using var host = new JarvisApiFactory();
        Assert.IsType<PinnedIngestionTransport>(host.Services.GetRequiredService<IIngestionTransport>());
        Assert.IsType<SystemIngestionResolver>(host.Services.GetRequiredService<IIngestionResolver>());
        Assert.False(bool.TryParse(host.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>()[LabIngestionService.EnabledKey], out var enabled) && enabled);
    }
}
