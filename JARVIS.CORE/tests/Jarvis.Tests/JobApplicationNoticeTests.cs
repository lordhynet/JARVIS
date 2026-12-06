using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Career;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

// ADR 0057 slice 3c: due follow-ups raise a generic notice through the existing inbox: one per open application and follow-up date (a
// repeat adds nothing), with no company, role or contact in it; future, closed, deleted and undated applications raise none; re-dating,
// closing or deleting an application retires its pending notice.
public sealed class JobApplicationNoticeTests
{
    private const string Apps = "/api/career/applications";

    [Fact]
    public async Task Due_follow_ups_raise_one_generic_notice_each()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        var store = host.Services.GetRequiredService<IRuntimeStore>(); var service = host.Services.GetRequiredService<JobApplicationService>();
        var goal = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await store.UpdateAsync(s => { s.Goals[goal] = new(goal, 1, "Career", "Brief", JobApplicationService.CareerWorkflow, false, now.AddDays(1), now.AddDays(30), "Paused", now, now); return 0; });
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, TimeZoneInfo.FindSystemTimeZoneById("Europe/London")).DateTime);
        Task<JobApplication> Add(string company, int? dueInDays) => LifeScenarioTests.Post<JobApplication>(owner, Apps,
            new CreateJobApplicationRequest(Guid.NewGuid(), goal, company, "Engineer", Contact: "Sam Rivera", NextFollowUp: dueInDays is { } d ? today.AddDays(d) : null));
        var due = await Add("Secret Corp", -1); var dueToday = await Add("Other Corp", 0);
        await Add("Future Corp", 3); await Add("Undated Corp", null);
        var rejected = await Add("Rejected Corp", -2);
        await LifeScenarioTests.Post<JobApplication>(owner, $"{Apps}/{rejected.Id}/status", new MoveJobApplicationRequest(1, "rejected"));
        var deleted = await Add("Deleted Corp", -2);
        using (await owner.DeleteAsync($"{Apps}/{deleted.Id}?expectedRevision=1")) { }

        Assert.Equal(2, await service.RaiseDueNoticesAsync(default));
        Assert.Equal(0, await service.RaiseDueNoticesAsync(default));                                              // one per application and date
        var notices = await store.ReadAsync(s => s.AgentOutbox.Values.Where(n => n.Title == JobApplicationService.FollowUpTitle).ToArray());
        Assert.Equal(2, notices.Length);
        Assert.All(notices, n =>
        {
            Assert.Equal((NotificationCategories.Agent, Guid.Empty), (n.Category, n.RunId));
            Assert.DoesNotContain("Corp", n.Title); Assert.Null(n.PublicSummary);                                 // nothing identifying
            Assert.True(n.ExpiresAt > DateTimeOffset.UtcNow);
        });

        // Re-dating retires the old notice; the new date raises a fresh one when it comes.
        using (var edit = await owner.PutAsJsonAsync($"{Apps}/{due.Id}", new UpdateJobApplicationRequest(1, "Secret Corp", "Engineer", NextFollowUp: today.AddDays(5)), LifeScenarioTests.Json))
            Assert.True(edit.IsSuccessStatusCode);
        Assert.Equal(1, await Live(store));
        // JFUP-L1: re-dated back to the original (retired) date, it's raised again rather than staying suppressed.
        using (var back = await owner.PutAsJsonAsync($"{Apps}/{due.Id}", new UpdateJobApplicationRequest(2, "Secret Corp", "Engineer", NextFollowUp: today.AddDays(-1)), LifeScenarioTests.Json))
            Assert.True(back.IsSuccessStatusCode);
        Assert.Equal(1, await service.RaiseDueNoticesAsync(default));
        Assert.Equal(2, await Live(store));
        using (var away = await owner.PutAsJsonAsync($"{Apps}/{due.Id}", new UpdateJobApplicationRequest(3, "Secret Corp", "Engineer", NextFollowUp: today.AddDays(5)), LifeScenarioTests.Json))
            Assert.True(away.IsSuccessStatusCode);
        Assert.Equal(1, await Live(store));
        // Closing an application retires its notice; so does deleting one.
        await LifeScenarioTests.Post<JobApplication>(owner, $"{Apps}/{dueToday.Id}/status", new MoveJobApplicationRequest(1, "withdrawn"));
        Assert.Equal(0, await Live(store));
        Assert.Equal(0, await service.RaiseDueNoticesAsync(default));                                              // nothing open is due now
        var late = await Add("Late Corp", -1);
        Assert.Equal(1, await service.RaiseDueNoticesAsync(default));
        using (await owner.DeleteAsync($"{Apps}/{late.Id}?expectedRevision=1")) { }
        Assert.Equal(0, await Live(store));
    }

    private static Task<int> Live(IRuntimeStore store) =>
        store.ReadAsync(s => s.AgentOutbox.Values.Count(n => n.Title == JobApplicationService.FollowUpTitle && n.ExpiresAt > DateTimeOffset.UtcNow));
}
