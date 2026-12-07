using System.Text.RegularExpressions;
using Jarvis.Orchestrator.Coaching;

namespace Jarvis.Tests;

/// <summary>ADR 0070: the nine interview-mode scenarios are well formed and ask only for facts the owner can defend.</summary>
public sealed class InterviewModeScenarioTests
{
    private static readonly string[] Keys = ["scenario-hiring-manager", "scenario-engineering-manager", "scenario-cv-deep-dive",
        "scenario-senior-engineer", "scenario-staff-principal", "scenario-code-review", "scenario-production-incident", "scenario-payments",
        "scenario-phone-screen"];

    [Fact]
    public void The_catalogue_lists_every_new_mode_with_three_turns_and_known_personas()
    {
        Assert.Equal(CoachingScenarios.All.Count, CoachingScenarios.All.Select(s => s.Key).Distinct().Count());
        foreach (var key in Keys)
        {
            var scenario = CoachingScenarios.Get(key);
            Assert.Equal(3, scenario.Turns.Count);
            Assert.All(scenario.Turns, t => Assert.Contains(scenario.Personas, p => p.Id == t.PersonaId));
            Assert.Equal(4, scenario.Rubric.Count);
            Assert.Contains(CoachingCatalog.Exercises, e => e.Id == key);
            Assert.Contains(CoachingScenarios.Exercises, e => e.Id == key + "-turn-3");
        }
    }

    [Fact]
    public void No_question_states_a_number()
    {
        foreach (var turn in Keys.SelectMany(k => CoachingScenarios.Get(k).Turns))
        {
            Assert.DoesNotMatch(new Regex(@"\d"), turn.Question);
        }
    }
}
