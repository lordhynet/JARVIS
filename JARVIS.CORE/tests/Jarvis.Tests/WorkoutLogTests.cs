using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Shifts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Jarvis.Tests;

// ADR 0091 §3 on PostgreSQL: the shared exercise, and the rollback rule.
public sealed partial class PostgresSessionTests
{
    private const string BeforeWorkoutEntries = "20261218045227_WorkoutPreferences";

    [PostgresFact]
    public async Task Workout_log_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using (var host = new PostgresApiFactory(database.ConnectionString, manualAgents: true))
            await WorkoutLogTests.Exercise(host.Services);
        await using var db = SchemaContext(database.ConnectionString);
        Assert.Equal(0, await db.WorkoutEntries.CountAsync()); // the exercise ends by erasing
        var row = new Jarvis.Persistence.WorkoutEntryRow();
        row.Apply(new(WorkShifts.OwnerScope, Guid.NewGuid(), Guid.NewGuid(), "tired", new(2027, 1, 4), "", null, 0, "", DateTimeOffset.UnixEpoch));
        db.WorkoutEntries.Add(row); await db.SaveChangesAsync();
        Assert.Equal("tired", (await db.WorkoutEntries.AsNoTracking().SingleAsync()).Contract().Kind);
        Assert.Contains("WorkoutEntries", (await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.GetService<IMigrator>().MigrateAsync(BeforeWorkoutEntries))).MessageText);
        await db.WorkoutEntries.ExecuteDeleteAsync();
        await db.Database.GetService<IMigrator>().MigrateAsync(BeforeWorkoutEntries);
        Assert.Equal(BeforeWorkoutEntries, (await db.Database.GetAppliedMigrationsAsync()).Last());
        await db.Database.GetService<IMigrator>().MigrateAsync(); Assert.Equal(0, await db.WorkoutEntries.CountAsync());
    }
}

