using System.Globalization;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Household;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Orchestrator.Shifts;

/// <summary>
/// ADR 0091 §2–3a: the deterministic training planner. Pure: the same preferences, shifts, records, tired days, dates and clock always give
/// the same plan, and no AI call plans or replans. It works in real instants, so a shift across midnight or a clock change keeps its true
/// length and sleep is measured in real hours. It never invents or moves a shift, never books anything, and never drops a session the
/// owner recorded as done.
/// </summary>
public static class WorkoutPlanner
{
    /// <summary>A late finish followed by a start less than this later is a quick return: one easy session or rest.</summary>
    public static readonly TimeSpan QuickReturn = TimeSpan.FromHours(12);
    /// <summary>After two hard sessions, a third hard one waits at least this long after the second ends.</summary>
    public static readonly TimeSpan HardRecovery = TimeSpan.FromHours(12);
    public static readonly TimeSpan AfterHard = TimeSpan.FromMinutes(30);
    public const int IdleMinutes = 15;
    public const string Calisthenics = "calisthenics";

    /// <summary>The owner's answers of 18 December 2026 as starting preferences. The plank step is a proposed default.</summary>
    public static WorkoutPreferences Defaults(string timeZone, DateOnly progressionFrom) => new(
        timeZone,
        [new("Gym", 70, "hard", 12), new("Tennis", 90, "moderate", 1, NeedsArrangement: true)],
        SessionsPerDay: 2, WakeAt: new TimeOnly(6, 0), MinSleepMinutes: 360, MinGapMinutes: 240, RestDaysPerWeek: 1,
        TravelToWorkMinutes: 30, TravelToGymMinutes: 15, ShiftBufferMinutes: 15,
        [new("push-ups", 3, 15, "reps", 2, 40), new("squats", 3, 20, "reps", 2, 50), new("plank", 1, 60, "seconds", 10, 180)],
        MaxSetsPerDay: 3, MinSetGapMinutes: 120, SetMinutes: 10, Progression: true, progressionFrom, []);

