using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Shifts;
using Jarvis.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Jarvis.Tests;

// ADR 0091 slice 1 on PostgreSQL: the shared exercises, and the rollback rule.
public sealed partial class PostgresSessionTests
{
    private const string BeforeShifts = "20261217223000_Recipes";

    [PostgresFact]
    public async Task Shifts_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using (var host = new PostgresApiFactory(database.ConnectionString, manualAgents: true))
        {
            await ShiftTests.Exercise(host.Services); await ShiftTests.EditedRequest(host.Services); await ShiftTests.Store(host.Services);
            // The exercise ends by erasing: no row is left, not even the ids of deleted shifts.
            await using var db = SchemaContext(database.ConnectionString); Assert.Equal(0, await db.WorkShifts.CountAsync());
            var row = new WorkShiftRow(); row.Apply(ShiftTests.New(new(2027, 1, 4, 9, 0, 0))); db.WorkShifts.Add(row); await db.SaveChangesAsync();
            Assert.Equal(row.Id, (await db.WorkShifts.AsNoTracking().SingleAsync()).Contract().Id);
        }
        // Going down refuses while a row is stored, also a deleted one, and works on an empty table.
        await using (var db = SchemaContext(database.ConnectionString))
        {
            Assert.Contains("WorkShifts", (await Assert.ThrowsAsync<PostgresException>(() => db.Database.GetService<IMigrator>().MigrateAsync(BeforeShifts))).MessageText);
            await db.WorkShifts.ExecuteUpdateAsync(x => x.SetProperty(r => r.DeletedAt, DateTimeOffset.UtcNow));
            await Assert.ThrowsAsync<PostgresException>(() => db.Database.GetService<IMigrator>().MigrateAsync(BeforeShifts));
            await db.WorkShifts.ExecuteDeleteAsync();
            await db.Database.GetService<IMigrator>().MigrateAsync(BeforeShifts); Assert.Equal(BeforeShifts, (await db.Database.GetAppliedMigrationsAsync()).Last());
            await db.Database.GetService<IMigrator>().MigrateAsync(); Assert.Equal(0, await db.WorkShifts.CountAsync());
        }
    }
}

