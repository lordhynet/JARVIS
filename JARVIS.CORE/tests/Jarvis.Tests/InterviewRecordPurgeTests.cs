using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Interviews;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0056 §4a: deleting one question removes its row text and its cards with their reviews, and only those; deleting the record
// removes every remaining copy (records, questions, cards, the private capture session's turns and messages), leaving unrelated
// material intact. Memory and PostgreSQL.
public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Interview_purge_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString);
        await InterviewRecordPurgeTests.Exercise(host.Services);
    }
}

public sealed class InterviewRecordPurgeTests
{
    private const string Q1 = "SENTINEL-Q1-ACME", Q2 = "SENTINEL-Q2-ACME", Spoken = "SENTINEL-SPOKEN-ANSWER", Company = "SENTINEL-COMPANY";

    [Fact]
    public async Task Interview_purge_in_memory()
    {
        using var host = new JarvisApiFactory();
        await Exercise(host.Services);
    }

    internal static async Task Exercise(IServiceProvider services)
    {
        var tx = services.GetRequiredService<ICoreTransaction>(); var store = services.GetRequiredService<IRuntimeStore>();
        var sessions = services.GetRequiredService<ISessionStore>(); var privacy = services.GetRequiredService<InterviewRecordPrivacy>();
        var learning = services.GetRequiredService<LearningService>();
        var now = DateTimeOffset.UtcNow; var owner = InterviewRecords.OwnerScope;
        var record = new InterviewRecord(owner, Guid.NewGuid(), Guid.NewGuid(), Company, "Backend", new DateOnly(2026, 12, 4), "technical", null, "unknown", now, now, 1);
        var q1 = new InterviewQuestion(owner, record.Id, Guid.NewGuid(), 1, 0, Q1, null, "typed " + Q1, null, null, true, now);
        var q2 = new InterviewQuestion(owner, record.Id, Guid.NewGuid(), 1, 1, Q2, null, null, null, null, true, now);
        await tx.ExecuteAsync(async w => { await w.SaveInterviewRecordAsync(record); await w.SaveInterviewQuestionAsync(q1); await w.SaveInterviewQuestionAsync(q2); return 0; });

        var privateSession = Guid.NewGuid(); var ordinarySession = Guid.NewGuid();
        await sessions.AddAsync(new(privateSession, ActivityType.General, "Debrief", SessionStatus.Active, null, null, now, now, [],
            Messages: [new ChatMessage(Guid.NewGuid(), ChatRoles.User, Spoken, now, IsVoice: true)]));
        await sessions.AddAsync(new(ordinarySession, ActivityType.General, "Chat", SessionStatus.Active, null, null, now, now, [],
            Messages: [new ChatMessage(Guid.NewGuid(), ChatRoles.User, "An ordinary chat", now)]));
        LearningItem Card(Guid question, string prompt) => new(Guid.NewGuid(), LearningDomain.InterviewStory, "A question from a real interview", prompt, 1, 5, now, now,
            InterviewRecordId: record.Id, InterviewQuestionId: question, InterviewQuestionVersion: 1);
        var card1 = Card(q1.Id, Q1); var card2 = Card(q2.Id, Q2);
        var ordinaryCard = new LearningItem(Guid.NewGuid(), LearningDomain.SystemDesign, "Token bucket?", "Refill rate", 1, 5, now, now);
        await store.UpdateAsync(s =>
        {
            foreach (var c in new[] { card1, card2, ordinaryCard }) s.Learning[c.Id] = c;
            var practice = new VoiceCoaching(Guid.NewGuid(), privateSession, "interview-debrief", null, null, null, Guid.NewGuid(), now, InterviewRecordId: record.Id);
            s.VoiceCoachings[practice.Id] = practice;
            var turn = new VoiceTurn(Guid.NewGuid(), privateSession, ChatRoles.User, Spoken, 4, now);
            s.VoiceTurns[turn.Id] = turn;
            return 0;
        });
        await learning.ReviewAsync(card1.Id, new(Guid.NewGuid(), ReviewRating.Hard, 3), default);

        // Delete Q1: its text and its card with the card's review go; Q2, its card and the session stay.
        Assert.True(await privacy.DeleteQuestionAsync(record.Id, q1.Id));
        Assert.False(await privacy.DeleteQuestionAsync(record.Id, q1.Id));                                       // idempotent
        await store.ReadAsync(s =>
        {
            Assert.False(s.Learning.ContainsKey(card1.Id)); Assert.DoesNotContain(s.Reviews.Values, r => r.Event.LearningItemId == card1.Id);
            Assert.True(s.Learning.ContainsKey(card2.Id)); Assert.Contains(s.VoiceTurns.Values, t => t.Text == Spoken);
            return 0;
        });
        var questions = await tx.ExecuteAsync(w => w.ListInterviewQuestionsAsync(owner, record.Id));
        Assert.Equal(("", true), (questions.Single(q => q.Id == q1.Id).Text, questions.Single(q => q.Id == q1.Id).DeletedAt is not null));
        Assert.Equal(Q2, questions.Single(q => q.Id == q2.Id).Text);

        // Delete the record: every remaining copy goes; unrelated material stays.
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => privacy.DeleteRecordAsync(record.Id, 99))).StatusCode);
        Assert.True(await privacy.DeleteRecordAsync(record.Id, 1));
        Assert.False(await privacy.DeleteRecordAsync(record.Id, 1));
        await store.ReadAsync(s =>
        {
            Assert.False(s.Learning.ContainsKey(card2.Id)); Assert.True(s.Learning.ContainsKey(ordinaryCard.Id));
            Assert.DoesNotContain(s.VoiceTurns.Values, t => t.SessionId == privateSession);
            Assert.DoesNotContain(s.VoiceCoachings.Values, p => p.InterviewRecordId == record.Id);
            Assert.Contains(privateSession, s.RetiredSessions);
            return 0;
        });
        Assert.Empty((await sessions.GetAsync(privateSession))!.Messages ?? []);
        Assert.Equal("An ordinary chat", (await sessions.GetAsync(ordinarySession))!.Messages!.Single().Text);
        var exported = JsonSerializer.Serialize(await services.GetRequiredService<IPrivacyStore>().ExportAsync(DateTimeOffset.UtcNow));
        foreach (var sentinel in new[] { Q1, Q2, Spoken, Company }) Assert.DoesNotContain(sentinel, exported);
        Assert.Equal(2, (await tx.ExecuteAsync(w => w.ListInterviewQuestionsAsync(owner, record.Id))).Count);   // ids kept, never reused
    }
}
