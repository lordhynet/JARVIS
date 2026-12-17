using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Career;
using Jarvis.Orchestrator.Runtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Jarvis.Tests;

// ADR 0090 slice 1 on PostgreSQL: the shared rules, a table that already has rows, a new host, and going down.
public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Interview_dates_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString, manualAgents: true);
        await JobApplicationInterviewDateTests.Exercise(host.Services);
    }

    [PostgresFact]
    public async Task The_interview_date_migration_keeps_existing_applications_and_never_drops_a_date()
    {
        const string before = "20261217043629_HouseholdRoutines";
        await using var database = await TestDatabase.CreateAsync();
        var old = JobApplicationStorageTests.New("Saved before the upgrade");
        await using (var db = SchemaContext(database.ConnectionString))
        {
            await db.Database.GetService<IMigrator>().MigrateAsync(before);
            var history = JsonSerializer.Serialize(old.History);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "JobApplications" ("OwnerScope", "Id", "RequestId", "GoalId", "Company", "Role", "Status", "HistoryJson", "CreatedAt", "UpdatedAt", "Revision")
                VALUES ({old.OwnerScope}, {old.Id}, {old.RequestId}, {old.GoalId}, {old.Company}, {old.Role}, {old.Status}, {history}, {old.CreatedAt}, {old.UpdatedAt}, {old.Revision})
                """);
            await db.Database.GetService<IMigrator>().MigrateAsync();
        }
        DateOnly date;
        using (var host = new PostgresApiFactory(database.ConnectionString, manualAgents: true))
        {
            var service = host.Services.GetRequiredService<JobApplicationService>();
            var kept = await service.GetAsync(old.Id, default);
            Assert.Equal((old.Company, old.Revision, (DateOnly?)null), (kept.Company, kept.Revision, kept.InterviewOn));
            date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(5);
            await service.SetInterviewDateAsync(old.Id, new(old.Revision, date), default);
        }
        using (var again = new PostgresApiFactory(database.ConnectionString, manualAgents: true))
        {
            var service = again.Services.GetRequiredService<JobApplicationService>();
            Assert.Equal(date, (await service.GetAsync(old.Id, default)).InterviewOn);
            await using (var db = SchemaContext(database.ConnectionString))
            {
                var refused = await Assert.ThrowsAsync<PostgresException>(() => db.Database.GetService<IMigrator>().MigrateAsync(before));
                Assert.Contains("interview dates", refused.MessageText);
            }
            Assert.Equal(date, (await service.GetAsync(old.Id, default)).InterviewOn);
            await service.SetInterviewDateAsync(old.Id, new(old.Revision + 1, null), default);
        }
        await using (var db = SchemaContext(database.ConnectionString))
        {
            await db.Database.GetService<IMigrator>().MigrateAsync(before);
            Assert.Equal(before, (await db.Database.GetAppliedMigrationsAsync()).Last());
            await db.Database.GetService<IMigrator>().MigrateAsync();
            Assert.Equal((old.Company, (DateOnly?)null), await db.JobApplications.Select(x => new ValueTuple<string, DateOnly?>(x.Company, x.InterviewOn)).SingleAsync());
        }
    }
}

// ADR 0090 slice 1: the next interview date on a job application. Its own route and revision; an ordinary edit or move keeps it.
public sealed class JobApplicationInterviewDateTests
{
    private const string Apps = "/api/career/applications";
    private static async Task<int> Refused(Func<Task> act) => (await Assert.ThrowsAsync<DomainException>(act)).StatusCode;

    [Fact]
    public async Task Interview_dates_in_memory()
    {
        using var host = new JarvisApiFactory();
        await Exercise(host.Services);
    }

    internal static async Task Exercise(IServiceProvider services)
    {
        var store = services.GetRequiredService<IRuntimeStore>(); var goal = Guid.NewGuid();
        var clock = new ForgeClock { Now = DateTimeOffset.Parse("2026-12-17T23:30Z") }; var now = clock.Now;
        await store.UpdateAsync(s =>
        {
            s.Goals[goal] = new(goal, 1, "Goal", "Brief", JobApplicationService.CareerWorkflow, false, now.AddDays(1), now.AddDays(30), "Paused", now, now); return 0;
        });
        Task Zone(string zone) => store.UpdateAsync(s => { s.AgentControls = s.AgentControls with { TimeZone = zone }; return 0; });
        var service = new JobApplicationService(services.GetRequiredService<ICoreTransaction>(), clock);
        Task<JobApplication> Set(JobApplication a, string? date) => service.SetInterviewDateAsync(a.Id, new(a.Revision, date is null ? null : DateOnly.Parse(date)), default);

        await Zone("Europe/London");
        var request = new CreateJobApplicationRequest(Guid.NewGuid(), goal, "Acme", "Engineer", Notes: "Keep me", NextFollowUp: new(2026, 12, 20));
        var a = await service.CreateAsync(request, default);
        Assert.Null(a.InterviewOn); Assert.Equal(a.Id, (await service.CreateAsync(request, default)).Id);

        // From today to 365 days ahead; a refused date changes nothing.
        Assert.Equal(400, await Refused(() => Set(a, "2026-12-16")));
        Assert.Equal(400, await Refused(() => Set(a, "2027-12-18")));
        Assert.Equal((1, (DateOnly?)null), ((await service.GetAsync(a.Id, default)).Revision, (await service.GetAsync(a.Id, default)).InterviewOn));
        a = await Set(a, "2026-12-17"); Assert.Equal((2, new DateOnly(2026, 12, 17)), (a.Revision, a.InterviewOn!.Value));
        a = await Set(a, "2027-12-17");
        Assert.Equal(("Keep me", new DateOnly(2026, 12, 20), "interested"), (a.Notes, a.NextFollowUp!.Value, a.Status));

        // "Today" is the owner's: at 23:30 UTC it is already the 18th in Auckland, and still the 17th in Pago Pago.
        await Zone("Pacific/Auckland"); Assert.Equal(400, await Refused(() => Set(a, "2026-12-17")));
        Assert.Equal(400, await Refused(() => Set(a, "2027-12-19"))); a = await Set(a, "2027-12-18"); a = await Set(a, "2026-12-18");
        await Zone("Pacific/Pago_Pago"); a = await Set(a, "2026-12-17");
        // The night the clocks go forward in London: 23:30 UTC is already the next day.
        await Zone("Europe/London"); clock.Now = DateTimeOffset.Parse("2027-03-28T23:30Z");
        Assert.Equal(400, await Refused(() => Set(a, "2027-03-28"))); a = await Set(a, "2027-03-29");

        // The wrong revision, and an unknown application.
        Assert.Equal(409, await Refused(() => service.SetInterviewDateAsync(a.Id, new(a.Revision - 1, null), default)));
        Assert.Equal(409, await Refused(() => service.SetInterviewDateAsync(a.Id, new(a.Revision - 1, new(2027, 4, 1)), default)));
        Assert.Equal(404, await Refused(() => service.SetInterviewDateAsync(Guid.NewGuid(), new(1, null), default)));

        // An edit and a move keep the date, also once it has passed; an edit from before it was set is refused.
        Assert.Equal(409, await Refused(() => service.UpdateAsync(a.Id, new(1, "Old page", "Engineer"), default)));
        clock.Now = clock.Now.AddDays(10);
        a = await service.UpdateAsync(a.Id, new(a.Revision, "Acme Ltd", "Engineer"), default);
        Assert.Equal(("Acme Ltd", new DateOnly(2027, 3, 29)), (a.Company, a.InterviewOn!.Value));
        a = await service.MoveAsync(a.Id, new(a.Revision, "interviewing"), default); Assert.Equal(new DateOnly(2027, 3, 29), a.InterviewOn);
        Assert.Equal(409, await Refused(() => service.CreateAsync(request, default)));                        // changed since it was created

        // A closed application keeps its date, can't get a new one, and can be cleared. Clearing doesn't reopen it.
        a = await service.MoveAsync(a.Id, new(a.Revision, "rejected"), default); Assert.NotNull(a.InterviewOn);
        Assert.Equal(409, await Refused(() => Set(a, "2027-04-20")));
        a = await Set(a, null); Assert.Equal((null, "rejected"), (a.InterviewOn, a.Status));

        // Two changes from one revision: one is saved.
        var second = await service.CreateAsync(new(Guid.NewGuid(), goal, "Globex", "Engineer"), default);
        async Task<bool> Try(string date) { try { await Set(second, date); return true; } catch (DomainException e) when (e.StatusCode == 409) { return false; } }
        var saved = await Task.WhenAll(Try("2027-05-01"), Try("2027-05-02")); Assert.Single(saved, x => x);
        second = await service.GetAsync(second.Id, default);
        Assert.Equal((2, saved[0] ? new DateOnly(2027, 5, 1) : new DateOnly(2027, 5, 2)), (second.Revision, second.InterviewOn!.Value));

        // Export holds the date; a deleted application can't be changed; full erasure removes it.
        var privacy = services.GetRequiredService<IPrivacyStore>();
        Assert.Equal(second.InterviewOn, (await privacy.ExportAsync(DateTimeOffset.UtcNow)).JobApplications!.Single(x => x.Id == second.Id).InterviewOn);
        await service.DeleteAsync(second.Id, second.Revision, default);
        Assert.Equal(404, await Refused(() => service.SetInterviewDateAsync(second.Id, new(second.Revision + 1, null), default)));
        var status = await privacy.StatusAsync();
        await privacy.EraseAsync(new(Guid.NewGuid(), status.Revision, PrivacyData.ErasePhrase), new string('a', 64), DateTimeOffset.UtcNow);
        Assert.Null((await privacy.ExportAsync(DateTimeOffset.UtcNow)).JobApplications);
    }

    [Fact]
    public async Task The_route_is_for_the_owner_and_an_application_without_a_date_looks_as_before()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient(); using var anonymous = host.CreateClient();
        var now = DateTimeOffset.UtcNow; var goal = Guid.NewGuid();
        await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s =>
        {
            s.Goals[goal] = new(goal, 1, "Goal", "Brief", JobApplicationService.CareerWorkflow, false, now.AddDays(1), now.AddDays(30), "Paused", now, now); return 0;
        });
        var a = await LifeScenarioTests.Post<JobApplication>(owner, Apps, new CreateJobApplicationRequest(Guid.NewGuid(), goal, "Acme", "Engineer"));
        var route = $"{Apps}/{a.Id}/interview-date"; var date = DateOnly.FromDateTime(now.UtcDateTime).AddDays(3);
        Assert.DoesNotContain("interviewOn", await owner.GetStringAsync(Apps), StringComparison.OrdinalIgnoreCase);
        using (var refused = await anonymous.PostAsJsonAsync(route, new SetInterviewDateRequest(1, date), LifeScenarioTests.Json)) Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal(date, (await LifeScenarioTests.Post<JobApplication>(owner, route, new SetInterviewDateRequest(1, date))).InterviewOn);
        Assert.Contains($"\"interviewOn\":\"{date:yyyy-MM-dd}\"", await owner.GetStringAsync(Apps));
        Assert.Null((await LifeScenarioTests.Post<JobApplication>(owner, route, new SetInterviewDateRequest(2, null))).InterviewOn);
        Assert.DoesNotContain("interviewOn", await owner.GetStringAsync(Apps), StringComparison.OrdinalIgnoreCase);
    }
}
