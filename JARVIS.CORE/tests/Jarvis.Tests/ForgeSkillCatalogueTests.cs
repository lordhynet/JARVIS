using Jarvis.Contracts;
using Jarvis.Orchestrator.Coaching;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Tests;

/// <summary>ADR 0064 slice 1: the authored TECH skill catalogue and its graph rules.</summary>
public sealed class ForgeSkillCatalogueTests
{
    [Fact]
    public void The_tech_catalogue_is_valid_and_covers_every_training_question_once()
    {
        Assert.Empty(ForgeSkills.Validate(ForgeSkills.All));
        var tech = ForgeSkills.All.Where(s => s.DivisionKey == "forge.tech").ToArray();
        Assert.All(tech, s => { Assert.Equal(ForgeSkills.TrainingAttempts, s.EvidenceType); Assert.Empty(s.Exercises); });
        var covered = tech.SelectMany(s => s.Questions).Select(q => q.QuestionId).ToArray();
        Assert.Equal(covered.Length, covered.Distinct().Count());
        Assert.Equal(QuestionBank.All.Select(q => q.Id).OrderBy(id => id), covered.OrderBy(id => id));
        Assert.All(ForgeSkills.All, s => Assert.Equal(ForgeSkills.RubricVersion, s.RubricVersion));
        Assert.Equal(["forge.career", "forge.tech", "forge.voice"], ForgeSkills.All.Select(s => s.DivisionKey).Distinct().Order());
    }

    [Fact]
    public void The_voice_catalogue_lists_existing_communication_exercises_including_every_scenario_turn()
    {
        var voice = ForgeSkills.All.Where(s => s.DivisionKey == "forge.voice").ToArray();
        Assert.Equal(["voice.calls", "voice.conversation", "voice.meetings", "voice.pace", "voice.plain-words", "voice.presenting",
            "voice.rapid", "voice.social", "voice.structure"],
            voice.Select(s => s.Key).Order());
        Assert.All(voice, s => { Assert.Equal(ForgeSkills.CoachingAttempts, s.EvidenceType); Assert.Empty(s.Questions); Assert.NotEmpty(s.Exercises); });
        // E352-1: all eight scenario turns resolve at v1, including the six that CoachingCatalog.Exercises does not list.
        string[] turns = ["scenario-presentation", "scenario-presentation-turn-2", "scenario-presentation-turn-3",
            "scenario-rapid-communication", "scenario-rapid-communication-turn-2", "scenario-rapid-communication-turn-3",
            "scenario-rapid-communication-turn-4", "scenario-rapid-communication-turn-5"];
        var listed = voice.SelectMany(s => s.Exercises).ToArray();
        Assert.All(turns, t => Assert.Contains(new ForgeSkillExercise(t, 1), listed));
        Assert.Contains(turns, t => !CoachingCatalog.Exercises.Any(e => e.Id == t));
        // Every listed exercise is real, current and Communication-area; the story exercises stay out (CAREER).
        Assert.All(listed, e => Assert.Equal(CoachingArea.Communication, CoachingCatalog.Get(e.ExerciseId).Area));
        Assert.All(listed, e => Assert.Equal(CoachingCatalog.Get(e.ExerciseId).Version, e.ExerciseVersion));
        Assert.DoesNotContain(listed, e => e.ExerciseId.StartsWith("story-", StringComparison.Ordinal));
        Assert.Equal(listed.Length, listed.Select(e => e.ExerciseId).Distinct().Count());
    }

    [Fact]
    public void Voice_validation_rejects_unknown_shared_and_mismatched_evidence()
    {
        var q1 = ForgeSkills.All[0].Questions[0];
        ForgeSkill V(string key, params ForgeSkillExercise[] exercises) =>
            new(key, "forge.voice", 1, "Title", [], ForgeSkills.RubricVersion, ForgeSkills.CoachingAttempts, [], exercises);
        var point = new ForgeSkillExercise("point-first", 1);

        Assert.Empty(ForgeSkills.Validate([V("voice.a", point, new("scenario-presentation-turn-3", 1))]));
        Assert.Contains(ForgeSkills.Validate([V("voice.a", new ForgeSkillExercise("no-such-exercise", 1))]), p => p.Contains("does not exist"));
        Assert.Contains(ForgeSkills.Validate([V("voice.a", point with { ExerciseVersion = 2 })]), p => p.Contains("does not exist"));
        Assert.Contains(ForgeSkills.Validate([V("voice.a", new ForgeSkillExercise("scenario-presentation-turn-9", 1))]), p => p.Contains("does not exist"));
        Assert.Contains(ForgeSkills.Validate([V("voice.a", point), V("voice.b", point)]), p => p.Contains("in both voice.a and voice.b"));
        Assert.Contains(ForgeSkills.Validate([V("voice.a", point, point)]), p => p.Contains("in both voice.a and voice.a"));
        // Mixed evidence: a question on a coaching skill, an exercise on a training skill, and an unknown evidence type.
        Assert.Contains(ForgeSkills.Validate([V("voice.a", point) with { Questions = [q1] }]), p => p.Contains("does not match"));
        Assert.Contains(ForgeSkills.Validate([new ForgeSkill("tech.a", "forge.tech", 1, "T", [], ForgeSkills.RubricVersion,
            ForgeSkills.TrainingAttempts, [q1], [point])]), p => p.Contains("does not match"));
        Assert.Contains(ForgeSkills.Validate([V("voice.a", point) with { EvidenceType = "recordings" }]), p => p.Contains("does not match"));
        Assert.Contains(ForgeSkills.Validate([V("voice.a")]), p => p.Contains("incomplete"));
        Assert.Contains(ForgeSkills.Validate([V("tech.a", point)]), p => p.Contains("does not start"));
    }

