using System.Globalization;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Lab;

/// <summary>An algorithm task in an exercise: a sort of <see cref="Values"/>, or a binary search for <see cref="Target"/>.</summary>
public sealed record LabAlgorithmTask(string Algorithm, IReadOnlyList<int> Values, int? Target = null);

/// <summary>
/// ADR 0055 §2: an authored lab exercise, a question with a stable id and version. Its inputs, calculator version and rubric version
/// are fixed by the version, so a graded attempt can be replayed against exactly what it answered. <see cref="Criteria"/> are what the
/// owner predicts; the solution is never stored here, only computed by the pinned calculator.
/// </summary>
public sealed record LabExercise(Guid Id, int Version, string Key, string Kind, string Title, string Task, string CalculatorVersion, string RubricVersion,
    IReadOnlyList<string> Criteria, CapacityInput? Capacity = null, LabAlgorithmTask? Algorithm = null, DataModel? Model = null);

/// <summary>
/// The authored lab exercises and their deterministic grading. This set is deliberately separate from <c>QuestionBank</c>: only the
/// opt-in resolver (<see cref="Jarvis.Orchestrator.Training.AuthoredQuestions"/>) reaches it, for an exam drill start and its submit.
/// </summary>
public static class LabExercises
{
    public const string Capacity = "capacity", Algorithm = "algorithm", DataModelKind = "data-model";
    public const string CapacityRubric = "capacity-rubric-v1", AlgorithmRubric = "algorithms-rubric-v1", DataModelRubric = "data-model-rubric-v1";
    public const int MaxFigures = 20, MaxResult = AlgorithmLab.MaxElements, MaxFindings = 40;
    public const string ReplayUnavailable = "Replay unavailable for this version: the calculator it was graded with is no longer here.";

    public static IReadOnlyList<LabExercise> All { get; } =
    [
        new(Guid.Parse("0f4a3c52-6f0e-4c55-9b8e-1a7d2c0b5501"), 1, "capacity-orders", Capacity, "Size an order service",
            "1,200 requests a second at peak, 2,000-byte payloads, half of them writes, kept 7 days with 2 copies. Each worker handles 200 " +
            "requests a second, with 25% headroom. Predict the workers, the bandwidth and the storage for the retention period.",
            CapacityLab.Version, CapacityRubric, ["Workers (workers)", "Bandwidth (bytes/s)", "Storage for retention (GB)"],
            Capacity: new(1_200, 2_000, 0.5, 7, 200, 25, 2)),
        new(Guid.Parse("0f4a3c52-6f0e-4c55-9b8e-1a7d2c0b5502"), 1, "capacity-events", Capacity, "Size an event log",
            "5,000 events a second at peak, 500 bytes each, all writes, kept 30 days with 3 copies. Each worker handles 1,000 events a " +
            "second, with 20% headroom. Predict the workers and the writes per day.",
            CapacityLab.Version, CapacityRubric, ["Workers (workers)", "Writes per day (writes/day)"],
            Capacity: new(5_000, 500, 1, 30, 1_000, 20, 3)),
        new(Guid.Parse("0f4a3c52-6f0e-4c55-9b8e-1a7d2c0b5503"), 1, "insertion-sort-three", Algorithm, "Insertion sort by hand",
            "Sort [3, 1, 2] with insertion sort. Predict the result, the comparisons and the swaps.",
            AlgorithmLab.Version, AlgorithmRubric, ["Result", "Comparisons", "Swaps"], Algorithm: new("insertion-sort", [3, 1, 2])),
        new(Guid.Parse("0f4a3c52-6f0e-4c55-9b8e-1a7d2c0b5504"), 1, "binary-search-nine", Algorithm, "Binary search by hand",
            "Search [1, 3, 5, 7, 9] for 9 with binary search. Predict the index found and the comparisons.",
            AlgorithmLab.Version, AlgorithmRubric, ["Result", "Comparisons"], Algorithm: new("binary-search", [1, 3, 5, 7, 9], 9)),
        new(Guid.Parse("0f4a3c52-6f0e-4c55-9b8e-1a7d2c0b5505"), 1, "order-lines-model", DataModelKind, "Check an order model",
            "OrderLine has the key (order_id, product_id) and product_name, which depends on product_id alone. Customer has no key and " +
            "the columns phone1, phone2 and name. Predict every finding, as rule@entity.",
            DataModelLab.Version, DataModelRubric, ["Findings"],
            Model: new([new("OrderLine", [new("order_id", "primary"), new("product_id", "primary"), new("product_name"), new("qty")]),
                        new("Customer", [new("phone1"), new("phone2"), new("name")])],
                [], [new("OrderLine", ["product_id"], ["product_name"])])),
    ];

