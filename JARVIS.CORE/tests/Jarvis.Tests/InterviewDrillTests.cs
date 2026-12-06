using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Intelligence;
using Jarvis.Orchestrator.Interviews;
using Jarvis.Orchestrator.Recordings;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0056 slice 4: drills from weak questions. The owner approves a private card for a question they marked weak, at the record revision
// and question version shown. The card holds only the neutral text and the identity (record, question, approved version), is private to
// the classifier and so left out of general context, and is due through the scheduler. A replay returns the same card; an unmarked question,
// a stale revision or version is refused. Editing the question's text retires the card (nothing is rebound) and the new version can be
// approved as a new card; a reorder changes nothing. Deleting the question removes its card. Memory through the API, and PostgreSQL.
public sealed class InterviewDrillTests
{
    private const string Interviews = "/api/interviews";
    private const string Sentinel = "Zephyrine Logistics";

    private static async Task<T> Send<T>(HttpClient c, HttpMethod method, string path, object body)
    {
        using var r = await c.SendAsync(new HttpRequestMessage(method, path) { Content = JsonContent.Create(body, options: LifeScenarioTests.Json) });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<T>(LifeScenarioTests.Json))!;
    }
    private static async Task<HttpStatusCode> Status(HttpClient c, string path, object body)
    {
        using var r = await c.PostAsJsonAsync(path, body, LifeScenarioTests.Json); return r.StatusCode;
    }

    internal static async Task Exercise(IServiceProvider services, HttpClient client)
    {
        var status = await services.GetRequiredService<IPrivacyReader>().StatusAsync();
        client.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var store = services.GetRequiredService<IRuntimeStore>();
        var record = await LifeScenarioTests.Post<InterviewRecord>(client, Interviews, new CreateInterviewRecordRequest(Guid.NewGuid(), Sentinel, "Engineer", new DateOnly(2026, 12, 4), "technical"));
        var q = Guid.NewGuid(); var other = Guid.NewGuid();
        var view = await Send<InterviewRecordView>(client, HttpMethod.Put, $"{Interviews}/{record.Id}/questions/{q}",
            new SaveInterviewQuestionRequest(1, $"How did {Sentinel} handle the rate limiter?", "We used a token bucket."));
        view = await Send<InterviewRecordView>(client, HttpMethod.Put, $"{Interviews}/{record.Id}/questions/{other}", new SaveInterviewQuestionRequest(view.Record.Revision, "Why Postgres?", null));
        var drill = $"{Interviews}/{record.Id}/questions/{q}/drill";

        // Not marked weak yet: refused. Marked weak: approved at the revision and version shown.
        Assert.Equal(HttpStatusCode.Conflict, await Status(client, drill, new ApproveInterviewDrillRequest(view.Record.Revision, 1)));
        view = await Send<InterviewRecordView>(client, HttpMethod.Put, $"{Interviews}/{record.Id}/questions/{q}/mark", new MarkInterviewQuestionRequest(view.Record.Revision, "weak"));
        Assert.Equal(HttpStatusCode.Conflict, await Status(client, drill, new ApproveInterviewDrillRequest(view.Record.Revision - 1, 1)));   // stale revision
        Assert.Equal(HttpStatusCode.Conflict, await Status(client, drill, new ApproveInterviewDrillRequest(view.Record.Revision, 2)));      // not that version
        Assert.Equal(HttpStatusCode.NotFound, await Status(client, $"{Interviews}/{record.Id}/questions/{Guid.NewGuid()}/drill", new ApproveInterviewDrillRequest(view.Record.Revision, 1)));
        var approved = await Send<InterviewDrillResult>(client, HttpMethod.Post, drill, new ApproveInterviewDrillRequest(view.Record.Revision, 1));
        Assert.True(approved.Interview.Questions.Single(x => x.Id == q).Drill);
        Assert.Equal(view.Record.Revision + 1, approved.Interview.Record.Revision);
        Assert.Equal(approved.CardId, (await Send<InterviewDrillResult>(client, HttpMethod.Post, drill, new ApproveInterviewDrillRequest(view.Record.Revision, 1))).CardId);   // replay

        // The card: neutral text and the identity only; private to the classifier, so general context leaves it out; due now.
        var card = await store.ReadAsync(s => s.Learning[approved.CardId]);
        Assert.Equal((InterviewRecordService.DrillPrompt, InterviewRecordService.DrillAnswerNoStory), (card.Prompt, card.Answer));   // no linked story: suggests one
        Assert.Equal((record.Id, q, 1), (card.InterviewRecordId!.Value, card.InterviewQuestionId!.Value, card.InterviewQuestionVersion!.Value));
        Assert.Null(card.SourceRecordingId);
        Assert.True(RecordedPracticePrivacy.PrivateCard(card));
        Assert.DoesNotContain(Sentinel, System.Text.Json.JsonSerializer.Serialize(card, LifeScenarioTests.Json));
        Assert.DoesNotContain("token bucket", System.Text.Json.JsonSerializer.Serialize(card, LifeScenarioTests.Json));
        var cards = await store.ReadAsync(s => s.Learning.Values.ToArray());
        Assert.DoesNotContain(ContextSelector.Select([], cards, "rate limiter token bucket", DateTimeOffset.UtcNow.AddDays(1), maxCards: 10).Due, c => c.Id == approved.CardId);
        Assert.True(card.DueAt <= DateTimeOffset.UtcNow);

        // A reorder keeps the version and the card.
        view = await Send<InterviewRecordView>(client, HttpMethod.Put, $"{Interviews}/{record.Id}/questions/{q}",
            new SaveInterviewQuestionRequest(approved.Interview.Record.Revision, $"How did {Sentinel} handle the rate limiter?", "We used a token bucket.", Position: 5));
        Assert.Equal((1, true), (view.Questions.Single(x => x.Id == q).Version, view.Questions.Single(x => x.Id == q).Drill));
        Assert.True(await store.ReadAsync(s => s.Learning.ContainsKey(approved.CardId)));

        // Editing the answer: a new version; the card is retired, nothing is rebound, and the old approval can't be reused.
        view = await Send<InterviewRecordView>(client, HttpMethod.Put, $"{Interviews}/{record.Id}/questions/{q}",
            new SaveInterviewQuestionRequest(view.Record.Revision, $"How did {Sentinel} handle the rate limiter?", "I chose a sliding window after measuring bursts."));
        Assert.Equal((2, false), (view.Questions.Single(x => x.Id == q).Version, view.Questions.Single(x => x.Id == q).Drill));
        Assert.False(await store.ReadAsync(s => s.Learning.ContainsKey(approved.CardId)));
        Assert.Empty(await store.ReadAsync(s => s.Learning.Values.Where(c => c.InterviewQuestionId == q).ToArray()));
        Assert.Equal(HttpStatusCode.Conflict, await Status(client, drill, new ApproveInterviewDrillRequest(view.Record.Revision, 1)));

        // The new version is approved as a new card; deleting the question removes it.
        var again = await Send<InterviewDrillResult>(client, HttpMethod.Post, drill, new ApproveInterviewDrillRequest(view.Record.Revision, 2));
        Assert.NotEqual(approved.CardId, again.CardId);
        Assert.Equal(2, (await store.ReadAsync(s => s.Learning[again.CardId])).InterviewQuestionVersion);
        using (var deleted = await client.DeleteAsync($"{Interviews}/{record.Id}/questions/{q}")) Assert.True(deleted.IsSuccessStatusCode);
        Assert.False(await store.ReadAsync(s => s.Learning.ContainsKey(again.CardId)));
        Assert.Equal(HttpStatusCode.NotFound, await Status(client, drill, new ApproveInterviewDrillRequest(again.Interview.Record.Revision + 1, 2)));
    }

    [Fact]
    public async Task Weak_questions_become_private_version_bound_drills_in_memory()
    {
        using var host = new JarvisApiFactory(); using var client = host.CreateAuthorisedClient();
        await Exercise(host.Services, client);
    }

    [Fact]
    public async Task A_drill_with_a_linked_story_has_the_plain_prompt()
    {
        using var host = new JarvisApiFactory(); using var client = host.CreateAuthorisedClient();
        var status = await host.Services.GetRequiredService<IPrivacyReader>().StatusAsync();
        client.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var story = await LifeScenarioTests.Post<Story>(client, "/api/stories", new CreateStoryRequest(Guid.NewGuid(), new StoryContent("Rate limiter", "Acme", "API")));
        var record = await LifeScenarioTests.Post<InterviewRecord>(client, Interviews, new CreateInterviewRecordRequest(Guid.NewGuid(), "Acme", "Engineer", new DateOnly(2026, 12, 4), "technical"));
        var q = Guid.NewGuid();
        var view = await Send<InterviewRecordView>(client, HttpMethod.Put, $"{Interviews}/{record.Id}/questions/{q}", new SaveInterviewQuestionRequest(1, "Rate limiting?", "Token bucket."));
        view = await Send<InterviewRecordView>(client, HttpMethod.Put, $"{Interviews}/{record.Id}/questions/{q}/links", new LinkInterviewQuestionRequest(view.Record.Revision, [new(InterviewRecords.LinkStory, story.Id)]));
        view = await Send<InterviewRecordView>(client, HttpMethod.Put, $"{Interviews}/{record.Id}/questions/{q}/mark", new MarkInterviewQuestionRequest(view.Record.Revision, "generic"));
        var approved = await Send<InterviewDrillResult>(client, HttpMethod.Post, $"{Interviews}/{record.Id}/questions/{q}/drill", new ApproveInterviewDrillRequest(view.Record.Revision, 1));
        Assert.Equal(InterviewRecordService.DrillAnswer, (await host.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.Learning[approved.CardId])).Answer);

        // IDRILL-L1: a link whose story has changed since isn't current, so it doesn't count as linked.
        var q2 = Guid.NewGuid(); var revision = approved.Interview.Record.Revision;
        view = await Send<InterviewRecordView>(client, HttpMethod.Put, $"{Interviews}/{record.Id}/questions/{q2}", new SaveInterviewQuestionRequest(revision, "Caching?", "A cache."));
        view = await Send<InterviewRecordView>(client, HttpMethod.Put, $"{Interviews}/{record.Id}/questions/{q2}/links", new LinkInterviewQuestionRequest(view.Record.Revision, [new(InterviewRecords.LinkStory, story.Id)]));
        await Send<Story>(client, HttpMethod.Put, $"/api/stories/{story.Id}", new UpdateStoryRequest(story.Version, story.Content with { Result = "Fewer timeouts" }));
        view = await Send<InterviewRecordView>(client, HttpMethod.Put, $"{Interviews}/{record.Id}/questions/{q2}/mark", new MarkInterviewQuestionRequest(view.Record.Revision, "weak"));
        var stale = await Send<InterviewDrillResult>(client, HttpMethod.Post, $"{Interviews}/{record.Id}/questions/{q2}/drill", new ApproveInterviewDrillRequest(view.Record.Revision, 1));
        Assert.Equal(InterviewRecordService.DrillAnswerNoStory, (await host.Services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.Learning[stale.CardId])).Answer);
    }
}

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Interview_drills_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString); using var client = host.AuthorisedClient();
        await InterviewDrillTests.Exercise(host.Services, client);
    }
}
