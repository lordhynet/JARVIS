using System.Text.Json;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;

namespace Jarvis.Orchestrator.Lab;

/// <summary>A replan request: the revision the owner is looking at, topics pinned to the top in order, and topics skipped.</summary>
public sealed record LabPlanRequest(Guid RequestId, int BaseRevision, IReadOnlyList<LearningDomain>? Pins = null, IReadOnlyList<LearningDomain>? Skips = null);

/// <summary>A diagnostic request: check up to 8 Lab cards of one topic.</summary>
public sealed record LabDiagnosticRequest(Guid RequestId, LearningDomain Topic);
/// <summary>The cards chosen for a diagnostic (still present ones, in the chosen order); the owner rates each through the normal review.</summary>
public sealed record LabDiagnosticView(Guid RequestId, LearningDomain Topic, IReadOnlyList<LearningItem> Cards);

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
// ADR 0063 §5: each operation reads every Lab card and its reviews through the narrow Lab read before its unit of work, and uses only
// those rows inside it, never the whole learning store. A review between the read and the write moves evidence by that one review.
public sealed class LabPlanService(ICoreTransaction transaction, TimeProvider clock, IRuntimeReader runtime)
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
        return ReplanCoreAsync(request, pins, skips, hash, ct);
    }

    private async Task<LabPlanRevisionRecord> ReplanCoreAsync(LabPlanRequest request, IReadOnlyList<LearningDomain> pins,
        IReadOnlyList<LearningDomain> skips, string hash, CancellationToken ct)
    {
        var lab = await runtime.ReadLabLearningAsync(ct);
        return await transaction.ExecuteAsync(async w =>
        {
            if (await w.ReadLabPlanRevisionByRequestAsync(OwnerScope, request.RequestId) is { } earlier)
            {
                Guard.Require(earlier.InputHash == hash, 409, "That plan request was already used for different input.");
                return earlier;
            }
            var latest = await w.ReadLatestLabPlanRevisionAsync(OwnerScope);
            Guard.Require((latest?.Revision ?? 0) == request.BaseRevision, 409, "The plan changed. Reload it and try again.");
            var now = clock.GetUtcNow();
            var evidence = LabRecall.Evidence(lab, now);
            var revision = new LabPlanRevisionRecord(OwnerScope, request.BaseRevision + 1, request.RequestId, hash, now,
                LabRecall.Order(evidence, pins, skips), pins, skips, JsonSerializer.Serialize(evidence));
            await w.AddLabPlanRevisionAsync(revision);
            return revision;
        }, ct);
    }

    /// <summary>
    /// ADR 0053 §3: up to 8 Lab cards of a topic, never-reviewed first, then the least recently reviewed (then by id). The choice is saved
    /// against the request id, so a replay returns the same cards (any since removed are left out) and the same id for another topic is a
    /// 409. Nothing is reviewed or rescheduled here: the owner rates each card through the normal review.
    /// </summary>
    public Task<LabDiagnosticView> DiagnosticAsync(LabDiagnosticRequest request, CancellationToken ct = default)
    {
        Guard.Require(request.RequestId != Guid.Empty && Enum.IsDefined(request.Topic), 400, "A request ID and a known topic are required.");
        return DiagnosticCoreAsync(request, ct);
    }

    private async Task<LabDiagnosticView> DiagnosticCoreAsync(LabDiagnosticRequest request, CancellationToken ct)
    {
        var lab = await runtime.ReadLabLearningAsync(ct);
        var cards = lab.Cards.ToDictionary(c => c.Id);
        return await transaction.ExecuteAsync(async w =>
        {
            if (await w.ReadLabDiagnosticAsync(OwnerScope, request.RequestId) is { } earlier)
            {
                Guard.Require(earlier.Topic == request.Topic, 409, "That diagnostic request was already used for another topic.");
                return new LabDiagnosticView(request.RequestId, earlier.Topic,
                    earlier.CardIds.Select(id => cards.GetValueOrDefault(id)).OfType<LearningItem>().Where(c => c.LabProvenance is not null).ToArray());
            }
            var lastReview = lab.Reviews.GroupBy(r => r.Event.LearningItemId).ToDictionary(g => g.Key, g => g.Max(r => r.Event.ReviewedAt));
            var chosen = lab.Cards.Where(c => c.LabProvenance is not null && c.Domain == request.Topic)
                .OrderBy(c => lastReview.ContainsKey(c.Id)).ThenBy(c => lastReview.GetValueOrDefault(c.Id)).ThenBy(c => c.Id)
                .Take(LabDiagnosticLimits.Cards).ToArray();
            await w.AddLabDiagnosticAsync(new(OwnerScope, request.RequestId, request.Topic, chosen.Select(c => c.Id).ToArray(), clock.GetUtcNow()));
            return new LabDiagnosticView(request.RequestId, request.Topic, chosen);
        }, ct);
    }

    public async Task<LabPlanView> ReadAsync(CancellationToken ct = default)
    {
        var lab = await runtime.ReadLabLearningAsync(ct);
        return await transaction.ExecuteAsync(async w =>
    {
        var latest = await w.ReadLatestLabPlanRevisionAsync(OwnerScope);
        var evidence = LabRecall.Evidence(lab, clock.GetUtcNow());
        return new LabPlanView(latest, await w.ListLabPlanRevisionsAsync(OwnerScope, HistoryShown),
            LabRecall.Order(evidence, latest?.Pins, latest?.Skips), evidence, latest is not null);
    }, ct);
    }

    /// <summary>The queue for a session: the latest saved pins and skips applied to the evidence as of now.</summary>
    public async Task<LabRecallQueueView> QueueAsync(int minutes, CancellationToken ct = default)
    {
        var lab = await runtime.ReadLabLearningAsync(ct);
        return await transaction.ExecuteAsync(async w =>
        {
            var latest = await w.ReadLatestLabPlanRevisionAsync(OwnerScope);
            var now = clock.GetUtcNow();
            var order = LabRecall.Order(LabRecall.Evidence(lab, now), latest?.Pins, latest?.Skips);
            return new LabRecallQueueView(minutes, order, LabRecall.Queue(lab, now, minutes, order), latest is not null);
        }, ct);
    }
}
