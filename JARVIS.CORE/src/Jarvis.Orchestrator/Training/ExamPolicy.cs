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
        // ADR 0055 (E224-3): a lab step stores no solution; while it may be shown, its worked solution is computed now by the exercise
        // version's pinned calculator. A withheld lab step keeps its empty reference and is marked below like any other step.
        if (drill.Steps.Any(s => Lab.LabExercises.Contains(s.QuestionId)))
            drill = drill with { Steps = drill.Steps.Select(s => Lab.LabExercises.Contains(s.QuestionId) && !withheld.Contains((s.QuestionId, s.QuestionVersion))
                ? s with { Reference = Lab.LabExercises.WorkedSolution(s.QuestionId, s.QuestionVersion) } : s).ToArray() };
        if (withheld.Count == 0 || !drill.Steps.Any(s => withheld.Contains((s.QuestionId, s.QuestionVersion)))) return drill;
        return drill with
        {
            Steps = drill.Steps.Select(s => withheld.Contains((s.QuestionId, s.QuestionVersion)) ? s with { Reference = "", Withheld = true } : s).ToArray()
        };
    }

    /// <summary>A bank question as it may be shown: a withheld version has no reference and no follow-ups.</summary>
    public static TrainingQuestion Project(TrainingQuestion question, IReadOnlySet<(Guid QuestionId, int Version)> withheld) =>
        IsWithheld(withheld, question.Id, question.Version) ? question with { Reference = "", FollowUps = [], Withheld = true } : question;

    /// <summary>
    /// A card as it may be shown. Cards carry no question version, so the rule is conservative by identity: the card of a question with
    /// any withheld version shows its prompt only. A missing version is never taken as safe to disclose.
    /// </summary>
    public static LearningItem Project(LearningItem card, IReadOnlySet<(Guid QuestionId, int Version)> withheld) =>
        withheld.Count > 0 && withheld.Any(w => w.QuestionId == card.Id) ? card with { Answer = "" } : card;

    /// <summary>
    /// An attempt as it may be shown (review E201-1 R3): AI-written feedback is built from the reference, so while any version of the
    /// attempt's question is withheld, the rationale of every AI assessment is left out. The owner's own answer, the scores and the
    /// evidence quoted from that answer stay; stored history is unchanged, and the canonical assessment (derived from the list) agrees.
    /// </summary>
    public static TrainingAttempt Project(TrainingAttempt attempt, IReadOnlySet<(Guid QuestionId, int Version)> withheld) =>
        withheld.Count > 0 && withheld.Any(w => w.QuestionId == attempt.QuestionId) && attempt.Assessments.Any(Ai)
            ? attempt with { Assessments = attempt.Assessments.Select(a => Ai(a) ? a with { Scores = a.Scores.Select(s => s with { Rationale = null }).ToArray() } : a).ToArray() }
            : attempt;
    private static bool Ai(TrainingAssessment assessment) => assessment.Source.StartsWith("ai:", StringComparison.Ordinal);

    /// <summary>An exam closes a step when its attempt is saved, and every step when cancelled. ClosedSteps only grows.</summary>
    public static TrainingDrill Close(TrainingDrill drill, IEnumerable<int> steps) => drill.Exam is { } exam
        ? drill with { Exam = exam with { ClosedSteps = exam.ClosedSteps.Concat(steps).Distinct().Order().ToArray() } }
        : drill;
}
