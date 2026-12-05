using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;
using Jarvis.Orchestrator.Interviews;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0056 slice 3c: owner-confirmed links from a remembered question to stories and CV claims, each bound to the story's version when
// confirmed. A link isn't content (the question version stays); the comparison shows it current until the story changes, then stale; a
// confirmed story link clears the no-linked-story pre-mark; a deleted question's links are redacted. Memory through the API, and PostgreSQL.
public sealed class InterviewLinkTests
{
    private const string Interviews = "/api/interviews";
    private const string Claim = "Built an idempotent payments retry queue";

    private static async Task<HttpClient> Owner(IServiceProvider services, HttpClient owner)
    {
        var status = await services.GetRequiredService<IPrivacyReader>().StatusAsync();
        owner.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return owner;
    }
    private static async Task<T> Put<T>(HttpClient c, string path, object body)
    {
        using var r = await c.PutAsJsonAsync(path, body, LifeScenarioTests.Json);
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<T>(LifeScenarioTests.Json))!;
    }
    private static async Task<HttpStatusCode> Status(Task<HttpResponseMessage> call) { using var r = await call; return r.StatusCode; }

    internal static async Task Exercise(IServiceProvider services, HttpClient client)
    {
        var owner = await Owner(services, client);
        var story = await LifeScenarioTests.Post<Story>(owner, "/api/stories", new CreateStoryRequest(Guid.NewGuid(),
            new StoryContent("Payments retry queue", "Acme", "Payments") { CvClaims = [Claim] }));
        var record = await LifeScenarioTests.Post<InterviewRecord>(owner, Interviews, new CreateInterviewRecordRequest(Guid.NewGuid(), "Beta", "Engineer", new DateOnly(2026, 12, 4), "technical"));
        var q = Guid.NewGuid();
        var view = await Put<InterviewRecordView>(owner, $"{Interviews}/{record.Id}/questions/{q}", new SaveInterviewQuestionRequest(1, "Duplicate payments?", "I added idempotency keys to the retry queue and cut duplicates to 0."));
        var before = (await owner.GetFromJsonAsync<InterviewComparisonView>($"{Interviews}/{record.Id}/comparison", LifeScenarioTests.Json))!.Questions[0];
        Assert.Contains(DebriefPremarks.NoStory, before.PreMark!.Reasons);

        // Confirm the story and its claim: bound to the story's current version; the question version stays; the record moves on.
        var hash = CvClaims.Hash(Claim);
        view = await Put<InterviewRecordView>(owner, $"{Interviews}/{record.Id}/questions/{q}/links", new LinkInterviewQuestionRequest(view.Record.Revision,
            [new(InterviewRecords.LinkStory, story.Id), new(InterviewRecords.LinkClaim, story.Id, hash)]));
        var linked = view.Questions.Single();
        Assert.Equal(1, linked.Version);
        Assert.Equal([(InterviewRecords.LinkStory, story.Id, story.Version, (string?)null), (InterviewRecords.LinkClaim, story.Id, story.Version, hash)],
            linked.Links!.Select(l => (l.Kind, l.StoryId, l.StoryVersion, l.ClaimHash)).ToArray());
        var compared = (await owner.GetFromJsonAsync<InterviewComparisonView>($"{Interviews}/{record.Id}/comparison", LifeScenarioTests.Json))!.Questions[0];
        Assert.All(compared.Links!, l => Assert.True(l.Current));
        Assert.DoesNotContain(DebriefPremarks.NoStory, compared.PreMark!.Reasons);                       // a confirmed link counts

        // Refusals: a stale record revision, an unknown story, a claim not in the story, a duplicate.
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PutAsJsonAsync($"{Interviews}/{record.Id}/questions/{q}/links",
            new LinkInterviewQuestionRequest(1, [new(InterviewRecords.LinkStory, story.Id)]), LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.NotFound, await Status(owner.PutAsJsonAsync($"{Interviews}/{record.Id}/questions/{q}/links",
            new LinkInterviewQuestionRequest(view.Record.Revision, [new(InterviewRecords.LinkStory, Guid.NewGuid())]), LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PutAsJsonAsync($"{Interviews}/{record.Id}/questions/{q}/links",
            new LinkInterviewQuestionRequest(view.Record.Revision, [new(InterviewRecords.LinkClaim, story.Id, CvClaims.Hash("Not in the story"))]), LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(owner.PutAsJsonAsync($"{Interviews}/{record.Id}/questions/{q}/links",
            new LinkInterviewQuestionRequest(view.Record.Revision, [new(InterviewRecords.LinkStory, story.Id), new(InterviewRecords.LinkStory, story.Id)]), LifeScenarioTests.Json)));

        // The story changes (its claim edited): both links become stale, never silently rebound.
        using (var edit = await owner.PutAsJsonAsync($"/api/stories/{story.Id}", new UpdateStoryRequest(story.Version,
            story.Content with { CvClaims = ["Built a payments retry queue"] }), LifeScenarioTests.Json)) Assert.True(edit.IsSuccessStatusCode);
        var stale = (await owner.GetFromJsonAsync<InterviewComparisonView>($"{Interviews}/{record.Id}/comparison", LifeScenarioTests.Json))!.Questions[0];
        Assert.All(stale.Links!, l => Assert.False(l.Current));
        Assert.All(stale.Links!, l => Assert.Equal(story.Version, l.Link.StoryVersion));

        // Clearing with an empty list removes them; deleting the question redacts any links it had.
        view = await Put<InterviewRecordView>(owner, $"{Interviews}/{record.Id}/questions/{q}/links", new LinkInterviewQuestionRequest(view.Record.Revision, []));
        Assert.Null(view.Questions.Single().Links);
        view = await Put<InterviewRecordView>(owner, $"{Interviews}/{record.Id}/questions/{q}/links", new LinkInterviewQuestionRequest(view.Record.Revision,
            [new(InterviewRecords.LinkStory, story.Id)]));
        using (await owner.DeleteAsync($"{Interviews}/{record.Id}/questions/{q}")) { }
        var stored = await services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ListInterviewQuestionsAsync(InterviewRecords.OwnerScope, record.Id));
        Assert.Null(stored.Single().Links);
    }

    [Fact]
    public async Task Links_are_bound_to_the_story_version_in_memory()
    {
        using var host = new JarvisApiFactory(); using var client = host.CreateAuthorisedClient();
        await Exercise(host.Services, client);
    }

    [Fact]
    public void Links_are_validated()
    {
        var q = new InterviewQuestion(InterviewRecords.OwnerScope, Guid.NewGuid(), Guid.NewGuid(), 1, 0, "Q", null, null, null, null, false, DateTimeOffset.UtcNow);
        static int Status(Action a) => Assert.Throws<DomainException>(a).StatusCode;
        var story = Guid.NewGuid();
        Assert.Equal(400, Status(() => InterviewRecords.Validate(q with { Links = [new("song", story, 1)] })));
        Assert.Equal(400, Status(() => InterviewRecords.Validate(q with { Links = [new(InterviewRecords.LinkClaim, story, 1)] })));              // a claim needs its hash
        Assert.Equal(400, Status(() => InterviewRecords.Validate(q with { Links = [new(InterviewRecords.LinkStory, story, 1, CvClaims.Hash("x"))] })));
        Assert.Equal(400, Status(() => InterviewRecords.Validate(q with { Links = [new(InterviewRecords.LinkStory, story, 0)] })));
        Assert.Equal(400, Status(() => InterviewRecords.Validate(q with { Links = Enumerable.Range(0, 11).Select(_ => new InterviewLink(InterviewRecords.LinkStory, Guid.NewGuid(), 1)).ToArray() })));
        Assert.Equal(1, InterviewRecords.Revise(q, q with { Links = [new(InterviewRecords.LinkStory, story, 2)] }, DateTimeOffset.UtcNow).Version);   // not content
    }
}

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Interview_links_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString); using var client = host.AuthorisedClient();
        await InterviewLinkTests.Exercise(host.Services, client);
    }
}
