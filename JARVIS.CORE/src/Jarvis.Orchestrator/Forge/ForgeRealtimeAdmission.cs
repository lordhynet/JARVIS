using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;

namespace Jarvis.Orchestrator.Forge;

// The conversation's desired Forge attribution. Programme, owner scope and configuration version come from the owner-authorised
// programme read, never from a model or request body. ConfigurationVersion is a configuration identity, not a revocation token:
// current availability, pause and deletion are re-read at every boundary. AdmittedAt is audit metadata only.
public sealed record ForgeRealtimeBinding(Guid SessionId, Guid ProgrammeId, string OwnerScope, int ConfigurationVersion, DateTimeOffset AdmittedAt,
    Guid AvailabilityHost = default, long AvailabilityGeneration = 0, Guid? PendingOperationId = null);

// The frozen, content-free attribution of one admitted window: programme, owner and configuration identity only. It never
// copies availability continuity or pending fields, so per-window history cannot carry request state.
public sealed record ForgeWindowAttribution(Guid SessionId, Guid ProgrammeId, string OwnerScope, int ConfigurationVersion)
{
    public static ForgeWindowAttribution From(ForgeRealtimeBinding b) => new(b.SessionId, b.ProgrammeId, b.OwnerScope, b.ConfigurationVersion);
}

public sealed class ForgeRealtimeAdmission(ICoreTransaction transaction, IForgeAvailability feature, TimeProvider clock)
{
    public const int MaximumBindings = 1000;

    // Records the desired binding in one composite transaction after checking availability, the programme (current, not
    // paused or deleted) and the conversation (not retired, not on a locked device). Rebinding the same programme and
    // configuration is idempotent; a different programme or configuration replaces it.
    public Task<ForgeRealtimeBinding> BindAsync(Guid sessionId, Guid programmeId, CancellationToken ct = default)
    {
        ForgeProgrammePolicy.RequireEnabled(feature);
        Guard.Require(sessionId != Guid.Empty && programmeId != Guid.Empty, 400, "A conversation and Forge programme are required.");
        return transaction.ExecuteAsync(async writes =>
        {
            var s = writes.Runtime;
            Guard.Require(!s.RetiredSessions.Contains(sessionId), 409, "This session was retired by retention.");
            Guard.Require(!VoiceAccessRules.Restricted(s, sessionId), 403, "Unlock before starting Forge practice.");
            var programme = await CurrentProgrammeAsync(writes, feature, ForgeProgrammePolicy.OwnerScope, programmeId);
            // The availability snapshot this binding is continuous with; an unprovable snapshot cannot authorise Forge work.
            var availability = feature.Snapshot;
            Guard.Require(availability is { Enabled: true } && availability.HostInstance != Guid.Empty, 503, "Forge availability can't be verified.");
            if (s.ForgeRealtimeBindings.TryGetValue(sessionId, out var existing) && existing.ProgrammeId == programme.Id &&
                existing.ConfigurationVersion == programme.ConfigurationVersion && existing.AvailabilityHost == availability.HostInstance &&
                existing.AvailabilityGeneration == availability.Generation && existing.PendingOperationId is null) return existing;
            Guard.Require(s.ForgeRealtimeBindings.ContainsKey(sessionId) || s.ForgeRealtimeBindings.Count < MaximumBindings, 409, "Too many conversations are bound to Forge.");
            var binding = new ForgeRealtimeBinding(sessionId, programme.Id, programme.OwnerScope, programme.ConfigurationVersion,
                ForgeProgrammePolicy.Timestamp(clock.GetUtcNow()), availability.HostInstance, availability.Generation);
            s.ForgeRealtimeBindings[sessionId] = binding;
            return binding;
        }, ct);
    }

    // Clears the desired binding (Forge practice stopped, admission failed or the programme went away). Idempotent.
    public Task<bool> ClearAsync(Guid sessionId, CancellationToken ct = default) =>
        transaction.ExecuteAsync(writes => Task.FromResult(writes.Runtime.ForgeRealtimeBindings.Remove(sessionId)), ct);

