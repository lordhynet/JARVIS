using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Interviews;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0056 slice 5b: the voice debrief. Started from the interview page (epoch and revision, consent to cloud voice; replay returns the
// same debrief), it runs in its own private session through core_coaching: question, answer, question, answer, "That's all". Each capture
// is a canonical captured turn: the question row is saved with its text, the answer row with the turn id; the turn and its session message
// carry the question's id; the opening prompt asks the first question and "That's all" is untagged. Typed or restricted text is refused.
// Deleting a question afterwards removes its tagged turns and messages and refuses a late capture for it, while the debrief continues
// for the next question. Memory and PostgreSQL.
public sealed class InterviewDebriefTests
{
    private const string Interviews = "/api/interviews";

    internal static async Task Exercise(IServiceProvider services, HttpClient client)
    {
        var status = await services.GetRequiredService<IPrivacyReader>().StatusAsync();
        client.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var tx = services.GetRequiredService<ICoreTransaction>(); var store = services.GetRequiredService<IRuntimeStore>(); var sessions = services.GetRequiredService<ISessionStore>();
        var record = await LifeScenarioTests.Post<InterviewRecord>(client, Interviews, new CreateInterviewRecordRequest(Guid.NewGuid(), "Acme", "Engineer", new DateOnly(2026, 12, 4), "technical"));

        // Start: consent required; a stale revision is refused; a replay returns the same debrief.
        var start = new StartInterviewDebriefRequest(Guid.NewGuid(), 1, true);
        using (var noConsent = await client.PostAsJsonAsync($"{Interviews}/{record.Id}/debrief", start with { ConfirmCloudVoice = false }, LifeScenarioTests.Json))
            Assert.Equal(HttpStatusCode.BadRequest, noConsent.StatusCode);
        using (var stale = await client.PostAsJsonAsync($"{Interviews}/{record.Id}/debrief", start with { RequestId = Guid.NewGuid(), ExpectedRecordRevision = 9 }, LifeScenarioTests.Json))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var debrief = await LifeScenarioTests.Post<InterviewDebriefStart>(client, $"{Interviews}/{record.Id}/debrief", start);
        Assert.Equal(debrief, await LifeScenarioTests.Post<InterviewDebriefStart>(client, $"{Interviews}/{record.Id}/debrief", start));
        var session = debrief.SessionId;
        Assert.Equal("Interview debrief", (await sessions.GetAsync(session))!.Title);                          // generic title, no private text

        var current = await RecordedInterviewFixture.Run(services, session, "current");
        Assert.Equal(InterviewDebrief.FirstPrompt, current!.Prompt!.Question);

        // Typed (restricted) text is refused.
        var typed = await RecordedInterviewFixture.Say(services, session, "How did you shard it?", restricted: true);
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => RecordedInterviewFixture.Run(services, session, "answer", typed))).StatusCode);

        // Q1 and its answer.
        var q1Turn = await RecordedInterviewFixture.Say(services, session, "How did you shard the orders table?");
        var afterQ1 = await RecordedInterviewFixture.Run(services, session, "answer", q1Turn);
        Assert.Equal((InterviewDebrief.AwaitingAnswer, InterviewDebrief.AnswerPrompt), (afterQ1!.Status, afterQ1.Prompt!.Question));
        Assert.Equal(afterQ1.Status, (await RecordedInterviewFixture.Run(services, session, "answer", q1Turn))!.Status);   // replay changes nothing
        var a1Turn = await RecordedInterviewFixture.Say(services, session, "By customer id, with a lookup table for moves.");
        Assert.Equal(InterviewDebrief.NextPrompt, (await RecordedInterviewFixture.Run(services, session, "answer", a1Turn))!.Prompt!.Question);

        // Q2 and its answer, then "That's all".
        var q2Turn = await RecordedInterviewFixture.Say(services, session, "Why Kafka over RabbitMQ?");
        await RecordedInterviewFixture.Run(services, session, "answer", q2Turn);
        var a2Turn = await RecordedInterviewFixture.Say(services, session, "Replay and ordering per partition.");
        await RecordedInterviewFixture.Run(services, session, "answer", a2Turn);
        var done = await RecordedInterviewFixture.Say(services, session, "That's all.");
        var finished = await RecordedInterviewFixture.Run(services, session, "answer", done);
        Assert.Equal(InterviewDebrief.Completed, finished!.Status); Assert.Null(finished.Prompt);
        Assert.Equal(InterviewDebrief.Completed, (await RecordedInterviewFixture.Run(services, session, "stop", done))!.Status);   // IDEB-L1

        // The record holds both questions: the question text, and the answer as the captured turn's id.
        var questions = (await tx.ExecuteAsync(w => w.ListInterviewQuestionsAsync(InterviewRecords.OwnerScope, record.Id))).OrderBy(q => q.Position).ToArray();
        Assert.Equal(["How did you shard the orders table?", "Why Kafka over RabbitMQ?"], questions.Select(q => q.Text).ToArray());
        Assert.Equal([a1Turn, a2Turn], questions.Select(q => q.AnswerTurnId!.Value).ToArray());
        Assert.All(questions, q => Assert.Null(q.AnswerText));

        // The turns and messages carry their question; "That's all" carries none.
        var turns = await store.ReadAsync(s => s.VoiceTurns.Values.Where(v => v.SessionId == session).ToDictionary(v => v.Id, v => v.InterviewQuestionId));
        Assert.Equal((questions[0].Id, questions[0].Id, questions[1].Id, questions[1].Id), (turns[q1Turn], turns[a1Turn], turns[q2Turn], turns[a2Turn]));
        Assert.Null(turns[done]);
        var messages = (await sessions.GetAsync(session))!.Messages!.ToDictionary(m => m.RequestId, m => m.InterviewQuestionId);
        Assert.Equal((questions[0].Id, questions[1].Id, (Guid?)null), (messages[a1Turn], messages[a2Turn], messages[done]));

        // Deleting Q1 removes its tagged turns and messages; Q2's stay.
        Assert.True(await services.GetRequiredService<InterviewRecordPrivacy>().DeleteQuestionAsync(record.Id, questions[0].Id));
        var left = await store.ReadAsync(s => s.VoiceTurns.Values.Where(v => v.SessionId == session).Select(v => v.Id).ToHashSet());
        Assert.DoesNotContain(q1Turn, left); Assert.DoesNotContain(a1Turn, left); Assert.Contains(a2Turn, left);
        var keptMessages = (await sessions.GetAsync(session))!.Messages!.Select(m => m.RequestId).ToHashSet();
        Assert.DoesNotContain(a1Turn, keptMessages); Assert.Contains(a2Turn, keptMessages);
    }

    [Fact]
    public async Task A_voice_debrief_captures_questions_and_answers_in_memory()
    {
        using var host = new JarvisApiFactory(); using var client = host.CreateAuthorisedClient();
        await Exercise(host.Services, client);
    }

    [Fact]
    public async Task A_late_capture_for_a_deleted_question_is_refused_and_the_debrief_continues()
    {
        using var host = new JarvisApiFactory(); using var client = host.CreateAuthorisedClient(); var services = host.Services;
        var status = await services.GetRequiredService<IPrivacyReader>().StatusAsync();
        client.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var record = await LifeScenarioTests.Post<InterviewRecord>(client, Interviews, new CreateInterviewRecordRequest(Guid.NewGuid(), "Acme", "Engineer", new DateOnly(2026, 12, 4), "technical"));
        var debrief = await LifeScenarioTests.Post<InterviewDebriefStart>(client, $"{Interviews}/{record.Id}/debrief", new StartInterviewDebriefRequest(Guid.NewGuid(), 1, true));
        var q1 = await RecordedInterviewFixture.Say(services, debrief.SessionId, "What is a bloom filter?");
        await RecordedInterviewFixture.Run(services, debrief.SessionId, "answer", q1);
        var awaited = await services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.VoiceCoachings[debrief.DebriefId].DebriefQuestionId!.Value);
        Assert.True(await services.GetRequiredService<InterviewRecordPrivacy>().DeleteQuestionAsync(record.Id, awaited));

        // The awaited question was deleted: its late answer is refused, nothing is written.
        var late = await RecordedInterviewFixture.Say(services, debrief.SessionId, "A probabilistic set.");
        Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => RecordedInterviewFixture.Run(services, debrief.SessionId, "answer", late))).StatusCode);
        Assert.Null(await services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.VoiceTurns[late].InterviewQuestionId));

        // IDEB-1: the debrief moves on to the next question, and Q2 is captured and tagged while Q1 stays deleted.
        var moved = await RecordedInterviewFixture.Run(services, debrief.SessionId, "current");
        Assert.Equal((InterviewDebrief.AwaitingQuestion, InterviewDebrief.NextPrompt), (moved!.Status, moved.Prompt!.Question));
        var q2 = await RecordedInterviewFixture.Say(services, debrief.SessionId, "How does a skip list work?");
        await RecordedInterviewFixture.Run(services, debrief.SessionId, "answer", q2);
        var a2 = await RecordedInterviewFixture.Say(services, debrief.SessionId, "Layered linked lists with random promotion.");
        Assert.Equal(InterviewDebrief.AwaitingQuestion, (await RecordedInterviewFixture.Run(services, debrief.SessionId, "answer", a2))!.Status);
        var rows = await services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ListInterviewQuestionsAsync(InterviewRecords.OwnerScope, record.Id));
        var second = rows.Single(q => q.DeletedAt is null);
        Assert.Equal(("How does a skip list work?", a2), (second.Text, second.AnswerTurnId!.Value));
        Assert.NotNull(rows.Single(q => q.Id == awaited).DeletedAt);
        Assert.Equal(second.Id, await services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.VoiceTurns[a2].InterviewQuestionId));

        // Deleting the whole interview retires the debrief session: any further capture is refused.
        Assert.True(await services.GetRequiredService<InterviewRecordPrivacy>().DeleteRecordAsync(record.Id, (await services.GetRequiredService<ICoreTransaction>()
            .ExecuteAsync(w => w.ReadInterviewRecordAsync(InterviewRecords.OwnerScope, record.Id)))!.Revision));
        await Assert.ThrowsAnyAsync<Exception>(() => RecordedInterviewFixture.Run(services, debrief.SessionId, "current"));
    }

    // IDEB-2 (§4): a voice answer is a new question version, so a drill card approved for the earlier version is retired.
    [Fact]
    public async Task A_voice_answer_retires_a_drill_made_from_the_earlier_version()
    {
        using var host = new JarvisApiFactory(); using var client = host.CreateAuthorisedClient(); var services = host.Services;
        var status = await services.GetRequiredService<IPrivacyReader>().StatusAsync();
        client.DefaultRequestHeaders.Add("X-Jarvis-Data-Epoch", status.Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var record = await LifeScenarioTests.Post<InterviewRecord>(client, Interviews, new CreateInterviewRecordRequest(Guid.NewGuid(), "Acme", "Engineer", new DateOnly(2026, 12, 4), "technical"));
        var debrief = await LifeScenarioTests.Post<InterviewDebriefStart>(client, $"{Interviews}/{record.Id}/debrief", new StartInterviewDebriefRequest(Guid.NewGuid(), 1, true));
        var q1 = await RecordedInterviewFixture.Say(services, debrief.SessionId, "What is consistent hashing?");
        await RecordedInterviewFixture.Run(services, debrief.SessionId, "answer", q1);
        var view = (await client.GetFromJsonAsync<InterviewRecordView>($"{Interviews}/{record.Id}", LifeScenarioTests.Json))!;
        var question = view.Questions.Single();
        using (var mark = await client.PutAsJsonAsync($"{Interviews}/{record.Id}/questions/{question.Id}/mark", new MarkInterviewQuestionRequest(view.Record.Revision, "weak"), LifeScenarioTests.Json))
            Assert.True(mark.IsSuccessStatusCode);
        var drill = await LifeScenarioTests.Post<InterviewDrillResult>(client, $"{Interviews}/{record.Id}/questions/{question.Id}/drill", new ApproveInterviewDrillRequest(view.Record.Revision + 1, 1));

        var a1 = await RecordedInterviewFixture.Say(services, debrief.SessionId, "A ring of nodes so few keys move on resize.");
        await RecordedInterviewFixture.Run(services, debrief.SessionId, "answer", a1);
        var answered = (await client.GetFromJsonAsync<InterviewRecordView>($"{Interviews}/{record.Id}", LifeScenarioTests.Json))!.Questions.Single();
        Assert.Equal((2, false, a1), (answered.Version, answered.Drill, answered.AnswerTurnId!.Value));
        Assert.False(await services.GetRequiredService<IRuntimeStore>().ReadAsync(s => s.Learning.ContainsKey(drill.CardId)));
    }

    [Fact]
    public void That_s_all_is_recognised_in_its_spoken_forms()
    {
        foreach (var said in new[] { "That's all", "that's all.", "That is all!", "Thats it", "that's everything" }) Assert.True(InterviewDebrief.IsThatsAll(said), said);
        foreach (var said in new[] { "That's all I said about caching", "All of it", "That's" }) Assert.False(InterviewDebrief.IsThatsAll(said), said);
    }
}

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Interview_debrief_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString); using var client = host.AuthorisedClient();
        await InterviewDebriefTests.Exercise(host.Services, client);
    }
}
