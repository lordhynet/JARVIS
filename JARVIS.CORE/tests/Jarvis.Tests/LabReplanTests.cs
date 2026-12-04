using System.Net;
using System.Net.Http.Json;
using Jarvis.Api.Endpoints;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0053 slice 2c: replanning through the real routes. Each replan appends one revision bound to its request; a stale base or a reused
// request id with different input is a 409; the saved pins and skips shape the plan read and the recall queue.
public sealed class LabReplanTests
{
    private const string Plan = LabEndpoints.Prefix + "/recall/plan";
    private static readonly LabProvenance Lab = new(Guid.NewGuid(), "Google SRE book", "Google", "CC BY-NC-ND 4.0", true);

    private static async Task<(JarvisApiFactory Host, HttpClient Owner)> Build()
    {
        var host = new JarvisApiFactory(); var owner = host.CreateAuthorisedClient(); var past = DateTimeOffset.UtcNow.AddDays(-1);
        await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s =>
        {
            foreach (var topic in new[] { LearningDomain.Databases, LearningDomain.SystemDesign, LearningDomain.ProductionDevOps })
            {
                var card = new LearningItem(Guid.NewGuid(), topic, "Q", "A", 1, 5, past, past, LabProvenance: Lab); s.Learning[card.Id] = card;
            }
            return true;
        });
        return (host, owner);
    }

    private static async Task<HttpStatusCode> Status(HttpClient c, object body) { using var r = await c.PostAsJsonAsync(Plan, body); return r.StatusCode; }
    private static async Task<LabPlanRevisionRecord> Replan(HttpClient c, LabPlanRequest body)
    {
        using var r = await c.PostAsJsonAsync(Plan, body); Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<LabPlanRevisionRecord>(LifeScenarioTests.Json))!;
    }

    [Fact]
    public async Task Replanning_appends_revisions_and_the_saved_pins_and_skips_shape_the_plan_and_the_queue()
    {
        var (host, owner) = await Build(); using var _ = host; using var __ = owner;
        var before = (await owner.GetFromJsonAsync<LabPlanView>(Plan, LifeScenarioTests.Json))!;
        Assert.Equal((false, null as LabPlanRevisionRecord), (before.Saved, before.Latest));
        Assert.False((await owner.GetFromJsonAsync<LabRecallQueueView>(LabEndpoints.Prefix + "/recall", LifeScenarioTests.Json))!.PlanSaved);

        var request = new LabPlanRequest(Guid.NewGuid(), 0, [LearningDomain.SystemDesign], [LearningDomain.ProductionDevOps]);
        var first = await Replan(owner, request);
        Assert.Equal(1, first.Revision);
        Assert.Equal([LearningDomain.SystemDesign, LearningDomain.Databases], first.Order);
        Assert.Equal(1, (await Replan(owner, request)).Revision);                                         // a replay returns the same revision

        var plan = (await owner.GetFromJsonAsync<LabPlanView>(Plan, LifeScenarioTests.Json))!;
        Assert.Equal((true, 1), (plan.Saved, plan.Latest!.Revision));
        Assert.Equal([LearningDomain.SystemDesign, LearningDomain.Databases], plan.Order);
        Assert.Single(plan.History);
        var queue = (await owner.GetFromJsonAsync<LabRecallQueueView>(LabEndpoints.Prefix + "/recall?minutes=15", LifeScenarioTests.Json))!;
        Assert.True(queue.PlanSaved);
        Assert.Equal([LearningDomain.SystemDesign, LearningDomain.Databases], queue.Cards.Select(c => c.Domain));   // skipped topic left out

        var second = await Replan(owner, new(Guid.NewGuid(), 1, [], []));
        Assert.Equal(2, second.Revision); Assert.Equal(3, second.Order.Count);
        Assert.Equal(2, (await owner.GetFromJsonAsync<LabPlanView>(Plan, LifeScenarioTests.Json))!.History.Count);
        Assert.Equal(1, (await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow)).LabPlanRevisions!.Count(r => r.Revision == 1));
    }

    [Fact]
    public async Task Stale_bases_reused_request_ids_and_malformed_requests_are_refused_with_no_revision()
    {
        var (host, owner) = await Build(); using var _ = host; using var __ = owner;
        var request = new LabPlanRequest(Guid.NewGuid(), 0, [LearningDomain.Databases], []);
        await Replan(owner, request);
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner, new LabPlanRequest(Guid.NewGuid(), 0, [], [])));                 // stale base
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner, request with { Pins = [LearningDomain.SystemDesign] }));         // same id, other input
        Assert.Equal(HttpStatusCode.BadRequest, await Status(owner, new LabPlanRequest(Guid.NewGuid(), 1, [LearningDomain.Databases], [LearningDomain.Databases])));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(owner, new LabPlanRequest(Guid.NewGuid(), 1, [LearningDomain.Databases, LearningDomain.Databases], [])));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(owner, new LabPlanRequest(Guid.Empty, 1, [], [])));
        Assert.Single((await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow)).LabPlanRevisions!);
    }
}
