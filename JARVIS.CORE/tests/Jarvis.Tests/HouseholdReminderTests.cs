using System.Text.Json;
using Jarvis.Api;
using Jarvis.Api.Notifications;
using Jarvis.Api.Security;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Household;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Household_reminders_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync(); var clock = new HouseholdReminderTests.Clock();
        using var first = new PostgresApiFactory(database.ConnectionString, clock); using var a = HouseholdReminderTests.Quiesced(first);
        using var second = new PostgresApiFactory(database.ConnectionString, clock); using var b = HouseholdReminderTests.Quiesced(second);
        await HouseholdReminderTests.Exercise(a.Services, b.Services, clock);
    }

    // A real reminder, then its notice cleared, then a new host: the date stored with the routine is what stops a second one.
    [PostgresFact]
    public async Task A_cleared_household_reminder_is_not_added_again_after_a_restart()
    {
        await using var database = await TestDatabase.CreateAsync(); var clock = new HouseholdReminderTests.Clock(); Guid id; Guid notice;
        async Task<T> Host<T>(Func<IServiceProvider, Task<T>> act)
        {
            using var root = new PostgresApiFactory(database.ConnectionString, clock); using var host = HouseholdReminderTests.Quiesced(root); return await act(host.Services);
        }
        static Task<int> Remind(IServiceProvider s) => s.GetRequiredService<HouseholdRoutineService>().RemindAsync(default);
        static Task<Guid[]> Notices(IServiceProvider s) => s.GetRequiredService<IRuntimeStore>().ReadAsync(r => r.AgentOutbox.Values.Where(n => n.Title == HouseholdReminders.Title).Select(n => n.Id).ToArray());
        (id, notice) = await Host(async s =>
        {
            var made = await s.GetRequiredService<HouseholdRoutineService>().CreateAsync(new(Guid.NewGuid(), HouseholdRoutineTests.Input() with { Reminder = true }), default);
            clock.Now = clock.Now.AddMinutes(1); Assert.Equal(1, await Remind(s)); return (made.Id, Assert.Single(await Notices(s)));
        });
        Assert.Equal(HouseholdReminders.NoticeId(id, new(2026, 12, 17)), notice);
        await Host(async s =>
        {
            Assert.Equal(0, await Remind(s)); Assert.Equal([notice], await Notices(s));                        // kept across the restart, and not repeated
            Assert.True(await s.GetRequiredService<IRuntimeStore>().UpdateAsync(r => r.AgentOutbox.Remove(notice))); return 0;
        });
        await Host(async s =>
        {
            clock.Now = clock.Now.AddMinutes(1); Assert.Equal(0, await Remind(s)); Assert.Empty(await Notices(s));
            clock.Now = clock.Now.AddDays(3); Assert.Equal(1, await Remind(s));                                // Sunday, its next day
            Assert.Equal(HouseholdReminders.NoticeId(id, new(2026, 12, 20)), Assert.Single(await Notices(s))); return 0;
        });
    }
}

