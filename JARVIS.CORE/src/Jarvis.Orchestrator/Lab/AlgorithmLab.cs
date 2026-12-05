using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Lab;

/// <summary>
/// One step of a trace: the operation, the positions or nodes involved, the state after it, and running counts. State is the array for
/// sorts and searches, and the visit order so far for graph walks.
/// </summary>
public sealed record AlgorithmStep(int Index, string Operation, IReadOnlyList<int> Involved, IReadOnlyList<int> State, int Comparisons, int Swaps,
    string? Note = null);

public sealed record AlgorithmTrace(string Algorithm, string Version, IReadOnlyList<int> Input, IReadOnlyList<AlgorithmStep> Steps,
    IReadOnlyList<int> Result, int Comparisons, int Swaps);

/// <summary>
/// ADR 0055 §1: step traces of Core's own fixed implementations for a supported set of algorithms, on bounded input. Nothing the owner
/// writes is executed; the same input always gives the same trace.
/// </summary>
public static class AlgorithmLab
{
    public const string Version = "algorithms-v1";
    public const int MaxElements = 32, MaxNodes = 20, MaxEdges = 60, MaxSteps = 5_000;
    public static readonly IReadOnlyList<string> Supported = ["insertion-sort", "merge-sort", "quick-sort", "binary-search", "bfs", "dfs"];

    private sealed class Recorder(IReadOnlyList<int> input)
    {
        public readonly List<AlgorithmStep> Steps = [];
        public int Comparisons, Swaps;
        // ADR 0055 §1a: the total work is bounded too, not only the input size.
        public void Add(string op, IReadOnlyList<int> involved, IReadOnlyList<int> state, string? note = null)
        {
            Guard.Require(Steps.Count < MaxSteps, 400, $"That trace would take more than {MaxSteps} steps.");
            AddStep(op, involved, state, note);
        }
        private void AddStep(string op, IReadOnlyList<int> involved, IReadOnlyList<int> state, string? note) =>
            Steps.Add(new(Steps.Count, op, involved.ToArray(), state.ToArray(), Comparisons, Swaps, note));
        public AlgorithmTrace Done(string name, IReadOnlyList<int> result) => new(name, Version, input.ToArray(), Steps, result.ToArray(), Comparisons, Swaps);
    }

    public static AlgorithmTrace Sort(string algorithm, IReadOnlyList<int> values)
    {
        Guard.Require(values is { Count: >= 1 and <= MaxElements }, 400, $"Give between 1 and {MaxElements} numbers.");
        var a = values.ToArray(); var r = new Recorder(values);
        switch (algorithm)
        {
            case "insertion-sort":
                for (var i = 1; i < a.Length; i++)
                    for (var j = i; j > 0; j--)
                    {
                        r.Comparisons++; r.Add("compare", [j - 1, j], a);
                        if (a[j - 1] <= a[j]) break;
                        (a[j - 1], a[j]) = (a[j], a[j - 1]); r.Swaps++; r.Add("swap", [j - 1, j], a);
                    }
                break;
            case "merge-sort":
                MergeSort(a, 0, a.Length - 1, r);
                break;
            case "quick-sort":
                QuickSort(a, 0, a.Length - 1, r);
                break;
            default:
                throw new DomainException(400, "That sort isn't supported. Supported: insertion-sort, merge-sort, quick-sort.");
        }
        r.Add("done", [], a);
        return r.Done(algorithm, a);
    }

    private static void MergeSort(int[] a, int lo, int hi, Recorder r)
    {
        if (lo >= hi) return;
        var mid = lo + (hi - lo) / 2;
        r.Add("split", [lo, mid, hi], a);
        MergeSort(a, lo, mid, r); MergeSort(a, mid + 1, hi, r);
        var merged = new List<int>(hi - lo + 1); int i = lo, j = mid + 1;
        while (i <= mid && j <= hi) { r.Comparisons++; merged.Add(a[i] <= a[j] ? a[i++] : a[j++]); }
        while (i <= mid) merged.Add(a[i++]);
        while (j <= hi) merged.Add(a[j++]);
        for (var k = 0; k < merged.Count; k++) a[lo + k] = merged[k];
        r.Add("merge", [lo, mid, hi], a);
    }

