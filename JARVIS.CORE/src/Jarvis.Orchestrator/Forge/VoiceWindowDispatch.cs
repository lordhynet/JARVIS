using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;

namespace Jarvis.Orchestrator.Forge;

// Marks a prepared voice window dispatched in one composite transaction together with every dispatch-time authority check, so
// a change committed before this decision is observed even when its local notification has not arrived:
// - audio and session authority: the connection's held lease must still be the current canonical lease (same fence, session
//   and device), unexpired by Core time (a renewal may extend it), and the canonical session must be active with that device;
// - the reservation must belong to that conversation;
// - Forge attribution: a Forge window starts only while its frozen attribution matches the desired binding and its programme
//   is current; a global window only while no Forge practice is desired;
// - the existing paid-pause, reconciliation and initial unsettled Preparing rules.
// A refusal commits nothing; the window stays undispatched under the existing accounting and is never relabelled.
public sealed class VoiceWindowDispatch(ICoreTransaction transaction, IForgeAvailability feature, TimeProvider clock)
{
    public Task MarkDispatchedAsync(AudioLease held, Guid reservationId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(held);
        return transaction.ExecuteAsync(async writes =>
        {
            var s = writes.Runtime;
            Guard.Require(s.UsageReservations.TryGetValue(reservationId, out var reservation) && reservation.RunId == held.SessionId, 409,
                "This window's reservation belongs to a different conversation.");
            var audio = await writes.ReadAudioStateAsync(held.SessionId);
            Guard.Require(audio is { Status: SessionStatus.Active } && audio.ActiveDeviceId == held.DeviceId, 409,
                "Audio ownership changed before provider dispatch.");
            Guard.Require(s.AudioLease is { } current && AudioFenceChanges.Matches(held, current) && current.ExpiresAt > clock.GetUtcNow(), 409,
                "Audio lease expired before provider dispatch.");
            await ForgeRealtimeAdmission.RequireDispatchableAsync(writes, feature, reservationId);
            UsageBudget.MarkVoiceDispatched(s, reservationId);
            return true;
        }, ct);
    }
}