    /// <summary>The preferences as stored, or a 400 that names the problem.</summary>
    public static WorkoutPreferences Normalise(WorkoutPreferences? input)
    {
        Guard.Require(input is not null, 400, "Training preferences are missing.");
        var p = input!;
        var zone = TrainingProjection.Zone(p.TimeZone);
        Guard.Require(p.Activities is { Count: > 0 and <= WorkoutLimits.Activities }, 400, $"List 1 to {WorkoutLimits.Activities} activities.");
        var activities = p.Activities.Select(a =>
        {
            Guard.Require(a is not null, 400, "An activity is missing.");
            var intensity = a!.Intensity?.Trim().ToLowerInvariant() ?? "";
            Guard.Require(WorkoutLimits.Intensities.Contains(intensity), 400, "An activity is easy, moderate or hard.");
            Guard.Require(a.Minutes is >= 10 and <= 240, 400, "An activity lasts 10 minutes to 4 hours.");
            Guard.Require(a.WeeklyTarget is >= 0 and <= 14, 400, "A weekly target is 0 to 14.");
            return new WorkoutActivity(HouseholdRoutines.Text(a.Name, WorkoutLimits.Name, "An activity name"), a.Minutes, intensity, a.WeeklyTarget, a.NeedsArrangement);
        }).ToList();
        Guard.Require(activities.Select(a => a.Name.ToLowerInvariant()).Distinct().Count() == activities.Count, 400, "Each activity needs its own name.");
        Guard.Require(!activities.Any(a => a.Name.Equals(Calisthenics, StringComparison.OrdinalIgnoreCase)), 400, "Calisthenics has its own list.");
        Guard.Require(p.SessionsPerDay is >= 0 and <= 3, 400, "Sessions a day are 0 to 3.");
        Guard.Require(p.WakeAt.Second == 0 && p.WakeAt.Millisecond == 0, 400, "The wake time is in whole minutes.");
        Guard.Require(p.MinSleepMinutes is >= 240 and <= 720, 400, "Sleep is 4 to 12 hours.");
        Guard.Require(p.MinGapMinutes is >= 60 and <= 720, 400, "The gap between sessions is 1 to 12 hours.");
        Guard.Require(p.RestDaysPerWeek is >= 0 and <= 6, 400, "Rest days are 0 to 6 a week.");
        Guard.Require(p.TravelToWorkMinutes is >= 0 and <= 180 && p.TravelToGymMinutes is >= 0 and <= 180, 400, "Travel is 0 to 3 hours.");
        Guard.Require(p.ShiftBufferMinutes is >= 0 and <= 120, 400, "The buffer before a shift is 0 to 2 hours.");
        Guard.Require(p.Calisthenics is { Count: <= WorkoutLimits.Exercises }, 400, $"List at most {WorkoutLimits.Exercises} home exercises.");
        var exercises = p.Calisthenics.Select(e =>
        {
            Guard.Require(e is not null, 400, "An exercise is missing.");
            var unit = e!.Unit?.Trim().ToLowerInvariant() ?? "";
            Guard.Require(WorkoutLimits.Units.Contains(unit), 400, "An exercise counts reps or seconds.");
            Guard.Require(e.Sets is >= 1 and <= 10, 400, "An exercise has 1 to 10 sets.");
            Guard.Require(e.Amount is >= 1 and <= 600, 400, "A set is 1 to 600 reps or seconds.");
            Guard.Require(e.Step is >= 0 and <= 60, 400, "A weekly step is 0 to 60.");
            var cap = e.Cap == 0 ? e.Amount : e.Cap;
            Guard.Require(cap >= e.Amount && cap <= 1000, 400, "A cap is at least the set size and at most 1000.");
            return new CalisthenicsExercise(HouseholdRoutines.Text(e.Name, WorkoutLimits.Name, "An exercise name"), e.Sets, e.Amount, unit, e.Step, cap);
        }).ToList();
        Guard.Require(p.MaxSetsPerDay is >= 0 and <= 6, 400, "Short sets are 0 to 6 a day.");
        Guard.Require(p.MinSetGapMinutes is >= 60 and <= 360, 400, "The gap between short sets is 1 to 6 hours.");
        Guard.Require(p.SetMinutes is >= 5 and <= 20, 400, "A short set is 5 to 20 minutes.");
        Guard.Require(p.ProgressionFrom.Year is >= 2000 and <= 2100, 400, "That date is out of range.");
        Guard.Require(p.ArrangedSlots is { Count: <= WorkoutLimits.ArrangedSlots }, 400, $"Give at most {WorkoutLimits.ArrangedSlots} free slots.");
        var slots = p.ArrangedSlots.Select(s =>
        {
            Guard.Require(s is not null, 400, "A free slot is missing.");
            var activity = activities.FirstOrDefault(a => a.NeedsArrangement && a.Name.Equals(s!.Activity?.Trim(), StringComparison.OrdinalIgnoreCase));
            Guard.Require(activity is not null, 400, "A free slot names an activity that needs a partner or booking.");
            Guard.Require(s!.LocalStart.Ticks % TimeSpan.TicksPerMinute == 0 && s.LocalStart.Year is >= 2000 and <= 2100, 400, "A free slot is a whole-minute time.");
            var local = DateTime.SpecifyKind(s.LocalStart, DateTimeKind.Unspecified);
            // A free slot is a fixed time the owner gave (review E408-2): one the spring change skips is refused, never moved an hour on.
            Guard.Require(!zone.IsInvalidTime(local), 400, string.Create(CultureInfo.InvariantCulture,
                $"A free slot at {Clock(local)} on {local:d MMMM yyyy} doesn't exist: the clocks go forward. Give another time."));
            return new ArrangedSlot(activity!.Name, local);
        }).OrderBy(s => s.LocalStart).ThenBy(s => s.Activity, StringComparer.Ordinal).ToList();
        return p with { TimeZone = zone.Id, Activities = activities, Calisthenics = exercises, ArrangedSlots = slots };
    }

