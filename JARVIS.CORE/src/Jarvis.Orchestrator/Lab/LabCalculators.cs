namespace Jarvis.Orchestrator.Lab;

/// <summary>An algorithm request for the free calculator: a sort or binary search of <see cref="Values"/>, or a walk over a graph.</summary>
public sealed record LabAlgorithmRequest(string Algorithm, IReadOnlyList<int>? Values = null, int? Target = null, int? Nodes = null,
    IReadOnlyList<LabEdge>? Edges = null, int? Start = null);
public sealed record LabEdge(int From, int To);

/// <summary>An exercise as listed: the task and its fixed inputs, never a solution (none is stored; the pinned calculator computes it).</summary>
public sealed record LabExerciseView(Guid Id, int Version, string Key, string Kind, string Title, string Task, string CalculatorVersion,
    IReadOnlyList<string> Criteria, CapacityInput? Capacity, LabAlgorithmTask? Algorithm, DataModel? Model);

/// <summary>
/// ADR 0055 §3a: free calculation outside any task. Each call returns the full result and stores nothing. (The refusal of an open
/// independent task's exact inputs lands with the exam integration, when such tasks can exist; none can be started today.)
/// </summary>
public static class LabCalculators
{
    public static AlgorithmTrace Algorithm(LabAlgorithmRequest? request)
    {
        // E217-1: a missing algorithm or a null edge is refused before any projection.
        Runtime.Guard.Require(request is not null && !string.IsNullOrWhiteSpace(request.Algorithm), 400, "Name the algorithm.");
        Runtime.Guard.Require(request!.Edges is null || request.Edges.Count <= AlgorithmLab.MaxEdges && request.Edges.All(e => e is not null), 400,
            $"Give at most {AlgorithmLab.MaxEdges} edges, each joining two nodes.");
        return Run(request);
    }

    private static AlgorithmTrace Run(LabAlgorithmRequest request) => request.Algorithm switch
    {
        "binary-search" => AlgorithmLab.BinarySearch(request.Values ?? [], request.Target ?? throw Missing("target")),
        "bfs" or "dfs" => AlgorithmLab.Walk(request.Algorithm, request.Nodes ?? throw Missing("node count"),
            (request.Edges ?? []).Select(e => (e.From, e.To)).ToArray(), request.Start ?? 0),
        _ => AlgorithmLab.Sort(request.Algorithm, request.Values ?? []),
    };

    public static LabExerciseView View(LabExercise e) =>
        new(e.Id, e.Version, e.Key, e.Kind, e.Title, e.Task, e.CalculatorVersion, e.Criteria, e.Capacity, e.Algorithm, e.Model);

    private static Runtime.DomainException Missing(string what) => new(400, $"Give the {what}.");
}
