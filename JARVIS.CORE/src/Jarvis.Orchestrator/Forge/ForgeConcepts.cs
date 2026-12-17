using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Forge;

/// <summary>ADR 0088: TECH skills, worked explanations and Lab exercises, joined by authored or exactly derived links.</summary>
public sealed record ForgeConceptGraph(IReadOnlyList<ForgeConceptSkill> Skills, IReadOnlyList<ForgeConceptExplanation> Explanations,
    IReadOnlyList<ForgeConceptExercise> Exercises);

/// <summary>
/// One skill: the skills it needs, the explanations that help with it, the Lab exercises that practise it, what is still to put right,
/// and StartHere, its direct prerequisites that also have something to put right. StartHere is a suggestion, never a cause.
/// </summary>
public sealed record ForgeConceptSkill(string Key, int Version, string Title, IReadOnlyList<string> Needs, IReadOnlyList<string> Explanations,
    IReadOnlyList<string> Exercises, IReadOnlyList<ForgeSkillRevisit> Revisit, IReadOnlyList<LabMistakeEntry> LabMistakes,
    IReadOnlyList<string> StartHere);
public sealed record ForgeConceptExplanation(string Id, int Version, string Title, IReadOnlyList<string> HelpsWith);
/// <summary>Practises is null when no current skill fits the exercise.</summary>
public sealed record ForgeConceptExercise(Guid Id, int Version, string Key, string Title, string? Practises);

/// <summary>ADR 0088 slice 1: the concept graph. Computed on request from authored content and the owner's attempts; never stored.</summary>
public static class ForgeConcepts
{
    /// <summary>The skill each Lab exercise version practises, chosen by hand. A new exercise version needs its own line.</summary>
    public static IReadOnlyDictionary<(string Key, int Version), string?> Practises { get; } = new Dictionary<(string, int), string?>
    {
        [("capacity-orders", 1)] = "tech.system-design-basics",
        [("capacity-events", 1)] = "tech.system-design-basics",
        [("insertion-sort-three", 1)] = "tech.algorithms",
        [("binary-search-nine", 1)] = "tech.algorithms",
        [("order-lines-model", 1)] = null,   // no current skill covers table design and normalisation
    };

    public static IReadOnlyList<ForgeSkill> Skills { get; } = ForgeSkills.All.Where(s => s.DivisionKey == "forge.tech").ToArray();

    public static ForgeConceptGraph Build(RuntimeState state, DateTimeOffset now)
    {
        // The graph shows no card-based score, so no learning card is read.
        var scores = ForgeSkillScores.Build(Skills, ForgeSkillService.Evidence(state, Skills), new Dictionary<Guid, LearningItem>(), now)
            .Skills.ToDictionary(s => s.Key, StringComparer.Ordinal);
        var exercises = LabExercises.All.Where(e => LabExercises.Current(e.Id) == e)
            .Select(e => new ForgeConceptExercise(e.Id, e.Version, e.Key, e.Title, Practises.GetValueOrDefault((e.Key, e.Version)))).ToArray();
        var practises = exercises.ToDictionary(e => e.Id, e => e.Practises);
        var mistakes = LabMistakes.List(state).ToLookup(m => practises.GetValueOrDefault(m.ExerciseId));
        // "Helps with": the explanation and the skill reference the same question id and version.
        var explanations = LabExplanationCatalog.Build().Select(x => new ForgeConceptExplanation(x.Id, x.Version, x.Title, Skills
            .Where(s => s.Questions.Any(q => x.Practice?.Any(p => p.QuestionId == q.QuestionId && p.QuestionVersion == q.QuestionVersion) == true))
            .Select(s => s.Key).ToArray())).ToArray();
        bool NeedsWork(string key) => scores[key].Revisit.Count > 0 || mistakes[key].Any();

        return new(Skills.Select(s => new ForgeConceptSkill(s.Key, s.Version, s.Title, s.Prerequisites,
            explanations.Where(x => x.HelpsWith.Contains(s.Key)).Select(x => x.Id).ToArray(),
            exercises.Where(e => e.Practises == s.Key).Select(e => e.Key).ToArray(),
            scores[s.Key].Revisit, mistakes[s.Key].ToArray(),
            NeedsWork(s.Key) ? s.Prerequisites.Where(NeedsWork).ToArray() : [])).ToArray(), explanations, exercises);
    }
}
