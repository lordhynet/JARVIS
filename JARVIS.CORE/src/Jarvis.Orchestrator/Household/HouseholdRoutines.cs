using System.Globalization;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Orchestrator.Household;

/// <summary>ADR 0086: the rules for household routines. Pure; storage is in the core transaction.</summary>
public static class HouseholdRoutines
{
    public const string OwnerScope = "owner";

    /// <summary>The input as it is stored: trimmed text and distinct days from Sunday, or a 400 that names the limit.</summary>
    public static HouseholdRoutineInput Normalise(HouseholdRoutineInput? input)
    {
        Guard.Require(input is { Steps: not null, Days: not null }, 400, "A routine needs a title, steps, days, a time and a time zone.");
        var title = Text(input!.Title, HouseholdLimits.Title, "The title");
        Guard.Require(input.Steps.Count is >= 1 and <= HouseholdLimits.Steps, 400, $"A routine has 1 to {HouseholdLimits.Steps} steps.");
        var steps = input.Steps.Select(s => Text(s, HouseholdLimits.Step, "Each step")).ToArray();
        Guard.Require(input.Days.Count is >= 1 and <= 7 && input.Days.All(Enum.IsDefined), 400, "Choose at least one day of the week.");
        Guard.Require(input.Time.Ticks % TimeSpan.TicksPerMinute == 0, 400, "The time is in whole minutes.");
        return input with { Title = title, Steps = steps, Days = input.Days.Distinct().Order().ToArray(), TimeZone = TrainingProjection.Zone(input.TimeZone).Id };
    }

    // Plain text on one line: no control characters and no line or paragraph separators.
    private static string Text(string? value, int limit, string what)
    {
        var text = value?.Trim() ?? "";
        Guard.Require(text.Length >= 1 && text.Length <= limit, 400, $"{what} is 1 to {limit} characters.");
        Guard.Require(!text.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) is UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator),
            400, $"{what} is plain text on one line.");
        return text;
    }

    public static HouseholdRoutine Create(Guid id, Guid requestId, HouseholdRoutineInput input, DateTimeOffset at) =>
        new(OwnerScope, id, requestId, input.Title, input.Steps, input.Days, input.Time, input.TimeZone, input.Reminder, input.Enabled, input.VoiceAllowed,
            null, [], null, at, at, 1);

    /// <summary>The routine still holds exactly this (normalised) input. Ticks don't count: they aren't part of what was asked for.</summary>
    public static bool Holds(HouseholdRoutine routine, HouseholdRoutineInput input) =>
        routine.Title == input.Title && routine.Steps.SequenceEqual(input.Steps) && routine.Days.SequenceEqual(input.Days) && routine.Time == input.Time &&
        routine.TimeZone == input.TimeZone && routine.Reminder == input.Reminder && routine.Enabled == input.Enabled && routine.VoiceAllowed == input.VoiceAllowed;

    /// <summary>Changing the steps clears the day's ticks, because a tick refers to a step by its position.</summary>
    public static HouseholdRoutine Edit(HouseholdRoutine current, HouseholdRoutineInput input, DateTimeOffset at)
    {
        var sameSteps = current.Steps.SequenceEqual(input.Steps);
        return current with
        {
            Title = input.Title, Steps = input.Steps, Days = input.Days, Time = input.Time, TimeZone = input.TimeZone, Reminder = input.Reminder,
            Enabled = input.Enabled, VoiceAllowed = input.VoiceAllowed, TickedOn = sameSteps ? current.TickedOn : null, Ticks = sameSteps ? current.Ticks : [],
            UpdatedAt = at, Revision = current.Revision + 1,
        };
    }

    /// <summary>Ticks or unticks a step for today. Ticks from an earlier date are replaced, not kept.</summary>
    public static HouseholdRoutine Tick(HouseholdRoutine current, int step, bool done, DateOnly date, DateTimeOffset at)
    {
        Guard.Require(step >= 1 && step <= current.Steps.Count, 400, "That step isn't in this routine.");
        Guard.Require(date == Today(current, at), 409, "The day has changed. Reload the routine and try again.");
        var ticks = TickedToday(current, at).Where(s => s != step).Concat(done ? [step] : []).Order().ToArray();
        return current with { TickedOn = date, Ticks = ticks, UpdatedAt = at, Revision = current.Revision + 1 };
    }

    /// <summary>What is kept after deletion: the ids and times, none of the owner's words.</summary>
    public static HouseholdRoutine Deleted(HouseholdRoutine current, DateTimeOffset at) => current with
    {
        Title = "", Steps = [], Days = [], Time = default, TimeZone = "", Reminder = false, Enabled = false, VoiceAllowed = false,
        TickedOn = null, Ticks = [], RemindedOn = null, UpdatedAt = at, Revision = current.Revision + 1, DeletedAt = at,
    };

    public static DateOnly Today(HouseholdRoutine routine, DateTimeOffset at) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, TrainingProjection.Zone(routine.TimeZone)).DateTime);

    public static IReadOnlyList<int> TickedToday(HouseholdRoutine routine, DateTimeOffset at) => routine.TickedOn == Today(routine, at) ? routine.Ticks : [];

    public static HouseholdRoutineView View(HouseholdRoutine r, DateTimeOffset at)
    {
        var today = Today(r, at); var ticked = TickedToday(r, at);
        return new(r.Id, r.Title, r.Steps, r.Days, r.Time, r.TimeZone, r.Reminder, r.Enabled, r.VoiceAllowed, today,
            r.Enabled && r.Days.Contains(today.DayOfWeek), ticked, ticked.Count == r.Steps.Count, r.Revision, r.UpdatedAt);
    }
}

