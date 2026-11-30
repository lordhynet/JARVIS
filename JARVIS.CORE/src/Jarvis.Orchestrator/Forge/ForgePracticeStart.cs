using System.Text.RegularExpressions;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;
using Jarvis.Orchestrator.Workflows;

namespace Jarvis.Orchestrator.Forge;

// An explicit "Forge practice" request not yet consumed. Identifiers and enums only, never captured text. It records the
// context it was created under (lease, window, utterance, availability), so consumption can prove it is continuous with the
// request that created it.
public sealed record ForgePendingStart(Guid SessionId, Guid OperationId, Guid UtteranceId, TrainingMode Mode, LearningDomain? Topic,
    Guid ProgrammeId, string OwnerScope, int ConfigurationVersion, string DeviceId, long LeaseFence, long CreatingWindow,
    Guid AvailabilityHost, long AvailabilityGeneration, DateTimeOffset CreatedAt);

// Core-held context of the realtime connection making the request, passed by the gateway like the lease today; never taken
// from a model or request body.
public sealed record ForgeVoiceContext(AudioLease Lease, long Window, bool Continuous);

// Core-held context of the window being admitted or dispatched: its connection lease, window number and Core time. A
// pending-owned binding is continuous only with it; without it pending continuity cannot be proven and fails closed.
public sealed record ForgeWindowContext(AudioLease Lease, long Window, DateTimeOffset Now);

// Records an explicit Forge practice request (VC1) and stops one. Starting binds the conversation pending-owned and writes the
// pending start in one composite transaction after re-validating capture, audio, privacy, availability and the single active
// owner programme. Nothing here creates a drill or reserves paid work; consumption and the voice tool are later slices.
public sealed partial class ForgePracticeStart(ICoreTransaction transaction, IForgeAvailability feature, TimeProvider clock)
{
    [GeneratedRegex(@"\bforge\s+practi[cs]e\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExplicitPhrase();

    // The owner's chosen trigger: plain "practise ..." stays ordinary practice.
    public static bool IsExplicit(string? text) => text is not null && ExplicitPhrase().IsMatch(text);

    public Task<ForgePendingStart> RequestAsync(ForgeVoiceContext context, Guid utteranceId, TrainingMode mode, LearningDomain? topic,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var held = context.Lease;
        Guard.Require(held.SessionId != Guid.Empty && utteranceId != Guid.Empty, 400, "A conversation and request are required.");
        Guard.Require(context.Continuous, 409, "Forge practice needs continuous voice.");
        ForgeProgrammePolicy.RequireEnabled(feature);
        return transaction.ExecuteAsync(async writes =>
        {
            var s = writes.Runtime;
            var session = held.SessionId;
            // Current capture, read under this transaction: the request must be the latest unrestricted user turn and say
            // "Forge practice". The model's routing flag never authorises anything.
            ChatMessage? latest = null;
            var conversation = await writes.UpdateSessionAsync(session, value => { latest = value.Messages?.LastOrDefault(m => m.Role == ChatRoles.User); return value; });
            Guard.Require(conversation is { Status: SessionStatus.Active }, 409, "Resume the conversation before practising.");
            Guard.Require(latest is { Restricted: false } && latest.RequestId == utteranceId, 409,
                "Use the latest unrestricted captured user utterance, not generated or historical text.");
            Guard.Require(IsExplicit(latest.Text), 409, "Say \"Forge practice\" to start Forge practice.");
            // Audio authority: the held lease is the current canonical lease, unexpired, on the active device.
            var audio = await writes.ReadAudioStateAsync(session);
            Guard.Require(audio is { Status: SessionStatus.Active } && audio.ActiveDeviceId == held.DeviceId, 409, "Audio ownership changed.");
            Guard.Require(s.AudioLease is { } current && AudioFenceChanges.Matches(held, current) && current.ExpiresAt > clock.GetUtcNow(), 409,
                "Audio lease expired.");
            Guard.Require(!s.RetiredSessions.Contains(session), 409, "This session was retired by retention.");
            Guard.Require(!VoiceAccessRules.Restricted(s, session), 403, "Unlock before starting Forge practice.");
            // The canonical private-interview policy, in this transaction: a private conversation only supports its selected
            // coaching activity, so it never records Forge intent.
            Guard.Require(!Recordings.RecordedPracticePrivacy.PrivateSession(s, session), 403,
                "This private interview conversation only supports its selected coaching activity.");
            var availability = feature.Snapshot;
            Guard.Require(availability is { Enabled: true } && availability.HostInstance != Guid.Empty, 503, "Forge availability can't be verified.");
            var operation = VoicePracticeService.Operation("start", session, utteranceId);
            if (s.ForgePendingStarts.TryGetValue(session, out var replay) && replay.OperationId == operation) return replay;
            // No resurrection: a request that was stopped, invalidated or cleared stays ended. Only a new explicit capture (a new
            // operation) can start Forge again; its old utterance never receives fresh continuity.
            Guard.Require(!(s.ForgeEndedStarts.TryGetValue(session, out var ended) && ended == operation), 409,
                "That Forge practice request has ended. Say Forge practice again to start.", Ended);
            // The single active owner programme, resolved in this transaction. None or several refuses.
            var active = (await writes.ReadLiveForgeProgrammesAsync(ForgeProgrammePolicy.OwnerScope)).Where(p => !p.Paused).ToList();
            Guard.Require(active.Count > 0, 409, "There's no active Forge programme.");
            Guard.Require(active.Count == 1, 409, "More than one Forge programme is active. Pause the others first.");
            var programme = active[0];
            Guard.Require(s.ForgeRealtimeBindings.ContainsKey(session) || s.ForgeRealtimeBindings.Count < ForgeRealtimeAdmission.MaximumBindings, 409,
                "Too many conversations are bound to Forge.");
            var now = ForgeProgrammePolicy.Timestamp(clock.GetUtcNow());
            // A newer valid explicit request supersedes an older pending one (a new operation ID).
            var pending = new ForgePendingStart(session, operation, utteranceId, mode, topic, programme.Id, programme.OwnerScope,
                programme.ConfigurationVersion, held.DeviceId, held.Fence, context.Window, availability.HostInstance, availability.Generation, now);
            s.ForgePendingStarts[session] = pending;
            s.ForgeRealtimeBindings[session] = new ForgeRealtimeBinding(session, programme.Id, programme.OwnerScope, programme.ConfigurationVersion,
                now, availability.HostInstance, availability.Generation, operation);
            return pending;
        }, ct);
    }

    // Stops Forge practice for the conversation: removes the pending start (even with no drill) and the binding in one
    // transaction. Idempotent; never fails because nothing was pending. Cancelling an active Forge drill stays with the
    // existing practice stop.
    public Task<bool> StopAsync(Guid sessionId, CancellationToken ct = default) =>
        transaction.ExecuteAsync(writes =>
        {
            var pending = EndPending(writes.Runtime, sessionId);
            var bound = writes.Runtime.ForgeRealtimeBindings.Remove(sessionId);
            return Task.FromResult(pending || bound);
        }, ct);

    public const string Ended = "forge_request_ended";

    // Removes an unconsumed pending start and remembers its operation as ended for that conversation: one identifier per
    // conversation (the latest ended request), never text or history. Since a request must be the latest captured turn, only the
    // most recent request can ever be repeated, so one identifier suffices. Cleared with the conversation on retirement.
    public static bool EndPending(RuntimeState s, Guid sessionId)
    {
        if (!s.ForgePendingStarts.Remove(sessionId, out var pending)) return false;
        s.ForgeEndedStarts[sessionId] = pending.OperationId;
        return true;
    }
}
