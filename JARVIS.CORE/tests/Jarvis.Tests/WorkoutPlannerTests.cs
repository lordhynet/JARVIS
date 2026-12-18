using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Shifts;

namespace Jarvis.Tests;

// ADR 0091 slice 2: the deterministic planner, before any storage.
public sealed class WorkoutPlannerTests
{
    private const string London = "Europe/London";
    private static readonly DateOnly Monday = new(2027, 1, 4);
    private static readonly DateTimeOffset Early = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly HashSet<DateOnly> NotTired = [];

    private static WorkShift Shift(DateTime start, DateTime end, string place = "Camden Road") =>
        WorkShifts.Create(Guid.NewGuid(), Guid.NewGuid(), WorkShifts.Normalise(new(start, end, place, London)), new DateTimeOffset(start.AddDays(-1), TimeSpan.Zero));

    // Rest days and short sets off unless a test is about them, so each test sees only its own rule.
    private static WorkoutPreferences Prefs(Func<WorkoutPreferences, WorkoutPreferences>? change = null)
    {
        var p = WorkoutPlanner.Defaults(London, Monday) with { RestDaysPerWeek = 0, MaxSetsPerDay = 0 };
        return change is null ? p : change(p);
    }

    private static WorkoutPlan Plan(WorkoutPreferences p, IReadOnlyList<WorkShift> shifts, DateOnly from, int days = 1,
        IReadOnlyList<WorkoutRecord>? records = null, IReadOnlySet<DateOnly>? tired = null, DateTimeOffset? now = null) =>
        WorkoutPlanner.Plan(p, shifts, records ?? [], tired ?? NotTired, from, days, now ?? Early);

    private static List<WorkoutItem> Sessions(WorkoutDay day) => day.Items.Where(i => i.Kind == "session").ToList();

    [Fact]
    public void A_free_day_gets_two_hard_sessions_at_least_four_hours_apart()
    {
        var day = Plan(Prefs(), [], Monday).Days.Single();
        var sessions = Sessions(day);
        Assert.Equal(2, sessions.Count);
        Assert.Equal(new DateTime(2027, 1, 4, 6, 0, 0), day.Wake);
        Assert.Equal(new DateTime(2027, 1, 4, 6, 15, 0), sessions[0].LocalStart);
        Assert.Equal("Gym at 6:15am, after you wake at 6am.", sessions[0].Reason);
        Assert.Equal(new DateTime(2027, 1, 4, 11, 25, 0), sessions[1].LocalStart);
        Assert.Equal("Gym at 11:25am, 4 hours after your gym.", sessions[1].Reason);
        Assert.All(sessions, s => Assert.Equal(("hard", 70, "planned"), (s.Intensity, s.Minutes, s.Status)));
    }

    [Fact]
    public void A_session_after_a_late_finish_needs_six_hours_sleep_before_the_next_shift()
    {
        // Owner answer 2: after an 11:59pm finish, gym only if the next shift leaves 6 hours' sleep plus travel.
        var late = Shift(new(2027, 1, 4, 12, 0, 0), new(2027, 1, 4, 23, 59, 0));
        var nextAtOne = Shift(new(2027, 1, 5, 13, 0, 0), new(2027, 1, 5, 21, 0, 0));
        var days = Plan(Prefs(), [late, nextAtOne], Monday, 2).Days;
        var monday = Sessions(days[0]);
        Assert.Equal(2, monday.Count);
        Assert.Equal("Gym after your 11:59pm finish, because you start at 1pm tomorrow.", monday[1].Reason);
        Assert.Equal(new DateTime(2027, 1, 5, 0, 44, 0), monday[1].LocalStart);
        // Home at 2:09am, so Tuesday's wake is six real hours later, before the 12:15pm leave for work.
        Assert.Equal(new DateTime(2027, 1, 5, 8, 9, 0), days[1].Wake);

        var dayOff = Sessions(Plan(Prefs(), [late], Monday).Days.Single());
        Assert.Single(dayOff); // up at 6am the next day: no gym that night
        Assert.Equal(new DateTime(2027, 1, 4, 6, 15, 0), dayOff[0].LocalStart);
    }

