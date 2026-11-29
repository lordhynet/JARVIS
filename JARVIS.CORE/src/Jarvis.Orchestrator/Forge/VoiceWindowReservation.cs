using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;

namespace Jarvis.Orchestrator.Forge;

// ForgeFallback is set when the conversation wanted Forge practice but Forge could not be admitted; the window was reserved as
// an ordinary global window and the desired binding was cleared in the same transaction.
public sealed record VoiceWindowGrant(UsageReservation Reservation, string? ForgeFallback);

// Reserves each realtime window with the attribution the conversation currently wants, in one composite transaction. With no
// desired Forge practice it is the ordinary global reservation, unchanged. With it, a Forge-attributed window is admitted. If a
// Forge-specific check refuses (unavailable, paused, deleted, reconfigured, locked, retired, allowance missing or reached), the
// desired binding is cleared and an ordinary window reserved instead, so a global window never coexists with desired Forge
// practice. Global budget refusals propagate exactly as before; nothing is relabelled.
public sealed class VoiceWindowReservation(ICoreTransaction transaction, IForgeAvailability feature)
{
    public const string ForgeFallbackReason = "forge_admission_refused";

    public Task<VoiceWindowGrant> ReserveAsync(UsageReservationRequest global, CancellationToken ct)
    {
        Guard.Require(global.Programme is null && global.Lane == UsageLane.Voice, 400, "A voice window is requested unattributed.");
        return transaction.ExecuteAsync(async writes =>
        {
            var session = global.RunId;
            if (!writes.Runtime.ForgeRealtimeBindings.ContainsKey(session)) return new VoiceWindowGrant(writes.ReserveUsage(global), null);
            var forge = global with { Programme = UsageProgrammes.Forge };
            ForgeRealtimeBinding? binding = null; string? reason = null;
            // Only the read-only Forge eligibility checks are treated as a Forge refusal.
            try { binding = await ForgeRealtimeAdmission.RequireAdmissibleAsync(writes, feature, session, forge); }
            catch (DomainException refused) { reason = refused.Code ?? ForgeFallbackReason; }
            if (binding is not null)
            {
                try
                {
                    var reservation = writes.ReserveUsage(forge);   // the shared decision refuses before writing anything
                    writes.Runtime.ForgeWindowAttributions[reservation.Id] = binding;
                    return new VoiceWindowGrant(reservation, null);
                }
                // The Forge sub-allowance is a Forge refusal; every other reservation refusal (global ceiling, pause,
                // reconciliation, replay) propagates exactly as for an ordinary window.
                catch (DomainException allowance) when (allowance.Code == UsageProgrammes.ForgeAllowanceReached) { reason = allowance.Code; }
            }
            writes.Runtime.ForgeRealtimeBindings.Remove(session);
            return new VoiceWindowGrant(writes.ReserveUsage(global), reason);
        }, ct);
    }
}
