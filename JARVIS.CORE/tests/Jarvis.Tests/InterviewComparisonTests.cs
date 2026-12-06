using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Interviews;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0056 slice 3b: the deterministic comparison through the real API. A typed answer gets labelled text heuristics, a pre-mark with its
// reasons, and story and CV-claim suggestions by shared words that never become links; a voice-captured answer and an unanswered question
// are listed without analysis. The owner confirms or clears a weak mark, which isn't content (the version stays).
public sealed class InterviewComparisonTests
{
    private const string Interviews = "/api/interviews";

    private static async Task<HttpClient> Owner(JarvisApiFactory host)
    {
        var owner = host.CreateAuthorisedClient();
        var status = await host.Services.GetRequiredService<IPrivacyReader>().StatusAsync();
        owner.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return owner;
    }
    private static async Task<T> Put<T>(HttpClient c, string path, object body)
    {
        using var r = await c.PutAsJsonAsync(path, body, LifeScenarioTests.Json);
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<T>(LifeScenarioTests.Json))!;
    }

    [Fact]
    public async Task Each_answer_is_compared_with_labelled_heuristics_premarks_and_suggestions()
    {
        using var host = new JarvisApiFactory(); using var owner = await Owner(host);
        const string Claim = "Built an idempotent payments retry queue handling 2M requests a day";
        var payments = await LifeScenarioTests.Post<Story>(owner, "/api/stories", new CreateStoryRequest(Guid.NewGuid(),
            new StoryContent("Payments retry queue", "Acme", "Payments", Problem: "Duplicate charges when the payments queue retried", Result: "Idempotency keys stopped duplicates")
            { CvClaims = [Claim] }));
        await LifeScenarioTests.Post<Story>(owner, "/api/stories", new CreateStoryRequest(Guid.NewGuid(), new StoryContent("Mentoring", "Acme", "Team", Context: "Coaching new engineers")));

        var record = await LifeScenarioTests.Post<InterviewRecord>(owner, Interviews, new CreateInterviewRecordRequest(Guid.NewGuid(), "Beta", "Engineer", new DateOnly(2026, 12, 4), "technical"));
        var weak = Guid.NewGuid(); var strong = Guid.NewGuid(); var empty = Guid.NewGuid(); var voice = Guid.NewGuid();
        var view = await Put<InterviewRecordView>(owner, $"{Interviews}/{record.Id}/questions/{weak}",
            new SaveInterviewQuestionRequest(1, "How did you stop duplicate payments?", "We built a retry queue for payments with idempotency keys."));
        view = await Put<InterviewRecordView>(owner, $"{Interviews}/{record.Id}/questions/{strong}",
            new SaveInterviewQuestionRequest(view.Record.Revision, "A schema you designed?", "I designed the PostgreSQL schema and cut p99 latency to 40 ms."));
        view = await Put<InterviewRecordView>(owner, $"{Interviews}/{record.Id}/questions/{empty}", new SaveInterviewQuestionRequest(view.Record.Revision, "Why us?"));
        await host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(async w =>
        {
            await w.SaveInterviewQuestionAsync(new(InterviewRecords.OwnerScope, record.Id, voice, 1, 9, "Spoken question", Guid.NewGuid(), null, null, null, false, DateTimeOffset.UtcNow));
            return 0;
        });

        var comparison = (await owner.GetFromJsonAsync<InterviewComparisonView>($"{Interviews}/{record.Id}/comparison", LifeScenarioTests.Json))!;
        Assert.Equal([weak, strong, empty, voice], comparison.Questions.Select(q => q.QuestionId).ToArray());
        Assert.All(comparison.Questions, q => Assert.Equal(InterviewComparison.Label, q.Label));

        var first = comparison.Questions[0];
        Assert.Equal(InterviewComparison.Typed, first.AnswerSource);
        Assert.True(first.PreMark!.SuggestWeak);
        Assert.Equal(["no-first-person-ownership", "no-specific-detail", "no-linked-story"], first.PreMark.Reasons.ToArray());
        Assert.Contains(first.TextHeuristics!.Observations, o => o.Code == "ownership-language");               // the existing text heuristic
        var story = Assert.Single(first.Suggestions, s => s.Kind == InterviewComparison.StoryKind);
        Assert.Equal((payments.Id, payments.Version, "Payments retry queue"), (story.StoryId, story.StoryVersion, story.Title));
        Assert.Contains("idempotency", story.SharedWords);
        var claim = Assert.Single(first.Suggestions, s => s.Kind == InterviewComparison.ClaimKind);
        Assert.Equal((Claim, Jarvis.Orchestrator.Coaching.CvClaims.Hash(Claim)), (claim.Title, claim.ClaimHash));

        Assert.Equal(["no-linked-story"], comparison.Questions[1].PreMark!.Reasons.ToArray());                  // owned, specific
        Assert.Empty(comparison.Questions[1].Suggestions);
        Assert.Equal((InterviewComparison.None, (InterviewPreMark?)null), (comparison.Questions[2].AnswerSource, comparison.Questions[2].PreMark));
        Assert.Equal((InterviewComparison.Voice, (CoachingAnalysis?)null), (comparison.Questions[3].AnswerSource, comparison.Questions[3].TextHeuristics));

        // A suggestion is never a link: the question still has none.
        var detail = (await owner.GetFromJsonAsync<InterviewRecordView>($"{Interviews}/{record.Id}", LifeScenarioTests.Json))!;
        Assert.Null(detail.Questions.Single(q => q.Id == weak).StoryIds);

        // The owner confirms the mark, then clears it; neither changes the version, both move the record revision on.
        var marked = await Put<InterviewRecordView>(owner, $"{Interviews}/{record.Id}/questions/{weak}/mark", new MarkInterviewQuestionRequest(detail.Record.Revision, "weak"));
        Assert.Equal(("weak", 1, detail.Record.Revision + 1), (marked.Questions.Single(q => q.Id == weak).Weak, marked.Questions.Single(q => q.Id == weak).Version, marked.Record.Revision));
        Assert.Equal("weak", (await owner.GetFromJsonAsync<InterviewComparisonView>($"{Interviews}/{record.Id}/comparison", LifeScenarioTests.Json))!.Questions[0].Weak);
        using (var bad = await owner.PutAsJsonAsync($"{Interviews}/{record.Id}/questions/{weak}/mark", new MarkInterviewQuestionRequest(marked.Record.Revision, "terrible"), LifeScenarioTests.Json))
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        using (var stale = await owner.PutAsJsonAsync($"{Interviews}/{record.Id}/questions/{weak}/mark", new MarkInterviewQuestionRequest(detail.Record.Revision, null), LifeScenarioTests.Json))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var cleared = await Put<InterviewRecordView>(owner, $"{Interviews}/{record.Id}/questions/{weak}/mark", new MarkInterviewQuestionRequest(marked.Record.Revision, null));
        Assert.Null(cleared.Questions.Single(q => q.Id == weak).Weak);
    }

    [Fact]
    public void Terms_ignore_short_and_common_words()
    {
        Assert.Equal(["built", "idempotency", "payments", "queue", "retry"], InterviewComparison.Terms("We built a retry queue for the payments, with idempotency.").Order().ToArray());
    }
}
