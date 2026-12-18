using System.Net;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Career;
using Jarvis.Orchestrator.Cqrs;
using Jarvis.Orchestrator.Cqrs.Stories;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

public sealed partial class PostgresSessionTests
{
    [PostgresFact]
    public async Task Interview_preparation_on_postgres()
    {
        await using var database = await TestDatabase.CreateAsync();
        using var host = new PostgresApiFactory(database.ConnectionString, manualAgents: true);
        await InterviewPreparationTests.Exercise(host.Services);
    }
}

// ADR 0090 slice 2: the nearest interview in the window, and the stories the readiness checklist doesn't pass.
public sealed class InterviewPreparationTests
{
    private const string Route = "/api/career/interview-preparation", Long = "I chose this because the alternative cost more.";

    [Fact]
    public async Task Interview_preparation_in_memory()
    {
        using var host = new JarvisApiFactory();
        await Exercise(host.Services);
    }

    // Two checks short: 72% with no quote. One short: 83% (usable) with no quote, 89% (interview-ready) with one.
    private static StoryContent Content(string title, int missing) => new(title, "Acme", "Ledger", Context: missing > 1 ? "" : Long, PersonalOwnership: Long,
        TechnicalDecisions: Long, TradeOffs: Long, FailureModes: Long, Result: Long, Metrics: "not measured", ChangeToday: missing > 0 ? "" : Long);

