namespace Jarvis.Orchestrator.Lab;

/// <summary>An algorithm request for the free calculator: a sort or binary search of <see cref="Values"/>, or a walk over a graph.</summary>
public sealed record LabAlgorithmRequest(string Algorithm, IReadOnlyList<int>? Values = null, int? Target = null, int? Nodes = null,
    IReadOnlyList<LabEdge>? Edges = null, int? Start = null);
public sealed record LabEdge(int From, int To);

/// <summary>An exercise as listed: the task and its fixed inputs, never a solution (none is stored; the pinned calculator computes it).</summary>
public sealed record LabExerciseView(Guid Id, int Version, string Key, string Kind, string Title, string Task, string CalculatorVersion,
    IReadOnlyList<string> Criteria, CapacityInput? Capacity, LabAlgorithmTask? Algorithm, DataModel? Model,
    // ADR 0055 §3: set only while this exercise version is an open exam step. Omitted otherwise, so the view keeps its shape.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Withheld = null);

/// <summary>
/// ADR 0055 §3a: free calculation outside any task. Each call returns the full result and stores nothing. While a lab exercise is an
/// open exam step, the calculator refuses that exercise's exact inputs (409), so the task can't be solved by pasting it in.
/// </summary>
public static class LabCalculators
{
    public static AlgorithmTrace Algorithm(LabAlgorithmRequest? request)
    {
        // E217-1: a missing algorithm or a null edge is refused before any projection.
        Runtime.Guard.Require(request is not null && !string.IsNullOrWhiteSpace(request.Algorithm), 400, "Name the algorithm.");
        Runtime.Guard.Require(request!.Edges is null || request.Edges.Count <= AlgorithmLab.MaxEdges && request.Edges.All(e => e is not null), 400,
            $"Give at most {AlgorithmLab.MaxEdges} edges, each joining two nodes.");
        // E225-1: a field the chosen algorithm doesn't use is refused, not ignored, so the inputs that are matched against an open exam
        // task are exactly the inputs the calculation uses (a sort with a stray target is not a different task).
        var walk = request.Algorithm is "bfs" or "dfs";
        Runtime.Guard.Require(walk ? request is { Values: null, Target: null } : request is { Nodes: null, Edges: null, Start: null }, 400,
            walk ? "A graph walk takes nodes, edges and a start, not values or a target." : "A sort or search takes values, not nodes, edges or a start.");
        Runtime.Guard.Require(request.Target is null || request.Algorithm == "binary-search", 400, "Only binary search takes a target.");
        return Run(request);
    }

    private static AlgorithmTrace Run(LabAlgorithmRequest request) => request.Algorithm switch
    {
        "binary-search" => AlgorithmLab.BinarySearch(request.Values ?? [], request.Target ?? throw Missing("target")),
        "bfs" or "dfs" => AlgorithmLab.Walk(request.Algorithm, request.Nodes ?? throw Missing("node count"),
            (request.Edges ?? []).Select(e => (e.From, e.To)).ToArray(), request.Start ?? 0),
        _ => AlgorithmLab.Sort(request.Algorithm, request.Values ?? []),
    };

    public static LabExerciseView View(LabExercise e, IReadOnlySet<(Guid QuestionId, int Version)>? withheld = null) =>
        new(e.Id, e.Version, e.Key, e.Kind, e.Title, e.Task, e.CalculatorVersion, e.Criteria, e.Capacity, e.Algorithm, e.Model,
            withheld?.Contains((e.Id, e.Version)) == true ? true : null);

    public const string OpenExamTask = "That's your open exam task. Finish or reveal it first.";

    /// <summary>The lab exercises that are open exam steps now, from the same state read as the request (ADR 0052 withholding).</summary>
    public static IEnumerable<LabExercise> OpenTasks(Runtime.RuntimeState state)
    {
        var withheld = Training.ExamPolicy.Withheld(state);
        return withheld.Count == 0 ? [] : LabExercises.All.Where(e => withheld.Contains((e.Id, e.Version)));
    }

    // Exact inputs only: any other numbers compute as usual.
    public static void RequireNotOpenTask(Runtime.RuntimeState state, CapacityInput input) =>
        Runtime.Guard.Require(!OpenTasks(state).Any(e => e.Capacity == input), 409, OpenExamTask);
    public static void RequireNotOpenTask(Runtime.RuntimeState state, LabAlgorithmRequest request) =>
        Runtime.Guard.Require(!OpenTasks(state).Any(e => e.Algorithm is { } t && t.Algorithm == request.Algorithm && t.Target == request.Target &&
            request.Values is { } v && t.Values.SequenceEqual(v)), 409, OpenExamTask);
    public static void RequireNotOpenTask(Runtime.RuntimeState state, DataModel model) =>
        Runtime.Guard.Require(!OpenTasks(state).Any(e => e.Model is not null && Same(e.Model, model)), 409, OpenExamTask);
    private static bool Same(DataModel a, DataModel b) =>
        System.Text.Json.JsonSerializer.Serialize(a with { Dependencies = a.Dependencies ?? [] }) == System.Text.Json.JsonSerializer.Serialize(b with { Dependencies = b.Dependencies ?? [] });

    private static Runtime.DomainException Missing(string what) => new(400, $"Give the {what}.");
}