    public static LabExercise? Find(Guid id, int version) => All.SingleOrDefault(x => x.Id == id && x.Version == version);
    /// <summary>The current version of a lab exercise, or null.</summary>
    public static LabExercise? Current(Guid id) => All.Where(x => x.Id == id).MaxBy(x => x.Version);

    /// <summary>
    /// The exercise as a training question (ADR 0055 plan slice 3): same id and version, capacity and data-model under system design and
    /// algorithms under C#; the prompt is the task, and the reference is the worked solution, computed now by the pinned calculator.
    /// </summary>
    public static TrainingQuestion AsQuestion(LabExercise exercise) => new(exercise.Id, exercise.Version,
        exercise.Kind == Algorithm ? LearningDomain.CSharpDotNet : LearningDomain.SystemDesign, exercise.Title, exercise.Task,
        "Worked solution: " + Canonical(exercise, Solution(exercise)), [], "");

    /// <summary>The prediction that meets every criterion, computed by the exercise's pinned calculator.</summary>
    public static LabPrediction Solution(LabExercise exercise) => exercise.Kind switch
    {
        Capacity when exercise.CalculatorVersion == CapacityLab.Version && exercise.Capacity is not null =>
            new(Figures: CapacityLab.Estimate(exercise.Capacity).Figures.ToDictionary(f => $"{f.Name} ({f.Unit})", f => f.Value)),
        Algorithm when exercise.CalculatorVersion == AlgorithmLab.Version && exercise.Algorithm is { } task =>
            (task.Target is { } target ? AlgorithmLab.BinarySearch(task.Values, target) : AlgorithmLab.Sort(task.Algorithm, task.Values)) is var trace
                ? new(Result: trace.Result, Comparisons: trace.Comparisons, Swaps: trace.Swaps) : null!,
        DataModelKind when exercise.CalculatorVersion == DataModelLab.Version && exercise.Model is not null =>
            new(Findings: DataModelLab.Check(exercise.Model).Findings.Select(f => $"{f.Rule}@{f.Entity}").ToArray()),
        _ => throw new DomainException(409, ReplayUnavailable),
    };
    private static readonly IReadOnlySet<Guid> Ids = All.Select(x => x.Id).ToHashSet();
    /// <summary>Whether a question id is a lab exercise (any version).</summary>
    public static bool Contains(Guid questionId) => Ids.Contains(questionId);

    /// <summary>
    /// Grades a prediction against the exercise's pinned calculator. A calculator version that is no longer present is reported
    /// (409), never replaced by the current one. Each criterion is met or not; nothing else is inferred.
    /// </summary>
    public static LabAttemptPayload Grade(LabExercise exercise, LabPrediction prediction)
    {
        RequireBounded(prediction);
        var criteria = exercise.Kind switch
        {
            Capacity => GradeCapacity(exercise, prediction),
            Algorithm => GradeAlgorithm(exercise, prediction),
            DataModelKind => GradeDataModel(exercise, prediction),
            _ => throw new DomainException(409, ReplayUnavailable),
        };
        return new(exercise.Kind, exercise.CalculatorVersion, exercise.RubricVersion, Canonical(exercise, prediction), criteria);
    }

