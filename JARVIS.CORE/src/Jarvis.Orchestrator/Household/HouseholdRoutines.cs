using System.Globalization;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Domains;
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

    /// <summary>
    /// When the routine falls on a local date: the agent schedule's rule, so a time skipped by the spring change is an hour later and a
    /// time that happens twice in autumn is the first of the two.
    /// </summary>
    public static DateTimeOffset DueAt(HouseholdRoutine routine, DateOnly date)
    {
        var zone = TrainingProjection.Zone(routine.TimeZone); var local = date.ToDateTime(routine.Time);
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);
        return new DateTimeOffset(local, zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local)).ToUniversalTime();
    }

    internal static bool AllTicked(HouseholdRoutine routine, DateOnly date) => routine.TickedOn == date && routine.Ticks.Count == routine.Steps.Count;

    public static HouseholdRoutineView View(HouseholdRoutine r, DateTimeOffset at)
    {
        var today = Today(r, at); var ticked = TickedToday(r, at);
        return new(r.Id, r.Title, r.Steps, r.Days, r.Time, r.TimeZone, r.Reminder, r.Enabled, r.VoiceAllowed, today,
            r.Enabled && r.Days.Contains(today.DayOfWeek), ticked, ticked.Count == r.Steps.Count, r.Revision, r.UpdatedAt);
    }
}

/// <summary>ADR 0086 §4: when a routine's reminder is due and what ends it. The notice never holds the owner's words.</summary>
public static class HouseholdReminders
{
    public const string Title = "A household routine is due";
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(30), Life = TimeSpan.FromHours(2);

    public static Guid NoticeId(Guid routineId, DateOnly date) =>
        DomainPolicy.StableId($"household-routine-v1:{routineId:N}:{date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");

    /// <summary>
    /// The local date to remind for now, or null. Yesterday counts too: a routine at 23:50 is still within its half hour just after
    /// midnight. There is one reminder for each local date at most.
    /// </summary>
    public static DateOnly? DueDate(HouseholdRoutine routine, DateTimeOffset at)
    {
        if (routine is not { DeletedAt: null, Enabled: true, Reminder: true }) return null;
        var today = HouseholdRoutines.Today(routine, at);
        foreach (var date in new[] { today, today.AddDays(-1) })
        {
            if (!routine.Days.Contains(date.DayOfWeek) || routine.RemindedOn >= date || HouseholdRoutines.AllTicked(routine, date)) continue;
            var due = HouseholdRoutines.DueAt(routine, date);
            if (at >= due && at - due <= Window) return date;
        }
        return null;
    }

    /// <summary>The change takes away the reminder's reason: the last step is ticked, or the routine no longer asks for it as it was.</summary>
    public static bool Ends(HouseholdRoutine before, HouseholdRoutine after, DateTimeOffset at) =>
        after is not { DeletedAt: null, Enabled: true, Reminder: true } || after.Time != before.Time || after.TimeZone != before.TimeZone ||
        !after.Days.SequenceEqual(before.Days) || !after.Steps.SequenceEqual(before.Steps) || HouseholdRoutines.AllTicked(after, HouseholdRoutines.Today(after, at));

    public static void Raise(RuntimeState state, HouseholdRoutine routine, DateOnly date, DateTimeOffset at)
    {
        var id = NoticeId(routine.Id, date);
        state.AgentOutbox.TryAdd(id, new(id, Guid.Empty, Title, at, at, HouseholdRoutines.DueAt(routine, date) + Life, Category: NotificationCategories.Agent));
    }

