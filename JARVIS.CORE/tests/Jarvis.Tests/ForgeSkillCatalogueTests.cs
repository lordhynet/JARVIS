using Jarvis.Contracts;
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
        Assert.All(ForgeSkills.All, s => Assert.Equal("forge.tech", s.DivisionKey));
        var covered = ForgeSkills.All.SelectMany(s => s.Questions).Select(q => q.QuestionId).ToArray();
        Assert.Equal(covered.Length, covered.Distinct().Count());
        Assert.Equal(QuestionBank.All.Select(q => q.Id).OrderBy(id => id), covered.OrderBy(id => id));
        Assert.All(ForgeSkills.All, s => Assert.Equal(ForgeSkills.RubricVersion, s.RubricVersion));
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