    /// <summary>The prediction's canonical text, in the exercise's criterion order: the attempt's answer text.</summary>
    public static string Canonical(LabExercise exercise, LabPrediction prediction) => string.Join("; ", exercise.Criteria.Select(c => c + ": " + (c switch
    {
        "Result" => prediction.Result is null ? "—" : "[" + string.Join(", ", prediction.Result) + "]",
        "Comparisons" => prediction.Comparisons?.ToString(CultureInfo.InvariantCulture) ?? "—",
        "Swaps" => prediction.Swaps?.ToString(CultureInfo.InvariantCulture) ?? "—",
        "Findings" => prediction.Findings is null ? "—" : "[" + string.Join(", ", prediction.Findings.Order(StringComparer.Ordinal)) + "]",
        _ => prediction.Figures?.TryGetValue(c, out var v) == true ? v.ToString("G", CultureInfo.InvariantCulture) : "—",
    })));

    private static IReadOnlyList<LabCriterionResult> GradeCapacity(LabExercise exercise, LabPrediction prediction)
    {
        Guard.Require(exercise.CalculatorVersion == CapacityLab.Version && exercise.Capacity is not null, 409, ReplayUnavailable);
        var figures = CapacityLab.Estimate(exercise.Capacity!).Figures.ToDictionary(f => $"{f.Name} ({f.Unit})");
        return exercise.Criteria.Select(c => new LabCriterionResult(c, figures.TryGetValue(c, out var figure) &&
            prediction.Figures?.TryGetValue(c, out var predicted) == true && CapacityLab.Grade(figure, predicted))).ToArray();
    }

    private static IReadOnlyList<LabCriterionResult> GradeAlgorithm(LabExercise exercise, LabPrediction prediction)
    {
        Guard.Require(exercise.CalculatorVersion == AlgorithmLab.Version && exercise.Algorithm is not null, 409, ReplayUnavailable);
        var task = exercise.Algorithm!;
        var trace = task.Target is { } target ? AlgorithmLab.BinarySearch(task.Values, target) : AlgorithmLab.Sort(task.Algorithm, task.Values);
        return exercise.Criteria.Select(c => new LabCriterionResult(c, c switch
        {
            "Result" => prediction.Result is { } r && r.SequenceEqual(trace.Result),
            "Comparisons" => prediction.Comparisons == trace.Comparisons,
            "Swaps" => prediction.Swaps == trace.Swaps,
            _ => false,
        })).ToArray();
    }

    // The set of findings must match exactly: every finding the checker reports, and nothing else.
    private static IReadOnlyList<LabCriterionResult> GradeDataModel(LabExercise exercise, LabPrediction prediction)
    {
        Guard.Require(exercise.CalculatorVersion == DataModelLab.Version && exercise.Model is not null, 409, ReplayUnavailable);
        var actual = DataModelLab.Check(exercise.Model!).Findings.Select(f => $"{f.Rule}@{f.Entity}").ToHashSet(StringComparer.Ordinal);
        return exercise.Criteria.Select(c => new LabCriterionResult(c, c == "Findings" && prediction.Findings is { } p && actual.SetEquals(p))).ToArray();
    }

    private static void RequireBounded(LabPrediction prediction)
    {
        Guard.Require((prediction.Findings?.Count ?? 0) <= MaxFindings && (prediction.Findings?.All(f => f.Length <= 250) ?? true), 400,
            $"A prediction can list at most {MaxFindings} findings.");
        Guard.Require((prediction.Figures?.Count ?? 0) <= MaxFigures && (prediction.Figures?.All(f => f.Key.Length <= 100 && double.IsFinite(f.Value)) ?? true), 400,
            $"A prediction can give at most {MaxFigures} finite figures.");
        Guard.Require((prediction.Result?.Count ?? 0) <= MaxResult, 400, $"A predicted result can have at most {MaxResult} numbers.");
        Guard.Require(prediction.Comparisons is null or >= 0 && prediction.Swaps is null or >= 0, 400, "Counts can't be negative.");
    }
}
