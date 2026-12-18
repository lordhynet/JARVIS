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

// ADR 0091 slice 2 on PostgreSQL: the shared exercise, and the rollback rule.
public sealed partial class PostgresSessionTests
{
    private const string BeforeWorkoutPreferences = "20261218025726_WorkShifts";

    [PostgresFact]
    public async Task Workout_preferences_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using (var host = new PostgresApiFactory(database.ConnectionString, manualAgents: true))
            await WorkoutPreferenceTests.Exercise(host.Services);
        await using var db = SchemaContext(database.ConnectionString);
        Assert.Equal(0, await db.WorkoutPreferences.CountAsync()); // the exercise ends by erasing
        var row = new Jarvis.Persistence.WorkoutPreferenceRow();
        row.Apply(new(WorkShifts.OwnerScope, WorkoutPlanner.Defaults("Europe/London", new(2027, 1, 4)), 1, DateTimeOffset.UnixEpoch));
        db.WorkoutPreferences.Add(row); await db.SaveChangesAsync();
        Assert.Equal(12, (await db.WorkoutPreferences.AsNoTracking().SingleAsync()).Contract().Preferences.Activities[0].WeeklyTarget);
        Assert.Contains("WorkoutPreferences", (await Assert.ThrowsAsync<PostgresException>(() =>
            db.Database.GetService<IMigrator>().MigrateAsync(BeforeWorkoutPreferences))).MessageText);
        await db.WorkoutPreferences.ExecuteDeleteAsync();
        await db.Database.GetService<IMigrator>().MigrateAsync(BeforeWorkoutPreferences);
        Assert.Equal(BeforeWorkoutPreferences, (await db.Database.GetAppliedMigrationsAsync()).Last());
        await db.Database.GetService<IMigrator>().MigrateAsync(); Assert.Equal(0, await db.WorkoutPreferences.CountAsync());
    }
}

