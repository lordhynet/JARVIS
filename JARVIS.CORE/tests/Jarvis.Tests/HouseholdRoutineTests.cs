using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Household;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Jarvis.Tests;

// ADR 0086 slice 1 on PostgreSQL: the shared exercise, a restart, and the rollback rules (E376-1).
public sealed partial class PostgresSessionTests
{
    private const string BeforeHouseholdRoutines = "20261212024348_HostingState";

    [PostgresFact]
    public async Task Household_routines_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString, manualAgents: true);
        await HouseholdRoutineTests.Exercise(host.Services);
        // The exercise ends by erasing: no row is left, not even the ids of deleted routines.
        await using var db = SchemaContext(database.ConnectionString); Assert.Equal(0, await db.HouseholdRoutines.CountAsync());
    }

    [PostgresFact]
    public async Task Household_routines_survive_other_writes_a_restart_and_an_older_build()
    {
        await using var database = await TestDatabase.CreateAsync(); var now = DateTimeOffset.UtcNow;
        var input = HouseholdRoutines.Normalise(HouseholdRoutineTests.Input());
        var ticked = HouseholdRoutines.Create(Guid.NewGuid(), Guid.NewGuid(), input, now);
        ticked = ticked with { TickedOn = HouseholdRoutines.Today(ticked, now), Ticks = [1, 3], RemindedOn = HouseholdRoutines.Today(ticked, now) };
        async Task<HouseholdRoutine?> Read(IServiceProvider services) =>
            await services.GetRequiredService<ICoreTransaction>().ExecuteAsync(w => w.ReadHouseholdRoutineAsync(HouseholdRoutines.OwnerScope, ticked.Id));
        void Same(HouseholdRoutine? read)
        {
            Assert.NotNull(read); Assert.True(HouseholdRoutines.Holds(read, input));
            Assert.Equal((ticked.TickedOn, ticked.RemindedOn, 1), (read.TickedOn, read.RemindedOn, read.Revision)); Assert.Equal([1, 3], read.Ticks);
        }
        using (var host = new PostgresApiFactory(database.ConnectionString, manualAgents: true))
        {
            await host.Services.GetRequiredService<ICoreTransaction>().ExecuteAsync(async w => { await w.SaveHouseholdRoutineAsync(ticked); return 0; });
            // An unrelated change rewrites the runtime document, which is where a runtime collection would have been lost.
            await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s =>
            {
                var goal = Guid.NewGuid(); s.Goals[goal] = new(goal, 1, "Unrelated", "Brief", "personal-plan", false, now.AddDays(1), now.AddDays(30), "Paused", now, now); return 0;
            });
            Same(await Read(host.Services));
        }
        using (var again = new PostgresApiFactory(database.ConnectionString, manualAgents: true)) Same(await Read(again.Services));

        // A build that doesn't know this migration refuses, both to start and to migrate, and changes nothing.
        async Task<(string Routine, string Runtime, int Migrations)> Snapshot()
        {
            await using var db = SchemaContext(database.ConnectionString);
            return ((await db.HouseholdRoutines.AsNoTracking().SingleAsync()).Json, (await db.RuntimeDocuments.AsNoTracking().SingleAsync()).Json,
                (await db.Database.GetAppliedMigrationsAsync()).Count());
        }
        var before = await Snapshot();
        await using (var older = new SessionDbContext(new DbContextOptionsBuilder<SessionDbContext>().UseNpgsql(database.ConnectionString)
            .ReplaceService<IMigrationsAssembly, BuildBeforeHouseholdRoutines>().Options))
        {
            Assert.Equal(BeforeHouseholdRoutines, older.Database.GetMigrations().Last());
            var start = await Assert.ThrowsAsync<DomainException>(() => PostgresSchemaCompatibility.RequireCurrentAsync(older));
            var migrate = await Assert.ThrowsAsync<DomainException>(() => PostgresSchemaCompatibility.MigrateAsync(older));
            Assert.All(new[] { start, migrate }, e => Assert.Equal((503, "schema_unknown_migration"), (e.StatusCode, e.Code)));
        }
        Assert.Equal(before, await Snapshot());

        // Going down refuses while a routine is stored, and works on an empty table.
        await using (var db = SchemaContext(database.ConnectionString))
        {
            var refused = await Assert.ThrowsAsync<PostgresException>(() => db.Database.GetService<IMigrator>().MigrateAsync(BeforeHouseholdRoutines));
            Assert.Contains("HouseholdRoutines", refused.MessageText);
        }
        Assert.Equal(before, await Snapshot());
        await using (var db = SchemaContext(database.ConnectionString))
        {
            await db.HouseholdRoutines.ExecuteDeleteAsync();
            await db.Database.GetService<IMigrator>().MigrateAsync(BeforeHouseholdRoutines);
            Assert.Equal(BeforeHouseholdRoutines, (await db.Database.GetAppliedMigrationsAsync()).Last());
            await db.Database.GetService<IMigrator>().MigrateAsync(); Assert.Equal(0, await db.HouseholdRoutines.CountAsync());
        }
    }

