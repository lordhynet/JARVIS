using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Orchestrator.Forge;

// VC2: the canonical Forge fence on every write that continues a Forge drill. The answer is written by the same canonical
// training write (TrainingService.Apply) inside ONE composite transaction, after these checks hold:
// - capture, audio and privacy: the answer is the latest unrestricted captured turn; the held lease is the current canonical
//   lease (unexpired, not locked) on the active device; the conversation is active, not retired, not a private interview;
// - Forge: available on a provable host, and the drill's programme is current for its attribution (unpaused, undeleted, same
//   configuration);
// - continuity: the conversation's binding is active (not pending) and equals the drill's attribution, continuous with the
//   current availability host and generation; the current window (Core-held reservation) is this conversation's Forge window
//   frozen to the same attribution.
// A window or binding mismatch (an ordinary or fallback window, Forge practice stopped or changed) ends the drill with a
// recorded reason, committed, and then refuses; every other refusal writes nothing.
// A language practice drill (PF-04 and the S3 design) passes exactly the same fences, and three more things: the language
// practice switch must be on in the current availability snapshot, the drill's content must still match the running code, and
// its answer is written by LanguagePracticeTurns.Apply, never by TrainingService. The switch turned off, or changed content,
// also ends the drill with a recorded reason, committed, and then refuses. Cancelling (stop) stays with the existing
// drill cancel, which never needs these fences.
public sealed class ForgeDrillWrites(ICoreTransaction transaction, IForgeAvailability feature, TimeProvider clock)
{
    public const string DrillEnded = "forge_drill_ended";

    // CF1: the answer is derived from the transaction's current capture, never from caller-supplied text or identity: the operation
    // ID is VoicePracticeService.Operation("answer", session, utterance) (one capture, one answer), the text is the captured turn's
    // text, the question is the drill's current step, and the consumed start or any speech from before the drill existed is
    // refused as an answer (the same eligibility as ordinary voice practice).
    // Resume (PF-04, PF-05): ends an active language drill of this conversation whose content no longer exists in the running
    // code, with the recorded reason language_content_changed, committed. It re-checks inside the transaction and changes nothing
    // for any other drill, so it never ends a drill that can still run. Returns whether it ended one.
    public Task<bool> EndChangedLanguageDrillAsync(Guid sessionId, Guid drillId, CancellationToken ct = default) =>
        transaction.ExecuteAsync(writes =>
        {
            var s = writes.Runtime;
            if (!s.TrainingDrills.TryGetValue(drillId, out var drill) || drill.SessionId != sessionId || drill.Status != "Active" ||
                drill.Language is null || drill.Forge is not { } forge || drill.AttemptIds.Count >= drill.Steps.Count ||
                LanguagePracticeTurns.CurrentItem(drill, drill.Steps[drill.AttemptIds.Count]) is not null)
                return Task.FromResult(false);
            s.TrainingDrills[drill.Id] = drill with { Status = "Cancelled", Revision = checked(drill.Revision + 1),
                Forge = forge with { EndedReason = LanguagePracticeTurns.ContentChanged } };
            return Task.FromResult(true);
        }, ct);