    [Fact]
    public void A_session_can_sit_before_a_shift_with_travel_and_buffer()
    {
        var shift = Shift(new(2027, 1, 4, 15, 30, 0), new(2027, 1, 4, 23, 59, 0));
        var sessions = Sessions(Plan(Prefs(), [shift], Monday).Days.Single());
        Assert.Equal("Gym at 11:25am, before your 3:30pm shift.", sessions[1].Reason);
        var withLongTravel = Sessions(Plan(Prefs(p => p with { TravelToWorkMinutes = 180 }), [shift], Monday).Days.Single());
        Assert.Single(withLongTravel); // leaving at 12:15pm leaves no room for the second session
    }

    [Fact]
    public void A_quick_return_gets_one_easy_session_or_rest()
    {
        var late = Shift(new(2027, 1, 4, 14, 0, 0), new(2027, 1, 4, 23, 0, 0));
        var early = Shift(new(2027, 1, 5, 7, 0, 0), new(2027, 1, 5, 15, 0, 0));
        var tuesday = Plan(Prefs(), [late, early], Monday, 2).Days[1];
        Assert.Equal("Quick return between shifts: rest or one easy session.", tuesday.Note);
        Assert.Empty(Sessions(tuesday)); // gym is hard

        var walk = Prefs(p => p with { Activities = [.. p.Activities, new("Walk", 30, "easy", 7)] });
        var easy = Sessions(Plan(walk, [late, early], Monday, 2).Days[1]);
        Assert.Equal("Walk", Assert.Single(easy).Activity);
    }

    [Fact]
    public void Saying_you_are_tired_drops_the_hard_sessions()
    {
        var day = Plan(Prefs(), [], Monday, tired: new HashSet<DateOnly> { Monday }).Days.Single();
        Assert.Empty(Sessions(day));
        Assert.Equal("You said you're tired: no hard sessions today.", day.Note);
    }

    [Fact]
    public void The_rest_day_is_the_busiest_day_of_the_week_and_stays_put_on_a_replan()
    {
        var wednesday = Shift(new(2027, 1, 6, 8, 0, 0), new(2027, 1, 6, 18, 0, 0));
        var friday = Shift(new(2027, 1, 8, 9, 0, 0), new(2027, 1, 8, 17, 0, 0));
        var p = Prefs(p => p with { RestDaysPerWeek = 1, MaxSetsPerDay = 3 });
        var week = Plan(p, [wednesday, friday], Monday, 7).Days;
        Assert.Equal([new DateOnly(2027, 1, 6)], week.Where(d => d.Rest).Select(d => d.Date));
        Assert.DoesNotContain(week[2].Items, i => i.Kind is "session" or "calisthenics");
        Assert.Equal("Rest day.", week[2].Note);
        var replan = Plan(p, [wednesday, friday], new DateOnly(2027, 1, 5), 6, now: new(2027, 1, 5, 0, 0, 0, TimeSpan.Zero)).Days;
        Assert.Equal([new DateOnly(2027, 1, 6)], replan.Where(d => d.Rest).Select(d => d.Date));
    }

    [Fact]
    public void Tennis_goes_only_in_a_slot_the_owner_gave_and_once_a_week()
    {
        var p = Prefs(p => p with
        {
            ArrangedSlots = [new("tennis", new(2027, 1, 7, 14, 0, 0)), new("Tennis", new(2027, 1, 8, 14, 0, 0))],
        });
        var week = Plan(p, [], Monday, 7).Days;
        var tennis = week.SelectMany(d => d.Items).Where(i => i.Activity == "Tennis").ToList();
        var only = Assert.Single(tennis);
        Assert.Equal(new DateTime(2027, 1, 7, 14, 0, 0), only.LocalStart);
        Assert.Equal("Tennis at 2pm, when you said it's free. Arrange it: JARVIS doesn't book.", only.Reason);
        Assert.Equal(["Gym", "Tennis"], Sessions(week[3]).Select(s => s.Activity));
        // Two hard sessions every other day still fit: the 12-hour wait follows a hard double, not every hard session.
        Assert.Equal([2, 2, 2, 2, 2, 2, 1], week.Select(d => Sessions(d).Count)); // 12 gym and 1 tennis: the weekly targets
        Assert.DoesNotContain(Plan(Prefs(), [], Monday, 7).Days.SelectMany(d => d.Items), i => i.Activity == "Tennis");
    }