    // The re-check every Forge boundary runs inside its own composite transaction (admission, prepared activation, dispatch,
    // canonical effects): availability, then the bound programme current for its owner, unpaused, undeleted, same configuration.
    public static Task<ForgeProgramme> RequireCurrentAsync(ICoreTransactionWrites writes, IForgeAvailability feature, ForgeRealtimeBinding binding) =>
        RequireCurrentAsync(writes, feature, ForgeWindowAttribution.From(binding));

    public static async Task<ForgeProgramme> RequireCurrentAsync(ICoreTransactionWrites writes, IForgeAvailability feature, ForgeWindowAttribution attribution)
    {
        var programme = await CurrentProgrammeAsync(writes, feature, attribution.OwnerScope, attribution.ProgrammeId);
        Guard.Require(programme.ConfigurationVersion == attribution.ConfigurationVersion, 409, "This Forge programme's configuration changed. Start Forge practice again.");
        return programme;
    }

    // Compare-and-clear: removes the binding only if it still equals the full record observed (continuity and pending fields
    // included), together with the pending start it owns, so an older invalidation never clears a newer valid request. Runs
    // inside the caller's composite transaction; accounting is never touched.
    public static bool Invalidate(RuntimeState s, ForgeRealtimeBinding? observed)
    {
        if (observed is null || !s.ForgeRealtimeBindings.TryGetValue(observed.SessionId, out var current) || current != observed) return false;
        s.ForgeRealtimeBindings.Remove(observed.SessionId);
        if (observed.PendingOperationId is { } operation && s.ForgePendingStarts.TryGetValue(observed.SessionId, out var pending) &&
            pending.OperationId == operation) ForgePracticeStart.EndPending(s, observed.SessionId);
        return true;
    }

    public const string ContinuityLost = "forge_continuity_lost";

    // The desired binding may authorise new Forge work only while it is continuous with current availability: the same host
    // instance and generation it was recorded under (any reload or restart since breaks continuity), a provable host, and no
    // unconsumed pending start (pending continuity is proven by the pending-start slice; until then it cannot be proven).
    // Missing or legacy metadata fails closed. Programme configuration and accounting are untouched by this check.
    public static void RequireContinuity(ForgeAvailabilitySnapshot availability, ForgeRealtimeBinding binding) =>
        Guard.Require(availability.Enabled && availability.HostInstance != Guid.Empty && binding.AvailabilityHost == availability.HostInstance &&
            binding.AvailabilityGeneration == availability.Generation && binding.PendingOperationId is null, 409,
            "Forge practice was interrupted. Say Forge practice again to continue.", ContinuityLost);

    // Admits one Forge-attributed window: the conversation's current binding is re-checked and the reservation written in the
    // same composite transaction, so a pause, deletion, configuration change or disable that commits first refuses it.
    public static async Task<UsageReservation> AdmitWindowAsync(ICoreTransactionWrites writes, IForgeAvailability feature, Guid sessionId,
        UsageReservationRequest request)
    {
        var binding = await RequireAdmissibleAsync(writes, feature, sessionId, request);
        var reservation = writes.ReserveUsage(request);
        // The prepared candidate's frozen attribution: fixed with its reservation, separate from the conversation's desired
        // binding, content-free, and never changed afterwards.
        writes.Runtime.ForgeWindowAttributions[reservation.Id] = ForgeWindowAttribution.From(binding);
        return reservation;
    }

    // The read-only Forge eligibility part of admission (no accounting writes), so a caller can tell a Forge refusal apart from
    // a global budget refusal and fall back to an ordinary window only for the former.
    public static async Task<ForgeRealtimeBinding> RequireAdmissibleAsync(ICoreTransactionWrites writes, IForgeAvailability feature, Guid sessionId,
        UsageReservationRequest request)
    {
        Guard.Require(request.Programme == UsageProgrammes.Forge, 400, "A Forge window must be reserved with Forge attribution.");
        // The charged conversation is the admitted conversation: the reservation and prepared voice attempt carry this session's
        // identity, never another conversation's, and nothing is rewritten or relabelled.
        Guard.Require(request.RunId == sessionId, 409, "This reservation belongs to a different conversation.");
        Guard.Require(writes.Runtime.ForgeRealtimeBindings.TryGetValue(sessionId, out var binding) && binding.SessionId == sessionId, 409,
            "This conversation is not bound to a Forge programme.");
        Guard.Require(!writes.Runtime.RetiredSessions.Contains(sessionId), 409, "This session was retired by retention.");
        // Current canonical device lock, in the reservation transaction: a binding made before a lock never admits work after it.
        Guard.Require(!VoiceAccessRules.Restricted(writes.Runtime, sessionId), 403, "Unlock before continuing Forge practice.");
        RequireContinuity(feature.Snapshot, binding);   // before any new paid Forge reservation
        await RequireCurrentAsync(writes, feature, binding);
        Guard.Require(request.Limits.ForgeMonthlyGbp is > 0 and <= 200, 503,
            "Configure a positive Forge monthly GBP allowance before paid Forge practice. Offline and unpaid practice remain available.");
        return binding;
    }

