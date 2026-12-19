using Jarvis.Contracts;
using Jarvis.Orchestrator.Household;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Orchestrator.Shifts;

/// <summary>ADR 0091 §1: the rules for work shifts. Pure; storage is in the core transaction.</summary>
public static class WorkShifts
{
    public const string OwnerScope = "owner";
    public static readonly TimeSpan Kept = TimeSpan.FromDays(ShiftLimits.KeptDays);

    /// <summary>A shift's input resolved to instants, with its real length in minutes.</summary>
    public sealed record Resolved(DateTime LocalStart, int Minutes, string Place, string TimeZone, string Source, DateTimeOffset StartsAt, DateTimeOffset EndsAt);

    /// <summary>
    /// The input as it is stored, or a 400 that names the problem. Times are whole minutes. A wall-clock time the spring change skips is
    /// refused, because no shift can start or end then; a time the autumn change repeats is the first of the two, the schedule rule.
    /// </summary>
    public static Resolved Normalise(ShiftInput? input)
    {
        Guard.Require(input is not null, 400, "A shift needs a start, an end and a time zone.");
        var zone = TrainingProjection.Zone(input!.TimeZone);
        var place = string.IsNullOrWhiteSpace(input.Place) ? "" : HouseholdRoutines.Text(input.Place, ShiftLimits.Place, "The place");
        var source = input.Source?.Trim().ToLowerInvariant() ?? "";
        Guard.Require(ShiftLimits.Sources.Contains(source), 400, "A shift is typed, spoken or read from a screenshot.");
        var start = Local(input.LocalStart); var end = Local(input.LocalEnd);
        if (end <= start) end = end.Date == start.Date ? end.AddDays(1) : end;
        Guard.Require(end > start, 400, "The shift ends before it starts.");
        var startsAt = Instant(start, zone, "start"); var endsAt = Instant(end, zone, "end");
        var minutes = (endsAt - startsAt).TotalMinutes;
        Guard.Require(minutes is >= 1 and <= ShiftLimits.MaxHours * 60, 400, $"A shift is 1 minute to {ShiftLimits.MaxHours} hours.");
        return new(start, (int)minutes, place, zone.Id, source, startsAt, endsAt);
    }

    private static DateTime Local(DateTime value)
    {
        Guard.Require(value.Ticks % TimeSpan.TicksPerMinute == 0, 400, "Shift times are in whole minutes.");
        Guard.Require(value.Year is >= 2000 and <= 2100, 400, "That date is out of range.");
        return DateTime.SpecifyKind(value, DateTimeKind.Unspecified);
    }