    [Fact]
    public void An_exercise_is_found_the_way_the_catalogue_resolves_it_without_throwing()
    {
        Assert.Equal("point-first", ForgeSkills.FindExercise("point-first")!.Id);
        Assert.Equal("scenario-rapid-communication-turn-5", ForgeSkills.FindExercise("scenario-rapid-communication-turn-5")!.Id);
        Assert.Null(ForgeSkills.FindExercise("no-such-exercise"));
        foreach (var e in CoachingCatalog.Exercises.Concat(CoachingScenarios.Exercises))
            Assert.Same(CoachingCatalog.Get(e.Id), ForgeSkills.FindExercise(e.Id));
    }

    [Fact]
    public void Validation_rejects_broken_graphs()
    {
        var q1 = ForgeSkills.All[0].Questions[0];
        var q2 = ForgeSkills.All[1].Questions[0];
        ForgeSkill S(string key, string division, string[] prerequisites, params ForgeSkillQuestion[] questions) =>
            new(key, division, 1, "Title", prerequisites, ForgeSkills.RubricVersion, ForgeSkills.TrainingAttempts, questions);

        Assert.Contains(ForgeSkills.Validate([S("tech.a", "forge.tech", [], q1), S("tech.a", "forge.tech", [], q2)]), p => p.Contains("Duplicate"));
        Assert.Contains(ForgeSkills.Validate([S("tech.a", "forge.unknown", [], q1)]), p => p.Contains("unknown division"));
        Assert.Contains(ForgeSkills.Validate([S("wrong.a", "forge.tech", [], q1)]), p => p.Contains("does not start"));
        Assert.Contains(ForgeSkills.Validate([S("tech.a", "forge.tech", ["tech.missing"], q1)]), p => p.Contains("unknown prerequisite"));
        Assert.Contains(ForgeSkills.Validate([S("tech.a", "forge.tech", ["tech.b"], q1), S("tech.b", "forge.tech", ["tech.a"], q2)]), p => p.Contains("cycle"));
        Assert.Contains(ForgeSkills.Validate([S("tech.a", "forge.tech", [], new ForgeSkillQuestion(Guid.NewGuid(), 1))]), p => p.Contains("does not exist"));
        Assert.Contains(ForgeSkills.Validate([S("tech.a", "forge.tech", [], q1 with { QuestionVersion = 2 })]), p => p.Contains("does not exist"));
        Assert.Contains(ForgeSkills.Validate([S("tech.a", "forge.tech", [], q1), S("tech.b", "forge.tech", [], q1)]), p => p.Contains("in both"));
        Assert.Contains(ForgeSkills.Validate([S("tech.a", "forge.tech", [])]), p => p.Contains("incomplete"));
        Assert.Contains(ForgeSkills.Validate([S("tech.a", "forge.tech", [], q1, q1)]), p => p.Contains("in both tech.a and tech.a"));
        Assert.Contains(ForgeSkills.Validate([S("tech.a", "forge.tech", [], q1) with { RubricVersion = " " }]), p => p.Contains("incomplete"));
        Assert.Contains(ForgeSkills.Validate([S("tech.a", "forge.tech", [], q1) with { EvidenceType = "" }]), p => p.Contains("incomplete"));
        Assert.Contains(ForgeSkills.Validate([S("tech.b", "forge.tech", [], q2), S("tech.a", "forge.tech", ["tech.b", "tech.b"], q1)]), p => p.Contains("duplicate prerequisite"));
    }

    [Fact]
    public void Prerequisites_stay_inside_the_division()
    {
        var other = ForgeDivisions.All.First(d => d.Key != "forge.tech").Key;
        var q1 = ForgeSkills.All[0].Questions[0];
        var q2 = ForgeSkills.All[1].Questions[0];
        var otherKey = other["forge.".Length..] + ".b";
        var problems = ForgeSkills.Validate([
            new("tech.a", "forge.tech", 1, "A", [otherKey], ForgeSkills.RubricVersion, ForgeSkills.TrainingAttempts, [q1]),
            new(otherKey, other, 1, "B", [], ForgeSkills.RubricVersion, ForgeSkills.TrainingAttempts, [q2])]);
        Assert.Equal([$"tech.a: prerequisite {otherKey} is in another division."], problems);
    }
}