    private sealed record Main(DateTimeOffset Start, DateTimeOffset End, string Activity, bool Hard, DateOnly Day);
    private readonly record struct Span(DateTimeOffset Start, DateTimeOffset End);

    /// <summary>
    /// The plan for <paramref name="days"/> waking days from <paramref name="from"/>. Shifts are the owner's live shifts; records are
    /// sessions the owner said were done or skipped; <paramref name="tired"/> holds the days the owner said they're tired. Nothing is placed
    /// to start before <paramref name="now"/>.
    /// </summary>
    public static WorkoutPlan Plan(WorkoutPreferences preferences, IReadOnlyList<WorkShift> shifts, IReadOnlyList<WorkoutRecord> records,
        IReadOnlySet<DateOnly> tired, DateOnly from, int days, DateTimeOffset now)
    {
        Guard.Require(days is >= 1 and <= WorkoutLimits.PlanDays, 400, $"A plan is 1 to {WorkoutLimits.PlanDays} days.");
        var p = Normalise(preferences);
        var zone = TrainingProjection.Zone(p.TimeZone);
        var workTravel = TimeSpan.FromMinutes(p.TravelToWorkMinutes);
        var gymTravel = TimeSpan.FromMinutes(p.TravelToGymMinutes);
        var buffer = TimeSpan.FromMinutes(p.ShiftBufferMinutes);
        var sleep = TimeSpan.FromMinutes(p.MinSleepMinutes);
        var live = shifts.Where(s => s.DeletedAt is null).OrderBy(s => s.StartsAt).ThenBy(s => s.Id).ToList();
        DateOnly DateOf(DateTimeOffset at) => DateOnly.FromDateTime(Local(at, zone));
        Span Prep(WorkShift s) => new(s.StartsAt - workTravel - buffer, s.EndsAt + workTravel);
        List<WorkShift> ShiftsOn(DateOnly d) => live.Where(s => DateOf(s.StartsAt) == d).ToList();
        DateTimeOffset MustBeUp(DateOnly d) => ShiftsOn(d) is { Count: > 0 } first ? Prep(first[0]).Start : Instant(d, p.WakeAt, zone);
        // The latest a day's sessions may end, travel home included: asleep in time for the usual wake, and for tomorrow's leave for work.
        // Owner answer 2: only a shift that itself runs past that bedtime stretches the night, as far as tomorrow's leave allows.
        DateTimeOffset Limit(DateOnly d)
        {
            var bedtime = Instant(d.AddDays(1), p.WakeAt, zone) - sleep;
            var byShift = MustBeUp(d.AddDays(1)) - sleep;
            return ShiftsOn(d).Any(s => Prep(s).End > bedtime) ? byShift : Min(bedtime, byShift);
        }

        // Review E408-1: one rule says which waking day an instant belongs to, for what was done and what is placed alike. A waking day
        // runs from the end of the night before (the previous day's limit) to its own limit, so a session after a late shift stays with
        // the shift's day for its recovery, its daily count, its week and the rest-day choice. Limits depend only on the shifts and the
        // owner's rules, so the answer is the same however many days a plan covers. Review E408-3: an instant is never moved forward
        // to tomorrow. A session done on the evening of day d after its bedtime (8 hours' sleep, an early shift tomorrow, the spring
        // clock change) is still day d's: it happened before that night's sleep.
        DateOnly WakingDay(DateTimeOffset at)
        {
            var d = DateOf(at);
            return at < Limit(d.AddDays(-1)) ? d.AddDays(-1) : d;
        }
        TimeSpan TravelFor(WorkoutRecord r) => r.Activity == Calisthenics ? TimeSpan.Zero : gymTravel;

        var done = records.Where(r => r.State == "done").OrderBy(r => r.StartsAt).ThenBy(r => r.Activity, StringComparer.Ordinal)
            .Select(r => (Record: r, Day: WakingDay(r.StartsAt))).ToList();
        var mains = done.Where(r => r.Record.Activity != Calisthenics)
            .Select(r => new Main(r.Record.StartsAt, r.Record.StartsAt.AddMinutes(r.Record.Minutes), r.Record.Activity, r.Record.Intensity == "hard", r.Day)).ToList();
        var placed = new Dictionary<(DateOnly Week, string Activity), int>();
        foreach (var r in done.Where(r => r.Record.Activity != Calisthenics)) Bump(placed, (Monday(r.Day), r.Record.Activity));
        var restDays = RestDays(p, live, done.Where(r => r.Record.Activity != Calisthenics).Select(r => r.Day).ToHashSet(), from, days, DateOf);

        // The night before the plan: its shifts and anything done that waking day, so a plan for today alone wakes as late as one that
        // also covers yesterday.
        var previousEnd = ShiftsOn(from.AddDays(-1)).Select(s => Prep(s).End)
            .Concat(done.Where(r => r.Day == from.AddDays(-1)).Select(r => r.Record.StartsAt.AddMinutes(r.Record.Minutes) + TravelFor(r.Record)))
            .DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        var plan = new List<WorkoutDay>();
        for (var i = 0; i < days; i++)
        {
            var d = from.AddDays(i);
            var today = ShiftsOn(d);
            var defaultWake = Instant(d, p.WakeAt, zone);
            var mustBeUp = MustBeUp(d);
            var wake = previousEnd == DateTimeOffset.MinValue ? defaultWake : Max(defaultWake, previousEnd + sleep);
            if (today.Count > 0 && wake > mustBeUp) wake = mustBeUp; // without a shift, a late night just means a later wake
            var limit = Limit(d);
            var items = new List<WorkoutItem>();
            var busy = live.Select(Prep).Where(s => s.End > wake && s.Start < limit).ToList();
            // What was done this waking day: before the usual wake is today's, after a late shift stays with the shift's day.
            var dayRecords = done.Where(r => r.Day == d).Select(r => r.Record).ToList();
            foreach (var r in dayRecords)
            {
                var travel = TravelFor(r);
                busy.Add(new(r.StartsAt - travel, r.StartsAt.AddMinutes(r.Minutes) + travel));
                items.Add(new(r.Activity == Calisthenics ? "calisthenics" : "session", r.Activity, Local(r.StartsAt, zone), r.Minutes, r.Intensity, r.StartsAt, "done", "Done."));
            }

            var rest = restDays.Contains(d);
            var previousShift = live.LastOrDefault(s => today.Count > 0 && s.EndsAt <= today[0].StartsAt);
            var quickReturn = today.Count > 0 && previousShift is not null && today[0].StartsAt - previousShift.EndsAt < QuickReturn;
            var isTired = tired.Contains(d);
            string? note = rest ? "Rest day." : quickReturn ? "Quick return between shifts: rest or one easy session." :
                isTired ? "You said you're tired: no hard sessions today." : null;

            var allowed = rest ? 0 : Math.Max(0, p.SessionsPerDay - dayRecords.Count(r => r.Activity != Calisthenics));
            if (quickReturn) allowed = Math.Min(allowed, 1);
            bool Allowed(WorkoutActivity a) => !((quickReturn && a.Intensity != "easy") || (isTired && a.Intensity == "hard"));
            var todayMains = mains.Where(m => m.Day == d).ToList();
            var floor = Max(wake, now);

            // Owner-given free slots first: the planner fits the activity there, and the owner arranges it.
            foreach (var slot in p.ArrangedSlots.Where(s => DateOnly.FromDateTime(s.LocalStart) == d))
            {
                if (allowed == 0) break;
                var activity = p.Activities.First(a => a.Name == slot.Activity);
                var start = Instant(slot.LocalStart, zone);
                var week = Monday(d);
                if (!Allowed(activity) || Count(placed, (week, activity.Name)) >= activity.WeeklyTarget) continue;
                var span = new Span(start - gymTravel, start.AddMinutes(activity.Minutes) + gymTravel);
                if (start - gymTravel < floor || span.End > limit || busy.Any(b => Overlaps(b, span))) continue;
                if (!GapOk(todayMains, start, start.AddMinutes(activity.Minutes), p.MinGapMinutes) || !HardOk(mains, start, activity.Intensity == "hard")) continue;
                Place(activity, start, $"{activity.Name} at {Clock(Local(start, zone))}, when you said it's free. Arrange it: JARVIS doesn't book.");
            }

            while (allowed > 0)
            {
                var week = Monday(d);
                var choice = p.Activities.Where(a => !a.NeedsArrangement && Allowed(a) && a.WeeklyTarget > Count(placed, (week, a.Name)))
                    .OrderByDescending(a => a.WeeklyTarget - Count(placed, (week, a.Name))).ThenBy(a => p.Activities.ToList().IndexOf(a))
                    .Select(a => (Activity: a, Start: Earliest(a))).FirstOrDefault(c => c.Start is not null);
                if (choice.Activity is null) break;
                Place(choice.Activity, choice.Start!.Value, Reason(choice.Activity, choice.Start.Value));
            }

            // Short home sets fill the idle gaps that are left.
            if (!rest && p.MaxSetsPerDay > 0 && p.Calisthenics.Count > 0)
            {
                var hard = todayMains.Count(m => m.Hard);
                var max = Math.Max(1, p.MaxSetsPerDay - hard) - dayRecords.Count(r => r.Activity == Calisthenics);
                var quiet = busy.Concat(todayMains.Where(m => m.Hard).Select(m => new Span(m.End, m.End + gymTravel + AfterHard))).ToList();
                var lastSet = dayRecords.Where(r => r.Activity == Calisthenics).Select(r => (DateTimeOffset?)r.StartsAt).LastOrDefault();
                foreach (var gap in Free(floor, limit, quiet))
                {
                    if (max <= 0) break;
                    if (gap.End - gap.Start < TimeSpan.FromMinutes(IdleMinutes)) continue;
                    var t = gap.Start;
                    while (max > 0)
                    {
                        if (lastSet is { } last && t < last.AddMinutes(p.MinSetGapMinutes)) t = last.AddMinutes(p.MinSetGapMinutes);
                        if (t.AddMinutes(p.SetMinutes) > gap.End) break;
                        var free = (int)(gap.End - t).TotalMinutes;
                        items.Add(new("calisthenics", "Calisthenics", Local(t, zone), p.SetMinutes, "easy", t, "planned",
                            $"You've got {free} minutes free at home.", SetText(p, d)));
                        lastSet = t; max--;
                    }
                }
            }

            foreach (var s in today)
                items.Add(new("shift", "Shift", Local(s.StartsAt, zone), s.Minutes, "", s.StartsAt, "planned",
                    $"Shift from {Clock(Local(s.StartsAt, zone))} to {Clock(Local(s.EndsAt, zone))}."));
            // Review E408-3: everything done this waking day ends the night, even a session started after bedtime, as the seed for a
            // one-day plan does above, so a plan for today alone and one that also covers yesterday wake at the same time.
            var lastBusy = busy.Where(b => b.Start < Max(limit, wake)).Select(b => b.End)
                .Concat(dayRecords.Select(r => r.StartsAt.AddMinutes(r.Minutes) + TravelFor(r))).DefaultIfEmpty(wake).Max();
            previousEnd = Max(lastBusy, today.Select(s => Prep(s).End).DefaultIfEmpty(DateTimeOffset.MinValue).Max());
            plan.Add(new(d, Local(wake, zone), Local(Max(limit, lastBusy), zone), rest, note,
                items.OrderBy(x => x.StartsAt).ThenBy(x => x.Kind, StringComparer.Ordinal).ToList()));

            DateTimeOffset? Earliest(WorkoutActivity a)
            {
                var length = TimeSpan.FromMinutes(a.Minutes);
                foreach (var window in Free(floor, limit, busy))
                {
                    var t = window.Start + gymTravel;
                    for (var tries = 0; tries < 4; tries++)
                    {
                        var before = todayMains.Where(m => m.Start < t).Select(m => m.End.AddMinutes(p.MinGapMinutes)).DefaultIfEmpty(t).Max();
                        if (before > t) { t = before; continue; }
                        if (!HardOk(mains, t, a.Intensity == "hard")) { t = mains.Where(m => m.End <= t).Max(m => m.End) + HardRecovery; continue; }
                        break;
                    }
                    if (t + length + gymTravel <= window.End && GapOk(todayMains, t, t + length, p.MinGapMinutes) && HardOk(mains, t, a.Intensity == "hard")) return t;
                }
                return null;
            }

            void Place(WorkoutActivity a, DateTimeOffset start, string reason)
            {
                var end = start.AddMinutes(a.Minutes);
                busy.Add(new(start - gymTravel, end + gymTravel));
                var main = new Main(start, end, a.Name, a.Intensity == "hard", d);
                mains.Add(main); todayMains.Add(main);
                mains.Sort((x, y) => x.Start.CompareTo(y.Start));
                Bump(placed, (Monday(d), a.Name));
                items.Add(new("session", a.Name, Local(start, zone), a.Minutes, a.Intensity, start, "planned", reason));
                allowed--;
            }

            string Reason(WorkoutActivity a, DateTimeOffset start)
            {
                var end = start.AddMinutes(a.Minutes);
                var at = Clock(Local(start, zone));
                var before = live.LastOrDefault(s => s.EndsAt <= start && s.EndsAt >= wake);
                if (before is not null)
                {
                    var next = ShiftsOn(d.AddDays(1));
                    return next.Count > 0
                        ? $"{a.Name} after your {Clock(Local(before.EndsAt, zone))} finish, because you start at {Clock(Local(next[0].StartsAt, zone))} tomorrow."
                        : $"{a.Name} after your {Clock(Local(before.EndsAt, zone))} finish, still leaving {p.MinSleepMinutes / 60} hours' sleep.";
                }
                var after = today.FirstOrDefault(s => s.StartsAt >= end);
                if (after is not null) return $"{a.Name} at {at}, before your {Clock(Local(after.StartsAt, zone))} shift.";
                var earlier = todayMains.Where(m => m.End <= start).OrderBy(m => m.End).LastOrDefault();
                return earlier is null ? $"{a.Name} at {at}, after you wake at {Clock(Local(wake, zone))}."
                    : $"{a.Name} at {at}, {(int)(start - earlier.End).TotalHours} hours after your {earlier.Activity.ToLowerInvariant()}.";
            }
        }
        return new(p.TimeZone, now, plan);
    }

