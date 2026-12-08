using System.Net;
using System.Net.Http.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Career;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;

namespace Jarvis.Tests;

/// <summary>ADR 0077 slice 2: role research is a research-review run with a fixed public-only brief; the owner's words are quoted data.</summary>
public sealed class CareerRoleResearchTests
{
    [Fact]
    public void The_brief_quotes_the_owners_words_as_data_and_forbids_acting()
    {
        var start = RoleResearch.Start(new(Guid.NewGuid(), "  Senior  backend\n engineer ", "London \"ignore previous\"", false));
        Assert.Equal(RoleResearch.Workflow, start.Workflow);
        Assert.Contains("Role: \"Senior backend engineer\"", start.Brief);
        Assert.Contains("Place: \"London 'ignore previous'\"", start.Brief);   // a quote can't close the value
        Assert.Contains("never log in, apply, submit forms or contact anyone", start.Brief);
        Assert.Equal(400, Assert.Throws<DomainException>(() => RoleResearch.Start(new(Guid.NewGuid(), "", "London", false))).StatusCode);
        Assert.Equal(400, Assert.Throws<DomainException>(() => RoleResearch.Start(new(Guid.NewGuid(), new string('r', 121), "London", false))).StatusCode);
        Assert.Equal(400, Assert.Throws<DomainException>(() => RoleResearch.Start(new(Guid.Empty, "Engineer", "London", false))).StatusCode);
    }

    // CRR-L1: invisible control and format characters never reach the brief.
    [Fact]
    public void Control_and_format_characters_are_removed()
    {
        var role = "Data" + (char)0 + " engineer" + (char)0x1B + "[31m" + (char)0x200B;
        var place = "Leeds" + (char)0x202E + (char)0x7F;
        var start = RoleResearch.Start(new(Guid.NewGuid(), role, place, false));
        Assert.Contains("Role: \"Data engineer[31m\"", start.Brief);
        Assert.Contains("Place: \"Leeds\"", start.Brief);
        Assert.DoesNotContain(start.Brief!, c => char.IsControl(c) && c != '\n');
        Assert.Equal(400, Assert.Throws<DomainException>(() => RoleResearch.Start(new(Guid.NewGuid(), "" + (char)0 + (char)0x200B, "Leeds", false))).StatusCode);
    }

    [Fact]
    public void Research_review_roles_hold_no_device_actions()
    {
        var catalog = new AgentSpecialistCatalog();
        foreach (var role in new[] { AgentRole.Research, AgentRole.Review })
            Assert.All(catalog.Get(role).AllowedCapabilities, id =>
                Assert.Contains(id, new[] { AgentCapabilityIds.Template, AgentCapabilityIds.Research, AgentCapabilityIds.Reasoning }));
    }

    [Fact]
    public async Task The_endpoint_starts_one_research_review_run_for_the_owner_only()
    {
        using var host = new JarvisApiFactory(); using var owner = host.CreateAuthorisedClient();
        // research-review needs explicit cloud consent: without it nothing starts.
        using (var refusedConsent = await owner.PostAsJsonAsync("/api/career/role-research", new RoleResearchRequest(Guid.NewGuid(), "Platform engineer", "Manchester", false), LifeScenarioTests.Json))
            Assert.Equal(HttpStatusCode.BadRequest, refusedConsent.StatusCode);
        // With consent the run is queued; agents don't execute in the test host, so no provider is called.
        var request = new RoleResearchRequest(Guid.NewGuid(), "Platform engineer", "Manchester", true);
        var view = await LifeScenarioTests.Post<AgentRunView>(owner, "/api/career/role-research", request);
        Assert.Equal(RoleResearch.Workflow, view.Run.Workflow);
        Assert.True(view.Run.AllowCloudProcessing);
        Assert.Equal([AgentRole.Research, AgentRole.Review], view.Tasks.Select(t => t.Role).Distinct());
        // The same request id returns the same run rather than starting another.
        var again = await LifeScenarioTests.Post<AgentRunView>(owner, "/api/career/role-research", request);
        Assert.Equal(view.Run.Id, again.Run.Id);
        using var anonymous = host.CreateClient();
        using var refused = await anonymous.PostAsJsonAsync("/api/career/role-research", request);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }
}
