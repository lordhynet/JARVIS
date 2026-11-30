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
// recorded reason, committed, and then refuses; every other refusal writes nothing. Cancelling (stop) stays with the existing
// drill cancel, which never needs these fences.
public sealed class ForgeDrillWrites(ICoreTransaction transaction, IForgeAvailability feature, TimeProvider clock)
{
    public const string DrillEnded = "forge_drill_ended";

    public async Task<TrainingAttempt> SubmitAnswerAsync(ForgeVoiceContext context, Guid reservationId, Guid utteranceId,
        SubmitTrainingAnswerRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        Guard.Require(context.Continuous, 409, "Forge practice needs continuous voice.");
        var held = context.Lease;
        Guard.Require(request.SessionId == held.SessionId && request.DrillId is not null, 409, "This answer belongs to a different conversation or drill.");
        var prepared = TrainingService.Prepare(request);
        var outcome = await transaction.ExecuteAsync<(TrainingAttempt? Attempt, DomainException? Refused)>(async writes =>
        {
            var s = writes.Runtime;
            var session = request.SessionId;
            var now = clock.GetUtcNow();
            Guard.Require(s.TrainingDrills.TryGetValue(request.DrillId!.Value, out var drill) && drill.SessionId == session && drill.Forge is { } attribution,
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

            // Replay after current authority: an identical retry returns its stored attempt without a new effect.
            if (s.TrainingOperations.ContainsKey(request.RequestId)) return (TrainingService.Apply(s, prepared, SessionStatus.Active, now, forge: true), null);
            Guard.Require(drill.Status == "Active", 409, "This Forge practice has ended.");

            // Continuity: active binding equal to the drill, continuous availability, and the current window is its Forge window.
            var binding = s.ForgeRealtimeBindings.GetValueOrDefault(session);
            var continuing = binding is { PendingOperationId: null } && binding.ProgrammeId == forge.ProgrammeId && binding.OwnerScope == forge.OwnerScope &&
                binding.ConfigurationVersion == forge.ConfigurationVersion &&
                s.UsageReservations.TryGetValue(reservationId, out var reservation) && reservation.RunId == session && reservation.Programme == UsageProgrammes.Forge &&
                s.ForgeWindowAttributions.TryGetValue(reservationId, out var window) && window == frozenDrill;
            if (continuing)
            {
                try { await ForgeRealtimeAdmission.RequireContinuityAsync(writes, feature.Snapshot, binding!, null); }
                catch (DomainException lost) when (lost.Code == ForgeRealtimeAdmission.ContinuityLost) { continuing = false; }
            }
            if (!continuing)
            {
                // Recorded end, committed; nothing is relabelled ordinary and no answer is written.
                s.TrainingDrills[drill.Id] = drill with { Status = "Cancelled", Revision = checked(drill.Revision + 1),
                    Forge = forge with { EndedReason = ForgeRealtimeAdmission.WindowMismatch } };
                return (null, new DomainException(409, "Forge practice changed, so this practice has ended.", DrillEnded));
            }
            return (TrainingService.Apply(s, prepared, SessionStatus.Active, now, forge: true), null);
        }, ct);
        if (outcome.Refused is { } refused) throw refused;
        return outcome.Attempt!;
    }
}