    /// <summary>Expires the latest reminder if it is unread. Release and push both skip an expired notice.</summary>
    public static void Expire(RuntimeState state, HouseholdRoutine before, DateTimeOffset at)
    {
        if (before.RemindedOn is { } date && state.AgentOutbox.TryGetValue(NoticeId(before.Id, date), out var notice) && !notice.Read && notice.ExpiresAt > at)
            state.AgentOutbox[notice.Id] = notice with { ExpiresAt = at };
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
    public const string VoiceToolName = "core_routines";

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
        var at = clock.GetUtcNow();
        await w.SaveHouseholdRoutineAsync(HouseholdRoutines.Deleted(found, at));
        HouseholdReminders.Expire(w.Runtime, found, at);
        return true;
    }, ct);

    /// <summary>
    /// ADR 0086 §4: adds the reminders that are due, each with its routine's last reminded date in the same transaction, so a restart, a
    /// second host or a cleared notice can't add another. They are ordinary notices: quiet hours and the agent pause hold them. Returns how
    /// many were added.
    /// </summary>
    public Task<int> RemindAsync(CancellationToken ct) => transaction.ExecuteAsync(async w =>
    {
        var at = clock.GetUtcNow(); var added = 0;
        foreach (var routine in await w.ListHouseholdRoutinesAsync(Owner))
        {
            if (HouseholdReminders.DueDate(routine, at) is not { } date) continue;
            await w.SaveHouseholdRoutineAsync(routine with { RemindedOn = date, Revision = routine.Revision + 1 });
            HouseholdReminders.Raise(w.Runtime, routine, date, at);
            added++;
        }
        return added;
    }, ct);

    /// <summary>
    /// ADR 0086 §6: the read-only voice tool. "list" gives today's routines that the owner lets voice read, after the given one if any;
    /// "read" gives one routine's steps from a step number. Each page takes whole routines or steps while <paramref name="fits"/> accepts
    /// the real result. A routine voice may not read gives the same answer as an unknown id.
    /// </summary>
    public async Task<object> VoiceAsync(string action, Guid session, Guid? routineId, int? fromStep, Func<object, bool> fits,
        Func<CancellationToken, Task<bool>>? audio, CancellationToken ct)
    {
        Guard.Require(action is "list" or "read", 400, "Unsupported routine action.");
        Guard.Require(action == "list" ? fromStep is null : routineId is not null, 400, "List takes no step. Read needs the routine_id from the list.");
        Guard.Require(CoreInvocationContext.Origin == InvocationOrigin.Voice && audio is not null && await audio(ct), 403, "A live audio window is required.");
        return await transaction.ExecuteAsync<object>(async w =>
        {
            var at = clock.GetUtcNow();
            Guard.Require(!VoiceAccessRules.ToolRestricted(w.Runtime, session) && w.Runtime.AudioLease is { } lease && lease.ExpiresAt > at &&
                !w.Runtime.RetiredSessions.Contains(session), 403, "Routines by voice need current unlocked audio.");
            var allowed = (await w.ListHouseholdRoutinesAsync(Owner)).Where(r => r is { DeletedAt: null, Enabled: true, VoiceAllowed: true })
                .OrderBy(r => r.Time).ThenBy(r => r.CreatedAt).ThenBy(r => r.Id).Select(r => HouseholdRoutines.View(r, at)).ToArray();
            return action == "list" ? VoiceList(allowed.Where(r => r.DueToday).ToArray(), routineId, fits) : VoiceSteps(allowed, routineId!.Value, fromStep ?? 1, fits);
        }, ct);
    }

    private static VoiceRoutineList VoiceList(HouseholdRoutineView[] today, Guid? after, Func<object, bool> fits)
    {
        var start = after is null ? 0 : Array.FindIndex(today, r => r.Id == after) + 1;
        Guard.Require(after is null || start > 0, 409, "The list has changed. List the routines again from the start.");
        VoiceRoutineList Page(int count) => new(today.Skip(start).Take(count)
            .Select(r => new VoiceRoutineSummary(r.Id, r.Title, r.Time.ToString("HH:mm", CultureInfo.InvariantCulture), r.TickedToday.Count, r.Steps.Count)).ToArray(),
            today.Length, today.Length - start - count, start + count < today.Length ? today[start + count - 1].Id : null);
        return Largest(today.Length - start, Page, fits);
    }

    private static VoiceRoutineSteps VoiceSteps(HouseholdRoutineView[] allowed, Guid id, int from, Func<object, bool> fits)
    {
        var routine = allowed.SingleOrDefault(r => r.Id == id);
        Guard.Require(routine is not null, 404, "There's no routine with that id.");
        Guard.Require(from >= 1 && from <= routine!.Steps.Count, 400, "That step isn't in this routine.");
        VoiceRoutineSteps Page(int count) => new(routine.Id, routine.Title, Enumerable.Range(from, count)
            .Select(n => new VoiceRoutineStep(n, routine.Steps[n - 1], routine.TickedToday.Contains(n))).ToArray(),
            routine.Steps.Count, from + count <= routine.Steps.Count ? from + count : null);
        return Largest(routine.Steps.Count - from + 1, Page, fits);
    }

    // The most whole entries that fit. One always does, within the length limits, so every page moves on.
    private static T Largest<T>(int available, Func<int, T> page, Func<object, bool> fits) where T : class
    {
        if (available == 0) return page(0);
        var count = 1; while (count < available && fits(page(count + 1))) count++;
        return page(count);
    }

    private Task<HouseholdRoutineView> ChangeAsync(Guid id, int expectedRevision, Func<HouseholdRoutine, DateTimeOffset, HouseholdRoutine> change, CancellationToken ct) =>
        transaction.ExecuteAsync(async w =>
        {
            var current = await w.ReadHouseholdRoutineAsync(Owner, id);
            Guard.Require(current is { DeletedAt: null }, 404, "There's no routine with that id.");
            RequireRevision(current!, expectedRevision);
            var at = clock.GetUtcNow(); var changed = change(current!, at);
            await w.SaveHouseholdRoutineAsync(changed);
            if (HouseholdReminders.Ends(current!, changed, at)) HouseholdReminders.Expire(w.Runtime, current!, at);
            return HouseholdRoutines.View(changed, at);
        }, ct);

    private static void RequireRevision(HouseholdRoutine routine, int expected) =>
        Guard.Require(routine.Revision == expected, 409, "The routine changed. Reload it and try again.");
}