    [Fact]
    public void Weekly_targets_cap_the_sessions()
    {
        var week = Plan(Prefs(p => p with { Activities = [new("Gym", 70, "hard", 3), new("Run", 30, "moderate", 2)] }), [], Monday, 7).Days;
        var all = week.SelectMany(Sessions).ToList();
        Assert.Equal(3, all.Count(s => s.Activity == "Gym"));
        Assert.Equal(2, all.Count(s => s.Activity == "Run"));
        Assert.Equal(["Gym", "Gym", "Run"], all.Take(3).Select(s => s.Activity)); // the biggest shortfall first, list order on a tie
    }

    [Fact]
    public void A_third_hard_session_waits_twelve_hours_after_the_second()
    {
        // Three sessions a day allowed, but after two hard ones the next hard one must wait 12 hours.
        var sessions = Sessions(Plan(Prefs(p => p with { SessionsPerDay = 3 }), [], Monday).Days.Single());
        Assert.Equal(2, sessions.Count);
    }

    [Fact]
    public void Done_sessions_survive_every_replan_and_count_towards_the_day()
    {
        var done = new WorkoutRecord("Gym", new DateTimeOffset(2027, 1, 4, 9, 0, 0, TimeSpan.Zero), 70, "hard", "done");
        var skipped = new WorkoutRecord("Gym", new DateTimeOffset(2027, 1, 4, 6, 15, 0, TimeSpan.Zero), 70, "hard", "skipped");
        var day = Plan(Prefs(), [], Monday, records: [done, skipped], now: new(2027, 1, 4, 10, 30, 0, TimeSpan.Zero)).Days.Single();
        var sessions = Sessions(day);
        Assert.Equal(2, sessions.Count);
        Assert.Equal(("done", "Done.", new DateTime(2027, 1, 4, 9, 0, 0)), (sessions[0].Status, sessions[0].Reason, sessions[0].LocalStart));
        Assert.Equal(new DateTime(2027, 1, 4, 14, 10, 0), sessions[1].LocalStart); // 4 hours after the done session ends
    }

    [Fact]
    public void A_session_done_before_the_usual_wake_still_counts_for_that_day()
    {
        // Up early: gym at 5:15am, before the 6am wake. It is that day's, and a late-night one after a shift stays with the shift's day.
        var early = new WorkoutRecord("Gym", new DateTimeOffset(2027, 1, 4, 5, 15, 0, TimeSpan.Zero), 70, "hard", "done");
        var day = Plan(Prefs(), [], Monday, records: [early], now: new(2027, 1, 4, 6, 30, 0, TimeSpan.Zero)).Days.Single();
        var sessions = Sessions(day);
        Assert.Equal([("done", new DateTime(2027, 1, 4, 5, 15, 0)), ("planned", new DateTime(2027, 1, 4, 10, 25, 0))], sessions.Select(s => (s.Status, s.LocalStart)));

        var late = Shift(new(2027, 1, 4, 12, 0, 0), new(2027, 1, 4, 23, 59, 0));
        var next = Shift(new(2027, 1, 5, 13, 0, 0), new(2027, 1, 5, 21, 0, 0));
        var afterShift = new WorkoutRecord("Gym", new DateTimeOffset(2027, 1, 5, 0, 44, 0, TimeSpan.Zero), 70, "hard", "done");
        var days = Plan(Prefs(), [late, next], Monday, 2, records: [afterShift]).Days;
        Assert.Contains(Sessions(days[0]), s => s.Status == "done");
        Assert.DoesNotContain(Sessions(days[1]), s => s.Status == "done");
    }

    [Fact]
    public void A_late_shift_tomorrow_does_not_stretch_tonight()
    {
        // Owner answer 2: the night stretches past midnight only after a shift that runs past bedtime. A 3:30pm shift on Monday doesn't
        // make Sunday's day run to Monday morning: at 5:30am on Monday the next gym is Monday's, after the 6am wake.
        var monday = Shift(new(2027, 1, 4, 15, 30, 0), new(2027, 1, 4, 23, 59, 0));
        var days = Plan(Prefs(), [monday], new DateOnly(2027, 1, 3), 2, now: new(2027, 1, 4, 5, 30, 0, TimeSpan.Zero)).Days;
        Assert.Equal(new DateTime(2027, 1, 4, 0, 0, 0), days[0].Bedtime);
        Assert.Empty(Sessions(days[0]));
        Assert.Equal(new DateTime(2027, 1, 4, 6, 0, 0), days[1].Wake);
        Assert.Equal(new DateTime(2027, 1, 4, 6, 15, 0), Sessions(days[1])[0].LocalStart);
    }

