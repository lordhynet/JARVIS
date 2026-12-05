using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Lab;

/// <summary>The owner's assumptions for a capacity estimate (ADR 0055 §1). Every value is checked against <see cref="CapacityLab"/>'s bounds.</summary>
public sealed record CapacityInput(double PeakRequestsPerSecond, double MeanPayloadBytes, double WriteFraction, double RetentionDays,
    double PerWorkerRequestsPerSecond, double HeadroomPercent, int ReplicationFactor, double? PricePerGbMonth = null, double? PricePerWorkerMonth = null);

/// <summary>One computed value, with the formula that produced it written out and the inputs it used.</summary>
/// <summary>How a figure is graded (ADR 0055 §1a): exact for counts (workers, writes per day), approximate (±5 per cent) for continuous quantities.</summary>
public enum CapacityGrading { Exact, Approximate }

public sealed record CapacityFigure(string Name, double Value, string Unit, string Formula, CapacityGrading Grading = CapacityGrading.Approximate);

public sealed record CapacityEstimate(IReadOnlyList<CapacityFigure> Figures, string Caveat, string Version);

/// <summary>
/// ADR 0055 §1: a pure, deterministic capacity calculator. It computes from the owner's assumptions only: no model, no measurement,
/// no execution of anything the owner wrote. Each figure carries its formula; the estimate says it is not measured performance.
/// </summary>
public static class CapacityLab
{
    public const string Version = "capacity-v1";
    public const string Caveat = "An estimate from your assumptions, not measured performance.";
    private const double SecondsPerDay = 86_400, BytesPerGb = 1_000_000_000;

    public static CapacityEstimate Estimate(CapacityInput input)
    {
        Check(input.PeakRequestsPerSecond, 0.001, 10_000_000, "Peak requests per second");
        Check(input.MeanPayloadBytes, 1, 100_000_000, "Mean payload bytes");
        Check(input.WriteFraction, 0, 1, "Write fraction");
        Check(input.RetentionDays, 0, 36_500, "Retention days");
        Check(input.PerWorkerRequestsPerSecond, 0.001, 10_000_000, "Requests per second per worker");
        Check(input.HeadroomPercent, 0, 500, "Headroom percent");
        Guard.Require(input.ReplicationFactor is >= 1 and <= 10, 400, "Replication factor must be between 1 and 10.");
        if (input.PricePerGbMonth is { } gb) Check(gb, 0, 1_000_000, "Price per GB-month");
        if (input.PricePerWorkerMonth is { } wk) Check(wk, 0, 1_000_000, "Price per worker-month");

        var rps = input.PeakRequestsPerSecond; var bytes = input.MeanPayloadBytes;
        var bandwidth = rps * bytes;
        var writesPerDay = rps * input.WriteFraction * SecondsPerDay;
        var storedPerDay = writesPerDay * bytes * input.ReplicationFactor;
        var retained = storedPerDay * input.RetentionDays;
        var workers = Math.Ceiling(rps / input.PerWorkerRequestsPerSecond * (1 + input.HeadroomPercent / 100));
        var figures = new List<CapacityFigure>
        {
            new("Bandwidth", bandwidth, "bytes/s", $"peak RPS × mean payload = {rps:G} × {bytes:G}"),
            new("Bandwidth", bandwidth * 8 / 1_000_000, "Mbit/s", $"bytes/s × 8 ÷ 1,000,000 = {bandwidth:G} × 8 ÷ 1,000,000"),
            new("Writes per day", writesPerDay, "writes/day", $"peak RPS × write fraction × 86,400 = {rps:G} × {input.WriteFraction:G} × 86,400", CapacityGrading.Exact),
            new("Storage per day", storedPerDay / BytesPerGb, "GB/day",
                $"writes/day × mean payload × replication ÷ 1,000,000,000 = {writesPerDay:G} × {bytes:G} × {input.ReplicationFactor} ÷ 1,000,000,000"),
            new("Storage for retention", retained / BytesPerGb, "GB", $"storage per day × retention days = {storedPerDay / BytesPerGb:G} × {input.RetentionDays:G}"),
            new("Workers", workers, "workers",
                $"ceil(peak RPS ÷ RPS per worker × (1 + headroom)) = ceil({rps:G} ÷ {input.PerWorkerRequestsPerSecond:G} × {1 + input.HeadroomPercent / 100:G})",
                CapacityGrading.Exact),
        };
        if (input.PricePerGbMonth is { } perGb)
            figures.Add(new("Storage cost", retained / BytesPerGb * perGb, "per month", $"retained GB × price per GB-month = {retained / BytesPerGb:G} × {perGb:G}"));
        if (input.PricePerWorkerMonth is { } perWorker)
            figures.Add(new("Worker cost", workers * perWorker, "per month", $"workers × price per worker-month = {workers:G} × {perWorker:G}"));
        return new(figures, Caveat, Version);
    }

    /// <summary>
    /// Grades a prediction for one figure by its own rule: exact figures (workers, writes) must match exactly, so an under-required
    /// worker count is wrong even within 5 per cent; approximate figures use <see cref="WithinTolerance"/>.
    /// </summary>
    public static bool Grade(CapacityFigure figure, double prediction) => figure.Grading == CapacityGrading.Exact
        ? double.IsFinite(prediction) && prediction == figure.Value
        : WithinTolerance(prediction, figure.Value);

    /// <summary>Whether a prediction is within the stated tolerance (±5 per cent; exact for a zero answer).</summary>
    public static bool WithinTolerance(double prediction, double answer) =>
        double.IsFinite(prediction) && (answer == 0 ? prediction == 0 : Math.Abs(prediction - answer) <= Math.Abs(answer) * 0.05);

    private static void Check(double value, double min, double max, string name) =>
        Guard.Require(double.IsFinite(value) && value >= min && value <= max, 400, $"{name} must be between {min:G} and {max:G}.");
}
