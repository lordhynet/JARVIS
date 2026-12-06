using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0057 §1a through the real Story Bank routes: list a story's claims with marks and cards, mark a claim, make its needs-work card,
// and see an edit retire both. Owner only; a malformed claim id is a 400.
public sealed class CvClaimRouteTests
{
    private const string Kafka = "Moved payment events to Kafka, cutting lag by 40%", Pg = "Owned the PostgreSQL migration for ledgers";

    private static async Task<T> Send<T>(HttpClient c, HttpMethod method, string path, object body)
    {
        using var r = await c.SendAsync(new HttpRequestMessage(method, path) { Content = JsonContent.Create(body, options: LifeScenarioTests.Json) });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<T>(LifeScenarioTests.Json))!;
    }

    [Fact]
    public async Task The_owner_marks_claims_makes_a_card_and_an_edit_retires_both()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var content = new StoryContent("Payments", "Acme", "Ledger") { CvClaims = [Kafka, Pg, " Owned the  PostgreSQL migration for ledgers"] };
        var story = await Send<Story>(owner, HttpMethod.Post, "/api/stories", new CreateStoryRequest(Guid.NewGuid(), content));
        var claims = (await owner.GetFromJsonAsync<CvClaimView[]>($"/api/stories/{story.Id}/claims", LifeScenarioTests.Json))!;
        Assert.Equal([Kafka, Pg], claims.Select(c => c.Text).ToArray());                                     // identical claims listed once
        var kafka = claims[0].Hash;
        Assert.Equal(CvClaims.Hash(Kafka), kafka);

        await Send<CvClaimStatus>(owner, HttpMethod.Post, $"/api/stories/{story.Id}/claims/{kafka}/status", new MarkCvClaimRequest(Guid.NewGuid(), 1, CvClaims.NeedsWork));
        var card = await Send<LearningItem>(owner, HttpMethod.Post, $"/api/stories/{story.Id}/claims/{kafka}/card", new CvClaimCardRequest(Guid.NewGuid(), 1));
        var marked = (await owner.GetFromJsonAsync<CvClaimView[]>($"/api/stories/{story.Id}/claims", LifeScenarioTests.Json))!.Single(c => c.Hash == kafka);
        Assert.Equal((CvClaims.NeedsWork, card.Id, 1), (marked.Mark, marked.CardId, marked.MarkRevision));
        using (var stale = await owner.PostAsJsonAsync($"/api/stories/{story.Id}/claims/{kafka}/status", new MarkCvClaimRequest(Guid.NewGuid(), 1, CvClaims.Defended), LifeScenarioTests.Json))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);                                            // must send the shown revision
        await Send<CvClaimStatus>(owner, HttpMethod.Post, $"/api/stories/{story.Id}/claims/{kafka}/status", new MarkCvClaimRequest(Guid.NewGuid(), 1, CvClaims.NeedsWork, marked.MarkRevision));

        await Send<Story>(owner, HttpMethod.Put, $"/api/stories/{story.Id}", new UpdateStoryRequest(1, content with { CvClaims = [Kafka + " (about)", Pg] }));
        var after = (await owner.GetFromJsonAsync<CvClaimView[]>($"/api/stories/{story.Id}/claims", LifeScenarioTests.Json))!;
        Assert.DoesNotContain(after, c => c.Hash == kafka);
        Assert.All(after, c => Assert.Null(c.CardId));
        Assert.False(await host.Services.GetRequiredService<Jarvis.Orchestrator.Runtime.IRuntimeStore>().ReadAsync(s => s.Learning.ContainsKey(card.Id)));   // the card is gone

        // ADR 0057 §1a: a CV Attack answer carries its claim's key; editing that claim retires the answer, and the other claim's answer stays.
        var session = await LifeScenarioTests.Post<ConversationSession>(owner, "/api/sessions", new CreateSessionRequest(ActivityType.MockInterview, "CV Attack", null));
        var v2 = (await owner.GetFromJsonAsync<Story>($"/api/stories/{story.Id}", LifeScenarioTests.Json))!;
        var defence = CoachingCatalog.Get(CvAttackPlanner.Exercise);
        async Task<CoachingAttemptView> Answer(int claimIndex, string text) => await Send<CoachingAttemptView>(owner, HttpMethod.Post, "/api/coaching/attempts",
            new SaveCoachingAnswerRequest(Guid.NewGuid(), session.Id, defence.Id, defence.Version, text, story.Id, v2.Version, claimIndex));
        var aboutKafka = await Answer(0, "I chose Kafka for ordered replay; I measured lag with consumer offsets.");
        var aboutPg = await Answer(1, "I planned the PostgreSQL cut-over and the rollback.");
        Assert.Equal((CvClaims.Hash(Kafka + " (about)"), CvClaims.Hash(Pg)), (aboutKafka.Attempt.CvClaimHash, aboutPg.Attempt.CvClaimHash));
        var general = await Send<CoachingAttemptView>(owner, HttpMethod.Post, "/api/coaching/attempts",
            new SaveCoachingAnswerRequest(Guid.NewGuid(), session.Id, "story-60", CoachingCatalog.Get("story-60").Version, "A general answer about the ledger.", story.Id, v2.Version));
        Assert.Null(general.Attempt.CvClaimHash);                                                           // only cv-defence answers carry a claim
        await Send<Story>(owner, HttpMethod.Put, $"/api/stories/{story.Id}", new UpdateStoryRequest(v2.Version, content with { CvClaims = ["Moved payment events to Kafka", Pg] }));
        var attempts = await host.Services.GetRequiredService<Jarvis.Orchestrator.Runtime.IRuntimeStore>().ReadAsync(s => s.CoachingAttempts.Values.ToDictionary(a => a.Id));
        Assert.NotNull(attempts[aboutKafka.Attempt.Id].DeletedAt); Assert.Empty(attempts[aboutKafka.Attempt.Id].Answers);   // its claim changed: retired
        Assert.Null(attempts[aboutPg.Attempt.Id].DeletedAt);                                                 // the other claim kept its answer
        Assert.Null(attempts[general.Attempt.Id].DeletedAt);

        using var bad = await owner.PostAsJsonAsync($"/api/stories/{story.Id}/claims/not-a-hash/status", new MarkCvClaimRequest(Guid.NewGuid(), 2, CvClaims.Defended), LifeScenarioTests.Json);
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        using var missing = await owner.GetAsync($"/api/stories/{Guid.NewGuid()}/claims");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var anonymous = host.CreateClient();
        using var refused = await anonymous.GetAsync($"/api/stories/{story.Id}/claims");
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }
}