/// <summary>ADR 0091 slice 1: the shift rules, storage, the 14-day removal, routes, export and erasure.</summary>
public sealed class ShiftTests
{
    private const string Routes = "/api/shifts", Owner = WorkShifts.OwnerScope, London = "Europe/London";
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 3, 0, 0, TimeSpan.Zero);
    internal static ShiftInput Input(DateTime start, double hours, string place = "Camden Road") => new(start, start.AddHours(hours), place, London);
    private static ShiftInput Between(DateTime start, DateTime end, string? place = "Camden Road") => new(start, end, place, London);
    internal static WorkShift New(DateTime start, double hours = 8, Guid? request = null) =>
        WorkShifts.Create(Guid.NewGuid(), request ?? Guid.NewGuid(), WorkShifts.Normalise(Input(start, hours)), Now);
    private static async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

    [Fact]
    public async Task Shifts_in_memory()
    {
        using var host = new JarvisApiFactory();
        await Exercise(host.Services); await Store(host.Services);
    }

    /// <summary>The owner's shifts through the service with a set clock. Leaves nothing live behind.</summary>
    internal static async Task Exercise(IServiceProvider services)
    {
        var clock = new ForgeClock { Now = Now }; var shifts = new ShiftService(services.GetRequiredService<ICoreTransaction>(), clock);

        // The screenshot's Monday shift. A repeat changes nothing; the same request id with other input is refused.
        var request = new CreateShiftRequest(Guid.NewGuid(), Between(new(2026, 12, 21, 15, 30, 0), new(2026, 12, 21, 23, 59, 0), " Camden Road "));
        var monday = await shifts.CreateAsync(request, default);
        Assert.Equal(("Camden Road", 509, new DateTimeOffset(2026, 12, 21, 15, 30, 0, TimeSpan.Zero), new DateTime(2026, 12, 21, 23, 59, 0), "typed", 1),
            (monday.Place, monday.Minutes, monday.StartsAt, monday.LocalEnd, monday.Source, monday.Revision));
        Assert.Equal((monday.Id, 1), (await shifts.CreateAsync(request, default)) is var again ? (again.Id, again.Revision) : default);
        Assert.Equal(409, await Status(() => shifts.CreateAsync(request with { Shift = request.Shift with { Place = "Elsewhere" } }, default)));

        // An overlap is refused without naming the place; a shift that starts as another ends is fine. An end earlier in the day is the next day.
        var clash = await Assert.ThrowsAsync<DomainException>(() => shifts.CreateAsync(new(Guid.NewGuid(), Input(new(2026, 12, 21, 23, 0, 0), 8)), default));
        Assert.Equal(409, clash.StatusCode); Assert.DoesNotContain("Camden", clash.Message);
        var night = await shifts.CreateAsync(new(Guid.NewGuid(), Between(new(2026, 12, 22, 22, 0, 0), new(2026, 12, 22, 6, 0, 0), null)), default);
        Assert.Equal((480, new DateTime(2026, 12, 23, 6, 0, 0), ""), (night.Minutes, night.LocalEnd, night.Place));
        var touching = await shifts.CreateAsync(new(Guid.NewGuid(), Between(new(2026, 12, 21, 23, 59, 0), new(2026, 12, 22, 2, 0, 0))), default);

        // Edits name the revision; an edit into another shift is refused.
        var moved = await shifts.UpdateAsync(night.Id, new(1, Input(new(2026, 12, 23, 13, 0, 0), 9, "Camden Road")), default);
        Assert.Equal((2, 540, "Camden Road"), (moved.Revision, moved.Minutes, moved.Place));
        Assert.Equal(409, await Status(() => shifts.UpdateAsync(night.Id, new(1, Input(new(2026, 12, 23, 14, 0, 0), 2)), default)));
        Assert.Equal(409, await Status(() => shifts.UpdateAsync(touching.Id, new(1, Input(new(2026, 12, 21, 23, 0, 0), 2)), default)));
        Assert.Equal([monday.Id, touching.Id, night.Id], (await shifts.ListAsync(default)).Select(s => s.Id));

        // Deleting keeps no place and frees the time; a repeat delete does nothing, and the old request stays used.
        Assert.Equal(409, await Status(() => shifts.DeleteAsync(touching.Id, 2, default)));
        await shifts.DeleteAsync(touching.Id, 1, default); await shifts.DeleteAsync(touching.Id, 1, default);
        Assert.Equal(404, await Status(() => shifts.GetAsync(touching.Id, default))); Assert.Equal(404, await Status(() => shifts.GetAsync(Guid.NewGuid(), default)));
        Assert.Equal(404, await Status(() => shifts.UpdateAsync(touching.Id, new(2, Input(new(2026, 12, 22, 0, 0, 0), 1)), default)));
        var tx = services.GetRequiredService<ICoreTransaction>();
        var tombstone = (await tx.ExecuteAsync(w => w.ReadShiftAsync(Owner, touching.Id)))!; Assert.Equal(("", true), (tombstone.Place, tombstone.DeletedAt is not null));
        await shifts.CreateAsync(new(Guid.NewGuid(), Between(new(2026, 12, 21, 23, 59, 0), new(2026, 12, 22, 1, 0, 0))), default);

        // A past shift can be added up to 14 days after it ended. Each row goes 14 days after its shift ends, deleted or not, and nothing
        // reads it before then; a late repeat of its request is then refused rather than bringing it back.
        Assert.Equal(400, await Status(() => shifts.CreateAsync(new(Guid.NewGuid(), Input(new(2026, 12, 3, 19, 0, 0), 8)), default)));
        var past = await shifts.CreateAsync(new(Guid.NewGuid(), Input(new(2026, 12, 4, 19, 0, 0), 8)), default);
        clock.Now = monday.EndsAt + WorkShifts.Kept - TimeSpan.FromTicks(1);
        Assert.Contains(monday.Id, (await shifts.ListAsync(default)).Select(s => s.Id)); Assert.DoesNotContain(past.Id, (await shifts.ListAsync(default)).Select(s => s.Id));
        Assert.Null(await tx.ExecuteAsync(w => w.ReadShiftAsync(Owner, past.Id)));
        clock.Now = monday.EndsAt + WorkShifts.Kept;
        Assert.Equal(404, await Status(() => shifts.GetAsync(monday.Id, default)));   // a refused read rolls back its removal; a list keeps it
        Assert.NotNull(await tx.ExecuteAsync(w => w.ReadShiftAsync(Owner, monday.Id))); Assert.DoesNotContain(monday.Id, (await shifts.ListAsync(default)).Select(s => s.Id));
        Assert.Null(await tx.ExecuteAsync(w => w.ReadShiftByRequestAsync(Owner, request.RequestId)));
        Assert.Equal(400, await Status(() => shifts.CreateAsync(request, default)));
        foreach (var s in await shifts.ListAsync(default)) await shifts.DeleteAsync(s.Id, s.Revision, default);
        Assert.Empty(await shifts.ListAsync(default));
    }

    [Fact]
    public async Task An_edited_shift_keeps_its_original_request_used_in_memory()
    {
        using var host = new JarvisApiFactory();
        await EditedRequest(host.Services);
    }

    /// <summary>
    /// Review E406-1: an edit can move a shift's end into the past, so its row goes early. The original create request must still be
    /// refused for as long as its own input could be accepted, and a fresh request for the same time still works.
    /// </summary>
    internal static async Task EditedRequest(IServiceProvider services)
    {
        var clock = new ForgeClock { Now = Now }; var shifts = new ShiftService(services.GetRequiredService<ICoreTransaction>(), clock);
        var tx = services.GetRequiredService<ICoreTransaction>();
        foreach (var deleteAfterEdit in new[] { false, true })
        {
            clock.Now = Now;
            var original = new CreateShiftRequest(Guid.NewGuid(), Input(new(2026, 12, 30, 9, 0, 0), 8));
            var made = await shifts.CreateAsync(original, default);
            var edited = await shifts.UpdateAsync(made.Id, new(1, Input(new(2026, 12, 5, 9, 0, 0), 8)), default);
            if (deleteAfterEdit) await shifts.DeleteAsync(made.Id, edited.Revision, default);

            // 14 days after the edited end: a normal read hides the row, and the original request still can't bring it back.
            clock.Now = new(2026, 12, 20, 3, 0, 0, TimeSpan.Zero);
            Assert.DoesNotContain(made.Id, (await shifts.ListAsync(default)).Select(s => s.Id));
            Assert.Equal(404, await Status(() => shifts.GetAsync(made.Id, default)));
            Assert.Equal(409, await Status(() => shifts.CreateAsync(original, default)));
            Assert.Empty(await shifts.ListAsync(default));
            var kept = await tx.ExecuteAsync(w => w.ReadShiftAsync(Owner, made.Id));
            Assert.Equal(("", true), (kept!.Place, kept.DeletedAt is not null));            // no place is kept with it

            // A fresh request for the same time works.
            var fresh = await shifts.CreateAsync(new(Guid.NewGuid(), original.Shift), default);
            await shifts.DeleteAsync(fresh.Id, fresh.Revision, default);

            // Once the original input could no longer be accepted, the row and its request go too.
            clock.Now = new DateTimeOffset(2026, 12, 30, 17, 0, 0, TimeSpan.Zero) + WorkShifts.Kept;
            Assert.Empty(await shifts.ListAsync(default));
            Assert.Null(await tx.ExecuteAsync(w => w.ReadShiftByRequestAsync(Owner, original.RequestId)));
            Assert.Equal(400, await Status(() => shifts.CreateAsync(original, default)));
        }
    }

    /// <summary>The storage rules both stores share, then export and full erasure.</summary>
    internal static async Task Store(IServiceProvider services)
    {
        var tx = services.GetRequiredService<ICoreTransaction>();
        Task<T> Do<T>(Func<ICoreTransactionWrites, Task<T>> f) => tx.ExecuteAsync(f);
        Task Save(WorkShift s, DateTimeOffset? at = null) => Do(async w => { await w.SaveShiftAsync(s, at ?? Now); return 0; });
        var day = new DateTime(2027, 1, 4, 9, 0, 0);

        await Do(w => w.PruneShiftsAsync(Owner, DateTimeOffset.MaxValue));                      // start empty: the exercise leaves deleted rows
        var first = New(day); await Save(first);
        Assert.Equal(409, await Status(() => Save(New(day.AddDays(1), request: first.RequestId)))); Assert.Equal(409, await Status(() => Save(first)));
        Assert.Equal(409, await Status(() => Save(first with { Revision = 3 }))); Assert.Equal(409, await Status(() => Save(New(day.AddHours(7)))));

        // A failure after a staged save writes nothing, and a staged prune comes back with it.
        var staged = New(day.AddDays(1));
        var seen = await Assert.ThrowsAsync<InvalidOperationException>(() => Do<int>(async w =>
        {
            await w.SaveShiftAsync(staged, Now); var pruned = await w.PruneShiftsAsync(Owner, first.EndsAt);
            throw new InvalidOperationException($"{(await w.ReadShiftAsync(Owner, staged.Id))?.Minutes}:{pruned}:{(await w.ListShiftsAsync(Owner)).Count}");
        }));
        Assert.Equal("480:1:1", seen.Message); Assert.Null(await Do(w => w.ReadShiftAsync(Owner, staged.Id))); Assert.NotNull(await Do(w => w.ReadShiftAsync(Owner, first.Id)));

        // Sixty shifts to come. A shift that has ended doesn't count, and an ended one can still be saved when the sixty are full.
        await Do(async w => { for (var i = 1; i < ShiftLimits.FutureShifts; i++) await w.SaveShiftAsync(New(day.AddDays(i)), Now); return 0; });
        Assert.Equal(409, await Status(() => Save(New(day.AddDays(ShiftLimits.FutureShifts)))));
        var ended = WorkShifts.Create(Guid.NewGuid(), Guid.NewGuid(), WorkShifts.Normalise(Input(new(2026, 12, 17, 9, 0, 0), 8)), Now); await Save(ended);
        Assert.Equal(204, await Do(async w =>
        {
            await w.SaveShiftAsync(WorkShifts.Deleted((await w.ReadShiftAsync(Owner, first.Id))!, Now), Now);
            await w.SaveShiftAsync(New(day.AddDays(ShiftLimits.FutureShifts)), Now); return 204;
        }));
        Assert.Equal(ShiftLimits.FutureShifts + 1, (await Do(w => w.ListShiftsAsync(Owner))).Count);

        var privacy = services.GetRequiredService<IPrivacyStore>();
        var exported = (await privacy.ExportAsync(DateTimeOffset.UtcNow)).WorkShifts!;
        Assert.Equal(ShiftLimits.FutureShifts + 1, exported.Count); Assert.DoesNotContain(exported, s => s.Id == first.Id);
        var status = await privacy.StatusAsync();
        await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        Assert.Null((await privacy.ExportAsync(DateTimeOffset.UtcNow)).WorkShifts);
    }

    [Fact]
    public void Clock_changes_give_the_real_length_and_a_skipped_time_is_refused()
    {
        // 25 October 2026: the clocks go back, so a 22:00 to 06:00 night is nine hours. 01:30 happens twice; the first is meant.
        var autumn = WorkShifts.Normalise(Between(new(2026, 10, 24, 22, 0, 0), new(2026, 10, 25, 6, 0, 0)));
        Assert.Equal((540, new DateTimeOffset(2026, 10, 24, 21, 0, 0, TimeSpan.Zero)), (autumn.Minutes, autumn.StartsAt));
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero), WorkShifts.Normalise(Input(new(2026, 10, 25, 1, 30, 0), 2)).StartsAt);
        // 28 March 2027: the clocks go forward, so the same night is seven hours, and 01:30 doesn't exist.
        var spring = WorkShifts.Normalise(Between(new(2027, 3, 27, 22, 0, 0), new(2027, 3, 28, 6, 0, 0)));
        Assert.Equal((420, new DateTimeOffset(2027, 3, 28, 5, 0, 0, TimeSpan.Zero)), (spring.Minutes, spring.EndsAt));
        Assert.Equal(400, Assert.Throws<DomainException>(() => WorkShifts.Normalise(Input(new(2027, 3, 28, 1, 30, 0), 2))).StatusCode);
        Assert.Equal(400, Assert.Throws<DomainException>(() => WorkShifts.Normalise(Between(new(2027, 3, 27, 23, 0, 0), new(2027, 3, 28, 1, 30, 0)))).StatusCode);
        // The view's local end follows the real length.
        var shift = WorkShifts.Create(Guid.NewGuid(), Guid.NewGuid(), spring, new(2027, 3, 1, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(new DateTime(2027, 3, 28, 6, 0, 0), WorkShifts.View(shift).LocalEnd);
    }

    [Fact]
    public void The_limits_hold_at_and_just_past_each_boundary()
    {
        var start = new DateTime(2027, 1, 4, 6, 0, 0);
        var ok = WorkShifts.Normalise(new(start, start.AddHours(16), new string('p', 80), London, " Screenshot "));
        Assert.Equal((960, 80, "screenshot"), (ok.Minutes, ok.Place.Length, ok.Source));
        Assert.Equal(1, WorkShifts.Normalise(Between(start, start.AddMinutes(1))).Minutes);
        Assert.Equal("", WorkShifts.Normalise(Between(start, start.AddHours(1), "  ")).Place);
        foreach (var bad in new ShiftInput?[]
        {
            null, Between(start, start.AddHours(16).AddMinutes(1)), Between(start, start.AddDays(-1)), Between(start, start.AddDays(1)),
            Between(start.AddSeconds(30), start.AddHours(1)), Between(start, start.AddHours(1).AddSeconds(1)),
            Input(start, 8, new string('p', 81)), Input(start, 8, "line\nbreak"), Input(start, 8) with { TimeZone = "Not/AZone" },
            Input(start, 8) with { TimeZone = "" }, Input(start, 8) with { Source = "guessed" }, Input(start, 8) with { Source = null! },
            Input(new(1999, 12, 31, 9, 0, 0), 8),
        }) Assert.Equal(400, Assert.Throws<DomainException>(() => WorkShifts.Normalise(bad)).StatusCode);
    }

    [Fact]
    public async Task The_owner_adds_edits_and_deletes_a_shift()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient(); using var anonymous = host.CreateClient();
        async Task<HttpStatusCode> Code(Task<HttpResponseMessage> call) { using var r = await call; return r.StatusCode; }
        async Task<ShiftView> Ok(Task<HttpResponseMessage> call)
        {
            using var r = await call; Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
            return (await r.Content.ReadFromJsonAsync<ShiftView>(LifeScenarioTests.Json))!;
        }
        var start = DateTime.UtcNow.Date.AddDays(30).AddHours(15).AddMinutes(30);
        var create = new CreateShiftRequest(Guid.NewGuid(), Input(start, 8));
        Assert.Equal(HttpStatusCode.Unauthorized, await Code(anonymous.GetAsync(Routes)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Code(anonymous.PostAsJsonAsync(Routes, create, LifeScenarioTests.Json)));

        var made = await Ok(owner.PostAsJsonAsync(Routes, create, LifeScenarioTests.Json));
        Assert.Equal((start, 480, "Camden Road", 1), (made.LocalStart, made.Minutes, made.Place, made.Revision));
        Assert.Equal(made.Id, (await Ok(owner.PostAsJsonAsync(Routes, create, LifeScenarioTests.Json))).Id);
        Assert.Equal(HttpStatusCode.BadRequest, await Code(owner.PostAsJsonAsync(Routes, create with { RequestId = Guid.Empty }, LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.BadRequest, await Code(owner.PostAsJsonAsync(Routes, new CreateShiftRequest(Guid.NewGuid(), Input(start, 17)), LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.Conflict, await Code(owner.PostAsJsonAsync(Routes, new CreateShiftRequest(Guid.NewGuid(), Input(start.AddHours(1), 2)), LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Code(anonymous.GetAsync($"{Routes}/{made.Id}")));
        Assert.Equal(made.Id, Assert.Single((await owner.GetFromJsonAsync<ShiftView[]>(Routes, LifeScenarioTests.Json))!).Id);
        var edited = await Ok(owner.PutAsJsonAsync($"{Routes}/{made.Id}", new UpdateShiftRequest(1, Input(start, 9, "Training")), LifeScenarioTests.Json));
        Assert.Equal(("Training", 540, 2), (edited.Place, edited.Minutes, edited.Revision));
        Assert.Equal(HttpStatusCode.Conflict, await Code(owner.PutAsJsonAsync($"{Routes}/{made.Id}", new UpdateShiftRequest(1, Input(start, 9)), LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Code(anonymous.DeleteAsync($"{Routes}/{made.Id}?expectedRevision=2")));
        Assert.Equal(HttpStatusCode.Conflict, await Code(owner.DeleteAsync($"{Routes}/{made.Id}?expectedRevision=1")));
        Assert.Equal(HttpStatusCode.NoContent, await Code(owner.DeleteAsync($"{Routes}/{made.Id}?expectedRevision=2")));
        Assert.Equal(HttpStatusCode.NotFound, await Code(owner.GetAsync($"{Routes}/{made.Id}")));
        Assert.Equal(HttpStatusCode.Conflict, await Code(owner.PostAsJsonAsync(Routes, create, LifeScenarioTests.Json)));
    }

    // ADR 0091: a shift never acts. The service takes only storage and a clock, and no part of a shift could hold an action.
    [Fact]
    public void A_shift_has_no_way_to_act()
    {
        Assert.Equal([typeof(ICoreTransaction), typeof(TimeProvider)], Assert.Single(typeof(ShiftService).GetConstructors()).GetParameters().Select(p => p.ParameterType));
        Assert.Equal(["CreatedAt", "DeletedAt", "EndsAt", "Id", "LatestEndsAt", "LocalStart", "Minutes", "OwnerScope", "Place", "RequestId", "Revision", "Source", "StartsAt", "TimeZone", "UpdatedAt"],
            typeof(WorkShift).GetProperties().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
    }
}