    private static DateTimeOffset Instant(DateTime local, TimeZoneInfo zone, string what)
    {
        Guard.Require(!zone.IsInvalidTime(local), 400, $"The {what} time doesn't exist that day, because the clocks go forward.");
        return new DateTimeOffset(local, zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local)).ToUniversalTime();
    }

    /// <summary>A new shift. One that ended 14 days ago or more is refused: it would be deleted at once.</summary>
    public static WorkShift Create(Guid id, Guid requestId, Resolved input, DateTimeOffset at)
    {
        Guard.Require(input.EndsAt > at - Kept, 400, $"That shift ended more than {ShiftLimits.KeptDays} days ago.");
        return new(OwnerScope, id, requestId, input.LocalStart, input.Minutes, input.Place, input.TimeZone, input.Source, input.StartsAt, input.EndsAt, at, at, 1);
    }

    /// <summary>The shift still holds exactly this (normalised) input.</summary>
    public static bool Holds(WorkShift shift, Resolved input) => shift.LocalStart == input.LocalStart && shift.Minutes == input.Minutes &&
        shift.Place == input.Place && shift.TimeZone == input.TimeZone && shift.Source == input.Source;

    public static WorkShift Edit(WorkShift current, Resolved input, DateTimeOffset at)
    {
        Guard.Require(input.EndsAt > at - Kept, 400, $"That shift ended more than {ShiftLimits.KeptDays} days ago.");
        return current with
        {
            LocalStart = input.LocalStart, Minutes = input.Minutes, Place = input.Place, TimeZone = input.TimeZone, Source = input.Source,
            StartsAt = input.StartsAt, EndsAt = input.EndsAt, UpdatedAt = at, Revision = current.Revision + 1,
            // Review E406-1: an edit never shortens how long the request that created the shift stays used.
            LatestEndsAt = RequestEnds(current) > input.EndsAt ? RequestEnds(current) : null,
        };
    }

    /// <summary>The latest end this shift has had. Its creating request could be accepted until 14 days after it.</summary>
    public static DateTimeOffset RequestEnds(WorkShift shift) => shift.LatestEndsAt is { } latest && latest > shift.EndsAt ? latest : shift.EndsAt;

    /// <summary>
    /// The row once shifts that ended by <paramref name="endedBy"/> are due to go: null when it goes. A shift an edit moved earlier is
    /// only hidden until its request can no longer be accepted: deleted, without its place.
    /// </summary>
    public static WorkShift? Pruned(WorkShift shift, DateTimeOffset endedBy)
    {
        if (RequestEnds(shift) <= endedBy) return null;
        if (shift.EndsAt > endedBy || shift.DeletedAt is not null) return shift;
        return Deleted(shift, endedBy >= DateTimeOffset.MaxValue - Kept ? DateTimeOffset.MaxValue : endedBy + Kept);
    }

    /// <summary>What is kept after deletion until the row goes: the ids and times, not the place.</summary>
    public static WorkShift Deleted(WorkShift current, DateTimeOffset at) => current with { Place = "", UpdatedAt = at, Revision = current.Revision + 1, DeletedAt = at };

    public static bool Overlap(WorkShift a, WorkShift b) => a.StartsAt < b.EndsAt && b.StartsAt < a.EndsAt;

    public static ShiftView View(WorkShift s) => new(s.Id, s.LocalStart,
        TimeZoneInfo.ConvertTime(s.EndsAt, TrainingProjection.Zone(s.TimeZone)).DateTime, s.Minutes, s.Place, s.TimeZone, s.Source, s.StartsAt, s.EndsAt, s.Revision, s.UpdatedAt);
}

/// <summary>ADR 0091 §1: the storage rules both stores share, so the memory store and PostgreSQL can't differ.</summary>
public static class ShiftStorage
{
    /// <summary>
    /// Refuses a save that breaks a rule. <paramref name="existing"/> holds at least the live shifts and any row, live or deleted, with this
    /// id or request id. Overlaps are checked against live shifts only; the 60 counts live shifts that haven't ended at <paramref name="at"/>.
    /// </summary>
    public static void RequireSavable(WorkShift shift, IReadOnlyCollection<WorkShift> existing, DateTimeOffset at)
    {
        Guard.Require(!existing.Any(x => x.RequestId == shift.RequestId && x.Id != shift.Id), 409, "That request id already belongs to another shift.");
        var current = existing.SingleOrDefault(x => x.Id == shift.Id);
        Guard.Require(shift.Revision == (current?.Revision ?? 0) + 1, 409, "The shift changed. Reload it and try again.");
        Guard.Require(current?.DeletedAt is null, 404, "That shift was deleted.");
        if (shift.DeletedAt is not null) return;
        var others = existing.Where(x => x.Id != shift.Id && x.DeletedAt is null).ToArray();
        var clash = others.Where(x => WorkShifts.Overlap(x, shift)).OrderBy(x => x.StartsAt).FirstOrDefault();
        Guard.Require(clash is null, 409, $"That overlaps your shift starting {clash?.LocalStart:ddd d MMM HH:mm}.");
        Guard.Require(shift.EndsAt <= at || others.Count(x => x.EndsAt > at) < ShiftLimits.FutureShifts, 409,
            $"You have {ShiftLimits.FutureShifts} shifts to come. Delete one before adding another.");
    }
}

