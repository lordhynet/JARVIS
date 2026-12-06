using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Career;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0057 slice 3b: the job application routes and due follow-ups, through the real API. An application needs a career goal; a create
// replays by request id; edits, moves and deletes name the revision; moves are recorded and invalid ones refused; follow-ups list open
// applications due today or earlier, by date; deleted applications disappear; other callers are refused.
public sealed class JobApplicationRouteTests
{
    private const string Apps = "/api/career/applications";

    private static async Task<(Guid Career, Guid Other)> Goals(JarvisApiFactory host)
    {
        var now = DateTimeOffset.UtcNow; var career = Guid.NewGuid(); var other = Guid.NewGuid();
        PersonalGoal Goal(Guid id, string workflow) => new(id, 1, "Goal", "Brief", workflow, false, now.AddDays(1), now.AddDays(30), "Paused", now, now);
        await host.Services.GetRequiredService<IRuntimeStore>().UpdateAsync(s =>
        {
            s.Goals[career] = Goal(career, JobApplicationService.CareerWorkflow); s.Goals[other] = Goal(other, "personal-plan"); return 0;
        });
        return (career, other);
    }
    private static async Task<HttpStatusCode> Status(Task<HttpResponseMessage> call) { using var r = await call; return r.StatusCode; }

    [Fact]
    public async Task The_owner_tracks_an_application_from_interest_to_offer()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var (career, other) = await Goals(host);
        var request = new CreateJobApplicationRequest(Guid.NewGuid(), career, " Acme ", "Backend engineer", "https://jobs.example.com/acme/1",
            Contact: "Sam Rivera", NextFollowUp: DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2));
        var created = await LifeScenarioTests.Post<JobApplication>(owner, Apps, request);
        Assert.Equal(("Acme", "interested", 1, 1), (created.Company, created.Status, created.Revision, created.History.Count));
        Assert.Equal(created.Id, (await LifeScenarioTests.Post<JobApplication>(owner, Apps, request)).Id);                       // replay
        // JAPP-1: the same request id with any other input is refused, under the same goal and starting status too.
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PostAsJsonAsync(Apps, request with { Company = "Globex" }, LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PostAsJsonAsync(Apps, request with { Role = "Staff engineer" }, LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PostAsJsonAsync(Apps, request with { Contact = null }, LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PostAsJsonAsync(Apps, request with { GoalId = other }, LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(owner.PostAsJsonAsync(Apps, request with { RequestId = Guid.NewGuid(), GoalId = other }, LifeScenarioTests.Json)));   // not a career goal
        Assert.Equal(HttpStatusCode.BadRequest, await Status(owner.PostAsJsonAsync(Apps, request with { RequestId = Guid.NewGuid(), Status = "offer" }, LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(owner.PostAsJsonAsync(Apps, request with { RequestId = Guid.NewGuid(), Contact = "sam@example.com" }, LifeScenarioTests.Json)));

        // Moves: recorded with their times; a stale revision, a backwards move and an unknown status are refused.
        var applied = await LifeScenarioTests.Post<JobApplication>(owner, $"{Apps}/{created.Id}/status", new MoveJobApplicationRequest(1, "applied"));
        Assert.Equal(("applied", 2), (applied.Status, applied.Revision)); Assert.NotNull(applied.AppliedOn);
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PostAsJsonAsync(Apps, request, LifeScenarioTests.Json)));          // changed since: no replay
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PostAsJsonAsync($"{Apps}/{created.Id}/status", new MoveJobApplicationRequest(1, "screening"), LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PostAsJsonAsync($"{Apps}/{created.Id}/status", new MoveJobApplicationRequest(2, "interested"), LifeScenarioTests.Json)));
        Assert.Equal(HttpStatusCode.BadRequest, await Status(owner.PostAsJsonAsync($"{Apps}/{created.Id}/status", new MoveJobApplicationRequest(2, "hired"), LifeScenarioTests.Json)));
        var offer = await LifeScenarioTests.Post<JobApplication>(owner, $"{Apps}/{created.Id}/status", new MoveJobApplicationRequest(2, "offer"));
        Assert.Equal(["interested", "applied", "offer"], offer.History.Select(h => h.Status).ToArray());

        // An edit changes details, not the status, at the expected revision.
        using (var edit = await owner.PutAsJsonAsync($"{Apps}/{created.Id}", new UpdateJobApplicationRequest(3, "Acme Ltd", "Senior backend engineer", Notes: "Offer call on Monday."), LifeScenarioTests.Json))
            Assert.Equal(HttpStatusCode.OK, edit.StatusCode);
        var edited = (await owner.GetFromJsonAsync<JobApplication>($"{Apps}/{created.Id}", LifeScenarioTests.Json))!;
        Assert.Equal(("Acme Ltd", "offer", 4, (string?)null), (edited.Company, edited.Status, edited.Revision, edited.Link));
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.PutAsJsonAsync($"{Apps}/{created.Id}", new UpdateJobApplicationRequest(3, "Acme", "Role"), LifeScenarioTests.Json)));

        // Listing by goal; deleting at the expected revision hides it everywhere, and a repeat delete is a no-op.
        Assert.Single((await owner.GetFromJsonAsync<JobApplication[]>($"{Apps}?goalId={career}", LifeScenarioTests.Json))!);
        Assert.Empty((await owner.GetFromJsonAsync<JobApplication[]>($"{Apps}?goalId={other}", LifeScenarioTests.Json))!);
        Assert.Equal(HttpStatusCode.Conflict, await Status(owner.DeleteAsync($"{Apps}/{created.Id}?expectedRevision=3")));
        Assert.Equal(HttpStatusCode.NoContent, await Status(owner.DeleteAsync($"{Apps}/{created.Id}?expectedRevision=4")));
        Assert.Equal(HttpStatusCode.NoContent, await Status(owner.DeleteAsync($"{Apps}/{created.Id}?expectedRevision=4")));
        Assert.Empty((await owner.GetFromJsonAsync<JobApplication[]>(Apps, LifeScenarioTests.Json))!);
        Assert.Equal(HttpStatusCode.NotFound, await Status(owner.GetAsync($"{Apps}/{created.Id}")));
        Assert.Equal(HttpStatusCode.NotFound, await Status(owner.PostAsJsonAsync(Apps, request, LifeScenarioTests.Json)));          // its replay is gone too

        using var anonymous = host.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, await Status(anonymous.GetAsync(Apps)));
    }

    [Fact]
    public async Task Follow_ups_list_open_applications_due_today_or_earlier_by_date()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var (career, _) = await Goals(host);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Europe/London")).DateTime);
        Task<JobApplication> Add(string company, int dueInDays) => LifeScenarioTests.Post<JobApplication>(owner, Apps,
            new CreateJobApplicationRequest(Guid.NewGuid(), career, company, "Engineer", NextFollowUp: today.AddDays(dueInDays)));
        var late = await Add("Late", -3); var dueToday = await Add("Today", 0); await Add("Future", 2);
        var rejected = await Add("Rejected", -5);
        await LifeScenarioTests.Post<JobApplication>(owner, $"{Apps}/{rejected.Id}/status", new MoveJobApplicationRequest(1, "rejected"));
        var deleted = await Add("Deleted", -1);
        using (await owner.DeleteAsync($"{Apps}/{deleted.Id}?expectedRevision=1")) { }
        await LifeScenarioTests.Post<JobApplication>(owner, Apps, new CreateJobApplicationRequest(Guid.NewGuid(), career, "No date", "Engineer"));

        var due = (await owner.GetFromJsonAsync<JobApplicationFollowUp[]>("/api/career/follow-ups?timeZone=Europe/London", LifeScenarioTests.Json))!;
        Assert.Equal([late.Id, dueToday.Id], due.Select(x => x.Application.Id).ToArray());
        Assert.Equal([3, 0], due.Select(x => x.DaysOverdue).ToArray());
    }
}
