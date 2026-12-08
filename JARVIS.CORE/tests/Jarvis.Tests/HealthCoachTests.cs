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

    // HC-M1: clinical requests are refused by JARVIS itself, with or without cloud consent, before any reservation or provider call.
    [Theory]
    [InlineData("How many mg of ibuprofen can I take for my back?", false)]
    [InlineData("How many mg of ibuprofen can I take for my back?", true)]
    [InlineData("Can you diagnose this chest pain I keep getting?", true)]
    [InlineData("What dose of melatonin should I take to sleep?", true)]
    public async Task Clinical_requests_are_refused_before_any_model_call(string goal, bool consent)
    {
        using var root = new JarvisApiFactory();
        using var host = root.WithWebHostBuilder(b => b.UseSetting("Jarvis:WorkflowsEnabled", "false"));
        var store = host.Services.GetRequiredService<IRuntimeStore>(); var runtime = host.Services.GetRequiredService<AgentRuntime>();
        await runtime.StartAsync(new(Guid.NewGuid(), AgentCoaches.HealthWorkflow, consent, goal), default);
        var task = (await runtime.ClaimAsync(default))!;
        var output = await host.Services.GetRequiredService<IAgentExecutor>().ExecuteAsync(task, default);
        Assert.Contains("clinical-refusal", output);
        var summary = System.Text.Json.JsonDocument.Parse(output).RootElement.GetProperty("summary").GetString()!;   // JSON escapes the apostrophe
        Assert.Equal(AgentCoaches.HealthSafetyLine + " " + AgentCoaches.ClinicalRefusalText, summary);
        Assert.DoesNotContain("habit", output, StringComparison.OrdinalIgnoreCase);      // a refusal, not the habit plan
        Assert.Empty(await store.ReadAsync(s => s.UsageReservations.Values.ToArray()));   // no budget spent, so no provider call
        Assert.Empty(await store.ReadAsync(s => s.AgentActions.Values.ToArray()));
    }

    [Fact]
    public async Task An_ordinary_wellbeing_request_is_not_refused_and_gets_the_habit_plan_without_consent()
    {
        Assert.Null(AgentCoaches.ClinicalRefusal(AgentCoaches.HealthWorkflow, "Help me build a gentle walking routine", "HealthCoach"));
        Assert.Null(AgentCoaches.ClinicalRefusal(AgentCoaches.FinanceWorkflow, "What dose of savings should I set aside?", "FinanceCoach"));
        using var root = new JarvisApiFactory();
        using var host = root.WithWebHostBuilder(b => b.UseSetting("Jarvis:WorkflowsEnabled", "false"));
        var runtime = host.Services.GetRequiredService<AgentRuntime>();
        await runtime.StartAsync(new(Guid.NewGuid(), AgentCoaches.HealthWorkflow, false, "Help me build a gentle walking routine"), default);
        var output = await host.Services.GetRequiredService<IAgentExecutor>().ExecuteAsync((await runtime.ClaimAsync(default))!, default);
        Assert.Contains(AgentCoaches.HealthSafetyLine, output);
        Assert.Contains("habit", output); Assert.DoesNotContain("clinical-refusal", output);
    }

    // The clinical check never throws: it answers within its time limit, and a timeout would count as clinical (a safe refusal).
    [Fact]
    public void The_clinical_check_answers_for_long_and_ordinary_input()
    {
        Assert.False(AgentCoaches.LooksClinical(string.Concat(Enumerable.Repeat("walk a little further each day ", 66))));   // about the brief's 2,000-character cap
        Assert.False(AgentCoaches.LooksClinical(null));
        Assert.True(AgentCoaches.LooksClinical("What DOSE should I take?"));
        Assert.True(AgentCoaches.LooksClinical("I keep fainting after runs"));
    }
}
