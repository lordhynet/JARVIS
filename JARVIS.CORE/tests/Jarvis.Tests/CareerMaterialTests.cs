using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Career;
using Jarvis.Orchestrator.Coaching;
using Jarvis.Orchestrator.Domains;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0077 slice 3 (R3): application material drafts. A draft whose sources changed is never shown; deletions purge it.</summary>
public sealed class CareerMaterialTests
{
    private const string Apps = "/api/career/applications";
    private const string Kafka = "Led the Kafka migration", Pg = "Tuned PostgreSQL ledgers";

    private static async Task<T> Send<T>(HttpClient c, HttpMethod method, string path, object body)
    {
        using var r = await c.SendAsync(new HttpRequestMessage(method, path) { Content = JsonContent.Create(body, options: LifeScenarioTests.Json) });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        return (await r.Content.ReadFromJsonAsync<T>(LifeScenarioTests.Json))!;
    }

    private sealed record World(JarvisApiFactory Host, HttpClient Owner, IRuntimeStore Store, Story Story, JobApplication Application) : IDisposable
    {
        public void Dispose() { Owner.Dispose(); Host.Dispose(); }
        public async Task<AgentRunView> Draft()
        {
            var view = await Send<AgentRunView>(Owner, HttpMethod.Post, $"{Apps}/{Application.Id}/material", new CareerMaterialRequest(Guid.NewGuid(), true));
            // Stand in for the executor: the review task completes with a draft whose refs are the defended claims it used.
            await Store.UpdateAsync(s =>
            {
                var refs = CareerMaterial.DefendedClaims(s).Select(c => CareerMaterial.Ref(s, c)).ToArray();
                foreach (var id in view.Run.TaskIds)
                    s.AgentTasks[id] = s.AgentTasks[id] with { Status = AgentTaskStatus.Succeeded, Output = "{\"summary\":\"Draft\"}", SourceRefs = refs };
                return true;
            });
            return view;
        }
        public async Task<(HttpStatusCode Status, CareerMaterialView? View)> Read()
        {
            using var r = await Owner.GetAsync($"{Apps}/{Application.Id}/material");
            return (r.StatusCode, r.IsSuccessStatusCode ? await r.Content.ReadFromJsonAsync<CareerMaterialView>(LifeScenarioTests.Json) : null);
        }
    }

    private static async Task<World> Build()
    {
        var host = new JarvisApiFactory(); var owner = host.CreateAuthorisedClient(); var store = host.Services.GetRequiredService<IRuntimeStore>();
        var story = await Send<Story>(owner, HttpMethod.Post, "/api/stories", new CreateStoryRequest(Guid.NewGuid(),
            new StoryContent("Payments", "Acme", "Ledger") { CvClaims = [Kafka, Pg] }));
        await Send<CvClaimStatus>(owner, HttpMethod.Post, $"/api/stories/{story.Id}/claims/{CvClaims.Hash(Kafka)}/status", new MarkCvClaimRequest(Guid.NewGuid(), 1, CvClaims.Defended));
        await Send<CvClaimStatus>(owner, HttpMethod.Post, $"/api/stories/{story.Id}/claims/{CvClaims.Hash(Pg)}/status", new MarkCvClaimRequest(Guid.NewGuid(), 1, CvClaims.NeedsWork));
        var goal = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
        await store.UpdateAsync(s => { s.Goals[goal] = new(goal, 1, "Career", "Brief", JobApplicationService.CareerWorkflow, false, now.AddDays(1), now.AddDays(30), "Paused", now, now); return 0; });
        var application = await LifeScenarioTests.Post<JobApplication>(owner, Apps, new CreateJobApplicationRequest(Guid.NewGuid(), goal, "Acme \"Ltd\"", "Engineer",
            Link: "https://example.org/job"));
        return new(host, owner, store, story, application);
    }

    [Fact]
    public void The_workflow_is_read_only_and_the_brief_binds_the_application()
    {
        var workflow = WorkflowCatalog.BuiltIns.Single(w => w.Key == CareerMaterial.Workflow);
        Assert.Equal([AgentRole.CareerPlanner, AgentRole.Review], workflow.Roles);
        Assert.True(workflow.RequiresCloud); Assert.True(workflow.UsesPersonalContext);
        var app = new JobApplication("owner", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Acme", "Engineer", "https://example.org/job", JobApplicationLimits.Applied,
            [], null, null, null, null, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, 3);
        var brief = CareerMaterial.Brief(app);
        Assert.StartsWith($"application: {app.Id:D} revision: 3\n", brief);
        Assert.Equal((app.Id, 3), CareerMaterial.Binding(brief));
        Assert.Null(CareerMaterial.Binding("Draft please\napplication: " + app.Id));          // only Core's first line binds
        Assert.DoesNotContain("example.org", brief);                                         // the link is never given to the model
        Assert.Equal(409, Assert.Throws<DomainException>(() => CareerMaterial.Start(app with { Status = JobApplicationLimits.Rejected }, new(Guid.NewGuid(), true))).StatusCode);
    }

