using Jarvis.Contracts;
using Jarvis.Orchestrator.Recordings;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Interviews;

/// <summary>
/// ADR 0056 §4a: deleting a remembered interview, or one of its questions, removes every copy in one core transaction. Deleted rows keep
/// their ids (never reused) with their private text cleared. Cards go through the shared card removal; the record's private capture
/// sessions go through the recording purge's session purge and composite session redaction. Nothing new is purged by a second engine.
/// </summary>
public sealed class InterviewRecordPrivacy(ICoreTransaction transaction, TimeProvider clock)
{
    public const string Removed = "removed";

    /// <summary>Deletes a record and everything derived from it. A second delete of a deleted record is false and changes nothing.</summary>
    public Task<bool> DeleteRecordAsync(Guid recordId, int expectedRevision, CancellationToken ct = default) => transaction.ExecuteAsync(async w =>
    {
        var owner = InterviewRecords.OwnerScope; var at = clock.GetUtcNow();
        var record = await w.ReadInterviewRecordAsync(owner, recordId);
        Guard.Require(record is not null, 404, "There's no interview with that id.");
        if (record!.DeletedAt is not null) return false;
        Guard.Require(record.Revision == expectedRevision, 409, "That interview changed. Reload it and try again.");
        await w.SaveInterviewRecordAsync(record with { Company = Removed, Role = Removed, Note = null, DeletedAt = at, UpdatedAt = at, Revision = record.Revision + 1 });
        foreach (var question in (await w.ListInterviewQuestionsAsync(owner, recordId)).Where(q => q.DeletedAt is null))
            await w.SaveInterviewQuestionAsync(Redacted(question, at));
        var state = w.Runtime;
        var cards = state.Learning.Values.Where(c => c.InterviewRecordId == recordId).Select(c => c.Id).ToHashSet();
        if (cards.Count > 0) LearningCardRemoval.Remove(state, cards, at);
        var practices = state.VoiceCoachings.Values.Where(p => p.InterviewRecordId == recordId).ToArray();
        foreach (var practice in practices) RecordedPracticePrivacy.PurgeSession(state, practice, at);
        await RecordedPracticePrivacy.RedactSessionsAsync(state, w.UpdateSessionAsync, practices.Select(p => p.SessionId), at);
        return true;
    }, ct);

    /// <summary>
    /// Deletes one question: its row is redacted and its cards (with their reviews, recalls, receipts and attempts) are removed. Other
    /// questions and the record's sessions are kept. Per-question capture copies (turns, coaching answers, messages) are tagged by the
    /// voice capture slice, which extends this deletion to them; until capture exists, the question row and its cards are its only copies.
    /// </summary>
    public Task<bool> DeleteQuestionAsync(Guid recordId, Guid questionId, CancellationToken ct = default) => transaction.ExecuteAsync(async w =>
    {
        var owner = InterviewRecords.OwnerScope; var at = clock.GetUtcNow();
        var record = await w.ReadInterviewRecordAsync(owner, recordId);
        Guard.Require(record is { DeletedAt: null }, 404, "There's no interview with that id.");
        var question = (await w.ListInterviewQuestionsAsync(owner, recordId)).SingleOrDefault(q => q.Id == questionId);
        Guard.Require(question is not null, 404, "There's no question with that id.");
        if (question!.DeletedAt is not null) return false;
        await w.SaveInterviewQuestionAsync(Redacted(question, at));
        var cards = w.Runtime.Learning.Values.Where(c => c.InterviewQuestionId == questionId).Select(c => c.Id).ToHashSet();
        if (cards.Count > 0) LearningCardRemoval.Remove(w.Runtime, cards, at);
        return true;
    }, ct);

    private static InterviewQuestion Redacted(InterviewQuestion q, DateTimeOffset at) =>
        q with { Text = "", AnswerTurnId = null, AnswerText = null, StoryIds = null, Links = null, Weak = null, Drill = false, DeletedAt = at, UpdatedAt = at };
}
