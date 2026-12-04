using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0053 slice 2a: the recall routes over the merged read models. Owner only and read-only; nothing is written.
public sealed class LabRecallRouteTests
{
    private const string Recall = LabEndpoints.Prefix + "/recall";
    private static readonly LabProvenance Lab = new(Guid.NewGuid(), "Google SRE book", "Google", "CC BY-NC-ND 4.0", true);

    private static async Task Seed(JarvisApiFactory host, params LearningItem[] cards) =>
        await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s => { foreach (var c in cards) s.Learning[c.Id] = c; return true; });

    private static LearningItem Card(LearningDomain topic, DateTimeOffset due, bool lab = true) =>
        new(Guid.NewGuid(), topic, "Why blameless?", "So people report problems.", 1, 5, due, due, LabProvenance: lab ? Lab : null);

    [Fact]
    public async Task The_owner_gets_due_lab_cards_sized_to_the_session_and_the_evidence_as_counts()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var past = DateTimeOffset.UtcNow.AddDays(-1);
        var due = Card(LearningDomain.Databases, past); var later = Card(LearningDomain.Databases, DateTimeOffset.UtcNow.AddDays(3));
        var plain = Card(LearningDomain.Databases, past, lab: false);
        await Seed(host, due, later, plain);
        var view = (await owner.GetFromJsonAsync<LabRecallQueueView>(Recall + "?minutes=15", LifeScenarioTests.Json))!;
        Assert.Equal((15, false), (view.Minutes, view.PlanSaved));
        Assert.Equal([due.Id], view.Cards.Select(c => c.Id));
        Assert.Equal([LearningDomain.Databases], view.Order);
        Assert.Equal(30, (await owner.GetFromJsonAsync<LabRecallQueueView>(Recall, LifeScenarioTests.Json))!.Minutes);   // default
        var evidence = (await owner.GetFromJsonAsync<LabTopicEvidence[]>(Recall + "/evidence", LifeScenarioTests.Json))!;
        var topic = Assert.Single(evidence);
        Assert.Equal((LearningDomain.Databases, 2, true), (topic.Topic, topic.Cards, topic.TooFewToSay));
        Assert.DoesNotContain("percent", (await owner.GetStringAsync(Recall + "/evidence")).ToLowerInvariant());
    }

    [Fact]
    public async Task An_unsupported_session_length_is_refused_and_nothing_is_written()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var before = await host.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => (s.Learning.Count, s.Reviews.Count));
        using var response = await owner.GetAsync(Recall + "?minutes=45");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(before, await host.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => (s.Learning.Count, s.Reviews.Count)));
    }

    [Fact]
    public async Task Without_the_owner_key_the_routes_are_refused()
    {
        using var host = new JarvisApiFactory(); using var anonymous = host.CreateClient();
        foreach (var path in new[] { Recall, Recall + "/evidence" })
        {
            using var response = await anonymous.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }
}
