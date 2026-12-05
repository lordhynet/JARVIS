using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Tests;

// ADR 0055 slice 2: traces of Core's fixed implementations, checked against hand-worked examples. Pure; nothing is executed from input.
public sealed class AlgorithmLabTests
{
    [Theory]
    [InlineData("insertion-sort")]
    [InlineData("merge-sort")]
    [InlineData("quick-sort")]
    public void Every_sort_sorts_and_its_last_state_is_the_result(string algorithm)
    {
        int[] input = [5, 2, 9, 1, 5, 6, -3, 0];
        var t = AlgorithmLab.Sort(algorithm, input);
        Assert.Equal(input.Order(), t.Result);
        Assert.Equal(t.Result, t.Steps[^1].State);
        Assert.Equal("done", t.Steps[^1].Operation);
        Assert.Equal(input, t.Input);
        Assert.Equal(Enumerable.Range(0, t.Steps.Count), t.Steps.Select(s => s.Index));
        Assert.Equal((t.Comparisons, t.Swaps), (t.Steps[^1].Comparisons, t.Steps[^1].Swaps));
    }

    [Fact]
    public void Insertion_sort_matches_a_hand_worked_trace()
    {
        // [3,1,2]: compare(0,1) swap(0,1) → [1,3,2]; compare(1,2) swap(1,2) → [1,2,3]; compare(0,1) no swap.
        var t = AlgorithmLab.Sort("insertion-sort", [3, 1, 2]);
        Assert.Equal(["compare", "swap", "compare", "swap", "compare", "done"], t.Steps.Select(s => s.Operation));
        Assert.Equal([1, 3, 2], t.Steps[1].State);
        Assert.Equal([1, 2, 3], t.Steps[3].State);
        Assert.Equal((3, 2), (t.Comparisons, t.Swaps));
    }

    [Fact]
    public void Merge_sort_counts_its_comparisons()
    {
        // [4,3,2,1]: merge([4],[3]) 1, merge([2],[1]) 1, merge([3,4],[1,2]) 2 = 4 comparisons, no swaps.
        var t = AlgorithmLab.Sort("merge-sort", [4, 3, 2, 1]);
        Assert.Equal((4, 0), (t.Comparisons, t.Swaps));
        Assert.Equal(3, t.Steps.Count(s => s.Operation == "split"));
        Assert.Equal(3, t.Steps.Count(s => s.Operation == "merge"));
    }

    [Fact]
    public void Quick_sort_uses_the_last_element_as_pivot()
    {
        var t = AlgorithmLab.Sort("quick-sort", [3, 1, 2]);
        Assert.Equal("pivot 2", t.Steps[0].Note);
        Assert.Equal([1, 2, 3], t.Result);
    }

    [Fact]
    public void Binary_search_probes_the_middle_and_reports_found_or_not()
    {
        var found = AlgorithmLab.BinarySearch([1, 3, 5, 7, 9, 11, 13], 11);
        Assert.Equal([5], found.Result);
        Assert.Equal([3, 5], found.Steps.Where(s => s.Operation == "probe").Select(s => s.Involved[1]));
        Assert.Equal(2, found.Comparisons);
        var missing = AlgorithmLab.BinarySearch([1, 3, 5], 4);
        Assert.Empty(missing.Result);
        Assert.Equal("not-found", missing.Steps[^1].Operation);
    }

    [Fact]
    public void Bfs_and_dfs_visit_in_their_order_with_smallest_neighbours_first()
    {
        (int, int)[] edges = [(0, 1), (0, 2), (1, 3), (2, 3), (3, 4)];
        Assert.Equal([0, 1, 2, 3, 4], AlgorithmLab.Walk("bfs", 5, edges, 0).Result);
        Assert.Equal([0, 1, 3, 2, 4], AlgorithmLab.Walk("dfs", 5, edges, 0).Result);
        Assert.Equal([2], AlgorithmLab.Walk("bfs", 3, [], 2).Result);          // an isolated start visits only itself
    }

