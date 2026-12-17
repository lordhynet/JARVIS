using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jarvis.Api.Voice;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;
using Jarvis.Orchestrator.Domains;
using Jarvis.Orchestrator.Forge;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>ADR 0084: conversations for the requirement §4.1 speaking contexts that had none, and a voice catalogue that still fits.</summary>
public sealed class SpeakingContextScenarioTests
{
    internal static readonly string[] Keys = ["scenario-technical-meeting", "scenario-phone-call", "scenario-networking", "scenario-social"];

    [Theory]
    [InlineData("scenario-technical-meeting", 60, PaceTargets.Technical, "Point")]
    [InlineData("scenario-phone-call", 45, PaceTargets.Social, "Point")]
    [InlineData("scenario-networking", 45, PaceTargets.Social, "Share")]
    [InlineData("scenario-social", 45, PaceTargets.Social, "Share")]
    public void Each_context_has_three_communication_turns_with_its_target_pace_and_rubric(string key, int seconds, string pace, string firstDimension)
    {
        var scenario = CoachingScenarios.Get(key);
        Assert.Equal((3, CoachingArea.Communication, seconds), (scenario.Turns.Count, scenario.Area, scenario.Seconds));
        Assert.All(scenario.Turns, t => Assert.Contains(scenario.Personas, p => p.Id == t.PersonaId));
        Assert.All(scenario.Personas, p => Assert.Contains(scenario.Turns, t => t.PersonaId == p.Id));
        Assert.All(scenario.Turns, t => Assert.DoesNotMatch(new Regex(@"\d"), t.Question));
        Assert.Equal(pace, PaceTargets.Scenarios[key]);
        Assert.Equal(firstDimension, scenario.Rubric[0].Dimension);
        Assert.Equal(AgentRole.CommunicationCoach, Assert.Single(DomainPolicy.BuiltIn(DomainCatalog.BuiltIns.Single(d => d.Key == key)).Roles));
    }

    [Fact]
    public void Each_conversation_marker_is_found_in_an_answer_that_uses_it()
    {
        var scenario = CoachingScenarios.Get("scenario-social");
        Assert.Equal(["Share", "Listen", "Ask", "Close"], scenario.Rubric.Select(r => r.Dimension));
        foreach (var rubric in scenario.Rubric)
            foreach (var marker in rubric.Markers)
                Assert.True(CoachingScenarios.Score(scenario, [$"Here is a sentence where {marker} appears."])
                    .Single(c => c.Dimension == rubric.Dimension).Score >= 1, $"{rubric.Dimension}: {marker}");
    }

    [Fact]
    public void The_new_voice_skills_list_every_turn_and_the_earlier_ones_are_unchanged()
    {
        Assert.Empty(ForgeSkills.Validate(ForgeSkills.All));
        string[] Turns(string key) => [key, key + "-turn-2", key + "-turn-3"];
        void Skill(string key, string[] prerequisites, string[] exercises)
        {
            var skill = ForgeSkills.All.Single(s => s.Key == key);
            Assert.Equal(prerequisites, skill.Prerequisites); Assert.Equal(exercises, skill.Exercises.Select(e => e.ExerciseId));
        }
        Skill("voice.meetings", ["voice.structure"], Turns("scenario-technical-meeting"));
        Skill("voice.calls", ["voice.structure"], Turns("scenario-phone-call"));
        Skill("voice.social", ["voice.conversation"], [.. Turns("scenario-networking"), .. Turns("scenario-social")]);
        Skill("voice.pace", [], ["slow-warmup", "slower-repeat", "daily-review"]);
        Skill("voice.structure", [], ["point-first", "workplace-update", "recovery"]);
        Skill("voice.plain-words", ["voice.structure"], ["explain-simply"]);
        Skill("voice.conversation", [], ["small-talk"]);
        Skill("voice.presenting", ["voice.structure"], Turns("scenario-presentation"));
        Skill("voice.rapid", ["voice.plain-words", "voice.conversation"],
            [.. Turns("scenario-rapid-communication"), "scenario-rapid-communication-turn-4", "scenario-rapid-communication-turn-5"]);
    }

    // ADR 0084 §5: over the voice limit the tool returns a note instead of the list, so the whole catalogue must fit with room to spare.
    [Fact]
    public async Task The_voice_catalogue_lists_every_exercise_once_with_its_flags_and_room_to_spare()
    {
        using var host = new JarvisApiFactory(); var session = await CoachingScenarioTests.Session(host.Services);
        var json = await host.Services.GetRequiredService<CoreVoiceTools>().ExecuteAsync("core_coaching_catalog", "{}", session, new HashSet<Guid>(), default);
        Assert.True(Encoding.UTF8.GetByteCount(json) <= CoreVoiceTools.MaxOutputBytes - 1000, $"{Encoding.UTF8.GetByteCount(json)} bytes");
        using var parsed = JsonDocument.Parse(json); Assert.False(parsed.RootElement.TryGetProperty("truncated", out _));
        var result = parsed.RootElement.GetProperty("result");
        foreach (var (group, area) in new[] { ("communication", CoachingArea.Communication), ("interview", CoachingArea.Interview) })
        {
            var expected = CoachingCatalog.Exercises.Where(e => e.Area == area).ToArray();
            var listed = result.GetProperty(group).EnumerateArray().ToArray();
            Assert.Equal(expected.Select(e => e.Id), listed.Select(e => e.GetProperty("id").GetString()));
            Assert.Equal(expected.Select(e => e.Title), listed.Select(e => e.GetProperty("title").GetString()));
            Assert.Equal(expected.Select(e => e.TargetSeconds), listed.Select(e => (int?)e.GetProperty("targetSeconds").GetInt32()));
            Assert.Equal(expected.Select(e => e.RequiresStory), listed.Select(e => e.TryGetProperty("requiresStory", out var flag) && flag.GetBoolean()));
            Assert.Equal(expected.Select(e => e.RequiresClaim), listed.Select(e => e.TryGetProperty("requiresClaim", out var flag) && flag.GetBoolean()));
        }
    }
}
