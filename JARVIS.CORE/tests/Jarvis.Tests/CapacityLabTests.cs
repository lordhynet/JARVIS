using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Tests;

// ADR 0055 slice 1: the capacity calculator against hand-computed examples. Pure; no model, no storage.
public sealed class CapacityLabTests
{
    private static readonly CapacityInput Payments = new(PeakRequestsPerSecond: 2_000, MeanPayloadBytes: 1_500, WriteFraction: 0.25,
        RetentionDays: 30, PerWorkerRequestsPerSecond: 300, HeadroomPercent: 40, ReplicationFactor: 3, PricePerGbMonth: 0.1, PricePerWorkerMonth: 50);

    private static double Value(CapacityEstimate e, string name, string unit) => e.Figures.Single(f => f.Name == name && f.Unit == unit).Value;

    [Fact]
    public void A_worked_example_matches_hand_computed_figures()
    {
        var e = CapacityLab.Estimate(Payments);
        // 2,000 × 1,500 = 3,000,000 bytes/s = 24 Mbit/s.
        Assert.Equal(3_000_000, Value(e, "Bandwidth", "bytes/s"));
        Assert.Equal(24, Value(e, "Bandwidth", "Mbit/s"), 9);
        // 2,000 × 0.25 × 86,400 = 43,200,000 writes/day; × 1,500 × 3 = 194.4 GB/day; × 30 = 5,832 GB.
        Assert.Equal(43_200_000, Value(e, "Writes per day", "writes/day"));
        Assert.Equal(194.4, Value(e, "Storage per day", "GB/day"), 9);
        Assert.Equal(5_832, Value(e, "Storage for retention", "GB"), 9);
        // ceil(2,000 ÷ 300 × 1.4) = ceil(9.333…) = 10.
        Assert.Equal(10, Value(e, "Workers", "workers"));
        Assert.Equal(583.2, Value(e, "Storage cost", "per month"), 9);
        Assert.Equal(500, Value(e, "Worker cost", "per month"));
        Assert.Equal((CapacityLab.Caveat, "capacity-v1"), (e.Caveat, e.Version));
    }

    [Fact]
    public void Every_figure_carries_its_formula_with_the_inputs_used()
    {
        var e = CapacityLab.Estimate(Payments);
        Assert.All(e.Figures, f => Assert.Contains("=", f.Formula));
        Assert.Contains("2000 × 1500", e.Figures.First(f => f.Unit == "bytes/s").Formula);
        Assert.Contains("ceil(2000 ÷ 300 × 1.4)", e.Figures.Single(f => f.Name == "Workers").Formula);
    }

    [Fact]
    public void Prices_are_optional_and_their_figures_absent_without_them()
    {
        var e = CapacityLab.Estimate(Payments with { PricePerGbMonth = null, PricePerWorkerMonth = null });
        Assert.DoesNotContain(e.Figures, f => f.Name.EndsWith("cost"));
        Assert.Equal(6, e.Figures.Count);
    }

    [Fact]
    public void Workers_round_up_and_exact_division_does_not()
    {
        Assert.Equal(1, Value(CapacityLab.Estimate(Payments with { PeakRequestsPerSecond = 1, HeadroomPercent = 0 }), "Workers", "workers"));
        Assert.Equal(4, Value(CapacityLab.Estimate(Payments with { PeakRequestsPerSecond = 1_200, HeadroomPercent = 0 }), "Workers", "workers"));
        Assert.Equal(5, Value(CapacityLab.Estimate(Payments with { PeakRequestsPerSecond = 1_201, HeadroomPercent = 0 }), "Workers", "workers"));
    }

    public static TheoryData<CapacityInput> OutOfBounds() => new()
    {
        Payments with { PeakRequestsPerSecond = 0 },
        Payments with { PeakRequestsPerSecond = double.NaN },
        Payments with { MeanPayloadBytes = double.PositiveInfinity },
        Payments with { WriteFraction = 1.01 },
        Payments with { WriteFraction = -0.1 },
        Payments with { RetentionDays = 36_501 },
        Payments with { PerWorkerRequestsPerSecond = 0 },
        Payments with { HeadroomPercent = 501 },
        Payments with { ReplicationFactor = 0 },
        Payments with { ReplicationFactor = 11 },
        Payments with { PricePerGbMonth = -1 },
        Payments with { PricePerWorkerMonth = double.NaN },
    };

    [Theory]
    [MemberData(nameof(OutOfBounds))]
    public void Out_of_range_or_non_finite_input_is_refused(CapacityInput input) =>
        Assert.Equal(400, Assert.Throws<DomainException>(() => CapacityLab.Estimate(input)).StatusCode);

    // ADR 0055 §1a: workers and writes are graded exactly; an under-required worker count is wrong even within 5 per cent. Continuous
    // figures are graded within the tolerance, and every figure carries its unit and its grading rule.
    [Fact]
    public void Counts_are_graded_exactly_and_continuous_figures_within_tolerance()
    {
        var e = CapacityLab.Estimate(Payments with { PeakRequestsPerSecond = 30_000, PerWorkerRequestsPerSecond = 300, HeadroomPercent = 0 });
        var workers = e.Figures.Single(f => f.Name == "Workers");
        Assert.Equal((100d, CapacityGrading.Exact), (workers.Value, workers.Grading));
        Assert.True(CapacityLab.Grade(workers, 100));
        Assert.False(CapacityLab.Grade(workers, 96));                                   // within 5 per cent, but too few workers
        Assert.False(CapacityLab.Grade(workers, 104));
        Assert.Equal(CapacityGrading.Exact, e.Figures.Single(f => f.Name == "Writes per day").Grading);
        var bandwidth = e.Figures.First(f => f.Unit == "bytes/s");
        Assert.Equal(CapacityGrading.Approximate, bandwidth.Grading);
        Assert.True(CapacityLab.Grade(bandwidth, bandwidth.Value * 1.04));
        Assert.False(CapacityLab.Grade(bandwidth, bandwidth.Value * 1.06));
        Assert.All(e.Figures, f => Assert.False(string.IsNullOrWhiteSpace(f.Unit)));
    }

    [Fact]
    public void Prediction_tolerance_is_five_per_cent_and_exact_for_zero()
    {
        Assert.True(CapacityLab.WithinTolerance(105, 100)); Assert.True(CapacityLab.WithinTolerance(95, 100));
        Assert.False(CapacityLab.WithinTolerance(105.01, 100)); Assert.False(CapacityLab.WithinTolerance(94.99, 100));
        Assert.True(CapacityLab.WithinTolerance(0, 0)); Assert.False(CapacityLab.WithinTolerance(0.001, 0));
        Assert.False(CapacityLab.WithinTolerance(double.NaN, 100));
    }

    [Fact]
    public void The_same_input_always_gives_the_same_estimate() =>
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(CapacityLab.Estimate(Payments)), System.Text.Json.JsonSerializer.Serialize(CapacityLab.Estimate(Payments)));
}
