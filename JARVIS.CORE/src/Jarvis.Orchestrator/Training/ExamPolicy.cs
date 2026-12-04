using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Training;

/// <summary>
/// ADR 0052 §2: one owner-scoped withholding rule. A question version is withheld while any live exam drill has an open step for it
/// (not closed by a saved attempt, a skip or a cancel). Computed from the same state read that builds a response, and applied to every
/// drill view, exam or ordinary, old or new. With no open exam step nothing changes, so legacy responses are byte-identical.
/// </summary>
public static class ExamPolicy
{
    public static bool Open(TrainingDrill drill, int stepIndex) =>
        drill.Exam is { } exam && drill.Status == "Active" && !exam.ClosedSteps.Contains(stepIndex);

    public static IReadOnlySet<(Guid QuestionId, int Version)> Withheld(RuntimeState state)
    {
        var withheld = new HashSet<(Guid, int)>();
        foreach (var drill in state.TrainingDrills.Values)
            if (drill.Exam is not null && drill.Status == "Active")
                foreach (var step in drill.Steps)
                    if (Open(drill, step.Index)) withheld.Add((step.QuestionId, step.QuestionVersion));
        return withheld;
    }

    public static bool IsWithheld(IReadOnlySet<(Guid QuestionId, int Version)> withheld, Guid questionId, int version) =>
        withheld.Count > 0 && withheld.Contains((questionId, version));

    /// <summary>The drill as it may be shown: each step whose question version is withheld has an empty reference and Withheld set.</summary>
    public static TrainingDrill Project(TrainingDrill drill, IReadOnlySet<(Guid QuestionId, int Version)> withheld)
    {
        if (withheld.Count == 0 || !drill.Steps.Any(s => withheld.Contains((s.QuestionId, s.QuestionVersion)))) return drill;
        return drill with
        {
            Steps = drill.Steps.Select(s => withheld.Contains((s.QuestionId, s.QuestionVersion)) ? s with { Reference = "", Withheld = true } : s).ToArray()
        };
    }

    /// <summary>An exam closes a step when its attempt is saved, and every step when cancelled. ClosedSteps only grows.</summary>
    public static TrainingDrill Close(TrainingDrill drill, IEnumerable<int> steps) => drill.Exam is { } exam
        ? drill with { Exam = exam with { ClosedSteps = exam.ClosedSteps.Concat(steps).Distinct().Order().ToArray() } }
        : drill;
}
