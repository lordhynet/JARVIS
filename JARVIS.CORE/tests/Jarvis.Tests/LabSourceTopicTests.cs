using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0049 owner answer 2: each source has a practice topic, set once by the owner as a source action. Setting it keeps the
// registry state (ADR4950-L1: an approved source stays approved), is refused on an excluded source, is recorded as a change, is
// kept by every other action, and is part of what a phone PIN challenge is bound to.
public sealed class LabSourceTopicTests
{
    private static readonly LabActor Owner = new(true, null, null);
    private const string Book = "google-sre-book";

    private static LabSourceService Service(JarvisApiFactory host) => new(host.Services.GetRequiredService<ICoreTransaction>(),
        host.Services.GetRequiredService<IPrivacyStore>(), TimeProvider.System);

    private static async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

    [Fact]
    public async Task Setting_the_topic_keeps_an_approved_source_approved_and_other_actions_keep_the_topic()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        Assert.All(await service.ListAsync(Owner), x => Assert.Null(x.PracticeDomain));                  // unset until the owner sets it
        await service.ApplyAsync(Owner, Book, new(LabSourceAction.Approve, 1));
        var set = await service.ApplyAsync(Owner, Book, new(LabSourceAction.SetPracticeTopic, 2, PracticeDomain: LearningDomain.ProductionDevOps));
        Assert.Equal((SourceState.Approved, 3L, LearningDomain.ProductionDevOps, true), (set.State, set.Revision, set.PracticeDomain!.Value, set.MayFetch));
        Assert.Equal(LearningDomain.ProductionDevOps, (await service.ListAsync(Owner)).Single(x => x.Key == Book).PracticeDomain);

        // LTOP-L1: the same topic again is refused and writes nothing.
        var same = await Assert.ThrowsAsync<DomainException>(() =>
            service.ApplyAsync(Owner, Book, new(LabSourceAction.SetPracticeTopic, 3, PracticeDomain: LearningDomain.ProductionDevOps)));
        Assert.Equal((409, "Nothing would change."), (same.StatusCode, same.Message));
        Assert.Equal(3L, (await service.ListAsync(Owner)).Single(x => x.Key == Book).Revision);
        // Changing it again, then other actions, keep the latest topic.
        await service.ApplyAsync(Owner, Book, new(LabSourceAction.SetPracticeTopic, 3, PracticeDomain: LearningDomain.SystemDesign));
        var paused = await service.ApplyAsync(Owner, Book, new(LabSourceAction.Pause, 4));
        Assert.Equal((SourceState.Paused, LearningDomain.SystemDesign), (paused.State, paused.PracticeDomain!.Value));
        var restored = await service.ApplyAsync(Owner, Book, new(LabSourceAction.RestoreToProposed, 5));
        Assert.Equal(LearningDomain.SystemDesign, restored.PracticeDomain);

        // Each topic change is one change row, with the state unchanged.
        var export = await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow);
        var changes = export.LabSourceChanges!.Where(x => x.Key == Book && x.Action == "SetPracticeTopic").ToList();
        Assert.Equal(2, changes.Count);
        Assert.All(changes, c => Assert.Equal(c.FromState, c.ToState));
        Assert.Equal(LearningDomain.SystemDesign, export.LabSources!.Single(x => x.Key == Book).PracticeDomain);
    }

    [Fact]
    public async Task An_excluded_source_is_refused_and_a_missing_or_unknown_topic_is_a_bad_request()
    {
        using var host = new JarvisApiFactory(); var service = Service(host);
        await service.ListAsync(Owner);
        Assert.Equal(400, await Status(() => service.ApplyAsync(Owner, Book, new(LabSourceAction.SetPracticeTopic, 1))));
        Assert.Equal(400, await Status(() => service.ApplyAsync(Owner, Book, new(LabSourceAction.SetPracticeTopic, 1, PracticeDomain: (LearningDomain)999))));
        await service.ApplyAsync(Owner, Book, new(LabSourceAction.Exclude, 1));
        var refused = await Assert.ThrowsAsync<DomainException>(() =>
            service.ApplyAsync(Owner, Book, new(LabSourceAction.SetPracticeTopic, 2, PracticeDomain: LearningDomain.ProductionDevOps)));
        Assert.Equal((409, "An excluded source can't be given a practice topic."), (refused.StatusCode, refused.Message));
        Assert.Null((await service.ListAsync(Owner)).Single(x => x.Key == Book).PracticeDomain);
    }

    [Fact]
    public void A_phone_challenge_is_bound_to_the_topic()
    {
        var a = LabSourceService.TargetOf(Book, new(LabSourceAction.SetPracticeTopic, 3, PracticeDomain: LearningDomain.ProductionDevOps));
        var b = LabSourceService.TargetOf(Book, new(LabSourceAction.SetPracticeTopic, 3, PracticeDomain: LearningDomain.SystemDesign));
        Assert.Equal(("SetPracticeTopic", 3L), (a.Action, a.BaseRevision));
        Assert.NotEqual("", a.PayloadHash);
        Assert.NotEqual(a.PayloadHash, b.PayloadHash);
        Assert.Equal(a, LabSourceService.TargetOf(Book, new(LabSourceAction.SetPracticeTopic, 3, PracticeDomain: LearningDomain.ProductionDevOps)));
    }

    [Fact]
    public void Action_values_are_appended()
    {
        Assert.Equal((6, 7), ((int)LabSourceAction.RestoreToProposed, (int)LabSourceAction.SetPracticeTopic));
    }

    [Fact]
    public async Task The_browser_route_sets_the_topic_with_the_epoch()
    {
        using var host = new JarvisApiFactory();
        using var owner = host.CreateClient();
        owner.DefaultRequestHeaders.Add("X-Jarvis-Key", JarvisApiFactory.TestKey);
        (await owner.GetAsync(LabEndpoints.Prefix + "/sources")).EnsureSuccessStatusCode();
        const string actions = LabEndpoints.Prefix + "/sources/google-sre-book/actions";
        var body = new { action = "SetPracticeTopic", baseRevision = 1, practiceDomain = "ProductionDevOps" };
        Assert.Equal((HttpStatusCode)428, (await owner.PostAsJsonAsync(actions, body)).StatusCode);   // no epoch
        var status = await host.Services.GetRequiredService<IPrivacyReader>().StatusAsync();
        owner.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var response = await owner.PostAsJsonAsync(actions, body);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var view = await response.Content.ReadFromJsonAsync<LabSourceView>(LifeScenarioTests.Json);
        Assert.Equal((SourceState.Proposed, LearningDomain.ProductionDevOps), (view!.State, view.PracticeDomain!.Value));
    }
}