/// <summary>ADR 0091 slice 2: stored training preferences, the plan read, routes, export and erasure.</summary>
public sealed class WorkoutPreferenceTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 4, 0, 0, 0, TimeSpan.Zero);
    private static async Task<int> Status(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

    [Fact]
    public async Task Workout_preferences_in_memory()
    {
        using var host = new JarvisApiFactory();
        await Exercise(host.Services);
    }

    internal static async Task Exercise(IServiceProvider services)
    {
        var clock = new ForgeClock { Now = Now };
        var tx = services.GetRequiredService<ICoreTransaction>();
        var service = new WorkoutService(tx, clock);
        var shifts = new ShiftService(tx, clock);

        // Nothing stored: the owner's answered defaults at revision 0.
        var start = await service.GetPreferencesAsync(default);
        Assert.Equal((0, (DateTimeOffset?)null, "Gym", 70, "hard", 2), (start.Revision, start.UpdatedAt, start.Preferences.Activities[0].Name,
            start.Preferences.Activities[0].Minutes, start.Preferences.Activities[0].Intensity, start.Preferences.SessionsPerDay));

        // Saving names the revision; the same save again returns it unchanged; a stale one is refused; bad values are a 400.
        var wanted = start.Preferences with { RestDaysPerWeek = 0, MaxSetsPerDay = 0, ArrangedSlots = [new("tennis", new(2027, 1, 7, 14, 0, 0))] };
        var saved = await service.SavePreferencesAsync(new(0, wanted), default);
        Assert.Equal((1, (DateTimeOffset?)Now, "Tennis"), (saved.Revision, saved.UpdatedAt, saved.Preferences.ArrangedSlots[0].Activity));
        clock.Now = Now.AddMinutes(1);
        Assert.Equal((1, (DateTimeOffset?)Now), (await service.SavePreferencesAsync(new(0, wanted), default)) is var again ? (again.Revision, again.UpdatedAt) : default);
        Assert.Equal(409, await Status(() => service.SavePreferencesAsync(new(0, wanted with { SessionsPerDay = 1 }), default)));
        Assert.Equal(409, await Status(() => service.SavePreferencesAsync(new(2, wanted), default)));
        Assert.Equal(400, await Status(() => service.SavePreferencesAsync(new(1, wanted with { SessionsPerDay = 9 }), default)));
        Assert.Equal(1, (await service.GetPreferencesAsync(default)).Revision);

        // A failure after a staged save writes nothing.
        await Assert.ThrowsAsync<InvalidOperationException>(() => tx.ExecuteAsync<int>(async w =>
        {
            await w.SaveWorkoutPreferencesAsync(new(WorkShifts.OwnerScope, wanted, 2, Now));
            throw new InvalidOperationException((await w.ReadWorkoutPreferencesAsync(WorkShifts.OwnerScope))!.Revision.ToString());
        }));
        Assert.Equal(1, (await service.GetPreferencesAsync(default)).Revision);

        // The plan comes from the stored preferences and the live shifts, from today in the owner's zone.
        var shift = await shifts.CreateAsync(new(Guid.NewGuid(), new(new(2027, 1, 5, 15, 30, 0), new(2027, 1, 5, 23, 59, 0), "Camden Road", "Europe/London")), default);
        var plan = await service.PlanAsync(null, null, default);
        Assert.Equal((7, new DateOnly(2027, 1, 4)), (plan.Days.Count, plan.Days[0].Date));
        Assert.Contains(plan.Days[1].Items, i => i.Kind == "shift" && i.StartsAt == shift.StartsAt);
        Assert.Contains(plan.Days[3].Items, i => i.Activity == "Tennis");
        Assert.DoesNotContain(plan.Days.SelectMany(d => d.Items), i => i.Kind == "calisthenics");
        Assert.Equal(2, (await service.PlanAsync(new DateOnly(2027, 1, 10), 2, default)).Days.Count);
        Assert.Equal(400, await Status(() => service.PlanAsync(null, 15, default)));
        await shifts.DeleteAsync(shift.Id, shift.Revision, default);

        // Export carries the preferences; erasure removes them.
        var privacy = services.GetRequiredService<IPrivacyStore>();
        Assert.Equal(1, Assert.Single((await privacy.ExportAsync(DateTimeOffset.UtcNow)).WorkoutPreferences!).Revision);
        var status = await privacy.StatusAsync();
        await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        Assert.Null((await privacy.ExportAsync(DateTimeOffset.UtcNow)).WorkoutPreferences);
    }

    [Fact]
    public async Task The_owner_reads_and_saves_preferences_and_reads_the_plan()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient(); using var anonymous = host.CreateClient();
        async Task<HttpStatusCode> Code(Task<HttpResponseMessage> call) { using var r = await call; return r.StatusCode; }
        const string Preferences = "/api/workouts/preferences", Plan = "/api/workouts/plan";
        Assert.Equal(HttpStatusCode.Unauthorized, await Code(anonymous.GetAsync(Preferences)));
        Assert.Equal(HttpStatusCode.Unauthorized, await Code(anonymous.GetAsync(Plan)));
        var start = (await owner.GetFromJsonAsync<WorkoutPreferencesView>(Preferences, LifeScenarioTests.Json))!;
        Assert.Equal(0, start.Revision);
        Assert.Equal(HttpStatusCode.Unauthorized, await Code(anonymous.PutAsJsonAsync(Preferences, new SaveWorkoutPreferencesRequest(0, start.Preferences), LifeScenarioTests.Json)));
        using (var put = await owner.PutAsJsonAsync(Preferences, new SaveWorkoutPreferencesRequest(0, start.Preferences with { SessionsPerDay = 1 }), LifeScenarioTests.Json))
        {
            Assert.True(put.IsSuccessStatusCode, await put.Content.ReadAsStringAsync());
            Assert.Equal(1, (await put.Content.ReadFromJsonAsync<WorkoutPreferencesView>(LifeScenarioTests.Json))!.Revision);
        }
        Assert.Equal(HttpStatusCode.Conflict, await Code(owner.PutAsJsonAsync(Preferences, new SaveWorkoutPreferencesRequest(0, start.Preferences), LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.BadRequest, await Code(owner.PutAsJsonAsync(Preferences,
            new SaveWorkoutPreferencesRequest(1, start.Preferences with { TimeZone = "Not/AZone" }), LifeScenarioTests.Json)));
        var plan = (await owner.GetFromJsonAsync<WorkoutPlan>($"{Plan}?from=2030-01-07&days=3", LifeScenarioTests.Json))!;
        Assert.Equal([new DateOnly(2030, 1, 7), new(2030, 1, 8), new(2030, 1, 9)], plan.Days.Select(d => d.Date));
        Assert.All(plan.Days.Where(d => !d.Rest), d => Assert.Single(d.Items, i => i.Kind == "session"));
        Assert.Equal(HttpStatusCode.BadRequest, await Code(owner.GetAsync($"{Plan}?days=0")));
    }

    // ADR 0091: planning never acts. The service takes only storage and a clock.
    [Fact]
    public void The_planner_has_no_way_to_act() =>
        Assert.Equal([typeof(ICoreTransaction), typeof(TimeProvider)],
            Assert.Single(typeof(WorkoutService).GetConstructors()).GetParameters().Select(p => p.ParameterType));
}
