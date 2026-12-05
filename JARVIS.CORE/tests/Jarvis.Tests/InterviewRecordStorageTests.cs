using Jarvis.Contracts;
using Jarvis.Orchestrator.Interviews;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0056 slice 1: remembered interview storage. Records and questions on memory and PostgreSQL: one record per request id, the caps,
// stable question ids with the version rule, soft deletion, staged reads inside a transaction, rollback, export and erasure. No routes.
public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Interview_records_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString);
        await InterviewRecordStorageTests.Exercise(host.Services);
    }
}

public sealed class InterviewRecordStorageTests
{
    private const string Owner = InterviewRecords.OwnerScope;
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-05T03:30Z");
    private static InterviewRecord Record(string company = "Acme", Guid? request = null) => new(Owner, Guid.NewGuid(), request ?? Guid.NewGuid(), company,
        "Backend engineer", new DateOnly(2026, 12, 4), "technical", null, "unknown", Now, Now, 1);
    private static InterviewQuestion Question(Guid record, int position, string text = "Design a rate limiter") =>
        new(Owner, record, Guid.NewGuid(), 1, position, text, null, null, null, null, false, Now);

    [Fact]
    public async Task Interview_records_in_memory()
    {
        using var host = new JarvisApiFactory();
        await Exercise(host.Services);
    }

    internal static async Task Exercise(IServiceProvider services)
    {
        var tx = services.GetRequiredService<ICoreTransaction>();
        Task<T> Do<T>(Func<ICoreTransactionWrites, Task<T>> f) => tx.ExecuteAsync(f);
        Task Save(InterviewRecord r) => Do(async w => { await w.SaveInterviewRecordAsync(r); return 0; });
        Task SaveQ(InterviewQuestion q) => Do(async w => { await w.SaveInterviewQuestionAsync(q); return 0; });
        async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

        var acme = Record(); await Save(acme);
        Assert.Equal("Acme", (await Do(w => w.ReadInterviewRecordByRequestAsync(Owner, acme.RequestId)))!.Company);
        Assert.Equal(409, await Status(() => Save(Record("Other") with { RequestId = acme.RequestId })));         // one record per request id
        await Save(acme with { Outcome = "offer", Revision = 2 });                                                  // the same record keeps it
        Assert.Equal(("offer", 2), ((await Do(w => w.ReadInterviewRecordAsync(Owner, acme.Id)))!.Outcome, (await Do(w => w.ReadInterviewRecordAsync(Owner, acme.Id)))!.Revision));

        // Questions: stable ids, a reorder keeps the version, a text change advances it; ids can't move between records.
        var q1 = Question(acme.Id, 0); var q2 = Question(acme.Id, 1, "Tell me about a failure");
        await SaveQ(q1); await SaveQ(q2);
        var reordered = InterviewRecords.Revise(q1, q1 with { Position = 2 }, Now);
        Assert.Equal(1, reordered.Version); await SaveQ(reordered);
        var reworded = InterviewRecords.Revise(reordered, reordered with { Text = "Design a distributed rate limiter" }, Now);
        Assert.Equal(2, reworded.Version); await SaveQ(reworded);
        var answered = InterviewRecords.Revise(reworded, reworded with { AnswerText = "Token buckets per tenant" }, Now);
        Assert.Equal(3, answered.Version); await SaveQ(answered);
        var listed = await Do(w => w.ListInterviewQuestionsAsync(Owner, acme.Id));
        Assert.Equal([q2.Id, q1.Id], listed.Select(q => q.Id).ToArray());                                          // by position
        Assert.Equal((3, "Token buckets per tenant"), (listed[1].Version, listed[1].AnswerText));
        var beta = Record("Beta"); await Save(beta);
        Assert.Equal(409, await Status(() => SaveQ(q2 with { RecordId = beta.Id })));
        await SaveQ(answered with { DeletedAt = Now });                                                             // soft delete keeps the id
        Assert.Equal(404, Assert.Throws<DomainException>(() => InterviewRecords.Revise(answered with { DeletedAt = Now }, answered, Now)).StatusCode);
        Assert.Equal(2, (await Do(w => w.ListInterviewQuestionsAsync(Owner, acme.Id))).Count);

        // The live-question cap: 30 per interview, deleted questions don't count.
        await Do(async w => { for (var i = 0; i < InterviewLimits.Questions - 1; i++) await w.SaveInterviewQuestionAsync(Question(beta.Id, i)); return 0; });
        var last = Question(beta.Id, 99); await SaveQ(last);
        Assert.Equal(409, await Status(() => SaveQ(Question(beta.Id, 100))));
        await SaveQ(last with { DeletedAt = Now });
        await SaveQ(Question(beta.Id, 101));

        // Inside one transaction a staged record is read back and listed; a failure afterwards writes nothing.
        var staged = Record("Staged");
        var seen = await Assert.ThrowsAsync<InvalidOperationException>(() => Do<int>(async w =>
        {
            await w.SaveInterviewRecordAsync(staged);
            var read = await w.ReadInterviewRecordByRequestAsync(Owner, staged.RequestId);
            var count = (await w.ListInterviewRecordsAsync(Owner)).Count;
            throw new InvalidOperationException($"{read?.Company}:{count}");
        }));
        Assert.Equal("Staged:3", seen.Message);
        Assert.Null(await Do(w => w.ReadInterviewRecordAsync(Owner, staged.Id)));

        var privacy = services.GetRequiredService<IPrivacyStore>();
        var exported = await privacy.ExportAsync(DateTimeOffset.UtcNow);
        Assert.Equal(2, exported.InterviewRecords!.Count);
        Assert.Equal(2 + InterviewLimits.Questions + 1, exported.InterviewQuestions!.Count);
        var status = await privacy.StatusAsync();
        await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        var erased = await privacy.ExportAsync(DateTimeOffset.UtcNow);
        Assert.Null(erased.InterviewRecords); Assert.Null(erased.InterviewQuestions);
    }

    [Fact]
    public void Records_and_questions_are_validated()
    {
        static int Status(Action a) => Assert.Throws<DomainException>(a).StatusCode;
        var record = Record();
        InterviewRecords.Validate(record);
        Assert.Equal(400, Status(() => InterviewRecords.Validate(record with { Company = new string('c', 121) })));
        Assert.Equal(400, Status(() => InterviewRecords.Validate(record with { Stage = "lunch" })));
        Assert.Equal(400, Status(() => InterviewRecords.Validate(record with { Outcome = "hired" })));
        Assert.Equal(400, Status(() => InterviewRecords.Validate(record with { Note = new string('n', 2_001) })));
        var question = Question(record.Id, 0);
        Assert.Equal(400, Status(() => InterviewRecords.Validate(question with { Text = new string('t', 1_201) })));
        Assert.Equal(400, Status(() => InterviewRecords.Validate(question with { AnswerTurnId = Guid.NewGuid(), AnswerText = "typed" })));   // not both
        Assert.Equal(400, Status(() => InterviewRecords.Validate(question with { AnswerText = new string('a', 4_001) })));
        Assert.Equal(400, Status(() => InterviewRecords.Validate(question with { Weak = "bad" })));
        Assert.Equal(409, Status(() => InterviewRecords.Revise(question, question with { Id = Guid.NewGuid() }, Now)));
        var marked = InterviewRecords.Revise(question, question with { Weak = "generic", Drill = true, StoryIds = [Guid.NewGuid()] }, Now);
        Assert.Equal(1, marked.Version);                                                                     // marks and links aren't content
    }
}