    public const string WindowMismatch = "forge_window_mismatch";

    // Whether a prepared candidate's frozen attribution still equals the conversation's desired binding: a Forge candidate needs
    // the same programme, owner scope and configuration; a global candidate needs no desired Forge practice. Used to decide
    // reuse of a prepared window; a false result means discard (known undispatched) and reserve a correctly attributed window.
    public static bool AttributionCurrent(RuntimeState s, UsageReservation prepared)
    {
        var desired = s.ForgeRealtimeBindings.GetValueOrDefault(prepared.RunId);
        return prepared.Programme == UsageProgrammes.Forge
            ? desired is not null && s.ForgeWindowAttributions.GetValueOrDefault(prepared.Id) is { } frozen && frozen.ProgrammeId == desired.ProgrammeId &&
              frozen.OwnerScope == desired.OwnerScope && frozen.ConfigurationVersion == desired.ConfigurationVersion
            : desired is null;
    }

    // Run inside the same composite transaction as prepared activation or provider dispatch. A Forge-attributed candidate starts
    // only while the conversation still wants exactly that programme and configuration, Forge is available, the programme is
    // current and the device is unlocked. A global candidate starts only while no Forge practice is desired. A mismatch refuses
    // with WindowMismatch so the caller discards or replaces the candidate; its reservation label is never changed here.
    public static async Task RequireDispatchableAsync(ICoreTransactionWrites writes, IForgeAvailability feature, Guid reservationId)
    {
        var s = writes.Runtime;
        Guard.Require(s.UsageReservations.TryGetValue(reservationId, out var reservation), 409, "This prepared window has no reservation.");
        var session = reservation.RunId;
        var desired = s.ForgeRealtimeBindings.GetValueOrDefault(session);
        if (reservation.Programme != UsageProgrammes.Forge)
        {
            Guard.Require(desired is null, 409, "Forge practice is active, so this prepared window can't start unattributed.", WindowMismatch);
            return;
        }
        Guard.Require(s.ForgeWindowAttributions.TryGetValue(reservationId, out var frozen) && frozen.SessionId == session, 409,
            "This prepared Forge window has no admitted attribution.", WindowMismatch);
        Guard.Require(desired is not null && desired.ProgrammeId == frozen.ProgrammeId && desired.OwnerScope == frozen.OwnerScope &&
            desired.ConfigurationVersion == frozen.ConfigurationVersion, 409, "Forge practice changed, so this prepared window can't start.", WindowMismatch);
        Guard.Require(!s.RetiredSessions.Contains(session), 409, "This session was retired by retention.");
        Guard.Require(!VoiceAccessRules.Restricted(s, session), 403, "Unlock before continuing Forge practice.");
        RequireContinuity(feature.Snapshot, desired);   // again at activation and dispatch
        await RequireCurrentAsync(writes, feature, frozen);
    }

    private static async Task<ForgeProgramme> CurrentProgrammeAsync(ICoreTransactionWrites writes, IForgeAvailability feature, string ownerScope, Guid programmeId)
    {
        ForgeProgrammePolicy.RequireEnabled(feature);
        var programme = await writes.ReadForgeProgrammeAsync(ownerScope, programmeId);
        Guard.Require(programme is { DeletedAt: null }, 404, "Forge programme not found.");
        Guard.Require(!programme.Paused, 409, "This Forge programme is paused.");
        return programme;
    }
}
