using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;
using Jarvis.Orchestrator.Interviews;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// IDEB-L2: a voice-captured answer is compared like a typed one: the text heuristics, the pre-mark (here: no first-person ownership and no
// linked story) and word-overlap story suggestions, with its source still "voice". If its captured turn is gone, it falls back to no
// analysis rather than failing.
public sealed class InterviewVoiceAnswerComparisonTests
{
    private const string Interviews = "/api/interviews";

    [Fact]
    public async Task A_voice_answer_gets_the_same_deterministic_comparison()
    {
        using var host = new JarvisApiFactory(); using var client = host.CreateAuthorisedClient(); var services = host.Services;
        var status = await services.GetRequiredService<IPrivacyReader>().StatusAsync();
        client.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var tag = Guid.NewGuid().ToString("N")[..8];
        var story = await LifeScenarioTests.Post<Story>(client, "/api/stories", new CreateStoryRequest(Guid.NewGuid(),
            new StoryContent($"Payments retry queue {tag}", "Acme", "Payments") { Problem = "Duplicate payments from retries", Result = "Idempotency keys removed duplicates" }));
        var record = await LifeScenarioTests.Post<InterviewRecord>(client, Interviews, new CreateInterviewRecordRequest(Guid.NewGuid(), "Acme", "Engineer", new DateOnly(2026, 12, 4), "technical"));
        var debrief = await LifeScenarioTests.Post<InterviewDebriefStart>(client, $"{Interviews}/{record.Id}/debrief", new StartInterviewDebriefRequest(Guid.NewGuid(), 1, true));
        var q = await RecordedInterviewFixture.Say(services, debrief.SessionId, "How did you stop duplicate payments?");
        await RecordedInterviewFixture.Run(services, debrief.SessionId, "answer", q);
        var a = await RecordedInterviewFixture.Say(services, debrief.SessionId, "We added idempotency keys to the payments retry queue.");
        await RecordedInterviewFixture.Run(services, debrief.SessionId, "answer", a);

        var compared = (await client.GetFromJsonAsync<InterviewComparisonView>($"{Interviews}/{record.Id}/comparison", LifeScenarioTests.Json))!.Questions.Single();
        Assert.Equal(InterviewComparison.Voice, compared.AnswerSource);
        Assert.NotNull(compared.TextHeuristics);
        Assert.True(compared.PreMark!.SuggestWeak);
        Assert.Contains(DebriefPremarks.NoStory, compared.PreMark.Reasons);
        Assert.Contains(compared.Suggestions, s => s.Kind == InterviewComparison.StoryKind && s.StoryId == story.Id);

        // The captured turn is gone (as after a purge of the turn alone): no analysis, no failure.
        await services.GetRequiredService<IRuntimeStore>().UpdateAsync(s => { s.VoiceTurns.Remove(a); return 0; });
        var fallback = (await client.GetFromJsonAsync<InterviewComparisonView>($"{Interviews}/{record.Id}/comparison", LifeScenarioTests.Json))!.Questions.Single();
        Assert.Equal((InterviewComparison.Voice, (object?)null, (object?)null), (fallback.AnswerSource, (object?)fallback.TextHeuristics, (object?)fallback.PreMark));
        Assert.Empty(fallback.Suggestions);
    }
}
