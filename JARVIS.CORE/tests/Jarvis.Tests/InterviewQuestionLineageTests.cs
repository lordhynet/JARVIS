using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Interviews;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0056 slice 5a (§4a R3): every capture is tagged with the question it belongs to, so deleting one question removes exactly its copies
// inside the record's private session: its canonical turns, coaching answers (and their receipts' fingerprints), session messages, tool
// invocations and provider results. Q2's copies and the untagged opening turn stay; the mixed summary, checkpoints, handoff and pending
// projections are cleared; and the deleted question is a fence: a later capture for Q1 is refused while Q2 is still accepted. Unrelated
// sessions are untouched. Memory and PostgreSQL.
public sealed class InterviewQuestionLineageTests
{
    private const string Q1 = "SENTINEL-LINEAGE-Q1", Q2 = "SENTINEL-LINEAGE-Q2", Opening = "SENTINEL-OPENING";

    [Fact]
    public async Task Deleting_a_question_removes_only_its_tagged_copies_in_memory()
    {
        using var host = new JarvisApiFactory();
        await Exercise(host.Services);
    }

    internal static async Task Exercise(IServiceProvider services)
    {
        var tx = services.GetRequiredService<ICoreTransaction>(); var store = services.GetRequiredService<IRuntimeStore>();
        var sessions = services.GetRequiredService<ISessionStore>(); var privacy = services.GetRequiredService<InterviewRecordPrivacy>();
        var now = DateTimeOffset.UtcNow; var owner = InterviewRecords.OwnerScope;
        var record = new InterviewRecord(owner, Guid.NewGuid(), Guid.NewGuid(), "Acme", "Backend", new DateOnly(2026, 12, 4), "technical", null, "unknown", now, now, 1);
        var q1 = new InterviewQuestion(owner, record.Id, Guid.NewGuid(), 1, 0, "Question one", null, null, null, null, false, now);
        var q2 = new InterviewQuestion(owner, record.Id, Guid.NewGuid(), 1, 1, "Question two", null, null, null, null, false, now);
        await tx.ExecuteAsync(async w => { await w.SaveInterviewRecordAsync(record); await w.SaveInterviewQuestionAsync(q1); await w.SaveInterviewQuestionAsync(q2); return 0; });

        var session = Guid.NewGuid(); var ordinary = Guid.NewGuid();
        ChatMessage Message(string text, Guid? question) => new(Guid.NewGuid(), ChatRoles.User, text, now, IsVoice: true, InterviewQuestionId: question);
        await sessions.AddAsync(new(session, ActivityType.General, "Debrief", SessionStatus.Active, null, null, now, now,
            [new SessionCheckpoint(Guid.NewGuid(), session, 1, "mixed " + Q1 + " " + Q2, null, now)], new SessionHandoff(Guid.NewGuid(), "phone", "laptop", default, now, now.AddMinutes(5)),
            Messages: [Message(Opening, null), Message(Q1 + " asked", q1.Id), Message(Q1 + " answered", q1.Id), Message(Q2 + " asked", q2.Id)],
            PendingVoiceProjectionIds: [Guid.NewGuid()], VoiceSummary: new([new(ChatRoles.User, "mixed " + Q1 + " " + Q2)])));
        await sessions.AddAsync(new(ordinary, ActivityType.General, "Chat", SessionStatus.Active, null, null, now, now, [],
            Messages: [new ChatMessage(Guid.NewGuid(), ChatRoles.User, "An ordinary chat", now)]));

        VoiceTurn Turn(string text, Guid? question) => new(Guid.NewGuid(), session, ChatRoles.User, text, 3, now, InterviewQuestionId: question);
        CoachingAttempt Attempt(string text, Guid question) => new(Guid.NewGuid(), session, "interview-debrief", 1, null, null, null, 1, now,
            [new(1, text, null, now)], InterviewQuestionId: question);
        ToolInvocation Tool(Guid question) => new(Guid.NewGuid(), session, "core_coaching", "{}", ToolPermission.Allowed, ToolInvocationStatus.Succeeded, false, now, question);
        var opening = Turn(Opening, null); var t1 = Turn(Q1 + " spoken", q1.Id); var t2 = Turn(Q2 + " spoken", q2.Id);
        var a1 = Attempt(Q1 + " coached", q1.Id); var a2 = Attempt(Q2 + " coached", q2.Id);
        var tool1 = Tool(q1.Id); var tool2 = Tool(q2.Id);
        var r1 = new ProviderResult(Guid.NewGuid(), session, "fp1", "{\"t\":\"" + Q1 + "\"}", now, q1.Id);
        var r2 = new ProviderResult(Guid.NewGuid(), session, "fp2", "{\"t\":\"" + Q2 + "\"}", now, q2.Id);
        var receipt1 = Guid.NewGuid(); var receipt0 = Guid.NewGuid();
        var Route = new ModelRoute("fixture", "fixture-model", "fixture", "fixture-policy", "fixture-rates", new DateOnly(2026, 12, 1), 0m, 0m, 100);
        var a0 = Attempt(Q1 + " earlier", q1.Id) with { Answers = [], DeletedAt = now };                     // already purged before: its receipt still goes blank
        Guid practiceId = Guid.NewGuid();
        await store.UpdateAsync(s =>
        {
            var practice = new VoiceCoaching(practiceId, session, "interview-debrief", null, null, null, Guid.NewGuid(), now, AnswerUtteranceId: t1.Id, AttemptId: a1.Id,
                ScenarioAttempts: [a1.Id, a2.Id], ScenarioAnswers: [t1.Id, t2.Id], InterviewRecordId: record.Id);
            s.VoiceCoachings[practice.Id] = practice;
            foreach (var t in new[] { opening, t1, t2 }) s.VoiceTurns[t.Id] = t;
            foreach (var a in new[] { a1, a2 }) s.CoachingAttempts[a.Id] = a;
            s.CoachingOperations[receipt1] = new TrainingOperation("save", a1.Id, "fingerprint-of-q1");
            s.CoachingAttempts[a0.Id] = a0; s.CoachingOperations[receipt0] = new TrainingOperation("save", a0.Id, "fingerprint-of-q1-earlier");
            s.ProviderAttempts[r1.Id] = new ProviderAttempt(r1.Id, session, "provider-fp-q1", Route, Guid.NewGuid(), "Succeeded", now);
            s.ProviderAttempts[r2.Id] = new ProviderAttempt(r2.Id, session, "provider-fp-q2", Route, Guid.NewGuid(), "Succeeded", now);
            s.Tools[tool1.Id] = new AuditedTool(tool1, Q1 + " tool result", now); s.Tools[tool2.Id] = new AuditedTool(tool2, Q2 + " tool result", now);
            foreach (var r in new[] { r1, r2 }) s.ProviderResults[r.Id] = r;
            return 0;
        });

        // Before: a Q1 capture is accepted.
        await tx.ExecuteAsync(async w => { await InterviewRecordPrivacy.RequireCaptureTarget(w, record.Id, q1.Id); return 0; });

        Assert.True(await privacy.DeleteQuestionAsync(record.Id, q1.Id));

        await store.ReadAsync(s =>
        {
            Assert.False(s.VoiceTurns.ContainsKey(t1.Id)); Assert.True(s.VoiceTurns.ContainsKey(t2.Id)); Assert.True(s.VoiceTurns.ContainsKey(opening.Id));
            Assert.NotNull(s.CoachingAttempts[a1.Id].DeletedAt); Assert.Empty(s.CoachingAttempts[a1.Id].Answers);
            Assert.Null(s.CoachingAttempts[a2.Id].DeletedAt);
            Assert.Equal("", s.CoachingOperations[receipt1].Fingerprint); Assert.Equal("", s.CoachingOperations[receipt0].Fingerprint);
            Assert.Equal(("", true), (s.ProviderAttempts[r1.Id].Fingerprint, s.ProviderAttempts[r1.Id].SourceDeleted));
            Assert.Equal(("provider-fp-q2", false), (s.ProviderAttempts[r2.Id].Fingerprint, s.ProviderAttempts[r2.Id].SourceDeleted));
            var practice = s.VoiceCoachings[practiceId];                                                    // Q1's references gone, Q2's kept
            Assert.Equal([a2.Id], practice.ScenarioAttempts!.ToArray()); Assert.Equal([t2.Id], practice.ScenarioAnswers!.ToArray());
            Assert.Equal(((Guid?)null, (Guid?)null), (practice.AttemptId, practice.AnswerUtteranceId));
            Assert.False(s.Tools.ContainsKey(tool1.Id)); Assert.True(s.Tools.ContainsKey(tool2.Id));
            Assert.False(s.ProviderResults.ContainsKey(r1.Id)); Assert.True(s.ProviderResults.ContainsKey(r2.Id));
            Assert.DoesNotContain(Q1, JsonSerializer.Serialize(s.VoiceTurns.Values.Concat<object>(s.CoachingAttempts.Values).Concat(s.ProviderResults.Values)));
            return 0;
        });
        var kept = (await sessions.GetAsync(session))!;
        Assert.Equal([Opening, Q2 + " asked"], kept.Messages!.Select(m => m.Text).ToArray());
        Assert.Empty(kept.Checkpoints); Assert.Null(kept.Handoff); Assert.Null(kept.VoiceSummary); Assert.Empty(kept.PendingVoiceProjectionIds ?? []);
        Assert.Equal("An ordinary chat", (await sessions.GetAsync(ordinary))!.Messages!.Single().Text);

        // The fence: Q1 is refused from now on; Q2 (and a new question id) are still accepted.
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => tx.ExecuteAsync(async w => { await InterviewRecordPrivacy.RequireCaptureTarget(w, record.Id, q1.Id); return 0; }))).StatusCode);
        await tx.ExecuteAsync(async w => { await InterviewRecordPrivacy.RequireCaptureTarget(w, record.Id, q2.Id); await InterviewRecordPrivacy.RequireCaptureTarget(w, record.Id, Guid.NewGuid()); return 0; });

        Assert.Equal(400, (await Assert.ThrowsAsync<DomainException>(() => tx.ExecuteAsync(async w => { await InterviewRecordPrivacy.RequireCaptureTarget(w, record.Id, Guid.Empty); return 0; }))).StatusCode);

        // The export no longer holds Q1's sentinel anywhere.
        var exported = JsonSerializer.Serialize(await services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow));
        Assert.DoesNotContain(Q1, exported);
        Assert.Contains(Q2, exported);

        // Deleting the record retires everything, and a capture for any of its questions is refused.
        Assert.True(await privacy.DeleteRecordAsync(record.Id, 1));
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => tx.ExecuteAsync(async w => { await InterviewRecordPrivacy.RequireCaptureTarget(w, record.Id, q2.Id); return 0; }))).StatusCode);
    }
}

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Interview_question_lineage_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString);
        await InterviewQuestionLineageTests.Exercise(host.Services);
    }
}