/// <summary>
/// ADR 0091 slice 1: the owner's shifts. Every call runs in one core transaction and first removes rows whose shift ended 14 days ago or
/// more. It depends on nothing that can act: no device command, notice, booking or AI service.
/// </summary>
public sealed class ShiftService(ICoreTransaction transaction, TimeProvider clock)
{
    private const string Owner = WorkShifts.OwnerScope;

    /// <summary>Live shifts by start time.</summary>
    public Task<IReadOnlyList<ShiftView>> ListAsync(CancellationToken ct) => transaction.ExecuteAsync<IReadOnlyList<ShiftView>>(async w =>
    {
        await w.PruneShiftsAsync(Owner, clock.GetUtcNow() - WorkShifts.Kept);
        return (await w.ListShiftsAsync(Owner)).OrderBy(s => s.StartsAt).ThenBy(s => s.Id).Select(WorkShifts.View).ToArray();
    }, ct);

    public Task<ShiftView> GetAsync(Guid id, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        await w.PruneShiftsAsync(Owner, clock.GetUtcNow() - WorkShifts.Kept);
        return WorkShifts.View(Live(await w.ReadShiftAsync(Owner, id)));
    }, ct);

    /// <summary>Stores a shift. A repeat of the same request returns it while it still holds what was asked; anything else is a 409.</summary>
    public Task<ShiftView> CreateAsync(CreateShiftRequest request, CancellationToken ct)
    {
        Guard.Require(request.RequestId != Guid.Empty, 400, "A request id is required.");
        var input = WorkShifts.Normalise(request.Shift);
        return transaction.ExecuteAsync(async w =>
        {
            var at = clock.GetUtcNow(); await w.PruneShiftsAsync(Owner, at - WorkShifts.Kept);
            if (await w.ReadShiftByRequestAsync(Owner, request.RequestId) is { } previous)
            {
                Guard.Require(previous.DeletedAt is null && WorkShifts.Holds(previous, input), 409, "That request was used for a different shift, or the shift has changed since.");
                return WorkShifts.View(previous);
            }
            var shift = WorkShifts.Create(Guid.NewGuid(), request.RequestId, input, at);
            await w.SaveShiftAsync(shift, at); return WorkShifts.View(shift);
        }, ct);
    }

    public Task<ShiftView> UpdateAsync(Guid id, UpdateShiftRequest request, CancellationToken ct)
    {
        var input = WorkShifts.Normalise(request.Shift);
        return transaction.ExecuteAsync(async w =>
        {
            var at = clock.GetUtcNow(); await w.PruneShiftsAsync(Owner, at - WorkShifts.Kept);
            var changed = WorkShifts.Edit(Current(await w.ReadShiftAsync(Owner, id), request.ExpectedRevision), input, at);
            await w.SaveShiftAsync(changed, at); return WorkShifts.View(changed);
        }, ct);
    }

    /// <summary>Deletes at the expected revision, keeping no place. Deleting it again does nothing.</summary>
    public Task<bool> DeleteAsync(Guid id, int expectedRevision, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var at = clock.GetUtcNow(); await w.PruneShiftsAsync(Owner, at - WorkShifts.Kept);
        var found = await w.ReadShiftAsync(Owner, id);
        Guard.Require(found is not null, 404, "There's no shift with that id.");
        if (found!.DeletedAt is null) await w.SaveShiftAsync(WorkShifts.Deleted(Current(found, expectedRevision), at), at);
        return true;
    }, ct);

    private static WorkShift Live(WorkShift? found)
    {
        Guard.Require(found is { DeletedAt: null }, 404, "There's no shift with that id.");
        return found!;
    }

    private static WorkShift Current(WorkShift? found, int expectedRevision)
    {
        var live = Live(found);
        Guard.Require(live.Revision == expectedRevision, 409, "The shift changed. Reload it and try again.");
        return live;
    }
}
