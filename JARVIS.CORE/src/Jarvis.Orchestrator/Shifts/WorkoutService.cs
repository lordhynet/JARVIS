using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;
using Jarvis.Orchestrator.Workflows;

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
    public Task<WorkoutEntry> RecordAsync(RecordWorkoutRequest request, CancellationToken ct) => transaction.ExecuteAsync(w => RecordIn(w, request, clock.GetUtcNow()), ct);

    private static async Task<WorkoutEntry> RecordIn(ICoreTransactionWrites w, RecordWorkoutRequest request, DateTimeOffset at)
    {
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
    }

    /// <summary>
    /// ADR 0091 §4: adds the reminders that are due. Nothing is sent until the owner has saved preferences with reminders on. The plan
    /// covers yesterday's waking day too, so a session after a late shift is still seen after midnight. Returns how many were added.
    /// </summary>
    public Task<int> RemindAsync(CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var at = clock.GetUtcNow();
        if (await w.ReadWorkoutPreferencesAsync(Owner) is not { Preferences.Reminders: true } stored) return 0;
        var preferences = stored.Preferences;
        var zone = TrainingProjection.Zone(preferences.TimeZone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);
        await w.PruneShiftsAsync(Owner, at - WorkShifts.Kept);
        await w.PruneWorkoutEntriesAsync(Owner, WorkoutLog.Cutoff(at));
        var entries = await w.ListWorkoutEntriesAsync(Owner);
        var shifts = await w.ListShiftsAsync(Owner);
        var plan = WorkoutPlanner.Plan(preferences, shifts, WorkoutLog.Records(entries), WorkoutLog.Tired(entries), today.AddDays(-1), 3, at);
        return WorkoutReminders.Raise(w.Runtime, WorkoutReminders.DueAt(preferences, plan, shifts, at), at);
    }, ct);

    public const string VoiceToolName = "core_shift_plan";
    public static readonly TimeSpan TurnLifetime = TimeSpan.FromSeconds(90);

    /// <summary>
    /// ADR 0091 §4: the voice tool. "read" gives today's or tomorrow's plan. "done", "skipped" and "tired" record what the owner just said,
    /// only from their own latest captured speech in this unlocked window, with a request id made from that utterance so a retry can't
    /// record it twice. A session's time is today's local time the owner said ("HH:mm"), or now when they gave none. Nothing books, sends or
    /// changes a shift; the plan never names a place.
    /// </summary>
    public async Task<object> VoiceAsync(string action, Guid session, Guid source, string? day, string? activity, string? time,
        Func<CancellationToken, Task<bool>>? audio, AudioLease? window, CancellationToken ct)
    {
        Guard.Require(action is "read" or "done" or "skipped" or "tired", 400, "Unsupported training action.");
        Guard.Require(CoreInvocationContext.Origin == InvocationOrigin.Voice && audio is not null && await audio(ct), 403, "A live audio window is required.");
        Guard.Require(day is null or "today" or "tomorrow", 400, "The day is today or tomorrow.");
        if (action is "read" or "tired") Guard.Require(day is not null && activity is null && time is null, 400, "Read and tired take a day and nothing else.");
        else Guard.Require(day is null && !string.IsNullOrWhiteSpace(activity), 400, "Done and skipped take the activity, and a time or null.");
        TimeOnly? said = null;
        if (time is not null)
        {
            Guard.Require(TimeOnly.TryParseExact(time, "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed),
                400, "A time is HH:mm.");
            said = parsed;
        }
        return await transaction.ExecuteAsync<object>(async w =>
        {
            var at = clock.GetUtcNow();
            // Review E411-1: the audio must still be this window's (device and fence), not only this conversation's, as for recipes: after a
            // handoff the old window reads and commits nothing.
            Guard.Require(!VoiceAccessRules.ToolRestricted(w.Runtime, session) && w.Runtime.AudioLease is { } lease && window is not null &&
                AudioFenceChanges.Matches(window, lease) && lease.ExpiresAt > at &&
                !w.Runtime.RetiredSessions.Contains(session), 403, "Training by voice needs current unlocked audio.");
            var preferences = View(await w.ReadWorkoutPreferencesAsync(Owner), at).Preferences;
            var zone = TrainingProjection.Zone(preferences.TimeZone);
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);
            var date = day == "tomorrow" ? today.AddDays(1) : today;
            if (action == "read")
            {
                await w.PruneShiftsAsync(Owner, at - WorkShifts.Kept);
                await w.PruneWorkoutEntriesAsync(Owner, WorkoutLog.Cutoff(at));
                var entries = await w.ListWorkoutEntriesAsync(Owner);
                var plan = WorkoutPlanner.Plan(preferences, await w.ListShiftsAsync(Owner), WorkoutLog.Records(entries), WorkoutLog.Tired(entries), date, 1, at).Days[0];
                return new
                {
                    date = plan.Date.ToString("yyyy-MM-dd"), wake = plan.Wake.ToString("HH:mm"), rest = plan.Rest, note = plan.Note,
                    items = plan.Items.Select(i => new { time = i.LocalStart.ToString("HH:mm"), kind = i.Kind, activity = i.Activity, minutes = i.Minutes, status = i.Status, reason = i.Reason, detail = i.Detail }).ToArray(),
                };
            }
            Guard.Require(source != Guid.Empty && w.Runtime.VoiceTurns.TryGetValue(source, out var turn) && turn.SessionId == session && turn.Role == ChatRoles.User &&
                !turn.Restricted && turn.At >= at - TurnLifetime, 409, "Use the latest captured spoken request.");
            var request = new RecordWorkoutRequest(AgentRuntime.StableId($"workout-voice-v1:{session}:{source}"), action,
                action == "tired" ? null : activity!.Trim(), said is null ? null : today.ToDateTime(said.Value), action == "tired" ? date : null);
            var entry = await RecordIn(w, request, at);
            return new { recorded = entry.Kind, activity = entry.Activity, date = entry.Date.ToString("yyyy-MM-dd"),
                time = entry.StartsAt is { } start ? TimeZoneInfo.ConvertTime(start, zone).ToString("HH:mm") : null,
                next = "Read the plan again to hear the updated day." };
        }, ct);
    }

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
