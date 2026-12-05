using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Orchestrator.Lab;

/// <summary>A lab attempt as the Lab views show it: what was answered and how it was graded. Read from the canonical attempt.</summary>
public sealed record LabAttemptView(Guid Id, Guid ExerciseId, int ExerciseVersion, string? Key, string? Title, DateTimeOffset SubmittedAt,
    bool Skipped, bool Assisted, LabAttemptPayload? Lab);

/// <summary>
/// One attempt replayed against exactly the exercise version it answered: its task, and the worked solution from the calculator that
/// graded it. The solution is left out (Withheld) while that version is an open exam step, and replaced by a notice when the exercise
/// version or its pinned calculator is no longer here; it is never recomputed with a different version.
/// </summary>
public sealed record LabAttemptReplay(LabAttemptView Attempt, string? Task, string? Solution,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Withheld,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Notice);

/// <summary>
/// ADR 0055 plan D55-I1: the Lab attempt list and replay. They read the same canonical <see cref="TrainingAttempt"/>s that interview
/// readers leave out (<see cref="TrainingProjection.InterviewEvidence"/>), so a lab attempt appears here and only here; there is no
/// second history. Deleted attempts are never shown.
/// </summary>
public static class LabAttempts
{
    public const int MaxListed = 50;

    public static bool IsLab(TrainingAttempt attempt) => attempt.DeletedAt is null && !TrainingProjection.InterviewEvidence(attempt);

    /// <summary>The newest lab attempts first, at most <see cref="MaxListed"/>.</summary>
    public static IReadOnlyList<LabAttemptView> List(RuntimeState state) =>
        state.TrainingAttempts.Values.Where(IsLab).OrderByDescending(a => a.Sequence).Take(MaxListed).Select(View).ToArray();

    public static LabAttemptReplay Replay(RuntimeState state, Guid id)
    {
        Guard.Require(state.TrainingAttempts.TryGetValue(id, out var attempt) && IsLab(attempt), 404, "There's no lab attempt with that id.");
        var view = View(attempt!);
        var exercise = LabExercises.Find(attempt!.QuestionId, attempt.QuestionVersion);
        if (exercise is null) return new(view, null, null, null, LabExercises.ReplayUnavailable);
        if (ExamPolicy.IsWithheld(ExamPolicy.Withheld(state), exercise.Id, exercise.Version)) return new(view, exercise.Task, null, true, null);
        // The solution comes from the exercise's pinned calculator only; if the attempt was graded with another one, it is not shown.
        if (attempt.Lab is { } lab && lab.CalculatorVersion != exercise.CalculatorVersion) return new(view, exercise.Task, null, null, LabExercises.ReplayUnavailable);
        try { return new(view, exercise.Task, LabExercises.Canonical(exercise, LabExercises.Solution(exercise)), null, null); }
        catch (DomainException) { return new(view, exercise.Task, null, null, LabExercises.ReplayUnavailable); }
    }

    private static LabAttemptView View(TrainingAttempt a)
    {
        var exercise = LabExercises.Find(a.QuestionId, a.QuestionVersion);
        return new(a.Id, a.QuestionId, a.QuestionVersion, exercise?.Key, exercise?.Title, a.SubmittedAt, a.Skipped, a.Assisted == true, a.Lab);
    }
}