    [Fact]
    public void Nothing_is_placed_in_the_past()
    {
        var day = Plan(Prefs(), [], Monday, now: new(2027, 1, 4, 20, 0, 0, TimeSpan.Zero)).Days.Single();
        Assert.Equal(new DateTime(2027, 1, 4, 20, 15, 0), Assert.Single(Sessions(day)).LocalStart);
    }

    [Fact]
    public void Short_sets_fill_idle_gaps_two_hours_apart_and_fewer_on_hard_days()
    {
        var p = Prefs(p => p with { MaxSetsPerDay = 3 });
        var hardDay = Plan(p, [], Monday).Days.Single().Items.Where(i => i.Kind == "calisthenics").ToList();
        var set = Assert.Single(hardDay); // two hard sessions leave one set
        Assert.Equal(new DateTime(2027, 1, 4, 8, 10, 0), set.LocalStart); // 30 minutes after the first session and travel
        Assert.StartsWith("You've got ", set.Reason);

        var tiredDay = Plan(p, [], Monday, tired: new HashSet<DateOnly> { Monday }).Days.Single().Items.Where(i => i.Kind == "calisthenics").ToList();
        Assert.Equal(3, tiredDay.Count);
        Assert.All(tiredDay.Zip(tiredDay.Skip(1)), pair => Assert.True(pair.Second.StartsAt - pair.First.StartsAt >= TimeSpan.FromHours(2)));
    }

    [Fact]
    public void Short_sets_keep_clear_of_hard_sessions_and_shifts()
    {
        var shift = Shift(new(2027, 1, 4, 15, 30, 0), new(2027, 1, 4, 23, 59, 0));
        var day = Plan(Prefs(p => p with { MaxSetsPerDay = 6, MinSetGapMinutes = 60 }), [shift], Monday).Days.Single();
        var sessions = Sessions(day);
        foreach (var set in day.Items.Where(i => i.Kind == "calisthenics"))
        {
            Assert.True(set.StartsAt < shift.StartsAt.AddMinutes(-45) || set.StartsAt >= shift.EndsAt);
            Assert.All(sessions, s => Assert.True(set.StartsAt.AddMinutes(set.Minutes) <= s.StartsAt.AddMinutes(-15) ||
                set.StartsAt >= s.StartsAt.AddMinutes(s.Minutes + 15 + 30)));
        }
    }

    [Fact]
    public void Progression_adds_the_weekly_step_up_to_the_cap_only_when_on()
    {
        var p = WorkoutPlanner.Normalise(WorkoutPlanner.Defaults(London, Monday));
        Assert.Equal("3 × 15 push-ups, 3 × 20 squats, 1 × 60 seconds plank", WorkoutPlanner.SetText(p, Monday.AddDays(6)));
        Assert.Equal("3 × 19 push-ups, 3 × 24 squats, 1 × 80 seconds plank", WorkoutPlanner.SetText(p, Monday.AddDays(14)));
        Assert.Equal("3 × 40 push-ups, 3 × 50 squats, 1 × 180 seconds plank", WorkoutPlanner.SetText(p, Monday.AddDays(7 * 52)));
        Assert.Equal("3 × 15 push-ups, 3 × 20 squats, 1 × 60 seconds plank", WorkoutPlanner.SetText(p with { Progression = false }, Monday.AddDays(70)));
    }

