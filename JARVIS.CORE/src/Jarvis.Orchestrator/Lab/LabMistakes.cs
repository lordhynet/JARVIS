using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Orchestrator.Lab;

/// <summary>A criterion still to put right: how many graded attempts missed it, and the latest one, for the existing replay.</summary>
public sealed record LabOpenMistake(string Criterion, int TimesMissed, DateTimeOffset LastMissedAt, Guid LastMissedAttemptId);
public sealed record LabMistakeEntry(Guid ExerciseId, int ExerciseVersion, string Key, string Title, IReadOnlyList<LabOpenMistake> Open);

/// <summary>
/// ADR 0087: the Lab mistake library, derived from the canonical lab attempts at each exercise's current version. A miss opens a
/// criterion; only a later unassisted attempt that meets it closes it. Attempts from a private interview's session are left out before
/// anything is worked out, also after that interview is deleted, so they neither open nor close a criterion. Nothing is stored, and no solution or prediction is returned.
/// </summary>
public static class LabMistakes
{
    public static IReadOnlyList<LabMistakeEntry> List(RuntimeState state)
    {
        var withheld = ExamPolicy.Withheld(state);
        var graded = state.TrainingAttempts.Values.Where(a => LabAttempts.IsLab(a) && !a.Skipped && a.Lab is not null &&
            Recordings.RecordedPracticePrivacy.OrdinarySession(state, a.SessionId)).ToLookup(a => a.QuestionId);
        return LabExercises.All
            .Where(e => LabExercises.Current(e.Id) == e && !ExamPolicy.IsWithheld(withheld, e.Id, e.Version))
            .Select(e => new LabMistakeEntry(e.Id, e.Version, e.Key, e.Title, Open(e, graded[e.Id])))
            .Where(entry => entry.Open.Count > 0)
            .OrderByDescending(entry => entry.Open.Max(m => m.LastMissedAt))   // stable: ties keep the catalogue order
            .ToArray();
    }

    private static IReadOnlyList<LabOpenMistake> Open(LabExercise exercise, IEnumerable<TrainingAttempt> attempts)
    {
        var current = attempts.Where(a => a.QuestionVersion == exercise.Version && a.Lab!.CalculatorVersion == exercise.CalculatorVersion &&
            a.Lab.RubricVersion == exercise.RubricVersion).OrderBy(a => a.Sequence).ToArray();
        var open = new List<LabOpenMistake>();
        foreach (var criterion in exercise.Criteria)
        {
            LabOpenMistake? mistake = null; var missed = 0;
            foreach (var attempt in current)
            {
                if (attempt.Lab!.Criteria.FirstOrDefault(c => c.Criterion == criterion) is not { } result) continue;
                if (!result.Met) mistake = new(criterion, ++missed, attempt.SubmittedAt, attempt.Id);
                else if (attempt.Assisted != true) mistake = null;
            }
            if (mistake is not null) open.Add(mistake);
        }
        return open;
    }
}
