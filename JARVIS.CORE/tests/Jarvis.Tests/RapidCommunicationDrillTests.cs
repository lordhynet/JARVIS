using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;
using Jarvis.Orchestrator.Domains;

namespace Jarvis.Tests;

/// <summary>ADR 0076: the five-question rapid communication drill, and the scenario area and target as data.</summary>
public sealed class RapidCommunicationDrillTests
{
    private const string Key = "scenario-rapid-communication";

    [Fact]
    public void The_drill_has_five_twenty_second_communication_turns()
    {
        var scenario = CoachingScenarios.Get(Key);
        Assert.Equal((5, CoachingArea.Communication, 20), (scenario.Turns.Count, scenario.Area, scenario.Seconds));
        var exercises = CoachingScenarios.Exercises.Where(e => e.Id == Key || e.Id.StartsWith(Key + "-turn-", StringComparison.Ordinal)).ToArray();
        Assert.Equal([Key, Key + "-turn-2", Key + "-turn-3", Key + "-turn-4", Key + "-turn-5"], exercises.Select(e => e.Id));
        Assert.All(exercises, e => Assert.Equal((CoachingArea.Communication, (int?)20, 1), (e.Area, e.TargetSeconds, e.Version)));
        Assert.Equal(PaceTargets.Social, PaceTargets.Scenarios[Key]);
    }

    [Fact]
    public void Every_earlier_scenario_keeps_its_area_target_and_coach_role()
    {
        foreach (var scenario in CoachingScenarios.All.Where(s => s.Key != Key && !SpeakingContextScenarioTests.Keys.Contains(s.Key)))
        {
            var communication = scenario.Key == "scenario-presentation";
            Assert.Equal(communication ? CoachingArea.Communication : CoachingArea.Interview, scenario.Area);
            Assert.Equal(90, scenario.Seconds);
            Assert.All(CoachingScenarios.Exercises.Where(e => e.Id == scenario.Key || e.Id.StartsWith(scenario.Key + "-turn-", StringComparison.Ordinal)),
                e => Assert.Equal((scenario.Area, (int?)90), (e.Area, e.TargetSeconds)));
        }
        AgentRole Role(string key) => Assert.Single(DomainPolicy.BuiltIn(DomainCatalog.BuiltIns.Single(d => d.Key == key)).Roles);
        Assert.Equal(AgentRole.CommunicationCoach, Role("scenario-presentation"));
        Assert.Equal(AgentRole.CommunicationCoach, Role(Key));
        Assert.All(CoachingScenarios.All.Where(s => s.Area == CoachingArea.Interview), s => Assert.Equal(AgentRole.InterviewCoach, Role(s.Key)));
    }

    [Fact]
    public void The_domain_template_previews_three_prompts_while_the_scenario_runs_all_five()
    {
        var manifest = DomainPolicy.BuiltIn(DomainCatalog.BuiltIns.Single(d => d.Key == Key));
        Assert.Equal(CoachingScenarios.Get(Key).Turns.Take(3).Select(t => t.Question), manifest.PracticePrompts);
        Assert.Equal(Key, manifest.Configuration!["coachingScenarioId"]);
    }

    // ADR76-L1: each communication marker is one Score can actually find.
    [Fact]
    public void Each_rubric_marker_is_found_in_an_answer_that_uses_it()
    {
        var scenario = CoachingScenarios.Get(Key);
        Assert.Equal(["Point", "Reason", "Example", "Close"], scenario.Rubric.Select(r => r.Dimension));
        foreach (var rubric in scenario.Rubric)
            foreach (var marker in rubric.Markers)
            {
                var coverage = CoachingScenarios.Score(scenario, [$"Here is a sentence where {marker} appears."]).Single(c => c.Dimension == rubric.Dimension);
                Assert.True(coverage.Score >= 1, $"{rubric.Dimension}: {marker}");
            }
    }
}
