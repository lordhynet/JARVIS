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
    public async Task MarkDispatchedAsync(AudioLease held, Guid reservationId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(held);
        // A continuity refusal commits its conditional binding invalidation and is raised only after the transaction, so the
        // cleanup is never rolled back. Every other refusal throws inside and changes nothing, exactly as before.
        var refused = await transaction.ExecuteAsync<DomainException?>(async writes =>
        {
            var s = writes.Runtime;
            Guard.Require(s.UsageReservations.TryGetValue(reservationId, out var reservation) && reservation.RunId == held.SessionId, 409,
                "This window's reservation belongs to a different conversation.");
            var audio = await writes.ReadAudioStateAsync(held.SessionId);
            Guard.Require(audio is { Status: SessionStatus.Active } && audio.ActiveDeviceId == held.DeviceId, 409,
                "Audio ownership changed before provider dispatch.");
            Guard.Require(s.AudioLease is { } current && AudioFenceChanges.Matches(held, current) && current.ExpiresAt > clock.GetUtcNow(), 409,
                "Audio lease expired before provider dispatch.");
            // Forge attribution and eligibility refusals carry a code so the caller can replace the prepared window; audio,
            // session and identity refusals above do not, and must end the window instead.
            var observed = s.ForgeRealtimeBindings.GetValueOrDefault(held.SessionId);
            try { await ForgeRealtimeAdmission.RequireDispatchableAsync(writes, feature, reservationId); }
            catch (DomainException lost) when (lost.Code == ForgeRealtimeAdmission.ContinuityLost)
            {
                // Compare-and-clear the exact stale binding observed here (full record), never a newer valid request; the
                // reservation, its frozen attribution and its Preparing attempt are untouched.
                if (observed is not null && s.ForgeRealtimeBindings.TryGetValue(held.SessionId, out var now) && now == observed)
                    s.ForgeRealtimeBindings.Remove(held.SessionId);
                return lost;
            }
            catch (DomainException other) when (other.Code != ForgeRealtimeAdmission.WindowMismatch)
            {
                throw new DomainException(other.StatusCode, other.Message, AttributionRefused);
            }
            UsageBudget.MarkVoiceDispatched(s, reservationId);
            return null;
        }, ct);
        if (refused is not null) throw new DomainException(refused.StatusCode, refused.Message, AttributionRefused);
    }

    public const string AttributionRefused = "forge_attribution_refused";

    // A refusal that a correctly attributed replacement window can resolve: the frozen attribution no longer matches the desired
    // binding, or the bound programme/availability/lock no longer admits Forge work.
    public static bool IsReplaceable(DomainException error) =>
        error.Code is ForgeRealtimeAdmission.WindowMismatch or AttributionRefused;
}
