using Jarvis.Contracts;
using Jarvis.Orchestrator.Domains;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Workflows;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0077 slice 4: the conversation-only finance coach.</summary>
public sealed class FinanceCoachTests
{
    [Fact]
    public void The_finance_coach_has_no_device_or_payment_capability_and_its_workflow_uses_no_personal_context()
    {
        var specialist = new AgentSpecialistCatalog().Get(AgentRole.FinanceCoach);
        Assert.All(specialist.AllowedCapabilities, id => Assert.Contains(id, new[] { AgentCapabilityIds.Template, AgentCapabilityIds.Reasoning }));
        var workflow = WorkflowCatalog.BuiltIns.Single(w => w.Key == AgentCoaches.FinanceWorkflow);
        Assert.Equal([AgentRole.FinanceCoach, AgentRole.Review], workflow.Roles);
        Assert.False(workflow.RequiresCloud); Assert.False(workflow.UsesPersonalContext);
        Assert.Contains("not regulated financial advice", AgentCoaches.FinanceDisclaimer);
        Assert.Contains("Never recommend specific investments", AgentCoaches.Instructions(AgentCoaches.FinanceWorkflow));
        Assert.Null(AgentCoaches.Instructions("career-plan"));
        Assert.Equal("x", AgentCoaches.Summary("career-plan", "x"));
    }

    [Fact]
    public async Task Without_cloud_consent_the_coach_gives_its_own_budgeting_method_and_calls_nothing()
    {
        using var root = new JarvisApiFactory();
        using var host = root.WithWebHostBuilder(b => b.UseSetting("Jarvis:WorkflowsEnabled", "false"));
        var store = host.Services.GetRequiredService<IRuntimeStore>(); var runtime = host.Services.GetRequiredService<AgentRuntime>();
        await runtime.StartAsync(new(Guid.NewGuid(), AgentCoaches.FinanceWorkflow, false, "I earn 2,400 a month and want to clear a 1,200 card balance."), default);
        var task = (await runtime.ClaimAsync(default))!;
        Assert.Equal(AgentRole.FinanceCoach, task.Role);
        var output = await host.Services.GetRequiredService<IAgentExecutor>().ExecuteAsync(task, default);
        Assert.Contains(AgentCoaches.FinanceDisclaimer, output);
        Assert.Contains("deterministic", output);
        Assert.Contains("savings or debt", output);
        Assert.Empty(await store.ReadAsync(s => s.UsageReservations.Values.ToArray()));     // no provider reservation, so no paid call
        Assert.Empty(await store.ReadAsync(s => s.AgentActions.Values.ToArray()));          // and no proposed action
    }
}