    // Lomuto partition with the last element as pivot.
    private static void QuickSort(int[] a, int lo, int hi, Recorder r)
    {
        if (lo >= hi) return;
        var pivot = a[hi]; var store = lo;
        r.Add("pivot", [hi], a, $"pivot {pivot}");
        for (var i = lo; i < hi; i++)
        {
            r.Comparisons++; r.Add("compare", [i, hi], a);
            if (a[i] >= pivot) continue;
            if (i != store) { (a[i], a[store]) = (a[store], a[i]); r.Swaps++; r.Add("swap", [i, store], a); }
            store++;
        }
        if (store != hi) { (a[store], a[hi]) = (a[hi], a[store]); r.Swaps++; r.Add("swap", [store, hi], a); }
        QuickSort(a, lo, store - 1, r); QuickSort(a, store + 1, hi, r);
    }

    /// <summary>Binary search on sorted input; the result is [index] when found, or [] when not.</summary>
    public static AlgorithmTrace BinarySearch(IReadOnlyList<int> sorted, int target)
    {
        Guard.Require(sorted is { Count: >= 1 and <= MaxElements }, 400, $"Give between 1 and {MaxElements} numbers.");
        for (var k = 1; k < sorted.Count; k++) Guard.Require(sorted[k - 1] <= sorted[k], 400, "Binary search needs the numbers sorted.");
        var r = new Recorder(sorted); int lo = 0, hi = sorted.Count - 1;
        while (lo <= hi)
        {
            var mid = lo + (hi - lo) / 2;
            r.Comparisons++; r.Add("probe", [lo, mid, hi], sorted, $"look at {sorted[mid]}");
            if (sorted[mid] == target) { r.Add("found", [mid], sorted); return r.Done("binary-search", [mid]); }
            if (sorted[mid] < target) lo = mid + 1; else hi = mid - 1;
        }
        r.Add("not-found", [], sorted);
        return r.Done("binary-search", []);
    }

    /// <summary>BFS or DFS from <paramref name="start"/> over nodes 0..n-1; neighbours are visited in ascending order. Result is the visit order.</summary>
    public static AlgorithmTrace Walk(string algorithm, int nodes, IReadOnlyList<(int From, int To)> edges, int start)
    {
        Guard.Require(algorithm is "bfs" or "dfs", 400, "That walk isn't supported. Supported: bfs, dfs.");
        Guard.Require(nodes is >= 1 and <= MaxNodes, 400, $"Give between 1 and {MaxNodes} nodes.");
        Guard.Require(edges.Count <= MaxEdges, 400, $"Give at most {MaxEdges} edges.");
        Guard.Require(start >= 0 && start < nodes, 400, "The start node must be one of the nodes.");
        foreach (var (f, t) in edges) Guard.Require(f >= 0 && f < nodes && t >= 0 && t < nodes, 400, "Every edge must join two of the nodes.");
        var adjacent = Enumerable.Range(0, nodes).Select(n => edges.Where(e => e.From == n).Select(e => e.To)
            .Concat(edges.Where(e => e.To == n).Select(e => e.From)).Distinct().Order().ToArray()).ToArray();
        var r = new Recorder([]); var seen = new bool[nodes]; var order = new List<int>();
        if (algorithm == "bfs")
        {
            var queue = new Queue<int>(); queue.Enqueue(start); seen[start] = true; r.Add("enqueue", [start], order);
            while (queue.Count > 0)
            {
                var n = queue.Dequeue(); order.Add(n); r.Add("visit", [n], order);
                foreach (var m in adjacent[n]) { r.Comparisons++; if (seen[m]) continue; seen[m] = true; queue.Enqueue(m); r.Add("enqueue", [m], order); }
            }
        }
        else
        {
            var stack = new Stack<int>(); stack.Push(start); r.Add("push", [start], order);
            while (stack.Count > 0)
            {
                var n = stack.Pop(); r.Comparisons++;
                if (seen[n]) continue;
                seen[n] = true; order.Add(n); r.Add("visit", [n], order);
                // Pushed in descending order so the smallest neighbour is visited first.
                foreach (var m in adjacent[n].Reverse()) if (!seen[m]) { stack.Push(m); r.Add("push", [m], order); }
            }
        }
        // E196-1: checks after the last visit (seen neighbours, duplicate pops) are counted, so a terminal step shows the final counters.
        r.Add("done", [], order);
        return r.Done(algorithm, order);
    }
}