/// <summary>ADR 0086 slice 2: one generic reminder for each routine and date, held like any notice and ended with its reason.</summary>
public sealed class HouseholdReminderTests
{
    public sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 17, 17, 59, 0, TimeSpan.Zero);   // a Thursday; London is on UTC
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class Sender : IPushSender
    {
        public readonly List<AgentNotification> Sent = [];
        public Task SendAsync(BrowserPushSubscription subscription, Guid noticeId, CancellationToken ct) => throw new InvalidOperationException("The notice is sent whole.");
        public Task SendAsync(BrowserPushSubscription subscription, AgentNotification notice, CancellationToken ct) { Sent.Add(notice); return Task.CompletedTask; }
    }
    // Runs the operation and then fails, so everything it staged is rolled back.
    private sealed class FailsAtTheEnd(ICoreTransaction inner) : ICoreTransaction
    {
        public Task<T> ExecuteAsync<T>(Func<ICoreTransactionWrites, Task<T>> operation, CancellationToken ct = default) =>
            inner.ExecuteAsync<T>(async w => { await operation(w); throw new InvalidOperationException("Failed at the end."); }, ct);
    }

    /// <summary>The host without its own agent polling, so only the test releases notices.</summary>
    internal static WebApplicationFactory<Program> Quiesced(WebApplicationFactory<Program> host) =>
        host.WithWebHostBuilder(b => b.UseSetting("Jarvis:WorkflowsEnabled", "false"));

    private static HouseholdRoutineInput Input(string title = "Sunday reset") => HouseholdRoutineTests.Input(title) with { Reminder = true };

    [Fact]
    public async Task Household_reminders_in_memory()
    {
        var clock = new Clock(); using var root = new JarvisApiFactory();
        using var host = Quiesced(root).WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<TimeProvider>(clock)));
        await Exercise(host.Services, host.Services, clock);
    }

    internal static async Task Exercise(IServiceProvider one, IServiceProvider two, Clock clock)
    {
        var service = one.GetRequiredService<HouseholdRoutineService>(); var other = two.GetRequiredService<HouseholdRoutineService>();
        var store = one.GetRequiredService<IRuntimeStore>(); var agents = new AgentRuntime(store, clock); var sender = new Sender();
        var push = new PushNotifications(store, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["Push:Enabled"] = "true", ["Push:PublicKey"] = "fixture", ["Push:PrivateKey"] = "fixture", [ConfigKeys.CoreApiKey] = "reminder-key" }).Build(), sender, clock);
        await store.UpdateAsync(s =>
        {
            var id = Guid.NewGuid();
            s.PushSubscriptions[id] = new(id, "https://fcm.googleapis.com/fcm/send/fixture", "fixture", "fixture", PrivacyData.Hash("reminder-key"), clock.Now); return 0;
        });
        Task<HouseholdRoutineView> Add(HouseholdRoutineInput input) => service.CreateAsync(new(Guid.NewGuid(), input), default);
        async Task<HouseholdRoutineView> Now(Guid id) => (await service.ListAsync(default)).Single(r => r.Id == id);
        async Task<HouseholdRoutineView> Tick(Guid id, int step, bool done = true) { var r = await Now(id); return await service.TickAsync(id, new(r.Revision, step, done, r.Today), default); }
        async Task<HouseholdRoutineView> Edit(Guid id, HouseholdRoutineInput input) => await service.UpdateAsync(id, new((await Now(id)).Revision, input), default);
        Task Remove(Guid id) => Task.Run(async () => await service.DeleteAsync(id, (await Now(id)).Revision, default));
        Task<AgentNotification[]> Live() => store.ReadAsync(s => s.AgentOutbox.Values.Where(n => n.Title == HouseholdReminders.Title && n.ExpiresAt > clock.Now).ToArray());
        Task Controls(Func<AgentControls, AgentControls> change) => store.UpdateAsync(s => { s.AgentControls = change(s.AgentControls); return 0; });
        async Task<bool> ReleaseAndPush() { await agents.TickAsync(default); return await push.DispatchOneAsync(default); }
        DateTimeOffset At(int hour, int minute) => new(2026, 12, 17, hour, minute, 0, TimeSpan.Zero);

        // Nothing before the time; then exactly one from two hosts at once, and none again.
        var first = await Add(Input()); await Add(Input("No reminder") with { Reminder = false }); await Add(Input("Off") with { Enabled = false });
        await Add(Input("Another day") with { Days = [DayOfWeek.Friday] });
        Assert.Equal(0, await service.RemindAsync(default));
        clock.Now = At(18, 0);
        Assert.Equal(1, (await Task.WhenAll(service.RemindAsync(default), other.RemindAsync(default))).Sum());
        Assert.Equal(0, await other.RemindAsync(default));
        var notice = Assert.Single(await Live());
        Assert.Equal((HouseholdReminders.NoticeId(first.Id, new(2026, 12, 17)), Guid.Empty, NotificationCategories.Agent, At(20, 0), false),
            (notice.Id, notice.RunId, notice.Category, notice.ExpiresAt, notice.Delivered));
        Assert.True(await ReleaseAndPush()); Assert.Equal(notice.Id, Assert.Single(sender.Sent).Id); Assert.False(await ReleaseAndPush());
        foreach (var text in new[] { JsonSerializer.Serialize(sender.Sent[0]), WebPushSender.Payload(notice.Id, sender.Sent[0]) })
            Assert.DoesNotContain(first.Steps.Append(first.Title), word => text.Contains(word, StringComparison.OrdinalIgnoreCase));
        // A read notice stays as it was when the routine is finished, and a cleared one isn't added again that day.
        await store.UpdateAsync(s => { s.AgentOutbox[notice.Id] = s.AgentOutbox[notice.Id] with { Read = true }; return 0; });
        foreach (var step in new[] { 1, 2, 3 }) await Tick(first.Id, step);
        Assert.Equal(At(20, 0), Assert.Single(await Live()).ExpiresAt);
        await store.UpdateAsync(s => s.AgentOutbox.Remove(notice.Id)); await Tick(first.Id, 1, false);
        Assert.Equal(0, await service.RemindAsync(default)); Assert.Empty(await Live());
        await Remove(first.Id);

        // Held by quiet hours or by the agent pause: finishing the routine ends it, so nothing is released or pushed afterwards.
        foreach (var (hold, lift) in new (Func<AgentControls, AgentControls>, Func<AgentControls, AgentControls>)[]
        {
            (c => c with { QuietStart = "17:00", QuietEnd = "19:00" }, c => c with { QuietStart = "22:00", QuietEnd = "08:00" }),
            (c => c with { AgentsPaused = true }, c => c with { AgentsPaused = false }),
        })
        {
            await Controls(hold); var done = await Add(Input("Finished")); var left = await Add(Input("Unfinished"));
            Assert.Equal(2, await service.RemindAsync(default)); Assert.False(await ReleaseAndPush());
            Assert.All(await Live(), n => Assert.False(n.Delivered));
            await Tick(done.Id, 1); await Tick(done.Id, 2); Assert.Equal(2, (await Live()).Length);           // not the last step yet

            // A tick that is refused, or that fails as it commits, leaves the notice alone.
            var revision = (await Now(done.Id)).Revision;
            Assert.Equal(409, (await Assert.ThrowsAsync<DomainException>(() => service.TickAsync(done.Id, new(revision - 1, 3, true, done.Today), default))).StatusCode);
            await Assert.ThrowsAsync<InvalidOperationException>(() => new HouseholdRoutineService(new FailsAtTheEnd(one.GetRequiredService<ICoreTransaction>()), clock)
                .TickAsync(done.Id, new(revision, 3, true, done.Today), default));
            Assert.Equal((2, revision), ((await Live()).Length, (await Now(done.Id)).Revision));

            Assert.True((await Tick(done.Id, 3)).DoneToday);
            Assert.Equal(HouseholdReminders.NoticeId(left.Id, done.Today), Assert.Single(await Live()).Id);
            sender.Sent.Clear(); await Controls(lift);
            Assert.True(await ReleaseAndPush()); Assert.False(await ReleaseAndPush());
            Assert.Equal(HouseholdReminders.NoticeId(left.Id, done.Today), Assert.Single(sender.Sent).Id);     // only the unfinished one
            await Tick(done.Id, 3, false); Assert.Equal(0, await service.RemindAsync(default));                // unticking brings nothing back
            await Remove(done.Id); await Remove(left.Id); Assert.Empty(await Live());
        }

        // Each change that takes away the reason ends the reminder; a new title or the voice switch does not.
        foreach (var (change, ends) in new (Func<HouseholdRoutineInput, HouseholdRoutineInput>, bool)[]
        {
            (i => i with { Enabled = false }, true), (i => i with { Reminder = false }, true), (i => i with { Time = new(19, 0) }, true),
            (i => i with { TimeZone = "Europe/Paris" }, true), (i => i with { Days = [DayOfWeek.Thursday] }, true), (i => i with { Steps = ["Something else"] }, true),
            (i => i with { Title = "Renamed", VoiceAllowed = true }, false),
        })
        {
            var routine = await Add(Input()); Assert.Equal(1, await service.RemindAsync(default)); Assert.Single(await Live());
            await Edit(routine.Id, change(Input())); Assert.Equal(ends ? 0 : 1, (await Live()).Length);
            await Edit(routine.Id, Input()); Assert.Equal(0, await service.RemindAsync(default));              // and a change back adds no second one
            await Remove(routine.Id); Assert.Empty(await Live());
        }
    }

    private static HouseholdRoutine Routine(HouseholdRoutineInput input) =>
        HouseholdRoutines.Create(Guid.NewGuid(), Guid.NewGuid(), HouseholdRoutines.Normalise(input), DateTimeOffset.UnixEpoch);
    private static DateTimeOffset Utc(string value) => DateTimeOffset.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void A_reminder_is_due_for_thirty_minutes_on_its_weekdays()
    {
        var routine = Routine(Input()); var thursday = new DateOnly(2026, 12, 17);
        Assert.Null(HouseholdReminders.DueDate(routine, Utc("2026-12-17T17:59:59Z")));
        Assert.Equal(thursday, HouseholdReminders.DueDate(routine, Utc("2026-12-17T18:00Z"))); Assert.Equal(thursday, HouseholdReminders.DueDate(routine, Utc("2026-12-17T18:30Z")));
        Assert.Null(HouseholdReminders.DueDate(routine, Utc("2026-12-17T18:30:01Z")));
        Assert.Null(HouseholdReminders.DueDate(routine, Utc("2026-12-18T18:00Z"))); Assert.Equal(new(2026, 12, 20), HouseholdReminders.DueDate(routine, Utc("2026-12-20T18:00Z")));
        var at = Utc("2026-12-17T18:05Z");
        Assert.Null(HouseholdReminders.DueDate(routine with { RemindedOn = thursday }, at)); Assert.Equal(thursday, HouseholdReminders.DueDate(routine with { RemindedOn = thursday.AddDays(-4) }, at));
        Assert.Null(HouseholdReminders.DueDate(routine with { TickedOn = thursday, Ticks = [1, 2, 3] }, at)); Assert.Equal(thursday, HouseholdReminders.DueDate(routine with { TickedOn = thursday, Ticks = [1, 3] }, at));
        Assert.Equal(thursday, HouseholdReminders.DueDate(routine with { TickedOn = thursday.AddDays(-4), Ticks = [1, 2, 3] }, at));   // an earlier day's ticks don't count
        Assert.Null(HouseholdReminders.DueDate(HouseholdRoutines.Deleted(routine, at), at));
    }

    [Fact]
    public void A_late_evening_reminder_can_come_just_after_midnight()
    {
        var routine = Routine(Input() with { Time = new(23, 50), Days = [DayOfWeek.Thursday] }); var thursday = new DateOnly(2026, 12, 17);
        Assert.Equal(thursday, HouseholdReminders.DueDate(routine, Utc("2026-12-18T00:10Z"))); Assert.Null(HouseholdReminders.DueDate(routine, Utc("2026-12-18T00:21Z")));
        Assert.Null(HouseholdReminders.DueDate(routine with { RemindedOn = thursday }, Utc("2026-12-18T00:10Z")));
        Assert.Equal(Utc("2026-12-17T23:50Z"), HouseholdRoutines.DueAt(routine, thursday));
        // Finishing it after midnight still ends Thursday's reminder.
        var reminded = routine with { RemindedOn = thursday }; var at = Utc("2026-12-18T00:15Z"); var state = new RuntimeState();
        HouseholdReminders.Raise(state, routine, thursday, Utc("2026-12-18T00:10Z"));
        var done = HouseholdRoutines.Tick(HouseholdRoutines.Tick(HouseholdRoutines.Tick(reminded, 1, true, thursday.AddDays(1), at), 2, true, thursday.AddDays(1), at), 3, true, thursday.AddDays(1), at);
        Assert.True(HouseholdReminders.Ends(reminded, done, at)); HouseholdReminders.Expire(state, reminded, at);
        Assert.Equal(at, Assert.Single(state.AgentOutbox.Values).ExpiresAt);
    }

    // The agent schedule's rule: a skipped time moves an hour later, and a repeated time is the first of the two.
    [Fact]
    public void Reminders_follow_the_clock_changes()
    {
        var routine = Routine(Input() with { Time = new(1, 30), Days = [DayOfWeek.Sunday] });
        var spring = new DateOnly(2027, 3, 28); var autumn = new DateOnly(2026, 10, 25);
        Assert.Equal(Utc("2027-03-28T01:30Z"), HouseholdRoutines.DueAt(routine, spring));                      // 02:30 summer time
        Assert.Null(HouseholdReminders.DueDate(routine, Utc("2027-03-28T01:00Z"))); Assert.Equal(spring, HouseholdReminders.DueDate(routine, Utc("2027-03-28T01:30Z")));
        Assert.Equal(Utc("2026-10-25T00:30Z"), HouseholdRoutines.DueAt(routine, autumn));                      // the first 01:30
        Assert.Equal(autumn, HouseholdReminders.DueDate(routine, Utc("2026-10-25T00:30Z"))); Assert.Null(HouseholdReminders.DueDate(routine, Utc("2026-10-25T01:30Z")));
    }
}