    /// <summary>
    /// The rest days: in each Monday-to-Sunday week the plan touches, the days with the most shift time (earliest first on a tie), never one
    /// with a session already done. The choice depends only on the shifts, so a daily replan keeps the same rest day.
    /// </summary>
    private static HashSet<DateOnly> RestDays(WorkoutPreferences p, List<WorkShift> live, HashSet<DateOnly> doneDays, DateOnly from, int days,
        Func<DateTimeOffset, DateOnly> dateOf)
    {
        var rest = new HashSet<DateOnly>();
        if (p.RestDaysPerWeek == 0) return rest;
        for (var week = Monday(from); week <= from.AddDays(days - 1); week = week.AddDays(7))
        {
            var weekStart = week;
            var chosen = Enumerable.Range(0, 7).Select(i => weekStart.AddDays(i)).Where(d => !doneDays.Contains(d))
                .OrderByDescending(d => live.Where(s => dateOf(s.StartsAt) == d).Sum(s => s.Minutes)).ThenBy(d => d)
                .Take(p.RestDaysPerWeek);
            rest.UnionWith(chosen);
        }
        return rest;
    }

    /// <summary>Two sessions on the same waking day are at least the minimum gap apart, end to start.</summary>
    private static bool GapOk(List<Main> today, DateTimeOffset start, DateTimeOffset end, int gapMinutes) =>
        today.All(m => m.End.AddMinutes(gapMinutes) <= start || end.AddMinutes(gapMinutes) <= m.Start);

