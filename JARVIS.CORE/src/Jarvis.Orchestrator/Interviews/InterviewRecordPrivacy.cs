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
        var state = w.Runtime;
        var cards = state.Learning.Values.Where(c => c.InterviewQuestionId == questionId).Select(c => c.Id).ToHashSet();
        if (cards.Count > 0) LearningCardRemoval.Remove(state, cards, at);
        await PurgeQuestionCopiesAsync(state, w.UpdateSessionAsync, recordId, questionId, at);
        return true;
    }, ct);

    /// <summary>
    /// ADR 0056 §4a R3: inside the record's private capture sessions, removes exactly the copies tagged with one question (its canonical
    /// turns, coaching answers, session messages, tool invocations and provider results; the coaching receipts lose their fingerprints) and
    /// clears the mixed derived objects (summary, checkpoints, handoff, pending projections), which are rebuilt only from what remains.
    /// Other questions' copies and untagged turns are kept. The deleted question row (its id kept, never reused) is the fence that refuses a
    /// later capture for it (<see cref="RequireCaptureTarget"/>).
    /// </summary>
    internal static async Task PurgeQuestionCopiesAsync(RuntimeState state, Func<Guid, Func<ConversationSession, ConversationSession>, Task<ConversationSession?>>? update,
        Guid recordId, Guid questionId, DateTimeOffset at)
    {
        var sessions = state.VoiceCoachings.Values.Where(p => p.InterviewRecordId == recordId).Select(p => p.SessionId).ToHashSet();
        if (sessions.Count == 0) return;
        var turns = state.VoiceTurns.Values.Where(v => v.InterviewQuestionId == questionId && sessions.Contains(v.SessionId)).Select(v => v.Id).ToHashSet();
        foreach (var turn in turns) { Workflows.AgentRuntime.InvalidateSource(state, "voice", turn); state.VoiceTurns.Remove(turn); }
        // ILIN-2: every answer of the question, including one already purged earlier, loses its receipts' fingerprints; the live ones are purged.
        var attempts = state.CoachingAttempts.Values.Where(a => a.InterviewQuestionId == questionId && sessions.Contains(a.SessionId)).ToArray();
        foreach (var attempt in attempts.Where(a => a.DeletedAt is null)) Coaching.CoachingService.Purge(state, attempt, at);
        var purged = attempts.Select(a => a.Id).ToHashSet();
        foreach (var (key, receipt) in state.CoachingOperations.Where(p => purged.Contains(p.Value.AttemptId)).ToArray())
            state.CoachingOperations[key] = receipt with { Fingerprint = "" };
        foreach (var tool in state.Tools.Values.Where(t => t.Invocation.InterviewQuestionId == questionId && sessions.Contains(t.Invocation.SessionId)).ToArray())
            state.Tools.Remove(tool.Invocation.Id);
        foreach (var result in state.ProviderResults.Values.Where(r => r.InterviewQuestionId == questionId && sessions.Contains(r.ScopeId)).ToArray())
        {
            state.ProviderResults.Remove(result.Id);
            if (state.ProviderAttempts.TryGetValue(result.Id, out var attempt)) state.ProviderAttempts[result.Id] = attempt with { Fingerprint = "", SourceDeleted = true };
        }
        // ILIN-2: the record's practices no longer point at the removed turns and answers (Q2's references stay, in order).
        foreach (var practice in state.VoiceCoachings.Values.Where(p => p.InterviewRecordId == recordId).ToArray())
            state.VoiceCoachings[practice.Id] = WithoutReferences(practice, purged, turns);
        Guard.Require(update is not null, 503, "Private interview deletion requires the composite session transaction.");
        foreach (var session in sessions)
            await update!(session, s => s with
            {
                Messages = (s.Messages ?? []).Where(m => m.InterviewQuestionId != questionId).ToArray(),
                Checkpoints = [], Handoff = null, PendingVoiceProjectionIds = [], VoiceSummary = null, UpdatedAt = at,
            });
    }

    /// <summary>
    /// The capture fence: a write tagged with a question is accepted only while its record is live and the question isn't deleted (a new
    /// question id is fine; a deleted one is never reused).
    /// </summary>
    public static async Task RequireCaptureTarget(ICoreTransactionWrites w, Guid recordId, Guid questionId)
    {
        Guard.Require(recordId != Guid.Empty && questionId != Guid.Empty, 400, "An interview and a question are required.");   // ILIN-L1
        var record = await w.ReadInterviewRecordAsync(InterviewRecords.OwnerScope, recordId);
        Guard.Require(record is { DeletedAt: null }, 409, "That interview was deleted.");
        var question = (await w.ListInterviewQuestionsAsync(InterviewRecords.OwnerScope, recordId)).SingleOrDefault(q => q.Id == questionId);
        Guard.Require(question is not { DeletedAt: not null }, 409, "That question was deleted.");
    }

    // Removes references to purged answers and turns from a practice. When both scenario lists are filled they run in parallel (one answer
    // turn per coaching attempt), so a pair is dropped together whenever either side was removed.
    private static VoiceCoaching WithoutReferences(VoiceCoaching practice, IReadOnlySet<Guid> attempts, IReadOnlySet<Guid> turns)
    {
        IReadOnlyList<Guid>? scenarioAttempts = practice.ScenarioAttempts, scenarioAnswers = practice.ScenarioAnswers;
        if (scenarioAttempts is { } a && scenarioAnswers is { } t && a.Count == t.Count)
        {
            var keep = Enumerable.Range(0, a.Count).Where(i => !attempts.Contains(a[i]) && !turns.Contains(t[i])).ToArray();
            scenarioAttempts = keep.Select(i => a[i]).ToArray(); scenarioAnswers = keep.Select(i => t[i]).ToArray();
        }
        else
        {
            scenarioAttempts = scenarioAttempts?.Where(id => !attempts.Contains(id)).ToArray();
            scenarioAnswers = scenarioAnswers?.Where(id => !turns.Contains(id)).ToArray();
        }
        return practice with
        {
            ScenarioAttempts = scenarioAttempts, ScenarioAnswers = scenarioAnswers,
            AttemptId = practice.AttemptId is { } attempt && attempts.Contains(attempt) ? null : practice.AttemptId,
            AnswerUtteranceId = practice.AnswerUtteranceId is { } answer && turns.Contains(answer) ? null : practice.AnswerUtteranceId,
        };
    }

    private static InterviewQuestion Redacted(InterviewQuestion q, DateTimeOffset at) =>
        q with { Text = "", AnswerTurnId = null, AnswerText = null, StoryIds = null, Links = null, Weak = null, Drill = false, DeletedAt = at, UpdatedAt = at };
}