    public async Task<TrainingAttempt> SubmitAnswerAsync(ForgeVoiceContext context, Guid reservationId, Guid drillId, Guid utteranceId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        Guard.Require(context.Continuous, 409, "Forge practice needs continuous voice.");
        var held = context.Lease;
        Guard.Require(drillId != Guid.Empty && utteranceId != Guid.Empty, 400, "A drill and a captured answer are required.");
        var outcome = await transaction.ExecuteAsync<(TrainingAttempt? Attempt, DomainException? Refused)>(async writes =>
        {
            var s = writes.Runtime;
            var session = held.SessionId;
            var operation = VoicePracticeService.Operation("answer", session, utteranceId);
            var now = clock.GetUtcNow();
            Guard.Require(s.TrainingDrills.TryGetValue(drillId, out var drill) && drill.SessionId == session && drill.Forge is { } attribution,
                409, "This is not a Forge practice drill.");
            var forge = drill.Forge!;

            // Capture, audio and privacy authority, read under this transaction.
            ChatMessage? latest = null;
            var conversation = await writes.UpdateSessionAsync(session, value => { latest = value.Messages?.LastOrDefault(m => m.Role == ChatRoles.User); return value; });
            Guard.Require(conversation is { Status: SessionStatus.Active } && conversation.ActiveDeviceId == held.DeviceId, 409, "Audio ownership changed.");
            Guard.Require(latest is { Restricted: false } && latest.RequestId == utteranceId, 409,
                "Use the latest unrestricted captured user utterance, not generated or historical text.");
            Guard.Require(s.AudioLease is { } lease && AudioFenceChanges.Matches(held, lease) && lease.ExpiresAt > now && !lease.Locked, 409,
                "Audio lease expired or the device is locked.");
            Guard.Require(!s.RetiredSessions.Contains(session), 409, "This session was retired by retention.");
            Guard.Require(!VoiceAccessRules.Restricted(s, session), 403, "Unlock before continuing Forge practice.");
            Guard.Require(!Recordings.RecordedPracticePrivacy.PrivateSession(s, session), 403,
                "This private interview conversation only supports its selected coaching activity.");

            // Forge availability and programme currency for the drill's own attribution (pause, delete, reconfigure, disable).
            var frozenDrill = new ForgeWindowAttribution(session, forge.ProgrammeId, forge.OwnerScope, forge.ConfigurationVersion);
            await ForgeRealtimeAdmission.RequireCurrentAsync(writes, feature, frozenDrill);

            // Language practice: the operator switch is read from the current snapshot inside this transaction, at every answer.
            var language = drill.Language is not null;
            var availability = feature.Snapshot;   // read once: the switch and continuity are decided from the same snapshot
            if (language && !availability.LanguagePracticeEnabled)
            {
                Guard.Require(drill.Status == "Active", 409, "Language practice is switched off.", LanguagePracticeTurns.SwitchedOff);
                s.TrainingDrills[drill.Id] = drill with { Status = "Cancelled", Revision = checked(drill.Revision + 1),
                    Forge = forge with { EndedReason = LanguagePracticeTurns.SwitchedOff } };
                return (null, new DomainException(409, "Language practice is switched off, so this practice has ended.", LanguagePracticeTurns.SwitchedOff));
            }

            // Replay after current authority: this capture's answer, if already saved, is returned (a removed answer refuses), so
            // the same capture can never answer another step, whatever the caller proposes.
            // A language drill's replay is decided by the practice write itself, from the practice receipt.
            if (language && s.TrainingAttempts.ContainsKey(operation))
                return (LanguagePracticeTurns.Apply(s, operation, drill, utteranceId, latest!.Text, now), null);
            // The replay is decided from the operation's receipt (same answer, not purged), not from finding the attempt alone.
            if (s.TrainingAttempts.TryGetValue(operation, out var previous))
                return (CapturedAnswerReplay.Require(s, operation, previous, latest!.Text), null);
            Guard.Require(drill.Status == "Active", 409, "This Forge practice has ended.");
            Guard.Require(drill.Id != VoicePracticeService.Operation("start", session, utteranceId) && latest!.At >= drill.CreatedAt, 409,
                "The practice-start instruction is not an answer. Ask the question and wait for the user.");

            // Continuity: active binding equal to the drill, continuous availability, and the current window is its Forge window.
            var binding = s.ForgeRealtimeBindings.GetValueOrDefault(session);
            var continuing = binding is { PendingOperationId: null } && binding.ProgrammeId == forge.ProgrammeId && binding.OwnerScope == forge.OwnerScope &&
                binding.ConfigurationVersion == forge.ConfigurationVersion &&
                s.UsageReservations.TryGetValue(reservationId, out var reservation) && reservation.RunId == session && reservation.Programme == UsageProgrammes.Forge &&
                s.ForgeWindowAttributions.TryGetValue(reservationId, out var window) && window == frozenDrill;
            if (continuing)
            {
                try { await ForgeRealtimeAdmission.RequireContinuityAsync(writes, availability, binding!, null); }
                catch (DomainException lost) when (lost.Code == ForgeRealtimeAdmission.ContinuityLost) { continuing = false; }
            }
            if (!continuing)
            {
                // Recorded end, committed; nothing is relabelled ordinary and no answer is written.
                s.TrainingDrills[drill.Id] = drill with { Status = "Cancelled", Revision = checked(drill.Revision + 1),
                    Forge = forge with { EndedReason = ForgeRealtimeAdmission.WindowMismatch } };
                return (null, new DomainException(409, "Forge practice changed, so this practice has ended.", DrillEnded));
            }
            if (language)
            {
                // The drill never outlives its content: checked at every answer against the running code.
                if (LanguagePracticeTurns.CurrentItem(drill, drill.Steps[drill.AttemptIds.Count]) is null)
                {
                    s.TrainingDrills[drill.Id] = drill with { Status = "Cancelled", Revision = checked(drill.Revision + 1),
                        Forge = forge with { EndedReason = LanguagePracticeTurns.ContentChanged } };
                    return (null, new DomainException(409, "The language content changed, so this practice has ended. Start it again.",
                        LanguagePracticeTurns.ContentChanged));
                }
                return (LanguagePracticeTurns.Apply(s, operation, drill, utteranceId, latest!.Text, now), null);
            }
            // The answer is the captured turn's own text, for the drill's current step.
            var step = drill.Steps[drill.AttemptIds.Count];
            var prepared = TrainingService.Prepare(new SubmitTrainingAnswerRequest(operation, session, step.QuestionId, step.QuestionVersion,
                drill.Mode, latest!.Text, DrillId: drill.Id, StepIndex: step.Index));
            return (TrainingService.Apply(s, prepared, SessionStatus.Active, now, forge: true), null);
        }, ct);
        if (outcome.Refused is { } refused) throw refused;
        return outcome.Attempt!;
    }
}
