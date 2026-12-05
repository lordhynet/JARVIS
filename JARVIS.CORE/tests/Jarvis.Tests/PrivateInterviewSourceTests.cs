using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Intelligence;
using Jarvis.Orchestrator.Recordings;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Jarvis.Orchestrator.Workflows;

namespace Jarvis.Tests;

// ADR 0056 slice 2a: one classifier for private interview material. A remembered-interview card and session (no recording anywhere)
// are left out by the same general readers and guards as a recording-backed one; ordinary material is unaffected; recordings keep
// their meaning; and nothing puts a record id into SourceRecordingId.
public sealed class PrivateInterviewSourceTests
{
    private const string Sentinel = "SENTINEL-ACME-RATE-LIMITER";
    private sealed class Clock : TimeProvider { public override DateTimeOffset GetUtcNow() => DateTimeOffset.Parse("2026-12-05T04:30Z"); }
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-05T04:30Z");

    private static LearningItem Card(string prompt, Guid? record = null, Guid? recording = null) =>
        new(Guid.NewGuid(), LearningDomain.SystemDesign, prompt, "answer", 1, 5, Now.AddDays(-1), Now.AddDays(-10),
            SourceRecordingId: recording, InterviewRecordId: record, InterviewQuestionId: record is null ? null : Guid.NewGuid(), InterviewQuestionVersion: record is null ? null : 1);
    private static VoiceCoaching Practice(Guid session, Guid? record = null, Guid? recording = null) =>
        new(Guid.NewGuid(), session, "interview-debrief", null, null, null, Guid.NewGuid(), Now, SourceRecordingId: recording, InterviewRecordId: record);

    [Fact]
    public void The_classifier_covers_recordings_and_remembered_interviews_and_nothing_else()
    {
        var record = Guid.NewGuid(); var recording = Guid.NewGuid();
        Assert.True(RecordedPracticePrivacy.PrivateCard(Card("q", record: record)));
        Assert.True(RecordedPracticePrivacy.PrivateCard(Card("q", recording: recording)));
        Assert.False(RecordedPracticePrivacy.PrivateCard(Card("q")));
        var state = new RuntimeState(); var remembered = Guid.NewGuid(); var recorded = Guid.NewGuid(); var ordinary = Guid.NewGuid();
        foreach (var p in new[] { Practice(remembered, record: record), Practice(recorded, recording: recording), Practice(ordinary) }) state.VoiceCoachings[p.Id] = p;
        Assert.True(RecordedPracticePrivacy.PrivateSession(state, remembered));
        Assert.True(RecordedPracticePrivacy.PrivateSession(state, recorded));
        Assert.False(RecordedPracticePrivacy.PrivateSession(state, ordinary));
        Assert.Null(Card("q", record: record).SourceRecordingId);                                       // never borrowed for a record
        Assert.DoesNotContain("InterviewRecordId", JsonSerializer.Serialize(Card("q")));               // ordinary cards serialise as before
        Assert.DoesNotContain("InterviewRecordId", JsonSerializer.Serialize(Practice(ordinary)));
    }

    [Fact]
    public async Task General_readers_leave_out_remembered_interview_cards()
    {
        var store = new InMemoryRuntimeStore(); var record = Guid.NewGuid();
        var secret = Card(Sentinel, record: record); var open = Card("What is a token bucket?");
        await store.UpdateAsync(s => { s.Learning[secret.Id] = secret; s.Learning[open.Id] = open; return 0; });

        var context = ContextSelector.Select([], await store.ReadAsync(s => s.Learning.Values.ToArray()), "rate limiter token bucket", Now, maxCards: 10);
        Assert.DoesNotContain(Sentinel, JsonSerializer.Serialize(context));                              // context selector
        Assert.Contains(context.Due, c => c.Id == open.Id);

        var plan = await new PracticePlanProcessor(store, new Clock()).BuildAsync();
        Assert.DoesNotContain(plan.Steps, s => s.ResourceId == secret.Id);                               // practice planner
        Assert.DoesNotContain(Sentinel, JsonSerializer.Serialize(plan));

        await store.ReadAsync(s =>                                                                       // agent source eligibility
        {
            Assert.False(AgentRuntime.SourceCurrent(s, new AgentSourceRef("learning", secret.Id, AgentRuntime.LearningVersion(secret)), Now));
            Assert.True(AgentRuntime.SourceCurrent(s, new AgentSourceRef("learning", open.Id, AgentRuntime.LearningVersion(open)), Now));
            return 0;
        });

        var sessions = new InMemorySessionStore(); var session = Guid.NewGuid();
        var spoken = Guid.NewGuid();
        await sessions.AddAsync(new(session, ActivityType.General, "Recall", SessionStatus.Active, null, null, Now, Now,
            [], Messages: [new ChatMessage(spoken, ChatRoles.User, "Quiz me", Now, IsVoice: true)]));
        await store.UpdateAsync(s => { s.Learning.Remove(open.Id); return 0; });                        // only the private card is due now
        Assert.Null(await new VoiceRecallService(store, sessions, new Clock()).RunAsync(session, "start", spoken, "None", default));   // ordinary recall
    }
}
