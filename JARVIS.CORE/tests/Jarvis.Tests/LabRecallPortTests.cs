using Jarvis.Contracts;
using Jarvis.Orchestrator.Lab;
using Jarvis.Orchestrator.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Jarvis.Tests;

/// <summary>
/// ADR 0063 slice 4b: the Lab plan, diagnostic and queue use only the narrow Lab read. The fixture's Lab cards exist only in that read,
/// never in the runtime state, and any other read fails, so a path that still used the whole learning store would find nothing.
/// </summary>
public sealed class LabRecallPortTests
{
    private static readonly LabProvenance Provenance = new(Guid.NewGuid(), "Synthetic source", "Synthetic", "CC BY 4.0", false);
    private static LearningItem Card(LearningDomain topic, DateTimeOffset due) =>
        new(Guid.NewGuid(), topic, "Q", "A", 1, 5, due, due.AddDays(-10), LabProvenance: Provenance);

    private sealed class LabOnlyReader(LabLearningRead lab) : IRuntimeReader
    {
        public int Reads { get; private set; }
        public Task<T> ReadAsync<T>(Func<RuntimeState, T> read, CancellationToken ct = default) => throw new InvalidOperationException("Only the Lab read is allowed.");
        public Task<LabLearningRead> ReadLabLearningAsync(CancellationToken ct = default) { Reads++; return Task.FromResult(lab); }
    }

    [Fact]
    public async Task Plan_diagnostic_and_queue_read_only_the_lab_rows()
    {
        using var host = new ProviderFactory(_ => throw new InvalidOperationException());
        var now = DateTimeOffset.UtcNow;
        var devops = Card(LearningDomain.ProductionDevOps, now.AddDays(-1)); var databases = Card(LearningDomain.Databases, now.AddDays(-2));
        var review = new LearningReview(Guid.NewGuid(), new ReviewEvent(Guid.NewGuid(), databases.Id, ReviewRating.Good, TimeSpan.FromSeconds(4), now.AddDays(-3)), databases);
        var reader = new LabOnlyReader(new([devops, databases], [review]));
        var plans = new LabPlanService(host.Services.GetRequiredService<ICoreTransaction>(), TimeProvider.System, reader);

        var view = await plans.ReadAsync();
        Assert.Equal([LearningDomain.Databases, LearningDomain.ProductionDevOps], view.Evidence.Select(e => e.Topic));
        Assert.Equal(1, view.Evidence.Single(e => e.Topic == LearningDomain.Databases).RecentReviews);

        var queue = await plans.QueueAsync(15);
        Assert.Equal(new[] { devops.Id, databases.Id }.Order(), queue.Cards.Select(c => c.Id).Order());

        var diagnostic = await plans.DiagnosticAsync(new(Guid.NewGuid(), LearningDomain.ProductionDevOps));
        Assert.Equal([devops.Id], diagnostic.Cards.Select(c => c.Id));
        var replay = await plans.DiagnosticAsync(new(diagnostic.RequestId, LearningDomain.ProductionDevOps));
        Assert.Equal([devops.Id], replay.Cards.Select(c => c.Id));

        var saved = await plans.ReplanAsync(new(Guid.NewGuid(), 0, Pins: [LearningDomain.Databases]));
        Assert.Equal(LearningDomain.Databases, saved.Order[0]);
        Assert.Equal(5, reader.Reads);
    }
}
