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
        owner.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", await Epoch(host));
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

    private static async Task<string> Epoch(JarvisApiFactory host) =>
        (await host.Services.GetRequiredService<IPrivacyReader>().StatusAsync()).Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture);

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

    // E205-1: a replan needs the data epoch the client saw. Missing is 428, malformed or stale is refused, and a request kept from before
    // an erasure is refused after the reopen and writes nothing, while a fresh one at the current epoch succeeds.
    [Fact]
    public async Task A_replan_needs_the_current_data_epoch_and_a_pre_erasure_request_is_refused_after_reopen()
    {
        var (host, owner) = await Build(); using var _ = host; using var __ = owner;
        using var headerless = host.CreateAuthorisedClient();
        Assert.Equal((HttpStatusCode)428, await Status(headerless, new LabPlanRequest(Guid.NewGuid(), 0, [], [])));
        using var malformed = host.CreateAuthorisedClient(); malformed.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", "not-a-number");
        Assert.True(await Status(malformed, new LabPlanRequest(Guid.NewGuid(), 0, [], [])) is HttpStatusCode.BadRequest or HttpStatusCode.Conflict);
        Assert.Null((await host.Services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow)).LabPlanRevisions);

        var kept = new LabPlanRequest(Guid.NewGuid(), 0, [LearningDomain.Databases], []);                  // captured with the old epoch
        var privacy = host.Services.GetRequiredService<IPrivacyStore>();
        var status = await privacy.StatusAsync();
        var erased = await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        await privacy.ReopenAsync(new(erased.Revision, PrivacyData.ReopenPhrase), new string('b', 64));
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner, kept));                                // the old epoch header is stale
        Assert.Null((await privacy.ExportAsync(DateTimeOffset.UtcNow)).LabPlanRevisions);              // nothing written

        using var fresh = host.CreateAuthorisedClient(); fresh.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", await Epoch(host));
        Assert.Equal(1, (await Replan(fresh, new LabPlanRequest(Guid.NewGuid(), 0, [], []))).Revision);
    }
}
