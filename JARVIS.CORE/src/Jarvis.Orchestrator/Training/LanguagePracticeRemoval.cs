using Jarvis.Contracts;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Training;

/// <summary>Counts only. Never any captured text or identifier.</summary>
public sealed record LanguagePracticeRemoved(int Turns, int Receipts, int Drills, int PendingStarts, int Bindings);

/// <summary>
/// PF-04 "Remove language practice history": the hard removal of every language practice row, leaving no tombstone. It is the only
/// supported route to a binary rollback once language practice has ever been on. It never changes an interview attempt, card,
/// baseline, review or statistic, and never a technical Forge drill, its pending start or its binding.
/// </summary>
public static class LanguagePracticeRemoval
{
    public const string SwitchOn = "language_practice_on";

    public static LanguagePracticeRemoved Apply(RuntimeState state)
    {
        var turns = state.TrainingAttempts.Values.Where(a => a.Practice is not null).Select(a => a.Id).ToArray();
        var receipts = state.TrainingOperations.Where(o => o.Value.Kind == LanguagePracticeTurns.SubmitKind).Select(o => o.Key).ToArray();
        var drills = state.TrainingDrills.Values.Where(d => d.Language is not null).ToArray();
        var pending = state.ForgePendingStarts.Values.Where(p => p.Language is not null).ToArray();

        // A binding goes only when a removed pending language start owns it, or its session's active Forge drill was a removed
        // language drill and no other pending start has since taken the binding over.
        var bindings = new HashSet<Guid>();
        foreach (var start in pending)
            if (state.ForgeRealtimeBindings.GetValueOrDefault(start.SessionId) is { } owned && owned.PendingOperationId == start.OperationId) bindings.Add(start.SessionId);
        foreach (var drill in drills.Where(d => d.Status == "Active" && d.Forge is not null))
            if (state.ForgeRealtimeBindings.GetValueOrDefault(drill.SessionId) is { PendingOperationId: null }) bindings.Add(drill.SessionId);

        foreach (var id in turns) state.TrainingAttempts.Remove(id);
        foreach (var id in receipts) state.TrainingOperations.Remove(id);
        foreach (var drill in drills) state.TrainingDrills.Remove(drill.Id);
        foreach (var start in pending) state.ForgePendingStarts.Remove(start.SessionId);
        foreach (var session in bindings) state.ForgeRealtimeBindings.Remove(session);
        return new(turns.Length, receipts.Length, drills.Length, pending.Length, bindings.Count);
    }
}

/// <summary>The owner action. Refused while the language practice switch is on, so nothing can write a new row beside the removal.</summary>
public sealed class LanguagePracticeHistory(IRuntimeStore store, IForgeAvailability feature)
{
    public Task<LanguagePracticeRemoved> RemoveAsync(CancellationToken ct) => store.UpdateAsync(state =>
    {
        // Read inside the write, so the check and the removal are one decision.
        Guard.Require(!feature.Snapshot.LanguagePracticeEnabled, 409,
            "Switch language practice off before removing its history.", LanguagePracticeRemoval.SwitchOn);
        return LanguagePracticeRemoval.Apply(state);
    }, ct);
}