#pragma warning disable EF1001 // The test stands in for an older build: the same assembly without this migration.
    private sealed class BuildBeforeHouseholdRoutines(ICurrentDbContext context, IDbContextOptions options, IMigrationsIdGenerator ids,
        IDiagnosticsLogger<DbLoggerCategory.Migrations> logger)
        : Microsoft.EntityFrameworkCore.Migrations.Internal.MigrationsAssembly(context, options, ids, logger)
    {
        public override IReadOnlyDictionary<string, System.Reflection.TypeInfo> Migrations =>
            base.Migrations.Where(m => string.CompareOrdinal(m.Key, BeforeHouseholdRoutines) <= 0).ToDictionary(m => m.Key, m => m.Value);
    }
#pragma warning restore EF1001
}

/// <summary>ADR 0086 slice 1: the routine rules, storage, owner routes, export and erasure.</summary>
public sealed class HouseholdRoutineTests
{
    private const string Routes = "/api/household/routines", Owner = HouseholdRoutines.OwnerScope;
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);   // a Thursday
    internal static HouseholdRoutineInput Input(string title = "Sunday reset") => new(title,
        ["Start the laundry", "Change the bedding", "Plan the week's meals"], [DayOfWeek.Sunday, DayOfWeek.Thursday], new(18, 0), "Europe/London");
    private static HouseholdRoutine New(string title = "Sunday reset", Guid? request = null) =>
        HouseholdRoutines.Create(Guid.NewGuid(), request ?? Guid.NewGuid(), HouseholdRoutines.Normalise(Input(title)), Now);
    private static int Refused(Action act) => Assert.Throws<DomainException>(act).StatusCode;

    [Fact]
    public async Task Household_routines_in_memory()
    {
        using var host = new JarvisApiFactory();
        await Exercise(host.Services);
    }

    internal static async Task Exercise(IServiceProvider services)
    {
        var tx = services.GetRequiredService<ICoreTransaction>();
        Task<T> Do<T>(Func<ICoreTransactionWrites, Task<T>> f) => tx.ExecuteAsync(f);
        Task Save(HouseholdRoutine r) => Do(async w => { await w.SaveHouseholdRoutineAsync(r); return 0; });
        async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

        var first = New(); await Save(first);
        Assert.Equal(first.Id, (await Do(w => w.ReadHouseholdRoutineByRequestAsync(Owner, first.RequestId)))!.Id);
        Assert.Equal(409, await Status(() => Save(New(request: first.RequestId))));                 // one routine per request id
        Assert.Equal(409, await Status(() => Save(first)));                                         // the same revision again
        Assert.Equal(409, await Status(() => Save(first with { Revision = 3 })));                   // a skipped revision
        var ticked = HouseholdRoutines.Tick(first, 2, true, new(2026, 12, 17), Now); await Save(ticked);
        var read = (await Do(w => w.ReadHouseholdRoutineAsync(Owner, first.Id)))!;
        Assert.Equal((2, new DateOnly(2026, 12, 17), new TimeOnly(18, 0)), (read.Revision, read.TickedOn, read.Time));
        Assert.Equal([2], read.Ticks); Assert.Equal(first.Steps, read.Steps); Assert.Equal(first.Days, read.Days);

        // A failure after a staged save writes nothing.
        var staged = New("Staged");
        var seen = await Assert.ThrowsAsync<InvalidOperationException>(() => Do<int>(async w =>
        {
            await w.SaveHouseholdRoutineAsync(staged);
            throw new InvalidOperationException($"{(await w.ReadHouseholdRoutineAsync(Owner, staged.Id))?.Title}:{(await w.ListHouseholdRoutinesAsync(Owner)).Count}");
        }));
        Assert.Equal("Staged:2", seen.Message); Assert.Null(await Do(w => w.ReadHouseholdRoutineAsync(Owner, staged.Id)));

        // Twenty live routines; deleting one makes room. A deleted one can't be saved again.
        await Do(async w => { for (var i = 1; i < HouseholdLimits.Routines; i++) await w.SaveHouseholdRoutineAsync(New($"Routine {i}")); return 0; });
        Assert.Equal(409, await Status(() => Save(New("Over"))));
        var deleted = HouseholdRoutines.Deleted(read, Now.AddMinutes(1)); await Save(deleted);
        Assert.Equal(404, await Status(() => Save(deleted with { Revision = 4, DeletedAt = null, Title = "Back" })));
        Assert.Equal(409, await Status(() => Save(New(request: first.RequestId))));                 // its request id stays taken
        await Save(New("Room again"));

        // Only the newest hundred deleted ids are kept.
        await Do(async w =>
        {
            var last = (await w.ListHouseholdRoutinesAsync(Owner)).Last(r => r.DeletedAt is null);
            await w.SaveHouseholdRoutineAsync(HouseholdRoutines.Deleted(last, Now.AddMinutes(2)));
            for (var i = 0; i < HouseholdLimits.DeletedKept; i++)
            {
                var r = New($"Brief {i}"); await w.SaveHouseholdRoutineAsync(r);
                await w.SaveHouseholdRoutineAsync(HouseholdRoutines.Deleted(r, Now.AddMinutes(3 + i)));
            }
            return 0;
        });
        var all = await Do(w => w.ListHouseholdRoutinesAsync(Owner));
        Assert.Equal((HouseholdLimits.DeletedKept, HouseholdLimits.Routines - 1), (all.Count(r => r.DeletedAt is not null), all.Count(r => r.DeletedAt is null)));
        Assert.DoesNotContain(all, r => r.Id == first.Id);
        Assert.All(all.Where(r => r.DeletedAt is not null), r => Assert.True(r.Title == "" && r.Steps.Count == 0));

        // The export has the live routines only, and erasure removes every row.
        var privacy = services.GetRequiredService<IPrivacyStore>();
        Assert.Equal(all.Where(r => r.DeletedAt is null).Select(r => r.Id), (await privacy.ExportAsync(DateTimeOffset.UtcNow)).HouseholdRoutines!.Select(r => r.Id));
        var status = await privacy.StatusAsync();
        await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        Assert.Null((await privacy.ExportAsync(DateTimeOffset.UtcNow)).HouseholdRoutines);
    }

    [Fact]
    public void The_limits_hold_at_and_just_past_each_boundary()
    {
        var ok = HouseholdRoutines.Normalise(new(" " + new string('t', 80) + " ", Enumerable.Repeat(new string('s', 120), 12).ToArray(),
            [DayOfWeek.Saturday, DayOfWeek.Monday, DayOfWeek.Monday], new(23, 59), "Europe/London"));
        Assert.Equal((80, 12), (ok.Title.Length, ok.Steps.Count)); Assert.Equal([DayOfWeek.Monday, DayOfWeek.Saturday], ok.Days);
        Assert.False(ok.Reminder); Assert.False(ok.VoiceAllowed); Assert.True(ok.Enabled);
        foreach (var bad in new HouseholdRoutineInput?[]
        {
            null, Input() with { Title = new string('t', 81) }, Input() with { Title = "  " }, Input() with { Title = "a\nb" }, Input() with { Title = "a\u2028b" },
            Input() with { Steps = [] }, Input() with { Steps = Enumerable.Repeat("s", 13).ToArray() }, Input() with { Steps = [new string('s', 121)] },
            Input() with { Steps = ["ok", " "] }, Input() with { Steps = ["tab\there"] }, Input() with { Steps = null! }, Input() with { Days = [] },
            Input() with { Days = null! }, Input() with { Days = [(DayOfWeek)7] }, Input() with { Time = new(18, 0, 1) }, Input() with { TimeZone = "Nowhere/Else" },
        }) Assert.Equal(400, Refused(() => HouseholdRoutines.Normalise(bad)));
    }

    [Fact]
    public void Ticks_are_for_one_local_date()
    {
        var routine = New(); var thursday = new DateOnly(2026, 12, 17);
        var done = HouseholdRoutines.Tick(HouseholdRoutines.Tick(HouseholdRoutines.Tick(routine, 3, true, thursday, Now), 1, true, thursday, Now), 2, true, thursday, Now);
        Assert.Equal([1, 2, 3], done.Ticks); Assert.True(HouseholdRoutines.View(done, Now).DoneToday); Assert.True(HouseholdRoutines.View(done, Now).DueToday);
        Assert.Equal([1, 3], HouseholdRoutines.Tick(done, 2, false, thursday, Now).Ticks);
        Assert.Equal([1, 2, 3], HouseholdRoutines.Tick(done, 2, true, thursday, Now).Ticks);   // ticking twice is one tick
        Assert.Equal(400, Refused(() => HouseholdRoutines.Tick(routine, 0, true, thursday, Now))); Assert.Equal(400, Refused(() => HouseholdRoutines.Tick(routine, 4, true, thursday, Now)));
        // The next day the old ticks read as empty, a tick for the old date is refused, and the next tick replaces them.
        var friday = HouseholdRoutines.View(done, Now.AddDays(1));
        Assert.Empty(friday.TickedToday); Assert.False(friday.DoneToday); Assert.False(friday.DueToday);
        Assert.Equal(409, Refused(() => HouseholdRoutines.Tick(done, 1, true, thursday, Now.AddDays(1))));
        Assert.Equal([2], HouseholdRoutines.Tick(done, 2, true, thursday.AddDays(1), Now.AddDays(1)).Ticks);
        // The date is the routine's own: in Auckland it is already Friday.
        var auckland = routine with { TimeZone = "Pacific/Auckland" }; var late = Now.AddHours(4);
        Assert.Equal(thursday, HouseholdRoutines.Today(routine, late)); Assert.Equal(thursday.AddDays(1), HouseholdRoutines.Today(auckland, late));
    }

    [Fact]
    public void Only_a_change_to_the_steps_clears_the_ticks()
    {
        var ticked = HouseholdRoutines.Tick(New(), 2, true, new(2026, 12, 17), Now);
        var renamed = HouseholdRoutines.Edit(ticked, HouseholdRoutines.Normalise(Input("New name") with { Enabled = false }), Now);
        Assert.Equal([2], renamed.Ticks); Assert.False(HouseholdRoutines.View(renamed, Now).DueToday);
        var reordered = HouseholdRoutines.Edit(ticked, HouseholdRoutines.Normalise(Input() with { Steps = ticked.Steps.Reverse().ToArray() }), Now);
        Assert.Empty(reordered.Ticks); Assert.Null(reordered.TickedOn);
    }

    [Fact]
    public async Task The_owner_writes_ticks_edits_and_deletes_a_routine()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient(); using var anonymous = host.CreateClient();
        async Task<HttpStatusCode> Status(Task<HttpResponseMessage> call) { using var r = await call; return r.StatusCode; }
        async Task<HouseholdRoutineView> Ok(Task<HttpResponseMessage> call) { using var r = await call; Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync()); return (await r.Content.ReadFromJsonAsync<HouseholdRoutineView>(LifeScenarioTests.Json))!; }
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(anonymous.GetAsync(Routes)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(anonymous.PostAsJsonAsync(Routes, new CreateHouseholdRoutineRequest(Guid.NewGuid(), Input()), LifeScenarioTests.Json)));

        var create = new CreateHouseholdRoutineRequest(Guid.NewGuid(), Input(" Sunday reset "));
        var made = await Ok(owner.PostAsJsonAsync(Routes, create, LifeScenarioTests.Json));
        Assert.Equal(("Sunday reset", 1, false, false), (made.Title, made.Revision, made.Reminder, made.VoiceAllowed)); Assert.Empty(made.TickedToday);
        Assert.Equal(HttpStatusCode.BadRequest, await Status(owner.PostAsJsonAsync(Routes, create with { RequestId = Guid.Empty }, LifeScenarioTests.Json)));

        var ticked = await Ok(owner.PostAsJsonAsync($"{Routes}/{made.Id}/ticks", new TickHouseholdStepRequest(1, 2, true, made.Today), LifeScenarioTests.Json));
        Assert.Equal([2], ticked.TickedToday); Assert.Equal(2, ticked.Revision);
        // The same create again returns the routine, ticks and all; the same id for anything else is refused.
        Assert.Equal((made.Id, 2), (await Ok(owner.PostAsJsonAsync(Routes, create, LifeScenarioTests.Json))) is var replay ? (replay.Id, replay.Revision) : default);
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PostAsJsonAsync(Routes, create with { Routine = Input("Other") }, LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PostAsJsonAsync($"{Routes}/{made.Id}/ticks", new TickHouseholdStepRequest(1, 1, true, made.Today), LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PostAsJsonAsync($"{Routes}/{made.Id}/ticks", new TickHouseholdStepRequest(2, 1, true, made.Today.AddDays(-1)), LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(owner.PostAsJsonAsync($"{Routes}/{made.Id}/ticks", new TickHouseholdStepRequest(2, 4, true, made.Today), LifeScenarioTests.Json)));

        var edit = new UpdateHouseholdRoutineRequest(2, Input("Weekly reset") with { VoiceAllowed = true });
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PutAsJsonAsync($"{Routes}/{made.Id}", edit with { ExpectedRevision = 1 }, LifeScenarioTests.Json)));
        var edited = await Ok(owner.PutAsJsonAsync($"{Routes}/{made.Id}", edit, LifeScenarioTests.Json));
        Assert.Equal(("Weekly reset", 3, true), (edited.Title, edited.Revision, edited.VoiceAllowed)); Assert.Equal([2], edited.TickedToday);
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PostAsJsonAsync(Routes, create, LifeScenarioTests.Json)));   // changed since
        Assert.Equal(made.Id, Assert.Single((await owner.GetFromJsonAsync<HouseholdRoutineView[]>(Routes, LifeScenarioTests.Json))!).Id);

        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.DeleteAsync($"{Routes}/{made.Id}?expectedRevision=1")));
        Assert.Equal(HttpStatusCode.NoContent, await Status(owner.DeleteAsync($"{Routes}/{made.Id}?expectedRevision=3")));
        Assert.Equal(HttpStatusCode.NoContent, await Status(owner.DeleteAsync($"{Routes}/{made.Id}?expectedRevision=3")));
        Assert.Empty((await owner.GetFromJsonAsync<HouseholdRoutineView[]>(Routes, LifeScenarioTests.Json))!);
        Assert.Equal(HttpStatusCode.NotFound, await Status(owner.PutAsJsonAsync($"{Routes}/{made.Id}", edit with { ExpectedRevision = 4 }, LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.NotFound, await Status(owner.DeleteAsync($"{Routes}/{Guid.NewGuid()}?expectedRevision=1")));
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PostAsJsonAsync(Routes, create, LifeScenarioTests.Json)));   // a late repeat can't bring it back
    }

    // ADR 0086 §5: a routine never acts. The service takes only storage and a clock, and a routine has no field that could hold an action.
    [Fact]
    public void A_routine_has_no_way_to_act()
    {
        var needs = Assert.Single(typeof(HouseholdRoutineService).GetConstructors()).GetParameters().Select(p => p.ParameterType);
        Assert.Equal([typeof(ICoreTransaction), typeof(TimeProvider)], needs);
        Assert.Equal(["CreatedAt", "Days", "DeletedAt", "Enabled", "Id", "OwnerScope", "RemindedOn", "Reminder", "RequestId", "Revision", "Steps", "TickedOn", "Ticks",
            "Time", "TimeZone", "Title", "UpdatedAt", "VoiceAllowed"], typeof(HouseholdRoutine).GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(typeof(string), typeof(HouseholdRoutine).GetProperty("Steps")!.PropertyType.GenericTypeArguments.Single());
    }
}
