using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Lab;

/// <summary>A replan request: the revision the owner is looking at, topics pinned to the top in order, and topics skipped.</summary>
public sealed record LabPlanRequest(Guid RequestId, int BaseRevision, IReadOnlyList<LearningDomain>? Pins = null, IReadOnlyList<LearningDomain>? Skips = null);

/// <summary>The current plan: the latest saved revision (null before the first), recent history, and the order and evidence as of now.</summary>
public sealed record LabPlanView(LabPlanRevisionRecord? Latest, IReadOnlyList<LabPlanRevisionRecord> History, IReadOnlyList<LearningDomain> Order,
    IReadOnlyList<LabTopicEvidence> Evidence, bool Saved);

/// <summary>The recall queue for a session, the order it used, and whether that order comes from a saved plan revision.</summary>
public sealed record LabRecallQueueView(int Minutes, IReadOnlyList<LearningDomain> Order, IReadOnlyList<LearningItem> Cards, bool PlanSaved);

/// <summary>
/// ADR 0053 §3: replanning appends a revision; the plan read and the recall queue use the latest saved pins and skips. Each replan is one
/// core transaction: the request id is bound to its input (a replay returns the saved revision, different input is a 409), the base must
/// be the latest revision (a stale base is a 409), and the order comes from the evidence in that same transaction. Nothing is generated
/// or paid; only topic keys and counts are stored.
/// </summary>
public sealed class LabPlanService(ICoreTransaction transaction, TimeProvider clock)
{
    public const string OwnerScope = LabNotebookService.OwnerScope;
    public const int HistoryShown = 20;

    public static string InputHash(LabPlanRequest request, IReadOnlyList<LearningDomain> pins, IReadOnlyList<LearningDomain> skips) =>
        PrivacyData.Hash(JsonSerializer.Serialize(new { request.BaseRevision, Pins = pins, Skips = skips.Order().ToArray() }));

    private static IReadOnlyList<LearningDomain> Topics(IReadOnlyList<LearningDomain>? topics, string name)
    {
        var list = topics ?? [];
        Guard.Require(list.Count <= Enum.GetValues<LearningDomain>().Length && list.All(Enum.IsDefined) && list.Distinct().Count() == list.Count, 400,
            $"{name} must be distinct known topics.");
        return list;
    }

    public Task<LabPlanRevisionRecord> ReplanAsync(LabPlanRequest request, CancellationToken ct = default)
    {
        Guard.Require(request.RequestId != Guid.Empty && request.BaseRevision >= 0, 400, "A request ID and the plan revision you're looking at are required.");
        var pins = Topics(request.Pins, "Pinned topics"); var skips = Topics(request.Skips, "Skipped topics");
        Guard.Require(!pins.Intersect(skips).Any(), 400, "A topic can't be both pinned and skipped.");
        var hash = InputHash(request, pins, skips);
        return transaction.ExecuteAsync(async w =>
        {
            if (await w.ReadLabPlanRevisionByRequestAsync(OwnerScope, request.RequestId) is { } earlier)
            {
                Guard.Require(earlier.InputHash == hash, 409, "That plan request was already used for different input.");
                return earlier;
            }
            var latest = await w.ReadLatestLabPlanRevisionAsync(OwnerScope);
            Guard.Require((latest?.Revision ?? 0) == request.BaseRevision, 409, "The plan changed. Reload it and try again.");
            var now = clock.GetUtcNow();
            var evidence = LabRecall.Evidence(w.Runtime, now);
            var revision = new LabPlanRevisionRecord(OwnerScope, request.BaseRevision + 1, request.RequestId, hash, now,
                LabRecall.Order(evidence, pins, skips), pins, skips, JsonSerializer.Serialize(evidence));
            await w.AddLabPlanRevisionAsync(revision);
            return revision;
        }, ct);
    }

    public Task<LabPlanView> ReadAsync(CancellationToken ct = default) => transaction.ExecuteAsync(async w =>
    {
        var latest = await w.ReadLatestLabPlanRevisionAsync(OwnerScope);
        var evidence = LabRecall.Evidence(w.Runtime, clock.GetUtcNow());
        return new LabPlanView(latest, await w.ListLabPlanRevisionsAsync(OwnerScope, HistoryShown),
            LabRecall.Order(evidence, latest?.Pins, latest?.Skips), evidence, latest is not null);
    }, ct);

    /// <summary>The queue for a session: the latest saved pins and skips applied to the evidence as of now.</summary>
    public Task<LabRecallQueueView> QueueAsync(int minutes, CancellationToken ct = default) => transaction.ExecuteAsync(async w =>
    {
        var latest = await w.ReadLatestLabPlanRevisionAsync(OwnerScope);
        var now = clock.GetUtcNow();
        var order = LabRecall.Order(LabRecall.Evidence(w.Runtime, now), latest?.Pins, latest?.Skips);
        return new LabRecallQueueView(minutes, order, LabRecall.Queue(w.Runtime, now, minutes, order), latest is not null);
    }, ct);
}
