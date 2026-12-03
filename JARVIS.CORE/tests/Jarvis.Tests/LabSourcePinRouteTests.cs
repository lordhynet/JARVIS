using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Api.Security;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0046 routes: the owner manages the Lab-sources PIN in the browser. Reading the status needs the owner's Core key; every change needs
// owner step-up with the PIN scope and the data epoch. No response carries the PIN, its hash or its salt.
public sealed class LabSourcePinRouteTests
{
    private const string Route = LabEndpoints.SourcePin;
    private const string Pin = "271828";

    private static async Task<HttpClient> Owner(JarvisApiFactory host, bool stepUp = true, bool epoch = true)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey);
        if (stepUp) TestOwnerManagement.Authorize(client);
        if (epoch)
        {
            var status = await host.Services.GetRequiredService<IPrivacyReader>().StatusAsync();
            client.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return client;
    }

    private static Task<LabSourcePinRecord?> Stored(JarvisApiFactory host) =>
        host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ReadLabSourcePinAsync(LabSourcePinService.OwnerScope));

    private static async Task<LabSourcePinStatus> Read(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<LabSourcePinStatus>(LifeScenarioTests.Json))!;
    }

    [Fact]
    public async Task The_owner_sets_disables_reenables_and_removes_the_PIN_and_no_response_carries_a_secret()
    {
        using var host = new JarvisApiFactory(); using var owner = await Owner(host);
        var none = await Read(await owner.GetAsync(Route));
        Assert.Equal((false, LabSourcePinGate.NotSet), (none.Set, none.Gate));

        using var weak = await owner.PostAsJsonAsync(Route, new LabEndpoints.SetLabSourcePinRequest("123456"));
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        using var missing = await owner.PostAsJsonAsync(Route, new LabEndpoints.SetLabSourcePinRequest(null));
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Null(await Stored(host));

        using var set = await owner.PostAsJsonAsync(Route, new LabEndpoints.SetLabSourcePinRequest(Pin));
        var body = await set.Content.ReadAsStringAsync();
        var created = System.Text.Json.JsonSerializer.Deserialize<LabSourcePinStatus>(body, LifeScenarioTests.Json)!;
        Assert.Equal((HttpStatusCode.OK, true, true, LabSourcePinGate.Open), (set.StatusCode, created.Set, created.Enabled, created.Gate));
        var stored = (await Stored(host))!;
        Assert.True(LabSourcePin.Check(LabSourcePinService.State(stored), Pin, DateTimeOffset.UtcNow).Right);
        // Neither the answer to setting it nor the status carries the PIN, the hash or the salt.
        foreach (var text in new[] { body, await (await owner.GetAsync(Route)).Content.ReadAsStringAsync() })
        {
            Assert.DoesNotContain(Pin, text); Assert.DoesNotContain(Convert.ToBase64String(stored.Hash), text); Assert.DoesNotContain(Convert.ToBase64String(stored.Salt), text);
            Assert.DoesNotContain("hash", text, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("salt", text, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(LabSourcePinGate.Disabled, (await Read(await owner.PostAsync(Route + "/disable", null))).Gate);
        Assert.Equal(LabSourcePinGate.Open, (await Read(await owner.PostAsync(Route + "/reenable", null))).Gate);
        Assert.False((await Read(await owner.DeleteAsync(Route))).Set);
        Assert.Null(await Stored(host));
        using var gone = await owner.DeleteAsync(Route);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Fact]
    public async Task Every_change_needs_step_up_and_the_data_epoch_and_reading_needs_a_key()
    {
        using var host = new JarvisApiFactory();
        using (var owner = await Owner(host)) (await owner.PostAsJsonAsync(Route, new LabEndpoints.SetLabSourcePinRequest(Pin))).EnsureSuccessStatusCode();
        var before = (await Stored(host))!;
        var changes = new (HttpMethod Method, string Path)[] { (HttpMethod.Post, Route), (HttpMethod.Post, Route + "/disable"), (HttpMethod.Post, Route + "/reenable"), (HttpMethod.Delete, Route) };

        async Task<HttpStatusCode> Send(HttpClient client, HttpMethod method, string path)
        {
            using var request = new HttpRequestMessage(method, path);
            if (method == HttpMethod.Post && path == Route) request.Content = JsonContent.Create(new LabEndpoints.SetLabSourcePinRequest("602214"));
            using var response = await client.SendAsync(request);
            return response.StatusCode;
        }

        // The owner's Core key without step-up: refused for every change. It may read the status, as it may read the registry.
        using var plain = await Owner(host, stepUp: false);
        foreach (var (method, path) in changes) Assert.Equal(HttpStatusCode.Forbidden, await Send(plain, method, path));
        Assert.Equal(HttpStatusCode.OK, await Send(plain, HttpMethod.Get, Route));
        // Step-up without the data epoch: refused for every change.
        using var noEpoch = await Owner(host, epoch: false);
        foreach (var (method, path) in changes) Assert.Equal((HttpStatusCode)428, await Send(noEpoch, method, path));
        // No key at all.
        using var stranger = host.CreateClient();
        foreach (var (method, path) in changes) Assert.Equal(HttpStatusCode.Unauthorized, await Send(stranger, method, path));
        Assert.Equal(HttpStatusCode.Unauthorized, await Send(stranger, HttpMethod.Get, Route));

        var after = (await Stored(host))!;
        Assert.Equal((before.Revision, Convert.ToHexString(before.Hash), true), (after.Revision, Convert.ToHexString(after.Hash), after.Enabled));
    }

    [Fact]
    public async Task An_enrolled_browser_manages_the_PIN_only_with_the_PIN_scope()
    {
        using var host = new JarvisApiFactory();
        Assert.Contains(LabSourcePin.ManageScope, BrowserOwnerAccess.AllowedScopes);
        var epoch = (await host.Services.GetRequiredService<IPrivacyReader>().StatusAsync()).Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture);

        using var browser = BrowserEnrollmentTests.Browser(host, await BrowserEnrollmentTests.Enrol(host)); browser.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", epoch);
        var all = await BrowserEnrollmentTests.Elevate(browser, [.. BrowserOwnerAccess.AllowedScopes]);
        browser.DefaultRequestHeaders.Add(BrowserOwnerAccess.ElevationHeader, all.Token);
        (await browser.PostAsJsonAsync(Route, new LabEndpoints.SetLabSourcePinRequest(Pin))).EnsureSuccessStatusCode();

        // An elevation with every scope except the PIN scope (the fetch scope included) is refused.
        using var narrow = BrowserEnrollmentTests.Browser(host, await BrowserEnrollmentTests.Enrol(host)); narrow.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", epoch);
        var without = await BrowserEnrollmentTests.Elevate(narrow, [.. BrowserOwnerAccess.AllowedScopes.Where(s => s != LabSourcePin.ManageScope)]);
        narrow.DefaultRequestHeaders.Add(BrowserOwnerAccess.ElevationHeader, without.Token);
        using var refused = await narrow.PostAsJsonAsync(Route, new LabEndpoints.SetLabSourcePinRequest("602214"));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using var removal = await narrow.DeleteAsync(Route);
        Assert.Equal(HttpStatusCode.Forbidden, removal.StatusCode);
        Assert.True(LabSourcePin.Check(LabSourcePinService.State((await Stored(host))!), Pin, DateTimeOffset.UtcNow).Right);
    }
}