    [Theory]
    [InlineData(2026, 10, 24, 540)] // clocks go back at 2am on 25 October: the night shift is 9 real hours
    [InlineData(2027, 3, 27, 420)] // clocks go forward at 1am on 28 March: 7 real hours
    public void Sleep_after_a_night_shift_over_a_clock_change_is_real_hours(int y, int m, int d, int minutes)
    {
        var night = Shift(new(y, m, d, 22, 0, 0), new(y, m, d + 1, 6, 0, 0));
        Assert.Equal(minutes, night.Minutes);
        var from = new DateOnly(y, m, d);
        var days = Plan(Prefs(), [night], from, 2, now: new DateTimeOffset(y, m, d, 0, 0, 0, TimeSpan.Zero)).Days;
        var shift = days[0].Items.Single(i => i.Kind == "shift");
        Assert.Equal(minutes, shift.Minutes);
        // Home at 6:30am local, then six real hours of sleep.
        var home = night.EndsAt.AddMinutes(30);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(London);
        Assert.Equal(TimeZoneInfo.ConvertTime(home.AddHours(6), zone).DateTime, days[1].Wake);
        Assert.Equal(new DateTime(y, m, d + 1, 12, 30, 0), days[1].Wake);
        Assert.All(Sessions(days[0]), s => Assert.True(s.StartsAt.AddMinutes(s.Minutes + 15) <= night.StartsAt.AddMinutes(-45)));
    }

    [Fact]
    public void The_same_inputs_always_give_the_same_plan_and_no_place_or_booking()
    {
        var shifts = new[]
        {
            Shift(new(2027, 1, 4, 12, 0, 0), new(2027, 1, 4, 23, 59, 0), "Secret Depot"),
            Shift(new(2027, 1, 6, 6, 0, 0), new(2027, 1, 6, 14, 0, 0), "Secret Depot"),
        };
        var p = WorkoutPlanner.Defaults(London, Monday) with { ArrangedSlots = [new("Tennis", new(2027, 1, 9, 11, 0, 0))] };
        var first = JsonSerializer.Serialize(Plan(p, shifts, Monday, 14));
        var reversed = JsonSerializer.Serialize(Plan(p, [.. shifts.Reverse()], Monday, 14));
        Assert.Equal(first, reversed);
        Assert.DoesNotContain("Secret Depot", first);
    }

    [Fact]
    public void Deleted_shifts_are_not_planned_around()
    {
        var shift = Shift(new(2027, 1, 4, 8, 0, 0), new(2027, 1, 4, 16, 0, 0));
        var day = Plan(Prefs(), [WorkShifts.Deleted(shift, Early)], Monday).Days.Single();
        Assert.DoesNotContain(day.Items, i => i.Kind == "shift");
        Assert.Equal(2, Sessions(day).Count);
    }

    [Fact]
    public void Preferences_are_checked()
    {
        void Refused(WorkoutPreferences p, string message) => Assert.Equal(message,
            Assert.Throws<DomainException>(() => WorkoutPlanner.Normalise(p)).Message);
        var p = WorkoutPlanner.Defaults(London, Monday);
        Refused(p with { Activities = [new("Gym", 70, "brutal", 3)] }, "An activity is easy, moderate or hard.");
        Refused(p with { Activities = [new("Gym", 70, "hard", 3), new("gym", 30, "easy", 1)] }, "Each activity needs its own name.");
        Refused(p with { Activities = [new("Calisthenics", 30, "easy", 1)] }, "Calisthenics has its own list.");
        Refused(p with { ArrangedSlots = [new("Gym", new(2027, 1, 7, 14, 0, 0))] }, "A free slot names an activity that needs a partner or booking.");
        Refused(p with { MinSleepMinutes = 120 }, "Sleep is 4 to 12 hours.");
        Refused(p with { Calisthenics = [new("push-ups", 3, 15, "reps", 2, 10)] }, "A cap is at least the set size and at most 1000.");
        Refused(p with { TimeZone = "Mars/Base" }, "Unknown time zone.");
        Assert.Equal("Tennis", WorkoutPlanner.Normalise(p with { ArrangedSlots = [new(" tennis ", new(2027, 1, 7, 14, 0, 0))] }).ArrangedSlots[0].Activity);
        Assert.Throws<DomainException>(() => WorkoutPlanner.Plan(p, [], [], NotTired, Monday, 15, Early));
    }

    [Fact]
    public void Clock_text()
    {
        Assert.Equal(["6am", "3:30pm", "11:59pm", "12am", "12:05pm"],
            new[] { new DateTime(1, 1, 1, 6, 0, 0), new(1, 1, 1, 15, 30, 0), new(1, 1, 1, 23, 59, 0), new(1, 1, 1, 0, 0, 0), new(1, 1, 1, 12, 5, 0) }
                .Select(WorkoutPlanner.Clock));
    }
}