    [Fact]
    public void Inputs_are_bounded_and_unsupported_algorithms_refused()
    {
        int Status(Action act) => Assert.Throws<DomainException>(act).StatusCode;
        Assert.Equal(400, Status(() => AlgorithmLab.Sort("bubble-sort", [1])));
        Assert.Equal(400, Status(() => AlgorithmLab.Sort("merge-sort", [])));
        Assert.Equal(400, Status(() => AlgorithmLab.Sort("merge-sort", Enumerable.Range(0, 33).ToArray())));
        Assert.Equal(400, Status(() => AlgorithmLab.BinarySearch([3, 1], 1)));     // not sorted
        Assert.Equal(400, Status(() => AlgorithmLab.Walk("bfs", 21, [], 0)));
        Assert.Equal(400, Status(() => AlgorithmLab.Walk("dfs", 3, [(0, 3)], 0)));
        Assert.Equal(400, Status(() => AlgorithmLab.Walk("dfs", 3, [], 3)));
        Assert.Equal(400, Status(() => AlgorithmLab.Walk("bfs", 20, Enumerable.Range(0, 61).Select(i => (i % 20, (i + 1) % 20)).ToArray(), 0)));
        Assert.Equal(32, AlgorithmLab.Sort("quick-sort", Enumerable.Range(0, 32).Reverse().ToArray()).Result.Count);
    }

    // ADR 0055 §1a: within the input bounds every supported trace stays under the 5,000-step cap; the largest inputs are checked.
    [Fact]
    public void The_largest_inputs_stay_within_the_step_cap()
    {
        var worst = Enumerable.Range(0, AlgorithmLab.MaxElements).Reverse().ToArray();
        foreach (var sort in new[] { "insertion-sort", "merge-sort", "quick-sort" })
            Assert.True(AlgorithmLab.Sort(sort, worst).Steps.Count <= AlgorithmLab.MaxSteps, sort);
        var dense = Enumerable.Range(0, AlgorithmLab.MaxEdges).Select(i => (i % AlgorithmLab.MaxNodes, (i * 7 + 3) % AlgorithmLab.MaxNodes)).ToArray();
        Assert.True(AlgorithmLab.Walk("bfs", AlgorithmLab.MaxNodes, dense, 0).Steps.Count <= AlgorithmLab.MaxSteps);
        Assert.True(AlgorithmLab.Walk("dfs", AlgorithmLab.MaxNodes, dense, 0).Steps.Count <= AlgorithmLab.MaxSteps);
    }

    // E196-1: the last visible step always shows the final counters, so a step player ends on the totals it reports.
    [Fact]
    public void The_last_step_shows_the_final_counters_for_every_algorithm()
    {
        static void Ends(AlgorithmTrace t) => Assert.Equal((t.Comparisons, t.Swaps), (t.Steps[^1].Comparisons, t.Steps[^1].Swaps));
        var bfsPair = AlgorithmLab.Walk("bfs", 2, [(0, 1)], 0);                                   // visiting 1 rechecks 0 after the last visit
        Assert.Equal((2, "done"), (bfsPair.Comparisons, bfsPair.Steps[^1].Operation)); Ends(bfsPair);
        var diamond = AlgorithmLab.Walk("dfs", 5, [(0, 1), (0, 2), (1, 3), (2, 3), (3, 4)], 0);  // 2 is left on the stack and popped again
        Assert.Equal((6, "done"), (diamond.Comparisons, diamond.Steps[^1].Operation)); Ends(diamond);
        Ends(AlgorithmLab.Walk("bfs", 3, [(0, 1), (1, 2), (2, 0)], 0));                          // cyclic
        Ends(AlgorithmLab.Walk("dfs", 3, [(0, 1), (1, 2), (2, 0)], 0));
        Ends(AlgorithmLab.Walk("bfs", 3, [], 2));                                                 // isolated
        Ends(AlgorithmLab.Walk("dfs", 4, [(0, 1), (1, 2), (2, 3)], 0));                           // a path, no duplicates
        foreach (var sort in new[] { "insertion-sort", "merge-sort", "quick-sort" }) Ends(AlgorithmLab.Sort(sort, [5, 1, 4, 2, 3]));
        Ends(AlgorithmLab.BinarySearch([1, 3, 5, 7], 7)); Ends(AlgorithmLab.BinarySearch([1, 3, 5], 4));
    }

    [Fact]
    public void The_same_input_always_gives_the_same_trace()
    {
        string Json(object o) => System.Text.Json.JsonSerializer.Serialize(o);
        Assert.Equal(Json(AlgorithmLab.Sort("quick-sort", [9, 4, 7, 1])), Json(AlgorithmLab.Sort("quick-sort", [9, 4, 7, 1])));
        Assert.Equal(Json(AlgorithmLab.Walk("dfs", 4, [(0, 1), (1, 2), (2, 3)], 0)), Json(AlgorithmLab.Walk("dfs", 4, [(0, 1), (1, 2), (2, 3)], 0)));
    }
}