/// <summary>ADR 0091 §3: done, skipped and tired; the plan honours them; routes, export and erasure.</summary>
public sealed class WorkoutLogTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 4, 7, 0, 0, TimeSpan.Zero); // Monday 7am in London
    private static readonly DateOnly Monday = new(2027, 1, 4);
    private static async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

    [Fact]
    public async Task Workout_log_in_memory()
    {
        using var host = new JarvisApiFactory();
        await Exercise(host.Services);
    }

    internal static async Task Exercise(IServiceProvider services)
    {
        var clock = new ForgeClock { Now = Now };
        var tx = services.GetRequiredService<ICoreTransaction>();
        var service = new WorkoutService(tx, clock);
        var defaults = (await service.GetPreferencesAsync(default)).Preferences;
        await service.SavePreferencesAsync(new(0, defaults with { RestDaysPerWeek = 0, MaxSetsPerDay = 0 }), default);
        async Task<List<WorkoutItem>> MondaySessions() =>
            (await service.PlanAsync(Monday, 1, default)).Days.Single().Items.Where(i => i.Kind == "session").ToList();

        // "I went to the gym at 6:15." A repeat returns it; the same request id for something else, or the same session again, is refused.
        var request = new RecordWorkoutRequest(Guid.NewGuid(), "done", " gym ", new DateTime(2027, 1, 4, 6, 15, 0));
        var gym = await service.RecordAsync(request, default);
        Assert.Equal(("done", "Gym", 70, "hard", Monday, new DateTimeOffset(2027, 1, 4, 6, 15, 0, TimeSpan.Zero)),
            (gym.Kind, gym.Activity, gym.Minutes, gym.Intensity, gym.Date, gym.StartsAt!.Value));
        Assert.Equal(gym.Id, (await service.RecordAsync(request, default)).Id);
        Assert.Equal(409, await Status(() => service.RecordAsync(request with { Kind = "skipped" }, default)));
        Assert.Equal(409, await Status(() => service.RecordAsync(request with { RequestId = Guid.NewGuid() }, default)));

        // Refusals: done before it starts, an unknown activity, a tired day with a time, a date out of reach, no request id.
        Assert.Equal(400, await Status(() => service.RecordAsync(new(Guid.NewGuid(), "done", "Gym", new DateTime(2027, 1, 4, 9, 0, 0)), default)));
        Assert.Equal(400, await Status(() => service.RecordAsync(new(Guid.NewGuid(), "done", "Boxing", new DateTime(2027, 1, 4, 6, 0, 0)), default)));
        Assert.Equal(400, await Status(() => service.RecordAsync(new(Guid.NewGuid(), "tired", "Gym"), default)));
        Assert.Equal(400, await Status(() => service.RecordAsync(new(Guid.NewGuid(), "tired", Date: Monday.AddDays(3)), default)));
        Assert.Equal(400, await Status(() => service.RecordAsync(new(Guid.Empty, "tired"), default)));
        Assert.Equal(400, await Status(() => service.RecordAsync(new(Guid.NewGuid(), "maybe", "Gym"), default)));

        // The plan keeps the done session and fits the second one four hours after it ends.
        var sessions = await MondaySessions();
        Assert.Equal([("done", new DateTime(2027, 1, 4, 6, 15, 0)), ("planned", new DateTime(2027, 1, 4, 11, 25, 0))],
            sessions.Select(s => (s.Status, s.LocalStart)));

        // "I'm tired today" drops the hard session still to come; the done one stays. Saying it twice is refused; removing it brings it back.
        var tiredRequest = new RecordWorkoutRequest(Guid.NewGuid(), "tired");
        var tired = await service.RecordAsync(tiredRequest, default);
        Assert.Equal((Monday, "tired"), (tired.Date, tired.Kind));
        Assert.Equal(["done"], (await MondaySessions()).Select(s => s.Status));
        Assert.Equal(409, await Status(() => service.RecordAsync(new(Guid.NewGuid(), "tired", Date: Monday), default)));
        await service.RemoveEntryAsync(tired.Id, default); await service.RemoveEntryAsync(tired.Id, default);
        Assert.Equal(2, (await MondaySessions()).Count);
        Assert.Equal(404, await Status(() => service.RemoveEntryAsync(Guid.NewGuid(), default)));
        Assert.Equal(409, await Status(() => service.RecordAsync(tiredRequest, default)));   // a removed entry stays removed

        // "I've just done a set", resent after a lost reply a few minutes later, is still the one entry.
        var now = new RecordWorkoutRequest(Guid.NewGuid(), "done", "Calisthenics");
        var set = await service.RecordAsync(now, default);
        Assert.Equal(("calisthenics", 10, "easy", Now), (set.Activity, set.Minutes, set.Intensity, set.StartsAt!.Value));
        clock.Now = Now.AddMinutes(4);
        Assert.Equal(set.Id, (await service.RecordAsync(now, default)).Id);
        Assert.Equal([set.Id, gym.Id], (await service.ListEntriesAsync(default)).Select(e => e.Id));

        // A skipped session is kept as the owner's word but frees its slot.
        var skipped = await service.RecordAsync(new(Guid.NewGuid(), "skipped", "Gym", new DateTime(2027, 1, 4, 11, 25, 0)), default);
        Assert.Equal("skipped", skipped.Kind);

        // Export carries the live entries; each row goes 14 days after its date; erasure removes the rest.
        var privacy = services.GetRequiredService<IPrivacyStore>();
        var exported = (await privacy.ExportAsync(DateTimeOffset.UtcNow)).WorkoutEntries!;
        Assert.Equal(3, exported.Count); Assert.DoesNotContain(exported, e => e.Id == tired.Id);
        clock.Now = Now.AddDays(WorkoutEntryLimits.KeptDays);
        Assert.Empty(await service.ListEntriesAsync(default));
        Assert.Null(await tx.ExecuteAsync(w => w.ReadWorkoutEntryAsync(WorkShifts.OwnerScope, tired.Id)));
        await service.RecordAsync(new(Guid.NewGuid(), "tired"), default);
        var status = await privacy.StatusAsync();
        await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        Assert.Null((await privacy.ExportAsync(DateTimeOffset.UtcNow)).WorkoutEntries);
    }

    // Review E410-1: a session that hasn't started can't be done; it can be skipped ahead of time.
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(25)]
    public void A_session_is_not_done_before_it_starts(int minutes)
    {
        var p = WorkoutPlanner.Defaults("Europe/London", Monday);
        var at = new DateTimeOffset(2027, 1, 4, 12, 0, 0, TimeSpan.Zero);
        var ahead = new DateTime(2027, 1, 4, 12, 0, 0).AddMinutes(minutes);
        Assert.Equal("A session can be marked done once it starts.",
            Assert.Throws<DomainException>(() => WorkoutLog.Create(new(Guid.NewGuid(), "done", "Gym", ahead), p, Guid.NewGuid(), at)).Message);
        Assert.Equal("skipped", WorkoutLog.Create(new(Guid.NewGuid(), "skipped", "Gym", ahead), p, Guid.NewGuid(), at).Kind);
        Assert.Equal("done", WorkoutLog.Create(new(Guid.NewGuid(), "done", "Gym", new DateTime(2027, 1, 4, 12, 0, 0)), p, Guid.NewGuid(), at).Kind);
    }

    // Review E410-2: an entry on the pruning cutoff's date is refused, so it can't vanish on the next read with its request id.
    [Fact]
    public async Task An_entry_on_the_cutoff_date_is_refused_and_the_next_day_is_kept()
    {
        var at = new DateTimeOffset(2027, 1, 18, 12, 0, 0, TimeSpan.Zero);
        var p = WorkoutPlanner.Defaults("Europe/London", Monday);
        Assert.Equal(new DateOnly(2027, 1, 4), WorkoutLog.Cutoff(at));
        Assert.Equal(400, Assert.Throws<DomainException>(() =>
            WorkoutLog.Create(new(Guid.NewGuid(), "done", "Gym", new DateTime(2027, 1, 4, 18, 0, 0)), p, Guid.NewGuid(), at)).StatusCode);

        using var host = new JarvisApiFactory();
        var service = new WorkoutService(host.Services.GetRequiredService<ICoreTransaction>(), new ForgeClock { Now = at });
        var kept = await service.RecordAsync(new(Guid.NewGuid(), "done", "Gym", new DateTime(2027, 1, 5, 0, 0, 0)), default);
        Assert.Equal([kept.Id], (await service.ListEntriesAsync(default)).Select(e => e.Id));
    }

    [Fact]
    public void The_two_hundred_limit_and_the_storage_rules()
    {
        WorkoutEntry Entry(int i) => new(WorkShifts.OwnerScope, Guid.NewGuid(), Guid.NewGuid(), "done", Monday, "Gym",
            Now.AddMinutes(-i), 70, "hard", Now);
        var full = Enumerable.Range(0, WorkoutEntryLimits.Entries).Select(Entry).ToArray();
        Assert.Equal(409, Assert.Throws<DomainException>(() => WorkoutLog.RequireSavable(Entry(1000), full)).StatusCode);
        WorkoutLog.RequireSavable(WorkoutLog.Removed(full[0], Now), full);   // removing still works when full
        Assert.Equal(404, Assert.Throws<DomainException>(() => WorkoutLog.RequireSavable(full[1], [WorkoutLog.Removed(full[1], Now)])).StatusCode);
        Assert.Equal(409, Assert.Throws<DomainException>(() => WorkoutLog.RequireSavable(Entry(2000) with { RequestId = full[2].RequestId }, full)).StatusCode);
        Assert.Equal(Monday.AddDays(-14), WorkoutLog.Cutoff(new(2027, 1, 4, 23, 0, 0, TimeSpan.Zero)));
    }

    [Fact]
    public async Task The_owner_records_lists_and_removes_entries()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient(); using var anonymous = host.CreateClient();
        async Task<HttpStatusCode> Code(Task<HttpResponseMessage> call) { using var r = await call; return r.StatusCode; }
        const string Log = "/api/workouts/log";
        var tired = new RecordWorkoutRequest(Guid.NewGuid(), "tired");
        Assert.Equal(HttpStatusCode.Unauthorized, await Code(anonymous.GetAsync(Log)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Code(anonymous.PostAsJsonAsync(Log, tired, LifeScenarioTests.Json)));
        WorkoutEntry made;
        using (var post = await owner.PostAsJsonAsync(Log, tired, LifeScenarioTests.Json))
        {
            Assert.True(post.IsSuccessStatusCode, await post.Content.ReadAsStringAsync());
            made = (await post.Content.ReadFromJsonAsync<WorkoutEntry>(LifeScenarioTests.Json))!;
        }
        Assert.Equal(made.Id, Assert.Single((await owner.GetFromJsonAsync<WorkoutEntry[]>(Log, LifeScenarioTests.Json))!).Id);
        Assert.Equal(HttpStatusCode.BadRequest, await Code(owner.PostAsJsonAsync(Log, new RecordWorkoutRequest(Guid.NewGuid(), "done", "Boxing"), LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Code(anonymous.DeleteAsync($"{Log}/{made.Id}")));
        Assert.Equal(HttpStatusCode.NoContent, await Code(owner.DeleteAsync($"{Log}/{made.Id}")));
        Assert.Equal(HttpStatusCode.NotFound, await Code(owner.DeleteAsync($"{Log}/{Guid.NewGuid()}")));
        Assert.Empty((await owner.GetFromJsonAsync<WorkoutEntry[]>(Log, LifeScenarioTests.Json))!);
    }
}