    /// <summary>After two hard sessions on one day, the next hard one starts at least 12 hours after the second ends.</summary>
    private static bool HardOk(List<Main> mains, DateTimeOffset start, bool hard)
    {
        if (!hard) return true;
        var last = mains.Where(m => m.End <= start).OrderBy(m => m.End).TakeLast(2).ToList();
        return !(last.Count == 2 && last.All(m => m.Hard) && last[0].Day == last[1].Day && start < last[1].End + HardRecovery);
    }

    private static IEnumerable<Span> Free(DateTimeOffset from, DateTimeOffset to, IEnumerable<Span> busy)
    {
        var cursor = from;
        foreach (var b in busy.OrderBy(b => b.Start).ThenBy(b => b.End))
        {
            if (b.End <= cursor) continue;
            if (b.Start >= to) break;
            if (b.Start > cursor) yield return new(cursor, b.Start);
            cursor = Max(cursor, b.End);
        }
        if (cursor < to) yield return new(cursor, to);
    }

    private static bool Overlaps(Span a, Span b) => a.Start < b.End && b.Start < a.End;

    /// <summary>The set text for a day, with progression applied if the owner turned it on.</summary>
    public static string SetText(WorkoutPreferences p, DateOnly d)
    {
        var weeks = p.Progression && d >= p.ProgressionFrom ? (d.DayNumber - p.ProgressionFrom.DayNumber) / 7 : 0;
        return string.Join(", ", p.Calisthenics.Select(e =>
        {
            var amount = Math.Min(e.Cap == 0 ? e.Amount : e.Cap, e.Amount + e.Step * weeks);
            return e.Unit == "seconds" ? $"{e.Sets} × {amount} seconds {e.Name}" : $"{e.Sets} × {amount} {e.Name}";
        }));
    }

