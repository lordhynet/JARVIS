using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;

namespace Jarvis.Tests;

// ADR 0057 §1 through the real API: the CV Attack plan picks up to five saved claims, unmarked first, then needs work, then defended, each
// least recently marked first; every claim carries its fixed ladder (technology and measurement rungs only when the claim warrants them)
// and its mark revision; nothing is written.
public sealed class CvAttackPlanTests
{
    private const string Plan = "/api/stories/cv-attack";

    [Fact]
    public async Task The_plan_orders_claims_by_mark_and_age_with_their_ladders()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        Assert.Empty((await owner.GetFromJsonAsync<CvAttackPlan>(Plan, LifeScenarioTests.Json))!.Claims);
        async Task<Story> Story(string title, params string[] claims) =>
            await LifeScenarioTests.Post<Story>(owner, "/api/stories", new CreateStoryRequest(Guid.NewGuid(), new StoryContent(title, "Acme", "Payments") { CvClaims = claims }));
        async Task Mark(Story story, string claim, string mark, int expected) =>
            await LifeScenarioTests.Post<CvClaimStatus>(owner, $"/api/stories/{story.Id}/claims/{CvClaims.Hash(claim)}/status",
                new MarkCvClaimRequest(Guid.NewGuid(), story.Version, mark, expected));

        const string Kafka = "Moved order events to Kafka", Latency = "Cut p99 latency by 40%", Owned = "Owned the payments ledger";
        const string Queue = "Built the retry queue", Audit = "Designed the audit trail", Search = "Added search", Extra = "Ran the on-call rota";
        var a = await Story("A story", Kafka, Latency); var b = await Story("B story", Owned, Queue, Audit); var c = await Story("C story", Search, Extra);
        await Mark(a, Kafka, CvClaims.Defended, 0);
        await Mark(b, Owned, CvClaims.NeedsWork, 0);
        await Mark(b, Queue, CvClaims.NeedsWork, 0);                                                     // marked after Owned
        await Mark(c, Search, CvClaims.Defended, 0);

        var plan = (await owner.GetFromJsonAsync<CvAttackPlan>(Plan, LifeScenarioTests.Json))!;
        Assert.Equal((CvAttackLadder.Version, "cv-defence"), (plan.Version, plan.Exercise));
        // Unmarked (by story title: A's Latency, B's Audit, C's Extra), then needs work oldest first (Owned, Queue); defended ones are cut by the limit.
        Assert.Equal([Latency, Audit, Extra, Owned, Queue], plan.Claims.Select(x => x.Claim).ToArray());
        Assert.Equal(new string?[] { null, null, null, CvClaims.NeedsWork, CvClaims.NeedsWork }, plan.Claims.Select(x => x.Mark).ToArray());
        Assert.Equal((b.Id, b.Version, "B story", CvClaims.Hash(Owned), 1), (plan.Claims[3].StoryId, plan.Claims[3].StoryVersion, plan.Claims[3].StoryTitle, plan.Claims[3].ClaimHash, plan.Claims[3].MarkRevision));

        var latency = plan.Claims[0].Ladder.Select(x => x.Rung).ToArray();
        Assert.Contains("measurement", latency); Assert.DoesNotContain("technology", latency);
        Assert.Contains(plan.Claims[0].Ladder, x => x.Question.Contains("'Cut p99 latency by 40%'"));

        // A smaller session, and the defended claims once the rest are marked: least recently marked first.
        Assert.Equal(2, (await owner.GetFromJsonAsync<CvAttackPlan>($"{Plan}?limit=2", LifeScenarioTests.Json))!.Claims.Count);
        foreach (var (story, claim) in new[] { (a, Latency), (b, Audit), (c, Extra), (b, Owned), (b, Queue) }) await Mark(story, claim, CvClaims.Defended, claim is Owned or Queue ? 1 : 0);
        var later = (await owner.GetFromJsonAsync<CvAttackPlan>(Plan, LifeScenarioTests.Json))!;
        Assert.Equal([Kafka, Search, Latency, Audit, Extra], later.Claims.Select(x => x.Claim).ToArray());
        Assert.Contains("technology", later.Claims[0].Ladder.Select(x => x.Rung));                       // names Kafka

        using (var none = await owner.GetAsync($"{Plan}?limit=0")) Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        using (var many = await owner.GetAsync($"{Plan}?limit=6")) Assert.Equal(HttpStatusCode.BadRequest, many.StatusCode);
        using var anonymous = host.CreateClient();
        using var refused = await anonymous.GetAsync(Plan);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }
}
