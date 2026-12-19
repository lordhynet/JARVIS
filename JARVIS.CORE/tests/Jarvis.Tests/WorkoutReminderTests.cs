using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Shifts;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0091 §4: reminders from the plan as ordinary notices with fixed words.</summary>
public sealed class WorkoutReminderTests
{
    private static readonly DateTimeOffset Sunday = new(2027, 1, 3, 12, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset Monday(int hour, int minute) => new(2027, 1, 4, hour, minute, 0, TimeSpan.Zero);

    [Fact]
    public async Task Reminders_come_once_each_with_fixed_words_and_only_after_the_owner_saves()
    {
        using var host = new JarvisApiFactory();
        var clock = new ForgeClock { Now = Sunday };
        var tx = host.Services.GetRequiredService<ICoreTransaction>();
        var store = host.Services.GetRequiredService<IRuntimeStore>();
        var service = new WorkoutService(tx, clock);
        var shifts = new ShiftService(tx, clock);
        async Task<int> At(DateTimeOffset at) { clock.Now = at; return await service.RemindAsync(default); }
        Task<AgentNotification[]> Notices() => store.ReadAsync(s => s.AgentOutbox.Values.Where(n => n.RunId == Guid.Empty).OrderBy(n => n.CreatedAt).ToArray());

        // Nothing until the owner has saved preferences: the defaults alone send nothing.
        Assert.Equal(0, await At(Monday(5, 35)));
        clock.Now = Sunday;
        var defaults = (await service.GetPreferencesAsync(default)).Preferences;
        var saved = await service.SavePreferencesAsync(new(0, defaults with
        {
            RestDaysPerWeek = 0, MaxSetsPerDay = 0, ArrangedSlots = [new("Tennis", new(2027, 1, 5, 14, 0, 0))],
        }), default);
        await shifts.CreateAsync(new(Guid.NewGuid(), new(new(2027, 1, 4, 15, 30, 0), new(2027, 1, 4, 23, 59, 0), "SECRET_DEPOT", "Europe/London")), default);

        // Gym at 6:15 with 15 minutes' travel: the notice goes from 5:30, once.
        Assert.Equal(0, await At(Monday(5, 29)));
        Assert.Equal(1, await At(Monday(5, 30)));
        Assert.Equal(0, await At(Monday(5, 31)));
        var gym = Assert.Single(await Notices());
        Assert.Equal((WorkoutReminders.SessionTitle, Monday(7, 15), NotificationCategories.Agent), (gym.Title, gym.ExpiresAt, gym.Category));
        // Not started at 6:05: the plan now has it at 6:20, but that is a slid session, so no second notice.
        Assert.Equal(0, await At(Monday(6, 5)));

        // Tomorrow's tennis needs arranging: one notice 26 hours before. Then leave for the 3:30pm shift (30 minutes' travel, 15 buffer).
        Assert.Equal(1, await At(Monday(12, 0)));
        Assert.Equal(WorkoutReminders.ArrangeTitle, (await Notices()).Last().Title);
        Assert.Equal(0, await At(Monday(14, 29)));
        Assert.Equal(1, await At(Monday(14, 30)));
        Assert.Equal(0, await At(Monday(14, 59)));
        Assert.Equal(WorkoutReminders.ShiftTitle, (await Notices()).Last().Title);
        Assert.All(await Notices(), n => Assert.DoesNotMatch("Gym|Tennis|SECRET|Camden|\\d", n.Title));

        // Turned off: nothing more.
        clock.Now = Monday(15, 0);
        await service.SavePreferencesAsync(new(saved.Revision, saved.Preferences with { Reminders = false }), default);
        Assert.Equal(0, await At(new(2027, 1, 5, 5, 30, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void A_short_set_is_reminded_just_before_it_and_not_once_it_has_slid()
    {
        var p = WorkoutPlanner.Defaults("Europe/London", new(2027, 1, 4));
        var at = Monday(10, 0);
        WorkoutPlan Plan(DateTimeOffset start, string kind = "calisthenics") => new("Europe/London", at,
            [new(new(2027, 1, 4), new(2027, 1, 4, 6, 0, 0), new(2027, 1, 5, 0, 0, 0), false, null,
                [new(kind, kind == "session" ? "Gym" : "Calisthenics", start.UtcDateTime, 10, "easy", start, "planned", "")])]);
        Assert.Equal(WorkoutReminders.SetTitle, Assert.Single(WorkoutReminders.DueAt(p, Plan(at.AddMinutes(10)), [], at)).Title);
        Assert.Empty(WorkoutReminders.DueAt(p, Plan(at.AddMinutes(4)), [], at));
        Assert.Empty(WorkoutReminders.DueAt(p, Plan(at), [], at));                              // a set slid to now
        Assert.Empty(WorkoutReminders.DueAt(p, Plan(at.AddMinutes(15), "session"), [], at));    // a session slid to travel time from now
        Assert.Single(WorkoutReminders.DueAt(p, Plan(at.AddMinutes(45), "session"), [], at));
        // The same session later in the day order keeps its id, whatever its start.
        Assert.Equal(WorkoutReminders.DueAt(p, Plan(at.AddMinutes(45), "session"), [], at)[0].Id,
            WorkoutReminders.DueAt(p, Plan(at.AddMinutes(50), "session"), [], at.AddMinutes(5))[0].Id);
    }
}
