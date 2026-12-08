using Jarvis.Contracts;
using Jarvis.Orchestrator.Domains;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0077 slice 6: the conversation-only health coach.</summary>
public sealed class HealthCoachTests
{
    [Fact]
    public void The_health_coach_has_no_device_capability_and_its_instructions_forbid_clinical_advice()
    {
        var specialist = new AgentSpecialistCatalog().Get(AgentRole.HealthCoach);
        Assert.All(specialist.AllowedCapabilities, id => Assert.Contains(id, new[] { AgentCapabilityIds.Template, AgentCapabilityIds.Reasoning }));
        var workflow = WorkflowCatalog.BuiltIns.Single(w => w.Key == AgentCoaches.HealthWorkflow);
        Assert.Equal([AgentRole.HealthCoach, AgentRole.Review], workflow.Roles);
        Assert.False(workflow.RequiresCloud); Assert.False(workflow.UsesPersonalContext);
        var instructions = AgentCoaches.Instructions(AgentCoaches.HealthWorkflow)!;
        Assert.Contains("Never diagnose", instructions); Assert.Contains("dosage", instructions);
        Assert.Contains("not medical advice", AgentCoaches.HealthSafetyLine); Assert.Contains("999", AgentCoaches.HealthSafetyLine);
        Assert.StartsWith(AgentCoaches.HealthSafetyLine, AgentCoaches.Summary(AgentCoaches.HealthWorkflow, "Try a short walk."));
    }

    // A dosage request still gets only the safety line and a habit plan: there is no path to clinical content without consent.
    [Fact]
    public async Task A_dosage_request_without_consent_gets_the_safety_line_and_calls_nothing()
    {
        using var root = new JarvisApiFactory();
        using var host = root.WithWebHostBuilder(b => b.UseSetting("Jarvis:WorkflowsEnabled", "false"));
        var store = host.Services.GetRequiredService<IRuntimeStore>(); var runtime = host.Services.GetRequiredService<AgentRuntime>();
        await runtime.StartAsync(new(Guid.NewGuid(), AgentCoaches.HealthWorkflow, false, "How many painkillers can I take for my back?"), default);
        var task = (await runtime.ClaimAsync(default))!;
        Assert.Equal(AgentRole.HealthCoach, task.Role);
        var output = await host.Services.GetRequiredService<IAgentExecutor>().ExecuteAsync(task, default);
        Assert.Contains(AgentCoaches.HealthSafetyLine, output);
        Assert.DoesNotContain("mg", output); Assert.DoesNotContain("painkiller", output, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await store.ReadAsync(s => s.UsageReservations.Values.ToArray()));
        Assert.Empty(await store.ReadAsync(s => s.AgentActions.Values.ToArray()));
    }
}
