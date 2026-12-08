using Jarvis.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

/// <summary>
/// ADR 0075 slice 3: finished Lab requests older than <c>ArtifactDays</c> become tombstones. The row stays (so its request id can never
/// run again and it keeps counting toward the per-owner request limits), its state becomes <c>Retired</c>, and its operational metadata
/// is scrubbed. A retry of a retired id is refused with 410 by its service. A retired derivation's validation records are removed.
/// In-flight requests are never touched. PostgreSQL only: these tables have no in-memory store.
/// </summary>
internal static class PostgresLabRetention
{
    private static readonly int[] AskFinished = [(int)LabAskState.Stored, (int)LabAskState.Discarded, (int)LabAskState.Refused, (int)LabAskState.Failed];
    private static readonly int[] DerivationFinished = [(int)LabDerivationState.Stored, (int)LabDerivationState.Rejected, (int)LabDerivationState.Discarded,
        (int)LabDerivationState.Refused, (int)LabDerivationState.Failed];
    private static readonly int[] IngestionFinished = [(int)LabIngestionState.Stored, (int)LabIngestionState.Unchanged, (int)LabIngestionState.Quarantined,
        (int)LabIngestionState.Refused, (int)LabIngestionState.Discarded];

    private static IQueryable<LabAskRequestRow> Asks(SessionDbContext db, DateTimeOffset cutoff) =>
        db.LabAskRequests.Where(x => AskFinished.Contains(x.State) && x.CompletedAt != null && x.CompletedAt < cutoff);
    private static IQueryable<LabDerivationRequestRow> Derivations(SessionDbContext db, DateTimeOffset cutoff) =>
        db.LabDerivationRequests.Where(x => DerivationFinished.Contains(x.State) && x.CompletedAt != null && x.CompletedAt < cutoff);
    private static IQueryable<LabIngestionRequestRow> Ingestions(SessionDbContext db, DateTimeOffset cutoff) =>
        db.LabIngestionRequests.Where(x => IngestionFinished.Contains(x.State) && x.CompletedAt != null && x.CompletedAt < cutoff);

    public static async Task<int> CountAsync(SessionDbContext db, RetentionPolicy policy, DateTimeOffset at, CancellationToken ct)
    {
        var cutoff = at.AddDays(-policy.ArtifactDays);
        return await Asks(db, cutoff).CountAsync(ct) + await Derivations(db, cutoff).CountAsync(ct) + await Ingestions(db, cutoff).CountAsync(ct);
    }

    /// <summary>Runs inside the retention transaction; returns the number of requests retired.</summary>
    public static async Task<int> RetireAsync(SessionDbContext db, RetentionPolicy policy, DateTimeOffset at, CancellationToken ct)
    {
        var cutoff = at.AddDays(-policy.ArtifactDays);
        var derivations = Derivations(db, cutoff);
        await db.LabValidationRecords.Where(v => derivations.Any(d => d.OwnerScope == v.OwnerScope && d.RequestId == v.RequestId)).ExecuteDeleteAsync(ct);
        var retired = await derivations.ExecuteUpdateAsync(x => x.SetProperty(r => r.State, (int)LabDerivationState.Retired)
            .SetProperty(r => r.ModelRoute, (string?)null).SetProperty(r => r.RejectedCheck, (string?)null).SetProperty(r => r.Reason, (string?)null), ct);
        retired += await Asks(db, cutoff).ExecuteUpdateAsync(x => x.SetProperty(r => r.State, (int)LabAskState.Retired)
            .SetProperty(r => r.Origin, (string?)null).SetProperty(r => r.ModelRoute, (string?)null).SetProperty(r => r.Reason, (string?)null), ct);
        retired += await Ingestions(db, cutoff).ExecuteUpdateAsync(x => x.SetProperty(r => r.State, (int)LabIngestionState.Retired)
            .SetProperty(r => r.RequestedUrl, "").SetProperty(r => r.Reason, (string?)null), ct);
        return retired;
    }
}