    internal static async Task Exercise(IServiceProvider services)
    {
        var store = services.GetRequiredService<IRuntimeStore>(); var goal = Guid.NewGuid();
        var clock = new ForgeClock { Now = DateTimeOffset.Parse("2026-12-17T23:30Z") }; var now = clock.Now;
        await store.UpdateAsync(s =>
        {
            s.Goals[goal] = new(goal, 1, "Goal", "Brief", JobApplicationService.CareerWorkflow, false, now.AddDays(1), now.AddDays(30), "Paused", now, now);
            s.AgentControls = s.AgentControls with { TimeZone = "Europe/London" }; return 0;
        });
        var service = new JobApplicationService(services.GetRequiredService<ICoreTransaction>(), clock);
        Task<InterviewPreparationView> View() => service.InterviewPreparationAsync(default);
        async Task<JobApplication> Add(string company, string? on)
        {
            var a = await service.CreateAsync(new(Guid.NewGuid(), goal, company, "Engineer"), default);
            return on is null ? a : await service.SetInterviewDateAsync(a.Id, new(a.Revision, DateOnly.Parse(on)), default);
        }
        async Task<Guid> Story(string title, int missing, bool quote = false)
        {
            var story = new Story(Guid.NewGuid(), Content(title, missing), 1, now, now);
            await store.UpdateAsync(s =>
            {
                s.Stories[story.Id] = story;
                if (quote) { var claim = new SourceClaim(Guid.NewGuid(), Guid.NewGuid(), 1, story.Id, "quote", 0, 5, now); s.SourceClaims[claim.Id] = claim; }
                return 0;
            });
            return story.Id;
        }

        // Nothing in the window: day 8 and an application with no date. The day after, the same interview is 7 days away.
        await Add("No date", null); var late = await Add("Late", "2026-12-25");
        var view = await View();
        Assert.Null(view.Interview); Assert.Empty(view.Stories);
        Assert.Equal((7, 0, 0, "No interview in the next 7 days."), (view.WindowDays, view.MoreInterviews, view.MoreStories, view.Message));
        await store.UpdateAsync(s => { s.AgentControls = s.AgentControls with { TimeZone = "Pacific/Auckland" }; return 0; });      // already the 18th there
        view = await View();
        Assert.Equal(new UpcomingInterview(late.Id, "Late", "Engineer", new(2026, 12, 25), 7), view.Interview);
        Assert.Equal("Your Story Bank is empty. Add a story before the interview.", view.Message);
        await store.UpdateAsync(s => { s.AgentControls = s.AgentControls with { TimeZone = "Europe/London" }; return 0; });

        // Ties go by company, whatever its case, then id; closed and deleted applications never count.
        var twins = new[] { await Add("acme", "2026-12-19"), await Add("acme", "2026-12-19") }.OrderBy(a => a.Id).ToArray();
        await Add("Beta", "2026-12-19");
        var closed = await Add("Aardvark", "2026-12-17"); await service.MoveAsync(closed.Id, new(closed.Revision, "withdrawn"), default);
        var deleted = await Add("Aaa", "2026-12-17"); await service.DeleteAsync(deleted.Id, deleted.Revision, default);
        view = await View(); Assert.Equal((twins[0].Id, 2, 2), (view.Interview!.ApplicationId, view.Interview.DaysLeft, view.MoreInterviews));
        var today = await Add("Zeta", "2026-12-17");
        view = await View(); Assert.Equal((today.Id, 0, 3), (view.Interview!.ApplicationId, view.Interview.DaysLeft, view.MoreInterviews));
        // Yesterday's interview no longer counts, and its date stays stored.
        clock.Now = clock.Now.AddDays(1);
        view = await View(); Assert.Equal((twins[0].Id, 1), (view.Interview!.ApplicationId, view.Interview.DaysLeft));
        Assert.Equal(new DateOnly(2026, 12, 17), (await service.GetAsync(today.Id, default)).InterviewOn);

        // A quote decides between usable and ready. With only a ready story, nothing is listed.
        await Story("Quoted", 1, quote: true);
        view = await View(); Assert.Empty(view.Stories); Assert.Equal("Every story passes the readiness checklist.", view.Message);
        var unquoted = await Story("Unquoted", 1);
        view = await View();
        Assert.Equal(new StoryToStrengthen(unquoted, "Unquoted", 83, "usable", "Knowing what you know now, what would you change?"), Assert.Single(view.Stories));
        Assert.Equal("1 story to strengthen before the interview.", view.Message);

        // The same choice and order as the readiness list, at most three, and a count of the rest.
        await Story("B", 2); await Story("A", 2); await Story("A", 2); await Story("Complete", 0);
        view = await View();
        var list = await services.GetRequiredService<IQueryHandler<ListStoryReadiness, IReadOnlyList<StoryReadiness>>>().HandleAsync(new());
        var expected = list.Where(r => r.Level != "interview-ready").ToArray();
        Assert.Equal(4, expected.Length); Assert.Equal(6, list.Count);
        Assert.Equal(expected.Take(3).Select(r => new StoryToStrengthen(r.StoryId, r.Title, r.Score, r.Level, r.FollowUps[0])), view.Stories);
        Assert.Equal(["A", "A", "B"], view.Stories.Select(x => x.Title));
        Assert.Equal((1, "4 stories to strengthen before the interview."), (view.MoreStories, view.Message));
        Assert.Contains("how complete the written story is", view.ScoreMeaning);

        // The clocks go forward in London on 28 March 2027: at 23:30 UTC it is already the 29th.
        clock.Now = DateTimeOffset.Parse("2027-03-27T23:30Z");
        var spring = await Add("Spring", "2027-04-04");
        Assert.Null((await View()).Interview);                                                                  // day 8 from the 27th
        clock.Now = DateTimeOffset.Parse("2027-03-28T22:30Z"); Assert.Equal((spring.Id, 7), ((await View()).Interview!.ApplicationId, (await View()).Interview!.DaysLeft));
        clock.Now = DateTimeOffset.Parse("2027-03-28T23:30Z"); Assert.Equal(6, (await View()).Interview!.DaysLeft);
    }

    [Fact]
    public async Task The_view_is_for_the_owner_only()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient(); using var anonymous = host.CreateClient();
        using (var refused = await anonymous.GetAsync(Route)) Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Contains("\"message\":\"No interview in the next 7 days.\"", await owner.GetStringAsync(Route));
    }
}
