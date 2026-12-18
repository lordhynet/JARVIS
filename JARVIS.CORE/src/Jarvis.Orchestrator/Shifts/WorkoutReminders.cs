using Jarvis.Contracts;
using Jarvis.Orchestrator.Domains;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Shifts;

/// <summary>
/// ADR 0091 §4: reminders from the plan, as ordinary notices, so quiet hours and the agent pause hold them. Titles are fixed words: no
/// activity name, place or time goes into a notice, because a notice can show on a locked screen. A planned session isn't fixed: the plan
/// never places one before now, so it slides with the clock once the owner hasn't started it. So a session's notice is raised only in a
/// fixed ten-minute window well before its start (a slid session starts only travel time from now, outside it), and its id is its day,
/// activity and place in that day's order of that activity, not its start time. One session gets one notice however often the check runs.
/// </summary>
public static class WorkoutReminders
{
    public const string SessionTitle = "A training session starts soon", ShiftTitle = "Time to get ready for your shift",
        ArrangeTitle = "Tomorrow's session needs a partner or booking", SetTitle = "A short home set fits now";
    public static readonly TimeSpan SessionLead = TimeSpan.FromMinutes(30), ShiftLead = TimeSpan.FromMinutes(15), RaiseWindow = TimeSpan.FromMinutes(10),
        ArrangeLead = TimeSpan.FromHours(26), ArrangeWindow = TimeSpan.FromHours(2), SetLead = TimeSpan.FromMinutes(10), Life = TimeSpan.FromHours(1);

    public sealed record Due(Guid Id, string Title, DateTimeOffset ExpiresAt);

    /// <summary>The notices due at <paramref name="at"/> for the plan's items and the owner's shifts.</summary>
    public static IReadOnlyList<Due> DueAt(WorkoutPreferences preferences, WorkoutPlan plan, IReadOnlyList<WorkShift> shifts, DateTimeOffset at)
    {
        var due = new List<Due>();
        foreach (var (day, item, ordinal) in plan.Days.SelectMany(d => d.Items.Where(i => i.Kind is "session" or "calisthenics")
            .GroupBy(i => (i.Kind, i.Activity)).SelectMany(g => g.Select((i, n) => (Day: d.Date, Item: i, Ordinal: n)))).Where(x => x.Item.Status == "planned"))
        {
            var start = item.StartsAt;
            if (item.Kind == "session")
            {
                var from = start - SessionLead - TimeSpan.FromMinutes(preferences.TravelToGymMinutes);
                if (at >= from && at < from + RaiseWindow)
                    due.Add(new(Id("session", day, item.Activity, ordinal), SessionTitle, start + Life));
                var activity = preferences.Activities.FirstOrDefault(a => a.Name == item.Activity);
                if (activity is { NeedsArrangement: true } && at >= start - ArrangeLead && at < start - ArrangeLead + ArrangeWindow)
                    due.Add(new(Id("arrange", day, item.Activity, ordinal), ArrangeTitle, start + Life));
            }
            else if (item.Kind == "calisthenics" && at >= start - SetLead && at < start - SetLead / 2)
                due.Add(new(Id("set", day, item.Activity, ordinal), SetTitle, start + Life));
        }
        var leave = TimeSpan.FromMinutes(preferences.TravelToWorkMinutes + preferences.ShiftBufferMinutes);
        foreach (var shift in shifts.Where(s => s.DeletedAt is null))
            if (at >= shift.StartsAt - leave - ShiftLead && at < shift.StartsAt - TimeSpan.FromMinutes(preferences.TravelToWorkMinutes))
                due.Add(new(DomainPolicy.StableId($"workout-notice-v1:shift:{shift.Id:N}:{shift.StartsAt.UtcTicks}"), ShiftTitle, shift.StartsAt + Life));
        return due;
    }

    private static Guid Id(string kind, DateOnly day, string activity, int ordinal) =>
        DomainPolicy.StableId($"workout-notice-v1:{kind}:{day:yyyy-MM-dd}:{activity}:{ordinal}");

    /// <summary>Adds the due notices that aren't in the outbox yet. Returns how many were added.</summary>
    public static int Raise(RuntimeState state, IEnumerable<Due> due, DateTimeOffset at) =>
        due.Count(d => state.AgentOutbox.TryAdd(d.Id, new(d.Id, Guid.Empty, d.Title, at, at, d.ExpiresAt, Category: NotificationCategories.Agent)));
}