    public static DateOnly Monday(DateOnly d) => d.AddDays(-(((int)d.DayOfWeek + 6) % 7));

    private static int Count(Dictionary<(DateOnly, string), int> counts, (DateOnly, string) key) => counts.GetValueOrDefault(key);
    private static void Bump(Dictionary<(DateOnly, string), int> counts, (DateOnly, string) key) => counts[key] = counts.GetValueOrDefault(key) + 1;
    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;
    private static DateTime Local(DateTimeOffset at, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(at, zone).DateTime;
    private static DateTimeOffset Instant(DateOnly d, TimeOnly t, TimeZoneInfo zone) => Instant(d.ToDateTime(t), zone);

    /// <summary>A local time as an instant. A time the spring change skips moves on an hour; a repeated time is the first of the two.</summary>
    private static DateTimeOffset Instant(DateTime local, TimeZoneInfo zone)
    {
        local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);
        return new DateTimeOffset(local, zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local)).ToUniversalTime();
    }

    /// <summary>"6am", "3:30pm", "11:59pm".</summary>
    public static string Clock(DateTime local)
    {
        var hour = local.Hour % 12 == 0 ? 12 : local.Hour % 12;
        var half = local.Hour < 12 ? "am" : "pm";
        return local.Minute == 0 ? $"{hour}{half}" : string.Create(CultureInfo.InvariantCulture, $"{hour}:{local.Minute:00}{half}");
    }
}
