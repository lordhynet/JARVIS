using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Shifts;

/// <summary>ADR 0091 §3: the rules for what the owner says about training. Pure; storage is in the core transaction.</summary>
public static class WorkoutLog
{
    public static readonly TimeSpan Kept = TimeSpan.FromDays(WorkoutEntryLimits.KeptDays);

    /// <summary>The entry the request asks for, resolved against the owner's preferences and zone, or a 400 that names the problem.</summary>
    public static WorkoutEntry Create(RecordWorkoutRequest? request, WorkoutPreferences preferences, Guid id, DateTimeOffset at)
    {
        Guard.Require(request is not null, 400, "Say what was done, skipped or that you're tired.");
        Guard.Require(request!.RequestId != Guid.Empty, 400, "A request id is required.");
        var kind = request.Kind?.Trim().ToLowerInvariant() ?? "";
        Guard.Require(WorkoutEntryLimits.Kinds.Contains(kind), 400, "An entry is done, skipped or tired.");
        var zone = Training.TrainingProjection.Zone(preferences.TimeZone);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);
        if (kind == "tired")
        {
            Guard.Require(request.Activity is null && request.LocalStart is null, 400, "A tired day names only its date.");
            var date = request.Date ?? today;
            Guard.Require(date >= today.AddDays(-1) && date <= today.AddDays(1), 400, "Say you're tired for yesterday, today or tomorrow.");
            return new(WorkShifts.OwnerScope, id, request.RequestId, kind, date, "", null, 0, "", at);
        }
        Guard.Require(request.Date is null, 400, "A session names its start time, not a date.");
        var name = request.Activity?.Trim() ?? "";
        var activity = preferences.Activities.FirstOrDefault(a => a.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        var calisthenics = name.Equals(WorkoutPlanner.Calisthenics, StringComparison.OrdinalIgnoreCase);
        Guard.Require(activity is not null || calisthenics, 400, "That isn't one of your activities.");
        var local = request.LocalStart ?? TimeZoneInfo.ConvertTime(at, zone).DateTime;
        Guard.Require(local.Year is >= 2000 and <= 2100, 400, "That date is out of range.");
        local = DateTime.SpecifyKind(new DateTime(local.Ticks - local.Ticks % TimeSpan.TicksPerMinute), DateTimeKind.Unspecified);
        Guard.Require(!zone.IsInvalidTime(local), 400, "That time doesn't exist that day, because the clocks go forward.");
        var startsAt = new DateTimeOffset(local, zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local)).ToUniversalTime();
        // Review E410-1 (ADR 0091 R2 §4, intent is not completion): a session is done only once it has started.
        Guard.Require(kind != "done" || startsAt <= at, 400, "A session can be marked done once it starts.");
        // Review E410-2: the same date rule as the pruning, so nothing accepted is deleted on the next read.
        Guard.Require(startsAt > at - Kept && startsAt < at + Kept && DateOnly.FromDateTime(local) > Cutoff(at), 400,
            $"Record sessions within {WorkoutEntryLimits.KeptDays} days.");
        return calisthenics
            ? new(WorkShifts.OwnerScope, id, request.RequestId, kind, DateOnly.FromDateTime(local), WorkoutPlanner.Calisthenics, startsAt, preferences.SetMinutes, "easy", at)
            : new(WorkShifts.OwnerScope, id, request.RequestId, kind, DateOnly.FromDateTime(local), activity!.Name, startsAt, activity.Minutes, activity.Intensity, at);
    }

    /// <summary>
    /// The same request again is the same entry: same kind and activity, and the same start or date where the request named one. A repeat
    /// that left the time out ("I've just done a set", resent after a lost reply) matches whenever it arrives.
    /// </summary>
    public static bool Holds(WorkoutEntry entry, WorkoutEntry asked, RecordWorkoutRequest request) => entry.Kind == asked.Kind &&
        entry.Activity == asked.Activity && (request.LocalStart is null || entry.StartsAt == asked.StartsAt) && (request.Date is null || entry.Date == asked.Date);

    public static WorkoutEntry Removed(WorkoutEntry entry, DateTimeOffset at) => entry with { Activity = "", StartsAt = null, Minutes = 0, Intensity = "", DeletedAt = at };

    /// <summary>A row goes, removed or not, once its date is 14 days past in UTC terms.</summary>
    public static DateOnly Cutoff(DateTimeOffset at) => DateOnly.FromDateTime(at.UtcDateTime).AddDays(-WorkoutEntryLimits.KeptDays);

    /// <summary>
    /// Refuses a save that breaks a rule. <paramref name="existing"/> holds at least the live entries and any row with this id or request id.
    /// </summary>
    public static void RequireSavable(WorkoutEntry entry, IReadOnlyCollection<WorkoutEntry> existing)
    {
        Guard.Require(!existing.Any(x => x.RequestId == entry.RequestId && x.Id != entry.Id), 409, "That request id already belongs to another entry.");
        var current = existing.SingleOrDefault(x => x.Id == entry.Id);
        Guard.Require(current?.DeletedAt is null, 404, "That entry was removed.");
        if (entry.DeletedAt is not null) return;
        Guard.Require(current is not null || existing.Count(x => x.DeletedAt is null) < WorkoutEntryLimits.Entries, 409,
            $"There are {WorkoutEntryLimits.Entries} training entries. Remove one first.");
        Guard.Require(entry.Kind != "tired" || !existing.Any(x => x.Id != entry.Id && x.DeletedAt is null && x.Kind == "tired" && x.Date == entry.Date), 409,
            "That day is already marked tired.");
        Guard.Require(entry.Kind == "tired" || !existing.Any(x => x.Id != entry.Id && x.DeletedAt is null && x.Kind != "tired" && x.StartsAt == entry.StartsAt &&
            x.Activity == entry.Activity), 409, "That session is already recorded.");
    }

    public static IReadOnlyList<WorkoutRecord> Records(IEnumerable<WorkoutEntry> entries) => entries
        .Where(e => e.DeletedAt is null && e.Kind != "tired" && e.StartsAt is not null)
        .Select(e => new WorkoutRecord(e.Activity, e.StartsAt!.Value, e.Minutes, e.Intensity, e.Kind)).ToArray();

    public static IReadOnlySet<DateOnly> Tired(IEnumerable<WorkoutEntry> entries) =>
        entries.Where(e => e.DeletedAt is null && e.Kind == "tired").Select(e => e.Date).ToHashSet();
}