    [Fact]
    public async Task Only_defended_claims_are_supplied_and_a_draft_is_shown_until_a_source_changes()
    {
        using var w = await Build();
        var claims = await w.Store.ReadAsync(s => CareerMaterial.DefendedClaims(s));
        Assert.Equal([Kafka], claims.Select(c => c.Claim));                                    // needs-work and unmarked are excluded
        Assert.Equal((HttpStatusCode.NotFound, (CareerMaterialView?)null), await w.Read());     // no draft yet

        var first = await w.Draft(); var second = await w.Draft();
        var (status, view) = await w.Read();
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal((second.Run.Id, false, (string?)null), (view!.RunId, view.Stale, view.Reason));   // the latest draft
        Assert.Contains("Draft", view.Output);

        // Re-marking the used claim hides the draft (not purged: the claim text still exists).
        var mark = (await w.Owner.GetFromJsonAsync<CvClaimView[]>($"/api/stories/{w.Story.Id}/claims", LifeScenarioTests.Json))!.Single(c => c.Text == Kafka);
        await Send<CvClaimStatus>(w.Owner, HttpMethod.Post, $"/api/stories/{w.Story.Id}/claims/{mark.Hash}/status", new MarkCvClaimRequest(Guid.NewGuid(), 1, CvClaims.NeedsWork, mark.MarkRevision));
        (status, view) = await w.Read();
        Assert.Equal((true, "source_changed", (string?)null), (view!.Stale, view.Reason, view.Output));
    }

    [Fact]
    public async Task Editing_the_application_hides_the_draft_and_deleting_it_purges_the_draft()
    {
        using var w = await Build();
        var draft = await w.Draft();
        var app = await Send<JobApplication>(w.Owner, HttpMethod.Put, $"{Apps}/{w.Application.Id}", new UpdateJobApplicationRequest(w.Application.Revision, "Acme", "Senior engineer"));
        var (_, view) = await w.Read();
        Assert.Equal((true, (string?)null), (view!.Stale, view.Output));
        using (await w.Owner.DeleteAsync($"{Apps}/{app.Id}?expectedRevision={app.Revision}")) { }
        Assert.Equal(HttpStatusCode.NotFound, (await w.Read()).Status);
        var purged = await w.Store.ReadAsync(s => (s.AgentRuns[draft.Run.Id].DeletedAt, draft.Run.TaskIds.Select(id => (s.AgentTasks[id].Input, s.AgentTasks[id].Output)).ToArray()));
        Assert.NotNull(purged.DeletedAt);
        Assert.All(purged.Item2, t => Assert.Equal(("", (string?)null), t));                // no company or draft text kept
    }

    [Fact]
    public async Task Editing_a_used_claims_text_or_deleting_the_story_purges_the_draft()
    {
        using var w = await Build();
        var draft = await w.Draft();
        await Send<Story>(w.Owner, HttpMethod.Put, $"/api/stories/{w.Story.Id}", new UpdateStoryRequest(1, w.Story.Content with { CvClaims = [Kafka + " end to end", Pg] }));
        var tasks = await w.Store.ReadAsync(s => draft.Run.TaskIds.Select(id => s.AgentTasks[id]).ToArray());
        Assert.All(tasks, t => Assert.Equal(("", (string?)null, "source_deleted"), (t.Input, t.Output, t.ErrorCode)));
        Assert.Equal(HttpStatusCode.NotFound, (await w.Read()).Status);                     // the purged run no longer binds the application

        using var other = await Build();
        var second = await other.Draft();
        using (await other.Owner.DeleteAsync($"/api/stories/{other.Story.Id}?expectedVersion=1")) { }
        Assert.All(await other.Store.ReadAsync(s => second.Run.TaskIds.Select(id => s.AgentTasks[id]).ToArray()), t => Assert.Null(t.Output));
    }
}
