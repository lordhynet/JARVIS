using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Interviews;

/// <summary>
/// ADR 0056 slice 3: creating and editing remembered interviews on the owner's private page. Every change is one core transaction that
/// checks and advances the record revision, so a stale page is refused rather than overwriting newer content. Deletion stays with
/// <see cref="InterviewRecordPrivacy"/>, which purges every copy. No model is used.
/// </summary>
public sealed class InterviewRecordService(ICoreTransaction transaction, TimeProvider clock)
{
    private const string Owner = InterviewRecords.OwnerScope;

    public Task<IReadOnlyList<InterviewRecord>> ListAsync(CancellationToken ct) => transaction.ExecuteAsync<IReadOnlyList<InterviewRecord>>(async w =>
        (await w.ListInterviewRecordsAsync(Owner)).Where(r => r.DeletedAt is null).ToArray(), ct);

    public Task<InterviewRecordView> GetAsync(Guid id, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var record = Live(await w.ReadInterviewRecordAsync(Owner, id));
        return new InterviewRecordView(record, (await w.ListInterviewQuestionsAsync(Owner, id)).Where(q => q.DeletedAt is null).ToArray());
    }, ct);

    /// <summary>Creates a record. Replaying the same request returns it while it still holds what was asked; anything else is a 409.</summary>
    public Task<InterviewRecord> CreateAsync(CreateInterviewRecordRequest request, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        Guard.Require(request.RequestId != Guid.Empty, 400, "A request id is required.");
        var company = request.Company?.Trim() ?? ""; var role = request.Role?.Trim() ?? ""; var note = Blank(request.Note);
        if (await w.ReadInterviewRecordByRequestAsync(Owner, request.RequestId) is { } previous)
        {
            var record = Live(previous);
            Guard.Require((record.Company, record.Role, record.Date, record.Stage, record.Note, record.Outcome) == (company, role, request.Date, request.Stage, note, request.Outcome),
                409, "That request was used for a different interview, or the interview has changed since.");
            return record;
        }
        var now = clock.GetUtcNow();
        var created = new InterviewRecord(Owner, Guid.NewGuid(), request.RequestId, company, role, request.Date, request.Stage, note, request.Outcome, now, now, 1);
        InterviewRecords.Validate(created);
        await w.SaveInterviewRecordAsync(created);
        return created;
    }, ct);

    public Task<InterviewRecord> UpdateAsync(Guid id, UpdateInterviewRecordRequest request, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var current = Current(await w.ReadInterviewRecordAsync(Owner, id), request.ExpectedRevision);
        var updated = current with
        {
            Company = request.Company?.Trim() ?? "", Role = request.Role?.Trim() ?? "", Date = request.Date, Stage = request.Stage, Note = Blank(request.Note),
            Outcome = request.Outcome, UpdatedAt = clock.GetUtcNow(), Revision = current.Revision + 1,
        };
        InterviewRecords.Validate(updated);
        await w.SaveInterviewRecordAsync(updated);
        return updated;
    }, ct);

    /// <summary>
    /// Adds or edits one question by its caller-chosen id, at the expected record revision. A new id adds the question at the end (or the
    /// given position); an existing id is revised by the version rule (a text or answer change advances its version; a move doesn't). A
    /// deleted question's id is never reused. The record revision advances with every change.
    /// </summary>
    public Task<InterviewRecordView> SaveQuestionAsync(Guid recordId, Guid questionId, SaveInterviewQuestionRequest request, CancellationToken ct) =>
        transaction.ExecuteAsync(async w =>
        {
            Guard.Require(questionId != Guid.Empty, 400, "A question id is required.");
            var record = Current(await w.ReadInterviewRecordAsync(Owner, recordId), request.ExpectedRecordRevision);
            var questions = await w.ListInterviewQuestionsAsync(Owner, recordId);
            var now = clock.GetUtcNow(); var text = request.Text?.Trim() ?? ""; var answer = Blank(request.AnswerText);
            var existing = questions.SingleOrDefault(q => q.Id == questionId);
            InterviewQuestion saved;
            if (existing is null)
            {
                var position = request.Position ?? (questions.Where(q => q.DeletedAt is null).Select(q => q.Position).DefaultIfEmpty(-1).Max() + 1);
                saved = new InterviewQuestion(Owner, recordId, questionId, 1, position, text, null, answer, null, null, false, now);
                InterviewRecords.Validate(saved);
            }
            else
            {
                Guard.Require(existing.AnswerTurnId is null || answer is null, 409, "That answer was captured by voice; edit it there, not as text.");
                saved = InterviewRecords.Revise(existing, existing with
                {
                    Text = text, AnswerText = existing.AnswerTurnId is null ? answer : null, Position = request.Position ?? existing.Position,
                }, now);
            }
            await w.SaveInterviewQuestionAsync(saved);
            var revised = record with { UpdatedAt = now, Revision = record.Revision + 1 };
            await w.SaveInterviewRecordAsync(revised);
            return new InterviewRecordView(revised, (await w.ListInterviewQuestionsAsync(Owner, recordId)).Where(q => q.DeletedAt is null).ToArray());
        }, ct);

    /// <summary>ADR 0056 §3: the deterministic comparison of the record's questions against the owner's current stories and CV claims.</summary>
    public Task<InterviewComparisonView> CompareAsync(Guid id, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var record = Live(await w.ReadInterviewRecordAsync(Owner, id));
        return InterviewComparison.For(record, await w.ListInterviewQuestionsAsync(Owner, id), w.Runtime.Stories.Values);
    }, ct);

    /// <summary>The owner confirms a weak or generic mark, or clears it (null), at the expected record revision. A mark isn't content.</summary>
    public Task<InterviewRecordView> MarkQuestionAsync(Guid recordId, Guid questionId, MarkInterviewQuestionRequest request, CancellationToken ct) =>
        transaction.ExecuteAsync(async w =>
        {
            var record = Current(await w.ReadInterviewRecordAsync(Owner, recordId), request.ExpectedRecordRevision);
            var question = (await w.ListInterviewQuestionsAsync(Owner, recordId)).SingleOrDefault(q => q.Id == questionId);
            Guard.Require(question is not null, 404, "There's no question with that id.");
            var now = clock.GetUtcNow();
            await w.SaveInterviewQuestionAsync(InterviewRecords.Revise(question!, question! with { Weak = request.Weak }, now));
            var revised = record with { UpdatedAt = now, Revision = record.Revision + 1 };
            await w.SaveInterviewRecordAsync(revised);
            return new InterviewRecordView(revised, (await w.ListInterviewQuestionsAsync(Owner, recordId)).Where(q => q.DeletedAt is null).ToArray());
        }, ct);

    private static InterviewRecord Live(InterviewRecord? record)
    {
        Guard.Require(record is { DeletedAt: null }, 404, "There's no interview with that id.");
        return record!;
    }

    private static InterviewRecord Current(InterviewRecord? record, int expectedRevision)
    {
        var live = Live(record);
        Guard.Require(live.Revision == expectedRevision, 409, "The interview changed. Reload it and try again.");
        return live;
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
