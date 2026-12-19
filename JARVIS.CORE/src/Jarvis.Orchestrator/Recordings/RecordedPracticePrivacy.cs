using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;

namespace Jarvis.Orchestrator.Recordings;

public static class RecordedPracticePrivacy
{
    // ADR 0056 §1a: one classifier for private interview material, a recording (ADRs 0019–0021) or a remembered interview. Every
    // general reader and tool guard uses these, so both sources get the same exclusions.
    public static bool PrivatePractice(VoiceCoaching practice) => practice.SourceRecordingId is not null || practice.InterviewRecordId is not null;
    public static bool PrivateCard(LearningItem card) => card.SourceRecordingId is not null || card.InterviewRecordId is not null;
    public static bool PrivateSession(RuntimeState state, Guid session) => state.VoiceCoachings.Values.Any(p => PrivatePractice(p) && p.SessionId == session);
    /// <summary>
    /// What general readers may count: an attempt whose session isn't a private interview's and hasn't been retired. Deleting a private
    /// interview removes its marker but retires the session, so its attempts stay out. Retention retires an ordinary session only
    /// together with its attempts, so nothing ordinary is lost.
    /// </summary>
    public static bool OrdinarySession(RuntimeState state, Guid session) => !state.RetiredSessions.Contains(session) && !PrivateSession(state, session);
    public static ConversationSession Redact(ConversationSession session, DateTimeOffset at) => session with {
        Title = "Removed private interview practice", Status = SessionStatus.Ended, ActiveDeviceId = null, CurrentTask = null,
        Messages = [], Checkpoints = [], Handoff = null, PendingVoiceProjectionIds = [], VoiceSummary = null, UpdatedAt = at
    };
    public static async Task RedactSessionsAsync(RuntimeState state, Func<Guid, Func<ConversationSession, ConversationSession>, Task<ConversationSession?>>? update,
        IEnumerable<Guid> sessions, DateTimeOffset at)
    {
        var ids = sessions.Distinct().ToArray(); if (ids.Length == 0) return;
        Guard.Require(update is not null, 503, "Private interview deletion requires the composite session transaction.");
        foreach (var id in ids) await update(id, session => Redact(session, at));
    }
    public static IReadOnlyList<Guid> Purge(RuntimeState state, Guid recordingId, DateTimeOffset at)
    {
        var practices = state.VoiceCoachings.Values.Where(p => p.SourceRecordingId == recordingId).ToArray();
        var questions = practices.SelectMany(p => p.RecordedQuestions ?? []).ToHashSet();
        var evidence = state.Learning.Values.Concat(state.TrainingBaselines.Values).Concat(state.Reviews.Values.Select(r => r.Result)).ToArray();
        // Resolve transcript lineage only when question-only evidence needs it. A retained
        // baseline may be the last source-bearing record after ordinary card removal.
        if (evidence.Any(c => c.RecordedQuestionId is not null && c.SourceRecordingId is null) ||
            state.CreationReceipts.Values.Any(r => r.Result is { RecordedQuestionId: not null, SourceRecordingId: null }))
            foreach (var document in state.ImportedDocuments.Values.Where(d => d.SourceRecordingId == recordingId && d.DeletedAt is null))
                foreach (var question in RecordedInterviewPractice.Questions(state, document, matchStories: false)) questions.Add(question.Id);
        foreach (var card in evidence.Where(c => c.SourceRecordingId == recordingId))
            if (card.RecordedQuestionId is { } question) questions.Add(question);
        foreach (var practice in practices) PurgeSession(state, practice, at);
        var cardIds = evidence.Where(c => c.SourceRecordingId == recordingId || c.RecordedQuestionId is { } question && questions.Contains(question)).Select(c => c.Id)
            .Concat(state.CreationReceipts.Values.Where(r => r.Result is { } result &&
                (result.SourceRecordingId == recordingId || result.RecordedQuestionId is { } question && questions.Contains(question))).Select(r => r.Result!.Id)).ToHashSet();
        LearningCardRemoval.Remove(state, cardIds, at);
        return practices.Select(p => p.SessionId).Distinct().ToArray();
    }
    public static void PurgeSession(RuntimeState state, VoiceCoaching practice, DateTimeOffset at)
    {
        var session = practice.SessionId; state.RetiredSessions.Add(session); state.VoiceCoachings.Remove(practice.Id);
        foreach (var voice in state.VoiceTurns.Values.Where(v => v.SessionId == session).ToArray()) {
            AgentRuntime.InvalidateSource(state, "voice", voice.Id); state.VoiceTurns.Remove(voice.Id);
        }
        foreach (var attempt in state.CoachingAttempts.Values.Where(a => a.SessionId == session).ToArray())
            Jarvis.Orchestrator.Coaching.CoachingService.Purge(state, attempt, at);
        foreach (var tool in state.Tools.Values.Where(t => t.Invocation.SessionId == session).ToArray()) state.Tools.Remove(tool.Invocation.Id);
        foreach (var result in state.ProviderResults.Values.Where(r => r.ScopeId == session).ToArray()) state.ProviderResults.Remove(result.Id);
        foreach (var authority in state.DeviceVoiceAuthorities.Where(p => p.Value.SessionId == session).ToArray()) state.DeviceVoiceAuthorities.Remove(authority.Key);
        state.AgentVoiceReviews.Remove(session); state.GoalVoiceReviews.Remove(session); state.RecipeVoiceRequests.Remove(session); ReasoningLifecycle.Retire(state, session);
        if (state.AudioLease?.SessionId == session) state.AudioLease = null;
        if (state.AudioDrainLease?.SessionId == session) { state.AudioDrainLease = null; state.AudioDrainUntil = null; }
    }
}
