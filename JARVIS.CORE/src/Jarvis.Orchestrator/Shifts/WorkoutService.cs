using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Orchestrator.Shifts;

/// <summary>
/// ADR 0091 slice 2: the owner's training preferences and the plan made from them. The plan is worked out on every read from the stored
/// shifts and preferences, never stored or patched, so it is always current. No AI call, booking or message.
/// </summary>
public sealed class WorkoutService(ICoreTransaction transaction, TimeProvider clock)
{
    private const string Owner = WorkShifts.OwnerScope;
    /// <summary>The owner lives in London; the preferences page changes the zone.</summary>
    public const string DefaultTimeZone = "Europe/London";

    public Task<WorkoutPreferencesView> GetPreferencesAsync(CancellationToken ct) => transaction.ExecuteAsync(async w =>
        View(await w.ReadWorkoutPreferencesAsync(Owner), clock.GetUtcNow()), ct);

    /// <summary>Saves the preferences made from <c>ExpectedRevision</c>. Saving the same preferences again returns them unchanged.</summary>
    public Task<WorkoutPreferencesView> SavePreferencesAsync(SaveWorkoutPreferencesRequest request, CancellationToken ct)
    {
        Guard.Require(request is not null, 400, "Training preferences are missing.");
        var preferences = WorkoutPlanner.Normalise(request!.Preferences);
        return transaction.ExecuteAsync(async w =>
        {
            var at = clock.GetUtcNow();
            var current = await w.ReadWorkoutPreferencesAsync(Owner);
            if (current is not null && Same(current.Preferences, preferences) && request.ExpectedRevision == current.Revision - 1) return View(current, at);
            Guard.Require(request.ExpectedRevision == (current?.Revision ?? 0), 409, "The training preferences changed since you opened them.");
            var saved = new StoredWorkoutPreferences(Owner, preferences, (current?.Revision ?? 0) + 1, at);
            await w.SaveWorkoutPreferencesAsync(saved);
            return View(saved, at);
        }, ct);
    }

    /// <summary>The plan for <paramref name="days"/> days from <paramref name="from"/> (today in the owner's zone when omitted).</summary>
    public Task<WorkoutPlan> PlanAsync(DateOnly? from, int? days, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var at = clock.GetUtcNow();
        await w.PruneShiftsAsync(Owner, at - WorkShifts.Kept);
        var preferences = View(await w.ReadWorkoutPreferencesAsync(Owner), at).Preferences;
        var zone = TrainingProjection.Zone(preferences.TimeZone);
        var start = from ?? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);
        Guard.Require(start.Year is >= 2000 and <= 2100, 400, "That date is out of range.");
        await w.PruneWorkoutEntriesAsync(Owner, WorkoutLog.Cutoff(at));
        var entries = await w.ListWorkoutEntriesAsync(Owner);
        return WorkoutPlanner.Plan(preferences, await w.ListShiftsAsync(Owner), WorkoutLog.Records(entries), WorkoutLog.Tired(entries), start, days ?? 7, at);
    }, ct);

    /// <summary>The owner's live entries, newest first.</summary>
    public Task<IReadOnlyList<WorkoutEntry>> ListEntriesAsync(CancellationToken ct) => transaction.ExecuteAsync<IReadOnlyList<WorkoutEntry>>(async w =>
    {
        await w.PruneWorkoutEntriesAsync(Owner, WorkoutLog.Cutoff(clock.GetUtcNow()));
        return (await w.ListWorkoutEntriesAsync(Owner)).OrderByDescending(e => e.StartsAt ?? e.CreatedAt).ThenBy(e => e.Id).ToArray();
    }, ct);

    /// <summary>
    /// Records "done", "skipped" or "tired". A repeat of the same request returns the entry while it still says the same; anything else is a
    /// 409. The next plan read works the day out again with it.
    /// </summary>
    public Task<WorkoutEntry> RecordAsync(RecordWorkoutRequest request, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var at = clock.GetUtcNow();
        await w.PruneWorkoutEntriesAsync(Owner, WorkoutLog.Cutoff(at));
        var preferences = View(await w.ReadWorkoutPreferencesAsync(Owner), at).Preferences;
        var asked = WorkoutLog.Create(request, preferences, Guid.NewGuid(), at);
        if (await w.ReadWorkoutEntryByRequestAsync(Owner, asked.RequestId) is { } previous)
        {
            Guard.Require(previous.DeletedAt is null && WorkoutLog.Holds(previous, asked, request), 409, "That request was used for a different entry, or the entry was removed.");
            return previous;
        }
        await w.SaveWorkoutEntryAsync(asked);
        return asked;
    }, ct);

    /// <summary>Removes an entry ("I didn't go after all"). Removing it again does nothing.</summary>
    public Task RemoveEntryAsync(Guid id, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var at = clock.GetUtcNow();
        await w.PruneWorkoutEntriesAsync(Owner, WorkoutLog.Cutoff(at));
        var entry = await w.ReadWorkoutEntryAsync(Owner, id);
        Guard.Require(entry is not null, 404, "That entry doesn't exist.");
        if (entry!.DeletedAt is null) await w.SaveWorkoutEntryAsync(WorkoutLog.Removed(entry, at));
        return 0;
    }, ct);

    private static WorkoutPreferencesView View(StoredWorkoutPreferences? stored, DateTimeOffset at) => stored is null
        ? new(WorkoutPlanner.Normalise(WorkoutPlanner.Defaults(DefaultTimeZone, DateOnly.FromDateTime(at.UtcDateTime))), 0, null)
        : new(stored.Preferences, stored.Revision, stored.UpdatedAt);

    private static bool Same(WorkoutPreferences a, WorkoutPreferences b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);
}
