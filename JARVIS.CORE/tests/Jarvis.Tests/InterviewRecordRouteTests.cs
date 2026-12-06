using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0056 slice 3: the owner's private interview page through the real API. A record is created once per request id and edited at its
// revision; questions keep caller-chosen stable ids, a reorder keeps the version and a text or answer change advances it; every write
// needs the data epoch and moves the record revision on; deleting needs the privacy step-up and leaves nothing listed. Other callers are
// refused.
public sealed class InterviewRecordRouteTests
{
    private const string Interviews = "/api/interviews";

    private static async Task<HttpClient> Owner(JarvisApiFactory host)
    {
        var owner = host.CreateAuthorisedClient();
        var status = await host.Services.GetRequiredService<IPrivacyReader>().StatusAsync();
        owner.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return owner;
    }
    private static async Task<HttpStatusCode> Status(Task<HttpResponseMessage> call) { using var r = await call; return r.StatusCode; }
    private static async Task<T> Put<T>(HttpClient c, string path, object body)
    {
        using var r = await c.PutAsJsonAsync(path, body, LifeScenarioTests.Json);
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<T>(LifeScenarioTests.Json))!;
    }

    [Fact]
    public async Task The_owner_records_an_interview_and_its_questions()
    {
        using var host = new JarvisApiFactory(); using var owner = await Owner(host);
        var create = new CreateInterviewRecordRequest(Guid.NewGuid(), " Acme ", "Backend engineer", new DateOnly(2026, 12, 4), "technical");
        using (var noEpoch = host.CreateAuthorisedClient())
            Assert.Equal((HttpStatusCode)428, await Status(noEpoch.PostAsJsonAsync(Interviews, create, LifeScenarioTests.Json)));
        var record = await LifeScenarioTests.Post<InterviewRecord>(owner, Interviews, create);
        Assert.Equal(("Acme", 1, "unknown"), (record.Company, record.Revision, record.Outcome));
        Assert.Equal(record.Id, (await LifeScenarioTests.Post<InterviewRecord>(owner, Interviews, create)).Id);                          // replay
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PostAsJsonAsync(Interviews, create with { Role = "Other" }, LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(owner.PostAsJsonAsync(Interviews, create with { RequestId = Guid.NewGuid(), Stage = "lunch" }, LifeScenarioTests.Json)));

        // Questions: caller-chosen ids, appended in order; each write moves the record revision on and a stale one is refused.
        var q1 = Guid.NewGuid(); var q2 = Guid.NewGuid();
        var view = await Put<InterviewRecordView>(owner, $"{Interviews}/{record.Id}/questions/{q1}", new SaveInterviewQuestionRequest(1, "Design a rate limiter"));
        view = await Put<InterviewRecordView>(owner, $"{Interviews}/{record.Id}/questions/{q2}", new SaveInterviewQuestionRequest(2, "Tell me about a failure", "We lost a deploy"));
        Assert.Equal(3, view.Record.Revision); Assert.Equal([q1, q2], view.Questions.Select(q => q.Id).ToArray());
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PutAsJsonAsync($"{Interviews}/{record.Id}/questions/{q1}", new SaveInterviewQuestionRequest(2, "Stale"), LifeScenarioTests.Json)));
        view = await Put<InterviewRecordView>(owner, $"{Interviews}/{record.Id}/questions/{q1}", new SaveInterviewQuestionRequest(3, "Design a rate limiter", Position: 5));
        Assert.Equal([q2, q1], view.Questions.Select(q => q.Id).ToArray()); Assert.Equal(1, view.Questions[1].Version);              // a move keeps the version
        view = await Put<InterviewRecordView>(owner, $"{Interviews}/{record.Id}/questions/{q1}", new SaveInterviewQuestionRequest(4, "Design a distributed rate limiter", "Token buckets", 5));
        Assert.Equal((2, "Token buckets"), (view.Questions[1].Version, view.Questions[1].AnswerText));                              // text and answer advance it

        // The record's details change at its revision; the detail view lists live questions.
        var edited = await Put<InterviewRecord>(owner, $"{Interviews}/{record.Id}", new UpdateInterviewRecordRequest(5, "Acme", "Backend engineer", new DateOnly(2026, 12, 4), "final", Outcome: "offer"));
        Assert.Equal(("final", "offer", 6), (edited.Stage, edited.Outcome, edited.Revision));
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PostAsJsonAsync(Interviews, create, LifeScenarioTests.Json)));          // changed since: no replay

        // Deleting a question frees nothing: its id is never reused.
        Assert.Equal(HttpStatusCode.NoContent, await Status(owner.DeleteAsync($"{Interviews}/{record.Id}/questions/{q2}")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(owner.PutAsJsonAsync($"{Interviews}/{record.Id}/questions/{q2}", new SaveInterviewQuestionRequest(6, "Again"), LifeScenarioTests.Json)));
        var detail = (await owner.GetFromJsonAsync<InterviewRecordView>($"{Interviews}/{record.Id}", LifeScenarioTests.Json))!;
        Assert.Equal([q1], detail.Questions.Select(q => q.Id).ToArray());

        // Deleting the record at its revision hides it everywhere.
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.DeleteAsync($"{Interviews}/{record.Id}?expectedRevision=1")));
        Assert.Equal(HttpStatusCode.NoContent, await Status(owner.DeleteAsync($"{Interviews}/{record.Id}?expectedRevision={detail.Record.Revision}")));
        Assert.Empty((await owner.GetFromJsonAsync<InterviewRecord[]>(Interviews, LifeScenarioTests.Json))!);
        Assert.Equal(HttpStatusCode.NotFound, await Status(owner.GetAsync($"{Interviews}/{record.Id}")));
        var stored = await host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ReadInterviewRecordAsync(Jarvis.Orchestrator.Interviews.InterviewRecords.OwnerScope, record.Id));
        Assert.Equal(("removed", "removed"), (stored!.Company, stored.Role));                                                       // purged, not just hidden

        using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(anonymous.GetAsync(Interviews)));
    }

    [Fact]
    public async Task A_voice_captured_answer_is_not_overwritten_with_text()
    {
        using var host = new JarvisApiFactory(); using var owner = await Owner(host);
        var record = await LifeScenarioTests.Post<InterviewRecord>(owner, Interviews,
            new CreateInterviewRecordRequest(Guid.NewGuid(), "Beta", "Engineer", new DateOnly(2026, 12, 1), "screen"));
        var question = new InterviewQuestion(Jarvis.Orchestrator.Interviews.InterviewRecords.OwnerScope, record.Id, Guid.NewGuid(), 1, 0, "Why us?", Guid.NewGuid(),
            null, null, null, false, DateTimeOffset.UtcNow);
        await host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(async w => { await w.SaveInterviewQuestionAsync(question); return 0; });
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PutAsJsonAsync($"{Interviews}/{record.Id}/questions/{question.Id}",
            new SaveInterviewQuestionRequest(1, "Why us?", "Typed over it"), LifeScenarioTests.Json)));
        var view = await Put<InterviewRecordView>(owner, $"{Interviews}/{record.Id}/questions/{question.Id}", new SaveInterviewQuestionRequest(1, "Why us?", Position: 3));
        Assert.Equal((question.AnswerTurnId, 1, 3), (view.Questions[0].AnswerTurnId, view.Questions[0].Version, view.Questions[0].Position));
    }
}