/// <summary>ADR 0086 §7: the storage rules both stores share, so the memory store and PostgreSQL can't differ.</summary>
public static class HouseholdStorage
{
    public static void RequireSavable(HouseholdRoutine routine, IReadOnlyCollection<HouseholdRoutine> existing)
    {
        Guard.Require(!existing.Any(x => x.RequestId == routine.RequestId && x.Id != routine.Id), 409, "That request id already belongs to another routine.");
        var current = existing.SingleOrDefault(x => x.Id == routine.Id);
        Guard.Require(routine.Revision == (current?.Revision ?? 0) + 1, 409, "The routine changed. Reload it and try again.");
        Guard.Require(current?.DeletedAt is null, 404, "That routine was deleted.");
        Guard.Require(current is not null || existing.Count(x => x.DeletedAt is null) < HouseholdLimits.Routines, 409,
            $"You have {HouseholdLimits.Routines} routines. Delete one before adding another.");
    }

    public static IEnumerable<HouseholdRoutine> Prunable(IEnumerable<HouseholdRoutine> routines) =>
        routines.Where(x => x.DeletedAt is not null).OrderByDescending(x => x.DeletedAt).ThenByDescending(x => x.Id).Skip(HouseholdLimits.DeletedKept).ToArray();
}

/// <summary>
/// ADR 0086: the owner's household routines. Every change runs in one core transaction. It depends on nothing that can act: no device
/// command, smart-home, timer or workflow service.
/// </summary>
public sealed class HouseholdRoutineService(ICoreTransaction transaction, TimeProvider clock)
{
    private const string Owner = HouseholdRoutines.OwnerScope;

    public Task<IReadOnlyList<HouseholdRoutineView>> ListAsync(CancellationToken ct) => transaction.ExecuteAsync<IReadOnlyList<HouseholdRoutineView>>(async w =>
    {
        var at = clock.GetUtcNow();
        return (await w.ListHouseholdRoutinesAsync(Owner)).Where(r => r.DeletedAt is null)
            .OrderBy(r => r.Time).ThenBy(r => r.CreatedAt).ThenBy(r => r.Id).Select(r => HouseholdRoutines.View(r, at)).ToArray();
    }, ct);

    /// <summary>Creates a routine. A repeat of the same request returns it while it still holds what was asked; anything else is a 409.</summary>
    public Task<HouseholdRoutineView> CreateAsync(CreateHouseholdRoutineRequest request, CancellationToken ct)
    {
        Guard.Require(request.RequestId != Guid.Empty, 400, "A request id is required.");
        var input = HouseholdRoutines.Normalise(request.Routine);
        return transaction.ExecuteAsync(async w =>
        {
            var at = clock.GetUtcNow();
            if (await w.ReadHouseholdRoutineByRequestAsync(Owner, request.RequestId) is { } previous)
            {
                Guard.Require(previous.DeletedAt is null && HouseholdRoutines.Holds(previous, input), 409,
                    "That request was used for a different routine, or the routine has changed since.");
                return HouseholdRoutines.View(previous, at);
            }
            var created = HouseholdRoutines.Create(Guid.NewGuid(), request.RequestId, input, at);
            await w.SaveHouseholdRoutineAsync(created);
            return HouseholdRoutines.View(created, at);
        }, ct);
    }

    public Task<HouseholdRoutineView> UpdateAsync(Guid id, UpdateHouseholdRoutineRequest request, CancellationToken ct)
    {
        var input = HouseholdRoutines.Normalise(request.Routine);
        return ChangeAsync(id, request.ExpectedRevision, (current, at) => HouseholdRoutines.Edit(current, input, at), ct);
    }

    public Task<HouseholdRoutineView> TickAsync(Guid id, TickHouseholdStepRequest request, CancellationToken ct) =>
        ChangeAsync(id, request.ExpectedRevision, (current, at) => HouseholdRoutines.Tick(current, request.Step, request.Done, request.Date, at), ct);

    /// <summary>Deletes at the expected revision, keeping none of the words. Deleting it again does nothing.</summary>
    public Task<bool> DeleteAsync(Guid id, int expectedRevision, CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var found = await w.ReadHouseholdRoutineAsync(Owner, id);
        Guard.Require(found is not null, 404, "There's no routine with that id.");
        if (found!.DeletedAt is not null) return true;
        RequireRevision(found, expectedRevision);
        await w.SaveHouseholdRoutineAsync(HouseholdRoutines.Deleted(found, clock.GetUtcNow()));
        return true;
    }, ct);

    private Task<HouseholdRoutineView> ChangeAsync(Guid id, int expectedRevision, Func<HouseholdRoutine, DateTimeOffset, HouseholdRoutine> change, CancellationToken ct) =>
        transaction.ExecuteAsync(async w =>
        {
            var current = await w.ReadHouseholdRoutineAsync(Owner, id);
            Guard.Require(current is { DeletedAt: null }, 404, "There's no routine with that id.");
            RequireRevision(current!, expectedRevision);
            var at = clock.GetUtcNow(); var changed = change(current!, at);
            await w.SaveHouseholdRoutineAsync(changed);
            return HouseholdRoutines.View(changed, at);
        }, ct);

    private static void RequireRevision(HouseholdRoutine routine, int expected) =>
        Guard.Require(routine.Revision == expected, 409, "The routine changed. Reload it and try again.");
}
