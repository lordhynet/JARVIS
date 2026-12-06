using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0056 §5: the performance history. Interviews newest first, paged (at most 50 a page), each with its question, answered, weak and
// drill counts and "n of m recalled" (a drill card counts as recalled when its latest review was Good or Easy). Deleted interviews are
// left out; the outcome is only the owner's. Memory and PostgreSQL.
public sealed class InterviewHistoryTests
{
    private const string Interviews = "/api/interviews";

    private static async Task<T> Send<T>(HttpClient c, HttpMethod method, string path, object body)
    {
        using var r = await c.SendAsync(new HttpRequestMessage(method, path) { Content = JsonContent.Create(body, options: LifeScenarioTests.Json) });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<T>(LifeScenarioTests.Json))!;
    }

    internal static async Task Exercise(IServiceProvider services, HttpClient client)
    {
        var status = await services.GetRequiredService<IPrivacyReader>().StatusAsync();
        client.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var tag = Guid.NewGuid().ToString("N")[..8];
        async Task<InterviewRecord> Add(string company, DateOnly date) =>
            await LifeScenarioTests.Post<InterviewRecord>(client, Interviews, new CreateInterviewRecordRequest(Guid.NewGuid(), $"{company} {tag}", "Engineer", date, "technical"));
        var oldest = await Add("Oldest", new DateOnly(2026, 11, 1)); var middle = await Add("Middle", new DateOnly(2026, 11, 20)); var newest = await Add("Newest", new DateOnly(2026, 12, 4));
        var gone = await Add("Deleted", new DateOnly(2026, 12, 5));
        Assert.True(await services.GetRequiredService<Jarvis.Orchestrator.Interviews.InterviewRecordPrivacy>().DeleteRecordAsync(gone.Id, 1));

        // The newest interview: three questions, two answered, two marked weak, both made into drills; one drill recalled (Good), one not (Again).
        var view = await Send<InterviewRecordView>(client, HttpMethod.Put, $"{Interviews}/{newest.Id}/questions/{Guid.NewGuid()}", new SaveInterviewQuestionRequest(1, "Q one", "A one"));
        var ids = new List<Guid> { view.Questions[0].Id };
        view = await Send<InterviewRecordView>(client, HttpMethod.Put, $"{Interviews}/{newest.Id}/questions/{Guid.NewGuid()}", new SaveInterviewQuestionRequest(view.Record.Revision, "Q two", "A two"));
        ids.Add(view.Questions.Single(q => !ids.Contains(q.Id)).Id);
        view = await Send<InterviewRecordView>(client, HttpMethod.Put, $"{Interviews}/{newest.Id}/questions/{Guid.NewGuid()}", new SaveInterviewQuestionRequest(view.Record.Revision, "Q three", null));
        var cards = new List<Guid>();
        foreach (var q in ids)
        {
            view = await Send<InterviewRecordView>(client, HttpMethod.Put, $"{Interviews}/{newest.Id}/questions/{q}/mark", new MarkInterviewQuestionRequest(view.Record.Revision, "weak"));
            var drill = await Send<InterviewDrillResult>(client, HttpMethod.Post, $"{Interviews}/{newest.Id}/questions/{q}/drill", new ApproveInterviewDrillRequest(view.Record.Revision, 1));
            view = drill.Interview; cards.Add(drill.CardId);
        }
        var learning = services.GetRequiredService<LearningService>();
        await learning.ReviewAsync(cards[0], new(Guid.NewGuid(), ReviewRating.Again, 4), default);
        await learning.ReviewAsync(cards[0], new(Guid.NewGuid(), ReviewRating.Good, 3), default);         // latest is Good: recalled
        await learning.ReviewAsync(cards[1], new(Guid.NewGuid(), ReviewRating.Again, 5), default);        // latest is Again: not

        // Ours are the newest three of this owner's interviews only if no other test wrote later dates; filter to this run's tag.
        var all = await client.GetFromJsonAsync<InterviewHistoryPage>($"{Interviews}/history?pageSize=50", LifeScenarioTests.Json);
        var mine = all!.Items.Where(i => i.Record.Company.EndsWith(tag, StringComparison.Ordinal)).ToArray();
        Assert.Equal([newest.Id, middle.Id, oldest.Id], mine.Select(i => i.Record.Id).ToArray());              // newest first; the deleted one left out
        var top = mine[0];
        Assert.Equal((3, 2, 2, 2, 1), (top.Questions, top.Answered, top.Weak, top.Drills, top.Recalled));
        Assert.Equal((0, 0, 0, 0, 0), (mine[2].Questions, mine[2].Answered, mine[2].Weak, mine[2].Drills, mine[2].Recalled));
        Assert.Equal("unknown", top.Record.Outcome);

        // Paging: a page of one; the total counts every live interview; page size is 1 to 50.
        var first = await client.GetFromJsonAsync<InterviewHistoryPage>($"{Interviews}/history?page=1&pageSize=1", LifeScenarioTests.Json);
        Assert.Equal((1, 1, 1, all.Total), (first!.Items.Count, first.Page, first.PageSize, first.Total));
        var beyond = await client.GetFromJsonAsync<InterviewHistoryPage>($"{Interviews}/history?page={all.Total + 1}&pageSize=1", LifeScenarioTests.Json);
        Assert.Empty(beyond!.Items);
        // IHIST-1: a page far past the end is empty, never a wrapped-round earlier slice.
        foreach (var far in new[] { "page=2147483647&pageSize=50", "page=42949674&pageSize=50" })
        {
            var huge = await client.GetFromJsonAsync<InterviewHistoryPage>($"{Interviews}/history?{far}", LifeScenarioTests.Json);
            Assert.Empty(huge!.Items); Assert.Equal(all.Total, huge.Total);
        }
        using (var big = await client.GetAsync($"{Interviews}/history?pageSize=51")) Assert.Equal(HttpStatusCode.BadRequest, big.StatusCode);
        using (var zero = await client.GetAsync($"{Interviews}/history?page=0")) Assert.Equal(HttpStatusCode.BadRequest, zero.StatusCode);
    }

    [Fact]
    public async Task The_history_lists_interviews_newest_first_with_counts_in_memory()
    {
        using var host = new JarvisApiFactory(); using var client = host.CreateAuthorisedClient();
        await Exercise(host.Services, client);
    }
}

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Interview_history_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString); using var client = host.AuthorisedClient();
        await InterviewHistoryTests.Exercise(host.Services, client);
    }
}
