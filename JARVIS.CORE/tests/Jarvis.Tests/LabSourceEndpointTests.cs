using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0045 browser controls: owner-only routes over the registry service, with the data epoch on changes.
public sealed class LabSourceEndpointTests
{
    private const string Sources = LabEndpoints.Prefix + "/sources";

    private static async Task<HttpClient> Owner(JarvisApiFactory host)
    {
        var owner = host.CreateAuthorisedClient();
        var status = await host.Services.GetRequiredService<IPrivacyReader>().StatusAsync();
        owner.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return owner;
    }

    [Fact]
    public async Task The_owner_lists_approves_and_adds_sources_over_http()
    {
        using var host = new JarvisApiFactory(); using var owner = await Owner(host);
        var listed = (await owner.GetFromJsonAsync<LabSourceView[]>(Sources, LifeScenarioTests.Json))!;
        Assert.Equal(SourceRegistrySeed.Entries.Count, listed.Length);
        Assert.All(listed, x => Assert.Equal(SourceState.Proposed, x.State));

        using var approve = await owner.PostAsJsonAsync($"{Sources}/google-sre-book/actions", new LabSourceCommand(LabSourceAction.Approve, 1), LifeScenarioTests.Json);
        approve.EnsureSuccessStatusCode();
        var approved = (await approve.Content.ReadFromJsonAsync<LabSourceView>(LifeScenarioTests.Json))!;
        Assert.Equal((SourceState.Approved, 2L, true), (approved.State, approved.Revision, approved.MayFetch));

        using var stale = await owner.PostAsJsonAsync($"{Sources}/google-sre-book/actions", new LabSourceCommand(LabSourceAction.Pause, 1), LifeScenarioTests.Json);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var missing = await owner.PostAsJsonAsync($"{Sources}/nope/actions", new LabSourceCommand(LabSourceAction.Pause, 1), LifeScenarioTests.Json);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        using var added = await owner.PostAsJsonAsync(Sources, new LabEndpoints.AddLabSourceRequest("example-docs", "Example docs",
            "https://docs.example.org/", SourceOperation.Link | SourceOperation.Excerpt), LifeScenarioTests.Json);
        added.EnsureSuccessStatusCode();
        Assert.Equal(SourceState.Proposed, (await added.Content.ReadFromJsonAsync<LabSourceView>(LifeScenarioTests.Json))!.State);
        using var badRoot = await owner.PostAsJsonAsync(Sources, new LabEndpoints.AddLabSourceRequest("bad", "Bad", "not a url", SourceOperation.Link), LifeScenarioTests.Json);
        Assert.Equal(HttpStatusCode.BadRequest, badRoot.StatusCode);
    }

    [Fact]
    public async Task Changes_need_the_data_epoch_and_strangers_get_nothing()
    {
        using var host = new JarvisApiFactory();
        using var noEpoch = host.CreateAuthorisedClient();
        using var refused = await noEpoch.PostAsJsonAsync($"{Sources}/google-sre-book/actions", new LabSourceCommand(LabSourceAction.Approve, 1), LifeScenarioTests.Json);
        Assert.Equal((HttpStatusCode)428, refused.StatusCode);
        using var stranger = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.GetAsync(Sources)).StatusCode);
        // Nothing was approved by the refused request.
        using var owner = await Owner(host);
        var book = (await owner.GetFromJsonAsync<LabSourceView[]>(Sources, LifeScenarioTests.Json))!.Single(x => x.Key == "google-sre-book");
        Assert.Equal(SourceState.Proposed, book.State);
    }
}
