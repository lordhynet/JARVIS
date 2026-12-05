using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Training;

namespace Jarvis.Tests;

// ADR 0055 slice 2b: authored lab exercises and deterministic grading against hand-computed answers, pinned versions, honest missing
// versions, bounded predictions, and no route into the training question bank yet.
public sealed class LabExercisesTests
{
    private static LabExercise Get(string key) => LabExercises.All.Single(x => x.Key == key);
    private static bool[] Met(LabExercise e, LabPrediction p) => LabExercises.Grade(e, p).Criteria.Select(c => c.Met).ToArray();

    [Fact]
    public void Capacity_exercises_grade_against_hand_computed_figures()
    {
        // ceil(1,200 ÷ 200 × 1.25) = ceil(7.5) = 8 workers; 1,200 × 2,000 = 2,400,000 bytes/s;
        // 1,200 × 0.5 × 86,400 × 2,000 × 2 copies = 207.36 GB a day, × 7 days = 1,451.52 GB.
        var orders = Get("capacity-orders");
        var right = new LabPrediction(new Dictionary<string, double>
            { ["Workers (workers)"] = 8, ["Bandwidth (bytes/s)"] = 2_400_000, ["Storage for retention (GB)"] = 1_451.52 });
        var graded = LabExercises.Grade(orders, right);
        Assert.Equal([true, true, true], graded.Criteria.Select(c => c.Met).ToArray());
        Assert.Equal((LabExercises.Capacity, "capacity-v1", LabExercises.CapacityRubric, 3), (graded.Kind, graded.CalculatorVersion, graded.RubricVersion, graded.Met));
        Assert.Equal("Workers (workers): 8; Bandwidth (bytes/s): 2400000; Storage for retention (GB): 1451.52", graded.Prediction);
        // 7 workers is under-provisioned even though it's within 15%; storage within 5% passes; a missing figure isn't met.
        Assert.Equal([false, false, true], Met(orders, new(new Dictionary<string, double> { ["Workers (workers)"] = 7, ["Storage for retention (GB)"] = 1_451.52 * 1.04 })));
        // ceil(5,000 ÷ 1,000 × 1.2) = 6 workers; 5,000 × 1 × 86,400 = 432,000,000 writes a day.
        Assert.Equal([true, true], Met(Get("capacity-events"), new(new Dictionary<string, double> { ["Workers (workers)"] = 6, ["Writes per day (writes/day)"] = 432_000_000 })));
    }

    [Fact]
    public void Algorithm_exercises_grade_result_and_counts_exactly()
    {
        // Insertion sort of [3, 1, 2]: compare 3,1 (swap), compare 3,2 (swap), compare 1,2 (stop): 3 comparisons, 2 swaps.
        Assert.Equal([true, true, true], Met(Get("insertion-sort-three"), new(Result: [1, 2, 3], Comparisons: 3, Swaps: 2)));
        Assert.Equal([true, false, true], Met(Get("insertion-sort-three"), new(Result: [1, 2, 3], Comparisons: 2, Swaps: 2)));
        // Binary search for 9 in [1, 3, 5, 7, 9]: probes 5, 7, 9: found at index 4 after 3 comparisons.
        Assert.Equal([true, true], Met(Get("binary-search-nine"), new(Result: [4], Comparisons: 3)));
        Assert.Equal("Result: [4]; Comparisons: —", LabExercises.Grade(Get("binary-search-nine"), new(Result: [4])).Prediction);
    }

    // The order model: OrderLine's product_name depends on part of the key (2NF); Customer has no key and a repeating phone group.
    [Fact]
    public void Data_model_exercises_grade_the_exact_set_of_findings()
    {
        var model = Get("order-lines-model");
        string[] right = ["primary-key@Customer", "1nf-repeating-group@Customer", "2nf-partial-dependency@OrderLine"];
        var graded = LabExercises.Grade(model, new(Findings: right));
        Assert.Equal([true], graded.Criteria.Select(c => c.Met).ToArray());
        Assert.Equal(("data-model-v1", LabExercises.DataModelRubric), (graded.CalculatorVersion, graded.RubricVersion));
        Assert.Equal("Findings: [1nf-repeating-group@Customer, 2nf-partial-dependency@OrderLine, primary-key@Customer]", graded.Prediction);
        Assert.Equal([false], Met(model, new(Findings: right[..2])));                                   // one missed
        Assert.Equal([false], Met(model, new(Findings: [.. right, "3nf-transitive-dependency@OrderLine"])));   // one extra
        Assert.Equal([false], Met(model, new()));
        Assert.Equal(400, Assert.Throws<DomainException>(() => LabExercises.Grade(model, new(Findings: Enumerable.Range(0, 41).Select(i => $"r@{i}").ToArray()))).StatusCode);
    }

    [Fact]
    public void A_missing_calculator_version_is_reported_never_substituted()
    {
        foreach (var e in LabExercises.All)
            Assert.Equal(409, Assert.Throws<DomainException>(() => LabExercises.Grade(e with { CalculatorVersion = e.CalculatorVersion + "-retired" }, new())).StatusCode);
    }

    [Fact]
    public void Exercises_have_stable_unique_identities_and_stay_out_of_the_question_bank()
    {
        Assert.Equal(LabExercises.All.Count, LabExercises.All.Select(x => x.Id).Distinct().Count());
        Assert.Equal(LabExercises.All.Count, LabExercises.All.Select(x => x.Key).Distinct().Count());
        Assert.All(LabExercises.All, e => Assert.DoesNotContain(QuestionBank.All, q => q.Id == e.Id));
        Assert.Equal("capacity-orders", LabExercises.Find(Guid.Parse("0f4a3c52-6f0e-4c55-9b8e-1a7d2c0b5501"), 1)!.Key);
        Assert.Null(LabExercises.Find(Guid.Parse("0f4a3c52-6f0e-4c55-9b8e-1a7d2c0b5501"), 2));
    }

    [Fact]
    public void Predictions_are_bounded()
    {
        var orders = Get("capacity-orders");
        Assert.Equal(400, Assert.Throws<DomainException>(() => LabExercises.Grade(orders,
            new(Enumerable.Range(0, 21).ToDictionary(i => $"f{i}", i => (double)i)))).StatusCode);
        Assert.Equal(400, Assert.Throws<DomainException>(() => LabExercises.Grade(orders, new(new Dictionary<string, double> { ["Workers (workers)"] = double.NaN }))).StatusCode);
        Assert.Equal(400, Assert.Throws<DomainException>(() => LabExercises.Grade(Get("insertion-sort-three"), new(Result: Enumerable.Range(0, 33).ToArray()))).StatusCode);
        Assert.Equal(400, Assert.Throws<DomainException>(() => LabExercises.Grade(Get("insertion-sort-three"), new(Comparisons: -1))).StatusCode);
    }
}
