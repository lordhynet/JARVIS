using System.Diagnostics;
using Jarvis.Contracts;
using Jarvis.Orchestrator.Runtime;
using Jarvis.Orchestrator.Sessions;
using Microsoft.EntityFrameworkCore;
using Jarvis.Orchestrator.Domains;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Household;

namespace Jarvis.Persistence;

public sealed class PostgresCoreTransaction(IDbContextFactory<SessionDbContext> factory,
    AudioFenceChanges audioChanges, Jarvis.Orchestrator.Workflows.IBudgetPolicySource? policies = null, TimeProvider? clock = null) : ICoreTransaction
{
    public async Task<T> ExecuteAsync<T>(Func<ICoreTransactionWrites, Task<T>> operation, CancellationToken ct = default)
    {
        var started = Stopwatch.GetTimestamp();
        await using var db = await factory.CreateDbContextAsync(ct);
        var phase = CoreTelemetry.RecordStoragePhase(started, "runtime.update.context");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        phase = CoreTelemetry.RecordStoragePhase(phase, "runtime.update.begin");
        // Lock privacy and runtime first across all composite writes.
        var privacy = await PostgresPrivacyGate.LockAsync(db, ct);
        phase = CoreTelemetry.RecordStoragePhase(phase, "runtime.update.privacy_gate");
        var sessions = new List<(ConversationSession Before, ConversationSession After)>();
        var changed = await PostgresRuntimeStore.UpdateInTransactionAsync(db,
            state => operation(new Writes(db, state, sessions, privacy.Epoch, ct, policies, clock)), started, phase, ct);
        await transaction.CommitAsync(ct);
        CoreTelemetry.RecordStoragePhase(changed.SavedAt, "runtime.update.commit");
        audioChanges.LeaseChanged(changed.Before, changed.After);
        foreach (var (before, after) in sessions) audioChanges.SessionChanged(before, after);
        return changed.Result;
    }

    internal sealed class Writes(SessionDbContext db, RuntimeState runtime,
        List<(ConversationSession Before, ConversationSession After)> sessions, long epoch, CancellationToken ct,
        Jarvis.Orchestrator.Workflows.IBudgetPolicySource? policies = null, TimeProvider? clock = null) : ICoreTransactionWrites
    {
        public RuntimeState Runtime => runtime;
        // Saved by this transaction's own runtime save (the same path as an ordinary reservation), so it commits atomically.
        public Jarvis.Contracts.UsageReservation ReserveUsage(Jarvis.Orchestrator.Workflows.UsageReservationRequest request)
        {
            Guard.Require(policies is not null && clock is not null, 503, "Paid work cannot be admitted in this transaction.");
            return Jarvis.Orchestrator.Workflows.UsageBudget.Reserve(runtime, request, policies.Read(runtime), clock.GetUtcNow());
        }
        // Tracked row updates are saved by this transaction's own SaveChanges, so tombstones commit with the runtime change.
        public async Task<IReadOnlySet<Guid>> TombstoneGeneratedQuestionsInAsync(IReadOnlySet<Guid> sessions, DateTimeOffset at)
        {
            var ids = sessions.ToArray();
            var rows = await db.GeneratedPracticeQuestions.Where(r => ids.Contains(r.SessionId) && r.PurgedAt == null).ToListAsync(ct);
            foreach (var row in rows) { row.Json = null; row.Fingerprint = ""; row.Lineage = "[]"; row.PurgedAt = at; }
            return rows.Select(r => r.Id).ToHashSet();
        }
        public async Task<ForgeProgramme?> ReadForgeProgrammeAsync(string ownerScope, Guid id) =>
            (db.ForgeProgrammes.Local.SingleOrDefault(x => x.OwnerScope == ownerScope && x.Id == id) ??
                await db.ForgeProgrammes.SingleOrDefaultAsync(x => x.OwnerScope == ownerScope && x.Id == id, ct))?.Contract();
        public Task<int> CountForgeProgrammesAsync(string ownerScope) => db.ForgeProgrammes.CountAsync(x => x.OwnerScope == ownerScope && x.DeletedAt == null, ct);
        // Current values, staged writes included (as in memory): persisted rows come back as their tracked instances, added rows
        // are only in Local, and owner/deletion is filtered on those current values.
        public async Task<IReadOnlyList<ForgeProgramme>> ReadLiveForgeProgrammesAsync(string ownerScope)
        {
            // Persisted-undeleted rows (a staged deletion still matches here and is filtered below on its tracked value).
            var persisted = await db.ForgeProgrammes.Where(x => x.OwnerScope == ownerScope && x.DeletedAt == null).ToListAsync(ct);
            return persisted.Concat(db.ForgeProgrammes.Local).Distinct().Where(x => x.OwnerScope == ownerScope && x.DeletedAt == null)
                .Select(x => x.Contract()).OrderBy(x => x.Id).ToList();
        }
        public async Task<LabNotebook?> ReadLabNotebookAsync(string ownerScope, Guid id) =>
            (db.LabNotebooks.Local.SingleOrDefault(x => x.OwnerScope == ownerScope && x.Id == id) ??
                await db.LabNotebooks.SingleOrDefaultAsync(x => x.OwnerScope == ownerScope && x.Id == id, ct))?.Contract();
        // Headers projected in SQL (never Canvas), then this transaction's tracked values applied over them.
        public async Task<IReadOnlyList<LabNotebookHeader>> ListLabNotebookHeadersAsync(string ownerScope)
        {
            var persisted = await LabNotebookRow.Headers(db.LabNotebooks, ownerScope).ToListAsync(ct);
            var tracked = db.LabNotebooks.Local.Where(x => x.OwnerScope == ownerScope)
                .ToDictionary(x => x.Id, x => new LabNotebookHeader(x.Id, x.Incarnation, x.Revision, x.Title, x.UpdatedAt, x.DeletedAt != null));
            return persisted.Where(x => !tracked.ContainsKey(x.Id)).Concat(tracked.Values).OrderBy(x => x.Id).ToList();
        }
        public async Task<int> CountLabReceiptsAsync(string ownerScope) =>
            await db.LabMutationReceipts.CountAsync(x => x.OwnerScope == ownerScope, ct) +
            db.ChangeTracker.Entries<LabMutationReceiptRow>().Count(e => e.State == EntityState.Added && e.Entity.OwnerScope == ownerScope);
        public async Task SaveLabNotebookAsync(LabNotebook notebook)
        {
            var row = db.LabNotebooks.Local.SingleOrDefault(x => x.OwnerScope == notebook.OwnerScope && x.Id == notebook.Id) ??
                await db.LabNotebooks.SingleOrDefaultAsync(x => x.OwnerScope == notebook.OwnerScope && x.Id == notebook.Id, ct);
            if (row is null) { row = new() { OwnerScope = notebook.OwnerScope, Id = notebook.Id }; db.LabNotebooks.Add(row); }
            row.Apply(notebook);
        }
        public async Task<LabMutationReceipt?> ReadLabReceiptAsync(string ownerScope, Guid operationId) =>
            (db.LabMutationReceipts.Local.SingleOrDefault(x => x.OwnerScope == ownerScope && x.OperationId == operationId) ??
                await db.LabMutationReceipts.SingleOrDefaultAsync(x => x.OwnerScope == ownerScope && x.OperationId == operationId, ct))?.Contract();
        public Task AddLabReceiptAsync(LabMutationReceipt receipt) { db.LabMutationReceipts.Add(LabMutationReceiptRow.From(receipt)); return Task.CompletedTask; }
        // The Lab source registry (ADR 0045): persisted rows with this transaction's tracked values applied over them.
        public async Task<IReadOnlyList<LabSourceRecord>> ListLabSourcesAsync(string ownerScope)
        {
            var persisted = await db.LabSources.Where(x => x.OwnerScope == ownerScope).ToListAsync(ct);
            return persisted.Concat(db.LabSources.Local).Distinct().Where(x => x.OwnerScope == ownerScope)
                .Select(x => x.Contract()).OrderBy(x => x.Key, StringComparer.Ordinal).ToList();
        }
        public async Task SaveLabSourceAsync(LabSourceRecord source)
        {
            var row = db.LabSources.Local.SingleOrDefault(x => x.OwnerScope == source.OwnerScope && x.Key == source.Key) ??
                await db.LabSources.SingleOrDefaultAsync(x => x.OwnerScope == source.OwnerScope && x.Key == source.Key, ct);
            if (row is null) { row = new() { OwnerScope = source.OwnerScope, Key = source.Key }; db.LabSources.Add(row); }
            row.Apply(source);
        }
        public async Task<LabSourceTermsRecord?> ReadCurrentLabSourceTermsAsync(string ownerScope, string key)
        {
            var persisted = await db.LabSourceTerms.Where(x => x.OwnerScope == ownerScope && x.Key == key)
                .OrderByDescending(x => x.Sequence).FirstOrDefaultAsync(ct);
            var staged = db.LabSourceTerms.Local.Where(x => x.OwnerScope == ownerScope && x.Key == key).MaxBy(x => x.Sequence);
            return (staged is not null && (persisted is null || staged.Sequence > persisted.Sequence) ? staged : persisted)?.Contract();
        }
        public async Task<int> CountLabSourceTermsAsync(string ownerScope, string key) =>
            await db.LabSourceTerms.CountAsync(x => x.OwnerScope == ownerScope && x.Key == key, ct) +
            db.ChangeTracker.Entries<LabSourceTermsRow>().Count(e => e.State == EntityState.Added && e.Entity.OwnerScope == ownerScope && e.Entity.Key == key);
        public Task AddLabSourceTermsAsync(LabSourceTermsRecord terms) { db.LabSourceTerms.Add(LabSourceTermsRow.From(terms)); return Task.CompletedTask; }
        public async Task<int> CountLabSourceChangesAsync(string ownerScope, string key) =>
            await db.LabSourceChanges.CountAsync(x => x.OwnerScope == ownerScope && x.Key == key, ct) +
            db.ChangeTracker.Entries<LabSourceChangeRow>().Count(e => e.State == EntityState.Added && e.Entity.OwnerScope == ownerScope && e.Entity.Key == key);
        public Task AddLabSourceChangeAsync(LabSourceChangeRecord change) { db.LabSourceChanges.Add(LabSourceChangeRow.From(change)); return Task.CompletedTask; }
        // ADR 0047: stored source versions and fetch requests. The newest version is projected in SQL without its Text.
        public async Task<LabSourceVersionRecord?> ReadNewestLabSourceVersionAsync(string ownerScope, string sourceKey, string urlHash)
        {
            var tracked = db.LabSourceVersions.Local.Where(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey && x.UrlHash == urlHash).MaxBy(x => x.Sequence);
            var persisted = await db.LabSourceVersions.AsNoTracking().Where(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey && x.UrlHash == urlHash)
                .OrderByDescending(x => x.Sequence)
                .Select(x => new LabSourceVersionRow
                {
                    OwnerScope = x.OwnerScope, SourceKey = x.SourceKey, Sequence = x.Sequence, Url = x.Url, UrlHash = x.UrlHash, ContentHash = x.ContentHash,
                    Title = x.Title, StoredMode = x.StoredMode, TextBytes = x.TextBytes, RetrievedAt = x.RetrievedAt, TermsSequence = x.TermsSequence,
                    Licence = x.Licence, PrivateUseOnly = x.PrivateUseOnly, Status = x.Status, QuarantineReason = x.QuarantineReason, TextPurgedAt = x.TextPurgedAt
                }).FirstOrDefaultAsync(ct);
            // A tracked row (added or purged in this transaction) wins over the persisted copy of the same or an older sequence.
            var newest = tracked is not null && (persisted is null || tracked.Sequence >= persisted.Sequence) ? tracked : persisted;
            return newest is null ? null : newest.Contract() with { Text = null };
        }
        // Manifests only, projected in SQL without Text. Rows added or purged in this transaction replace their persisted copies.
        public async Task<IReadOnlyList<LabSourceVersionRecord>> ListLabSourceVersionsAsync(string ownerScope, string sourceKey, int take)
        {
            take = Math.Max(0, take);
            var tracked = db.LabSourceVersions.Local.Where(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey).ToDictionary(x => x.Sequence);
            var persisted = await db.LabSourceVersions.AsNoTracking().Where(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey)
                .OrderByDescending(x => x.Sequence).Take(take)
                .Select(x => new LabSourceVersionRow
                {
                    OwnerScope = x.OwnerScope, SourceKey = x.SourceKey, Sequence = x.Sequence, Url = x.Url, UrlHash = x.UrlHash, ContentHash = x.ContentHash,
                    Title = x.Title, StoredMode = x.StoredMode, TextBytes = x.TextBytes, RetrievedAt = x.RetrievedAt, TermsSequence = x.TermsSequence,
                    Licence = x.Licence, PrivateUseOnly = x.PrivateUseOnly, Status = x.Status, QuarantineReason = x.QuarantineReason, TextPurgedAt = x.TextPurgedAt
                }).ToListAsync(ct);
            return persisted.Where(x => !tracked.ContainsKey(x.Sequence)).Concat(tracked.Values).OrderByDescending(x => x.Sequence).Take(take)
                .Select(x => x.Contract() with { Text = null }).ToArray();
        }
        public async Task<int> CountLabSourceVersionsAsync(string ownerScope, string sourceKey) =>
            await db.LabSourceVersions.CountAsync(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey, ct) +
            db.ChangeTracker.Entries<LabSourceVersionRow>().Count(e => e.State == EntityState.Added && e.Entity.OwnerScope == ownerScope && e.Entity.SourceKey == sourceKey);
        public async Task<long> SumLabSourceTextBytesAsync(string ownerScope) =>
            await db.LabSourceVersions.Where(x => x.OwnerScope == ownerScope).SumAsync(x => x.TextBytes, ct) +
            db.ChangeTracker.Entries<LabSourceVersionRow>().Where(e => e.State == EntityState.Added && e.Entity.OwnerScope == ownerScope).Sum(e => e.Entity.TextBytes);
        public Task AddLabSourceVersionAsync(LabSourceVersionRecord version) { db.LabSourceVersions.Add(LabSourceVersionRow.From(version)); return Task.CompletedTask; }
        public async Task<int> PurgeLabSourceTextAsync(string ownerScope, string sourceKey, DateTimeOffset at)
        {
            const int stored = (int)LabSourceVersionStatus.Stored, purged = (int)LabSourceVersionStatus.Purged;
            // Versions added in this transaction are purged in place; persisted ones in one SQL statement that never loads their text.
            var added = db.ChangeTracker.Entries<LabSourceVersionRow>().Where(e => e.State == EntityState.Added && e.Entity.OwnerScope == ownerScope &&
                e.Entity.SourceKey == sourceKey && e.Entity.Status == stored).Select(e => e.Entity).ToList();
            foreach (var row in added) row.Purge(at);
            var updated = await db.LabSourceVersions.Where(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey && x.Status == stored)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Text, (string?)null).SetProperty(x => x.TextBytes, 0L).SetProperty(x => x.Status, purged)
                    .SetProperty(x => x.TextPurgedAt, (DateTimeOffset?)at), ct);
            return added.Count + updated;
        }
        public async Task<LabIngestionRequestRecord?> ReadLabIngestionRequestAsync(string ownerScope, Guid requestId) =>
            (db.LabIngestionRequests.Local.SingleOrDefault(x => x.OwnerScope == ownerScope && x.RequestId == requestId) ??
                await db.LabIngestionRequests.SingleOrDefaultAsync(x => x.OwnerScope == ownerScope && x.RequestId == requestId, ct))?.Contract();
        // Committed rows only, grouped in SQL; the text column is never read.
        public async Task<IReadOnlyList<LabSourceIngestionTally>> TallyLabIngestionAsync(string ownerScope)
        {
            var versions = await db.LabSourceVersions.AsNoTracking().Where(x => x.OwnerScope == ownerScope).GroupBy(x => new { x.SourceKey, x.Status })
                .Select(g => new { g.Key.SourceKey, g.Key.Status, Count = g.Count(), Bytes = g.Sum(x => x.TextBytes), Last = g.Max(x => x.RetrievedAt) }).ToListAsync(ct);
            var requests = await db.LabIngestionRequests.AsNoTracking().Where(x => x.OwnerScope == ownerScope).GroupBy(x => new { x.SourceKey, x.State })
                .Select(g => new { g.Key.SourceKey, g.Key.State, Count = g.Count(), Last = g.Max(x => x.StartedAt) }).ToListAsync(ct);
            return LabIngestionTallies.FromGroups(
                versions.Select(x => (x.SourceKey, (LabSourceVersionStatus)x.Status, x.Count, x.Bytes, x.Last)),
                requests.Select(x => (x.SourceKey, (LabIngestionState)x.State, x.Count, x.Last)));
        }
        public async Task<int> CountLabIngestionRequestsAsync(string ownerScope) =>
            await db.LabIngestionRequests.CountAsync(x => x.OwnerScope == ownerScope, ct) +
            db.ChangeTracker.Entries<LabIngestionRequestRow>().Count(e => e.State == EntityState.Added && e.Entity.OwnerScope == ownerScope);
        public async Task SaveLabIngestionRequestAsync(LabIngestionRequestRecord request)
        {
            var row = db.LabIngestionRequests.Local.SingleOrDefault(x => x.OwnerScope == request.OwnerScope && x.RequestId == request.RequestId) ??
                await db.LabIngestionRequests.SingleOrDefaultAsync(x => x.OwnerScope == request.OwnerScope && x.RequestId == request.RequestId, ct);
            if (row is null) { row = new() { OwnerScope = request.OwnerScope, RequestId = request.RequestId }; db.LabIngestionRequests.Add(row); }
            row.Apply(request);
        }
        // ADR 0048: derivation requests, validation records and derived items.
        public async Task<LabDerivationRequestRecord?> ReadLabDerivationRequestAsync(string ownerScope, Guid requestId) =>
            (db.LabDerivationRequests.Local.SingleOrDefault(x => x.OwnerScope == ownerScope && x.RequestId == requestId) ??
                await db.LabDerivationRequests.SingleOrDefaultAsync(x => x.OwnerScope == ownerScope && x.RequestId == requestId, ct))?.Contract();
        public async Task<int> CountLabDerivationRequestsAsync(string ownerScope) =>
            await db.LabDerivationRequests.CountAsync(x => x.OwnerScope == ownerScope, ct) +
            db.ChangeTracker.Entries<LabDerivationRequestRow>().Count(e => e.State == EntityState.Added && e.Entity.OwnerScope == ownerScope);
        public async Task SaveLabDerivationRequestAsync(LabDerivationRequestRecord request)
        {
            var row = db.LabDerivationRequests.Local.SingleOrDefault(x => x.OwnerScope == request.OwnerScope && x.RequestId == request.RequestId) ??
                await db.LabDerivationRequests.SingleOrDefaultAsync(x => x.OwnerScope == request.OwnerScope && x.RequestId == request.RequestId, ct);
            if (row is null) { row = new() { OwnerScope = request.OwnerScope, RequestId = request.RequestId }; db.LabDerivationRequests.Add(row); }
            row.Apply(request);
        }
        public async Task AddLabValidationRecordsAsync(IReadOnlyList<LabValidationRecord> records)
        {
            foreach (var record in records)
            {
                var exists = db.LabValidationRecords.Local.Any(x => x.OwnerScope == record.OwnerScope && x.RequestId == record.RequestId && x.Check == record.Check) ||
                    await db.LabValidationRecords.AnyAsync(x => x.OwnerScope == record.OwnerScope && x.RequestId == record.RequestId && x.Check == record.Check, ct);
                Guard.Require(!exists, 409, "That check was already recorded.");
                db.LabValidationRecords.Add(LabValidationRecordRow.From(record));
            }
        }
        public async Task<IReadOnlyList<LabValidationRecord>> ListLabValidationRecordsAsync(string ownerScope, Guid requestId)
        {
            var stored = await db.LabValidationRecords.Where(x => x.OwnerScope == ownerScope && x.RequestId == requestId).ToListAsync(ct);
            return stored.Concat(db.LabValidationRecords.Local.Where(x => x.OwnerScope == ownerScope && x.RequestId == requestId)).Distinct()
                .OrderBy(x => x.Check, StringComparer.Ordinal).Select(x => x.Contract()).ToArray();
        }
        public async Task<int> CountLabDerivedItemsAsync(string ownerScope, string? sourceKey = null, int? versionSequence = null)
        {
            var query = db.LabDerivedItems.Where(x => x.OwnerScope == ownerScope);
            if (sourceKey is not null) query = query.Where(x => x.SourceKey == sourceKey);
            if (versionSequence is not null) query = query.Where(x => x.VersionSequence == versionSequence);
            return await query.CountAsync(ct) + db.ChangeTracker.Entries<LabDerivedItemRow>().Count(e => e.State == EntityState.Added && e.Entity.OwnerScope == ownerScope &&
                (sourceKey is null || e.Entity.SourceKey == sourceKey) && (versionSequence is null || e.Entity.VersionSequence == versionSequence));
        }
        public async Task AddLabDerivedItemAsync(LabDerivedItemRecord item)
        {
            Guard.Require(item.Revision == 1, 409, "A new derived item starts at revision 1.");
            var exists = db.LabDerivedItems.Local.Any(x => x.OwnerScope == item.OwnerScope && (x.Id == item.Id || x.RequestId == item.RequestId)) ||
                await db.LabDerivedItems.AnyAsync(x => x.OwnerScope == item.OwnerScope && (x.Id == item.Id || x.RequestId == item.RequestId), ct);
            Guard.Require(!exists, 409, "That request already stored its item.");
            var row = new LabDerivedItemRow { OwnerScope = item.OwnerScope, Id = item.Id }; row.Apply(item); db.LabDerivedItems.Add(row);
        }
        public async Task<LabDerivedItemRecord?> ReadLabDerivedItemAsync(string ownerScope, Guid id) =>
            (db.LabDerivedItems.Local.SingleOrDefault(x => x.OwnerScope == ownerScope && x.Id == id) ??
                await db.LabDerivedItems.SingleOrDefaultAsync(x => x.OwnerScope == ownerScope && x.Id == id, ct))?.Contract();
        public async Task<IReadOnlyList<LabDerivedItemRecord>> ListLabDerivedItemsAsync(string ownerScope, string sourceKey, int take)
        {
            var stored = await db.LabDerivedItems.Where(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey)
                .OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).Take(Math.Max(0, take)).ToListAsync(ct);
            return stored.Concat(db.LabDerivedItems.Local.Where(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey)).Distinct()
                .OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Id).Take(Math.Max(0, take)).Select(x => x.Contract()).ToArray();
        }
        // Revision is the row's concurrency token, so a stale save fails the transaction as well as this check.
        public async Task SaveLabDerivedItemAsync(LabDerivedItemRecord item)
        {
            var row = db.LabDerivedItems.Local.SingleOrDefault(x => x.OwnerScope == item.OwnerScope && x.Id == item.Id) ??
                await db.LabDerivedItems.SingleOrDefaultAsync(x => x.OwnerScope == item.OwnerScope && x.Id == item.Id, ct);
            Guard.Require(row is not null && item.Revision == row.Revision + 1, 409, "That lesson changed at the same time. Reload it.");
            row!.Apply(item);
        }
        public async Task<LabSourceVersionRecord?> ReadLabSourceVersionTextAsync(string ownerScope, string sourceKey, int sequence) =>
            (db.LabSourceVersions.Local.SingleOrDefault(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey && x.Sequence == sequence) ??
                await db.LabSourceVersions.SingleOrDefaultAsync(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey && x.Sequence == sequence, ct))?.Contract();
        public async Task<int> WithdrawLabDerivedItemsAsync(string ownerScope, string sourceKey, DateTimeOffset at, int? versionSequence = null)
        {
            const int withdrawn = (int)LabDerivedItemStatus.Withdrawn;
            var rows = await db.LabDerivedItems.Where(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey && x.Status != withdrawn &&
                (versionSequence == null || x.VersionSequence == versionSequence)).ToListAsync(ct);
            // The SQL filter sees committed values only, so tracked rows already withdrawn in this transaction are filtered again here.
            rows = rows.Concat(db.LabDerivedItems.Local.Where(x => x.OwnerScope == ownerScope && x.SourceKey == sourceKey &&
                (versionSequence == null || x.VersionSequence == versionSequence))).Distinct()
                .Where(x => x.Status != withdrawn).ToList();
            foreach (var row in rows) row.Withdraw(at);
            return rows.Count;
        }
        // ADR 0049. SQL sees committed values only, so tracked rows are merged in and filtered again in memory.
        private async Task<List<LabDerivedItemRow>> OwnerItemsAsync(string ownerScope, System.Linq.Expressions.Expression<Func<LabDerivedItemRow, bool>> committed)
        {
            var stored = await db.LabDerivedItems.Where(x => x.OwnerScope == ownerScope).Where(committed).ToListAsync(ct);
            return stored.Concat(db.LabDerivedItems.Local.Where(x => x.OwnerScope == ownerScope)).Distinct().ToList();
        }
        // ADR 0050. SQL sees committed values only; tracked rows (added, changed or deleted in this transaction) are merged in.
        public async Task<LabAskRequestRecord?> ReadLabAskRequestAsync(string ownerScope, Guid requestId) =>
            (db.LabAskRequests.Local.SingleOrDefault(x => x.OwnerScope == ownerScope && x.RequestId == requestId) ??
                await db.LabAskRequests.SingleOrDefaultAsync(x => x.OwnerScope == ownerScope && x.RequestId == requestId, ct))?.Contract();
        public async Task<int> CountLabAskRequestsAsync(string ownerScope) =>
            await db.LabAskRequests.CountAsync(x => x.OwnerScope == ownerScope, ct) +
            db.ChangeTracker.Entries<LabAskRequestRow>().Count(e => e.State == EntityState.Added && e.Entity.OwnerScope == ownerScope);
        public async Task SaveLabAskRequestAsync(LabAskRequestRecord request)
        {
            var row = db.LabAskRequests.Local.SingleOrDefault(x => x.OwnerScope == request.OwnerScope && x.RequestId == request.RequestId) ??
                await db.LabAskRequests.SingleOrDefaultAsync(x => x.OwnerScope == request.OwnerScope && x.RequestId == request.RequestId, ct);
            if (row is null) { row = new() { OwnerScope = request.OwnerScope, RequestId = request.RequestId }; db.LabAskRequests.Add(row); }
            row.Apply(request);
        }
        private bool Live(LabNotebookOverlayRow row) => db.Entry(row).State is not (EntityState.Deleted or EntityState.Detached);
        private async Task<LabNotebookOverlayRow?> OverlayRowAsync(string ownerScope, Guid id)
        {
            var row = db.LabNotebookOverlays.Local.SingleOrDefault(x => x.OwnerScope == ownerScope && x.Id == id) ??
                await db.LabNotebookOverlays.SingleOrDefaultAsync(x => x.OwnerScope == ownerScope && x.Id == id, ct);
            return row is not null && Live(row) ? row : null;
        }
        private async Task<List<LabNotebookOverlayRow>> NotebookOverlayRowsAsync(string ownerScope, Guid notebookId)
        {
            var stored = await db.LabNotebookOverlays.Where(x => x.OwnerScope == ownerScope && x.NotebookId == notebookId).ToListAsync(ct);
            return stored.Concat(db.LabNotebookOverlays.Local.Where(x => x.OwnerScope == ownerScope && x.NotebookId == notebookId)).Distinct().Where(Live).ToList();
        }
        public async Task AddLabOverlayAsync(LabOverlayRecord overlay)
        {
            Guard.Require(overlay.Revision == 1 && overlay.Text.Length is > 0 and <= LabAskLimits.NoteMax, 409, "A new note starts at revision 1 with its text.");
            var exists = db.LabNotebookOverlays.Local.Any(x => x.OwnerScope == overlay.OwnerScope && (x.Id == overlay.Id || x.RequestId == overlay.RequestId)) ||
                await db.LabNotebookOverlays.AnyAsync(x => x.OwnerScope == overlay.OwnerScope && (x.Id == overlay.Id || x.RequestId == overlay.RequestId), ct);
            Guard.Require(!exists, 409, "That request already stored its note.");
            var row = new LabNotebookOverlayRow { OwnerScope = overlay.OwnerScope, Id = overlay.Id }; row.Apply(overlay); db.LabNotebookOverlays.Add(row);
        }
        public async Task<LabOverlayRecord?> ReadLabOverlayAsync(string ownerScope, Guid id) => (await OverlayRowAsync(ownerScope, id))?.Contract();
        public async Task<IReadOnlyList<LabOverlayRecord>> ListLabOverlaysAsync(string ownerScope, Guid notebookId) =>
            (await NotebookOverlayRowsAsync(ownerScope, notebookId)).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).Select(x => x.Contract()).ToArray();
        // Revision is the row's concurrency token, so a stale save fails the transaction as well as this check.
        public async Task SaveLabOverlayAsync(LabOverlayRecord overlay)
        {
            var row = await OverlayRowAsync(overlay.OwnerScope, overlay.Id);
            Guard.Require(row is not null && overlay.Revision == row.Revision + 1, 409, "That note changed at the same time. Reload it.");
            row!.Apply(overlay);
        }
        public async Task DeleteLabOverlayAsync(string ownerScope, Guid id)
        {
            var row = await OverlayRowAsync(ownerScope, id);
            Guard.Require(row is not null, 404, "There's no note with that ID.");
            db.LabNotebookOverlays.Remove(row!);
        }
        public async Task<int> DeleteLabOverlaysForNotebookAsync(string ownerScope, Guid notebookId)
        {
            var rows = await NotebookOverlayRowsAsync(ownerScope, notebookId);
            db.LabNotebookOverlays.RemoveRange(rows);
            return rows.Count;
        }
        public async Task<LabOverlayDecisionRecord?> ReadLabOverlayDecisionAsync(string ownerScope, Guid operationId) =>
            (db.LabOverlayDecisions.Local.SingleOrDefault(x => x.OwnerScope == ownerScope && x.OperationId == operationId) ??
                await db.LabOverlayDecisions.SingleOrDefaultAsync(x => x.OwnerScope == ownerScope && x.OperationId == operationId, ct))?.Contract();
        public async Task AddLabOverlayDecisionAsync(LabOverlayDecisionRecord decision)
        {
            Guard.Require(await ReadLabOverlayDecisionAsync(decision.OwnerScope, decision.OperationId) is null, 409, "That decision was already recorded.");
            db.LabOverlayDecisions.Add(LabOverlayDecisionRow.From(decision));
        }
        // E207-2: notes as this transaction sees them: committed rows that aren't tracked here, plus the tracked rows in their staged
        // state (added or edited, a soft delete or a source move included), deduplicated by owner and id, as the memory store's union.
        private async Task<IReadOnlyList<LabSourceNoteRow>> LiveNotesAsync(string ownerScope, string? sourceKey)
        {
            var tracked = db.ChangeTracker.Entries<LabSourceNoteRow>().Where(e => e.Entity.OwnerScope == ownerScope).ToArray();
            var trackedIds = tracked.Select(e => e.Entity.Id).ToArray();
            var committed = await db.LabSourceNotes.AsNoTracking()
                .Where(x => x.OwnerScope == ownerScope && x.DeletedAt == null && (sourceKey == null || x.SourceKey == sourceKey) && !trackedIds.Contains(x.Id))
                .ToListAsync(ct);
            var staged = tracked.Where(e => e.State != EntityState.Deleted).Select(e => e.Entity)
                .Where(x => x.DeletedAt == null && (sourceKey == null || x.SourceKey == sourceKey));
            return committed.Concat(staged).ToArray();
        }
        private async Task<int> CountLiveNotesAsync(string ownerScope, string? sourceKey)
        {
            var tracked = db.ChangeTracker.Entries<LabSourceNoteRow>().Where(e => e.Entity.OwnerScope == ownerScope).ToArray();
            var trackedIds = tracked.Select(e => e.Entity.Id).ToArray();
            return await db.LabSourceNotes.CountAsync(x => x.OwnerScope == ownerScope && x.DeletedAt == null &&
                       (sourceKey == null || x.SourceKey == sourceKey) && !trackedIds.Contains(x.Id), ct) +
                   tracked.Count(e => e.State != EntityState.Deleted && e.Entity.DeletedAt == null && (sourceKey == null || e.Entity.SourceKey == sourceKey));
        }
        public async Task<LabSourceNoteRecord?> ReadLabSourceNoteAsync(string ownerScope, Guid id) =>
            (db.LabSourceNotes.Local.SingleOrDefault(x => x.OwnerScope == ownerScope && x.Id == id) ??
                await db.LabSourceNotes.SingleOrDefaultAsync(x => x.OwnerScope == ownerScope && x.Id == id, ct))?.Contract();
        public async Task<LabSourceNoteRecord?> ReadLabSourceNoteByRequestAsync(string ownerScope, Guid requestId) =>
            (db.LabSourceNotes.Local.SingleOrDefault(x => x.OwnerScope == ownerScope && x.RequestId == requestId) ??
                await db.LabSourceNotes.SingleOrDefaultAsync(x => x.OwnerScope == ownerScope && x.RequestId == requestId, ct))?.Contract();
        public async Task<IReadOnlyList<LabSourceNoteRecord>> ListLabSourceNotesAsync(string ownerScope, string sourceKey) =>
            (await LiveNotesAsync(ownerScope, sourceKey)).Select(x => x.Contract()).ToArray();
        public async Task<(int Owner, int Source)> CountLabSourceNotesAsync(string ownerScope, string sourceKey) =>
            (await CountLiveNotesAsync(ownerScope, null), await CountLiveNotesAsync(ownerScope, sourceKey));
        public async Task SaveLabSourceNoteAsync(LabSourceNoteRecord note)
        {
            // E207-1: one note per owner and request id, refused before staging (the unique index stays the backstop).
            Guard.Require(!db.LabSourceNotes.Local.Any(x => x.OwnerScope == note.OwnerScope && x.RequestId == note.RequestId && x.Id != note.Id) &&
                !await db.LabSourceNotes.AnyAsync(x => x.OwnerScope == note.OwnerScope && x.RequestId == note.RequestId && x.Id != note.Id, ct), 409,
                "That request id already belongs to another note.");
            var row = db.LabSourceNotes.Local.SingleOrDefault(x => x.OwnerScope == note.OwnerScope && x.Id == note.Id) ??
                await db.LabSourceNotes.SingleOrDefaultAsync(x => x.OwnerScope == note.OwnerScope && x.Id == note.Id, ct);
            if (row is null) { row = new LabSourceNoteRow(); row.Apply(note); db.LabSourceNotes.Add(row); }
            else row.Apply(note);
        }
        // E204-1: the owner's plan rows as this transaction sees them. Loading tracks the committed rows (at most the 500 retained),
        // and Local merges them with this transaction's staged additions and leaves out its staged removals, as the memory store does.
        private async Task<IReadOnlyList<LabPlanRevisionRow>> OwnerPlansAsync(string ownerScope)
        {
            await db.LabPlanRevisions.Where(x => x.OwnerScope == ownerScope).LoadAsync(ct);
            return db.LabPlanRevisions.Local.Where(x => x.OwnerScope == ownerScope).OrderByDescending(x => x.Revision).ToArray();
        }
        // ADR 0056: interview records and questions as this transaction sees them: the owner's committed rows (at most 500 records, 200
        // question rows each) loaded into the change tracker, whose Local view includes this transaction's staged changes, as in memory.
        private async Task<IReadOnlyList<InterviewRecordRow>> OwnerInterviewsAsync(string ownerScope)
        {
            await db.InterviewRecords.Where(x => x.OwnerScope == ownerScope).LoadAsync(ct);
            return db.InterviewRecords.Local.Where(x => x.OwnerScope == ownerScope).ToArray();
        }
        public async Task<InterviewRecord?> ReadInterviewRecordAsync(string ownerScope, Guid id) =>
            (await OwnerInterviewsAsync(ownerScope)).SingleOrDefault(x => x.Id == id)?.Contract();
        public async Task<InterviewRecord?> ReadInterviewRecordByRequestAsync(string ownerScope, Guid requestId) =>
            (await OwnerInterviewsAsync(ownerScope)).SingleOrDefault(x => x.RequestId == requestId)?.Contract();
        public async Task<IReadOnlyList<InterviewRecord>> ListInterviewRecordsAsync(string ownerScope) =>
            (await OwnerInterviewsAsync(ownerScope)).OrderByDescending(x => x.Date).ThenBy(x => x.Id).Select(x => x.Contract()).ToArray();
        public async Task SaveInterviewRecordAsync(InterviewRecord record)
        {
            var existing = await OwnerInterviewsAsync(record.OwnerScope);
            Guard.Require(!existing.Any(x => x.RequestId == record.RequestId && x.Id != record.Id), 409, "That request id already belongs to another interview.");
            var row = existing.SingleOrDefault(x => x.Id == record.Id);
            Guard.Require(row is not null || existing.Count(x => x.DeletedAt is null) < InterviewLimits.Records, 409,
                $"You have {InterviewLimits.Records} interview records. Delete one before adding another.");
            if (row is null) { row = new InterviewRecordRow(); row.Apply(record); db.InterviewRecords.Add(row); } else row.Apply(record);
        }
        private async Task<IReadOnlyList<InterviewQuestionRow>> RecordQuestionsAsync(string ownerScope, Guid recordId)
        {
            await db.InterviewQuestions.Where(x => x.OwnerScope == ownerScope && x.RecordId == recordId).LoadAsync(ct);
            return db.InterviewQuestions.Local.Where(x => x.OwnerScope == ownerScope && x.RecordId == recordId).ToArray();
        }
        public async Task<IReadOnlyList<InterviewQuestion>> ListInterviewQuestionsAsync(string ownerScope, Guid recordId) =>
            (await RecordQuestionsAsync(ownerScope, recordId)).OrderBy(x => x.Position).ThenBy(x => x.Id).Select(x => x.Contract()).ToArray();
        public async Task SaveInterviewQuestionAsync(InterviewQuestion question)
        {
            var siblings = await RecordQuestionsAsync(question.OwnerScope, question.RecordId);
            var row = siblings.SingleOrDefault(x => x.Id == question.Id);
            Guard.Require(row is not null || (db.InterviewQuestions.Local.All(x => !(x.OwnerScope == question.OwnerScope && x.Id == question.Id)) &&
                !await db.InterviewQuestions.AnyAsync(x => x.OwnerScope == question.OwnerScope && x.Id == question.Id, ct)), 409, "That question id belongs to another interview.");
            Guard.Require(row is not null || siblings.Count < InterviewLimits.QuestionRows, 409, "That interview has too many questions.");
            Guard.Require(question.DeletedAt is not null || row is { DeletedAt: null } || siblings.Count(x => x.DeletedAt is null) < InterviewLimits.Questions, 409,
                $"An interview can hold at most {InterviewLimits.Questions} questions.");
            if (row is null) { row = new InterviewQuestionRow(); row.Apply(question); db.InterviewQuestions.Add(row); } else row.Apply(question);
        }
        // ADR 0057: job applications as this transaction sees them: the owner's committed rows (at most 1,000 live) loaded into the change
        // tracker, whose Local view includes this transaction's staged changes, as in memory.
        private async Task<IReadOnlyList<JobApplicationRow>> OwnerApplicationsAsync(string ownerScope)
        {
            await db.JobApplications.Where(x => x.OwnerScope == ownerScope).LoadAsync(ct);
            return db.JobApplications.Local.Where(x => x.OwnerScope == ownerScope).ToArray();
        }
        public async Task<JobApplication?> ReadJobApplicationAsync(string ownerScope, Guid id) =>
            (await OwnerApplicationsAsync(ownerScope)).SingleOrDefault(x => x.Id == id)?.Contract();
        public async Task<JobApplication?> ReadJobApplicationByRequestAsync(string ownerScope, Guid requestId) =>
            (await OwnerApplicationsAsync(ownerScope)).SingleOrDefault(x => x.RequestId == requestId)?.Contract();
        public async Task<IReadOnlyList<JobApplication>> ListJobApplicationsAsync(string ownerScope) =>
            (await OwnerApplicationsAsync(ownerScope)).OrderByDescending(x => x.UpdatedAt).ThenBy(x => x.Id).Select(x => x.Contract()).ToArray();
        public async Task SaveJobApplicationAsync(JobApplication application)
        {
            var existing = await OwnerApplicationsAsync(application.OwnerScope);
            Guard.Require(!existing.Any(x => x.RequestId == application.RequestId && x.Id != application.Id), 409, "That request id already belongs to another application.");
            var row = existing.SingleOrDefault(x => x.Id == application.Id);
            Guard.Require(row is not null || existing.Count(x => x.DeletedAt is null) < JobApplicationLimits.Applications, 409,
                $"You have {JobApplicationLimits.Applications:N0} job applications. Delete one before adding another.");
            if (row is null) { row = new JobApplicationRow(); row.Apply(application); db.JobApplications.Add(row); } else row.Apply(application);
        }
        // ADR 0086 §7: household routines as this transaction sees them, the same way. Deleted ids are kept until erasure, so only the live
        // rows (at most 20) and the one row asked for by id or request id are loaded.
        private async Task<IReadOnlyList<HouseholdRoutineRow>> RoutinesAsync(string ownerScope, Guid? id = null, Guid? requestId = null, bool live = false)
        {
            await db.HouseholdRoutines.Where(x => x.OwnerScope == ownerScope && ((live && x.DeletedAt == null) || x.Id == id || x.RequestId == requestId)).LoadAsync(ct);
            return db.HouseholdRoutines.Local.Where(x => x.OwnerScope == ownerScope && ((live && x.DeletedAt is null) || x.Id == id || x.RequestId == requestId)).ToArray();
        }
        public async Task<HouseholdRoutine?> ReadHouseholdRoutineAsync(string ownerScope, Guid id) =>
            (await RoutinesAsync(ownerScope, id: id)).SingleOrDefault()?.Contract();
        public async Task<HouseholdRoutine?> ReadHouseholdRoutineByRequestAsync(string ownerScope, Guid requestId) =>
            (await RoutinesAsync(ownerScope, requestId: requestId)).SingleOrDefault()?.Contract();
        public async Task<IReadOnlyList<HouseholdRoutine>> ListHouseholdRoutinesAsync(string ownerScope) =>
            (await RoutinesAsync(ownerScope, live: true)).Select(x => x.Contract()).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray();
        public async Task SaveHouseholdRoutineAsync(HouseholdRoutine routine)
        {
            var rows = await RoutinesAsync(routine.OwnerScope, routine.Id, routine.RequestId, live: true);
            HouseholdStorage.RequireSavable(routine, rows.Select(x => x.Contract()).ToArray());
            var row = rows.SingleOrDefault(x => x.Id == routine.Id);
            if (row is null) { row = new HouseholdRoutineRow(); row.Apply(routine); db.HouseholdRoutines.Add(row); } else row.Apply(routine);
        }
        // ADR 0089 §8: recipes, the same way. The owner's change number is the highest on any row, deleted ones included, so it only goes up.
        private async Task<IReadOnlyList<RecipeRow>> RecipesAsync(string ownerScope, Guid? id = null, Guid? requestId = null, bool live = false)
        {
            await db.Recipes.Where(x => x.OwnerScope == ownerScope && ((live && x.DeletedAt == null) || x.Id == id || x.RequestId == requestId)).LoadAsync(ct);
            return db.Recipes.Local.Where(x => x.OwnerScope == ownerScope && ((live && x.DeletedAt is null) || x.Id == id || x.RequestId == requestId)).ToArray();
        }
        public async Task<long> ReadRecipeChangeNumberAsync(string ownerScope) => Math.Max(
            await db.Recipes.Where(x => x.OwnerScope == ownerScope).MaxAsync(x => (long?)x.ChangeNumber, ct) ?? 0,
            db.Recipes.Local.Where(x => x.OwnerScope == ownerScope).Select(x => x.ChangeNumber).DefaultIfEmpty().Max());
        public async Task<Recipe?> ReadRecipeAsync(string ownerScope, Guid id) => (await RecipesAsync(ownerScope, id: id)).SingleOrDefault()?.Contract();
        public async Task<Recipe?> ReadRecipeByRequestAsync(string ownerScope, Guid requestId) =>
            (await RecipesAsync(ownerScope, requestId: requestId)).SingleOrDefault()?.Contract();
        public async Task<IReadOnlyList<Recipe>> ListRecipesAsync(string ownerScope) =>
            (await RecipesAsync(ownerScope, live: true)).Select(x => x.Contract()).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray();
        public async Task<Recipe> SaveRecipeAsync(Recipe recipe)
        {
            var rows = await RecipesAsync(recipe.OwnerScope, recipe.Id, recipe.RequestId, live: true);
            var stored = RecipeStorage.Savable(recipe, rows.Select(x => x.Contract()).ToArray(), await ReadRecipeChangeNumberAsync(recipe.OwnerScope));
            var row = rows.SingleOrDefault(x => x.Id == recipe.Id);
            if (row is null) { row = new RecipeRow(); row.Apply(stored); db.Recipes.Add(row); } else row.Apply(stored);
            return stored;
        }
        // ADR 0091 §1: work shifts, as this transaction sees them (committed rows merged with staged ones through the change tracker). Every
        // live shift is loaded with the asked-for rows; there are at most 60 to come and two weeks' worth that have ended.
        private async Task<IReadOnlyList<WorkShiftRow>> ShiftsAsync(string ownerScope, Guid? id = null, Guid? requestId = null, bool live = false)
        {
            await db.WorkShifts.Where(x => x.OwnerScope == ownerScope && ((live && x.DeletedAt == null) || x.Id == id || x.RequestId == requestId)).LoadAsync(ct);
            return db.WorkShifts.Local.Where(x => x.OwnerScope == ownerScope && ((live && x.DeletedAt is null) || x.Id == id || x.RequestId == requestId)).ToArray();
        }
        // ADR 0094 §1: Gmail accounts as this transaction sees them (committed rows merged with staged ones through the change tracker); at
        // most three. The privacy gate and runtime row taken by every core transaction serialise the limit and label checks.
        private async Task<IReadOnlyList<MailAccountRow>> MailRowsAsync(string ownerScope)
        {
            await db.MailAccounts.Where(x => x.OwnerScope == ownerScope).LoadAsync(ct);
            return db.MailAccounts.Local.Where(x => x.OwnerScope == ownerScope && db.Entry(x).State != EntityState.Deleted).ToArray();
        }
        public async Task<IReadOnlyList<Jarvis.Orchestrator.Mail.MailAccountRecord>> ListMailAccountsAsync(string ownerScope) =>
            (await MailRowsAsync(ownerScope)).Select(x => x.Contract()).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToArray();
        public async Task SaveMailAccountAsync(Jarvis.Orchestrator.Mail.MailAccountRecord account)
        {
            var rows = await MailRowsAsync(account.OwnerScope);
            Jarvis.Orchestrator.Mail.MailAccountStorage.RequireSavable(account, rows.Select(x => x.Contract()).ToArray());
            var row = rows.SingleOrDefault(x => x.Id == account.Id);
            if (row is null) { row = new MailAccountRow(); row.Apply(account); db.MailAccounts.Add(row); } else row.Apply(account);
        }
        public async Task DeleteMailAccountAsync(string ownerScope, Guid id, int expectedRevision)
        {
            var row = (await MailRowsAsync(ownerScope)).SingleOrDefault(x => x.Id == id);
            Jarvis.Orchestrator.Mail.MailAccountStorage.RequireDeletable(row?.Contract(), expectedRevision);
            db.MailAccounts.Remove(row!);
        }
        public async Task<WorkShift?> ReadShiftAsync(string ownerScope, Guid id) => (await ShiftsAsync(ownerScope, id: id)).SingleOrDefault()?.Contract();
        public async Task<WorkShift?> ReadShiftByRequestAsync(string ownerScope, Guid requestId) =>
            (await ShiftsAsync(ownerScope, requestId: requestId)).SingleOrDefault()?.Contract();
        public async Task<IReadOnlyList<WorkShift>> ListShiftsAsync(string ownerScope) =>
            (await ShiftsAsync(ownerScope, live: true)).Select(x => x.Contract()).OrderBy(x => x.StartsAt).ThenBy(x => x.Id).ToArray();
        public async Task SaveShiftAsync(WorkShift shift, DateTimeOffset at)
        {
            var rows = await ShiftsAsync(shift.OwnerScope, shift.Id, shift.RequestId, live: true);
            Jarvis.Orchestrator.Shifts.ShiftStorage.RequireSavable(shift, rows.Select(x => x.Contract()).ToArray(), at);
            var row = rows.SingleOrDefault(x => x.Id == shift.Id);
            if (row is null) { row = new WorkShiftRow(); row.Apply(shift); db.WorkShifts.Add(row); } else row.Apply(shift);
        }
        public async Task<int> PruneShiftsAsync(string ownerScope, DateTimeOffset endedBy)
        {
            await db.WorkShifts.Where(x => x.OwnerScope == ownerScope && x.EndsAt <= endedBy).LoadAsync(ct);
            var changed = 0;
            foreach (var row in db.WorkShifts.Local.Where(x => x.OwnerScope == ownerScope && x.EndsAt <= endedBy && db.Entry(x).State != EntityState.Deleted).ToArray())
            {
                var shift = row.Contract(); var kept = Jarvis.Orchestrator.Shifts.WorkShifts.Pruned(shift, endedBy);
                if (ReferenceEquals(kept, shift)) continue;
                if (kept is null) db.WorkShifts.Remove(row); else row.Apply(kept);
                changed++;
            }
            return changed;
        }
        public async Task<StoredWorkoutPreferences?> ReadWorkoutPreferencesAsync(string ownerScope) =>
            (await db.WorkoutPreferences.FindAsync([ownerScope], ct))?.Contract();
        public async Task SaveWorkoutPreferencesAsync(StoredWorkoutPreferences preferences)
        {
            var row = await db.WorkoutPreferences.FindAsync([preferences.OwnerScope], ct);
            if (row is null) { row = new WorkoutPreferenceRow(); row.Apply(preferences); db.WorkoutPreferences.Add(row); } else row.Apply(preferences);
        }
        // ADR 0091 §3: training entries as this transaction sees them. Every live entry is loaded with the asked-for rows; there are at most 200.
        private async Task<IReadOnlyList<WorkoutEntryRow>> EntriesAsync(string ownerScope, Guid? id = null, Guid? requestId = null, bool live = false)
        {
            await db.WorkoutEntries.Where(x => x.OwnerScope == ownerScope && ((live && x.DeletedAt == null) || x.Id == id || x.RequestId == requestId)).LoadAsync(ct);
            return db.WorkoutEntries.Local.Where(x => x.OwnerScope == ownerScope && db.Entry(x).State != EntityState.Deleted &&
                ((live && x.DeletedAt is null) || x.Id == id || x.RequestId == requestId)).ToArray();
        }
        public async Task<WorkoutEntry?> ReadWorkoutEntryAsync(string ownerScope, Guid id) => (await EntriesAsync(ownerScope, id: id)).SingleOrDefault()?.Contract();
        public async Task<WorkoutEntry?> ReadWorkoutEntryByRequestAsync(string ownerScope, Guid requestId) =>
            (await EntriesAsync(ownerScope, requestId: requestId)).SingleOrDefault()?.Contract();
        public async Task<IReadOnlyList<WorkoutEntry>> ListWorkoutEntriesAsync(string ownerScope) =>
            (await EntriesAsync(ownerScope, live: true)).Select(x => x.Contract()).OrderBy(x => x.Date).ThenBy(x => x.Id).ToArray();
        public async Task SaveWorkoutEntryAsync(WorkoutEntry entry)
        {
            var rows = await EntriesAsync(entry.OwnerScope, entry.Id, entry.RequestId, live: true);
            Jarvis.Orchestrator.Shifts.WorkoutLog.RequireSavable(entry, rows.Select(x => x.Contract()).ToArray());
            var row = rows.SingleOrDefault(x => x.Id == entry.Id);
            if (row is null) { row = new WorkoutEntryRow(); row.Apply(entry); db.WorkoutEntries.Add(row); } else row.Apply(entry);
        }
        public async Task<int> PruneWorkoutEntriesAsync(string ownerScope, DateOnly datedBy)
        {
            await db.WorkoutEntries.Where(x => x.OwnerScope == ownerScope && x.Date <= datedBy).LoadAsync(ct);
            var gone = db.WorkoutEntries.Local.Where(x => x.OwnerScope == ownerScope && x.Date <= datedBy && db.Entry(x).State != EntityState.Deleted).ToArray();
            db.WorkoutEntries.RemoveRange(gone);
            return gone.Length;
        }
        // Diagnostic receipts as this transaction sees them (committed rows merged with staged ones through the change tracker), so
        // reads, the duplicate check and pruning agree with the memory store inside one transaction. At most the 500 kept are loaded.
        private async Task<IReadOnlyList<LabDiagnosticRow>> OwnerDiagnosticsAsync(string ownerScope)
        {
            await db.LabDiagnostics.Where(x => x.OwnerScope == ownerScope).LoadAsync(ct);
            return db.LabDiagnostics.Local.Where(x => x.OwnerScope == ownerScope).ToArray();
        }
        public async Task<LabDiagnosticRecord?> ReadLabDiagnosticAsync(string ownerScope, Guid requestId) =>
            (await OwnerDiagnosticsAsync(ownerScope)).SingleOrDefault(x => x.RequestId == requestId)?.Contract();
        public async Task AddLabDiagnosticAsync(LabDiagnosticRecord diagnostic)
        {
            var kept = await OwnerDiagnosticsAsync(diagnostic.OwnerScope);
            Guard.Require(kept.All(x => x.RequestId != diagnostic.RequestId), 409, "That diagnostic request was already recorded.");
            db.LabDiagnostics.Add(LabDiagnosticRow.From(diagnostic));
            db.LabDiagnostics.RemoveRange(kept.OrderByDescending(x => x.At).ThenByDescending(x => x.RequestId).Skip(LabDiagnosticLimits.Kept - 1));
        }
        public async Task<LabPlanRevisionRecord?> ReadLatestLabPlanRevisionAsync(string ownerScope) =>
            (await OwnerPlansAsync(ownerScope)).FirstOrDefault()?.Contract();
        public async Task<LabPlanRevisionRecord?> ReadLabPlanRevisionByRequestAsync(string ownerScope, Guid requestId) =>
            (await OwnerPlansAsync(ownerScope)).SingleOrDefault(x => x.RequestId == requestId)?.Contract();
        public async Task<IReadOnlyList<LabPlanRevisionRecord>> ListLabPlanRevisionsAsync(string ownerScope, int limit) =>
            (await OwnerPlansAsync(ownerScope)).Take(Math.Clamp(limit, 1, LabPlanLimits.Revisions)).Select(x => x.Contract()).ToArray();
        public async Task AddLabPlanRevisionAsync(LabPlanRevisionRecord revision)
        {
            var plans = await OwnerPlansAsync(revision.OwnerScope);
            Guard.Require(revision.Revision == (plans.FirstOrDefault()?.Revision ?? 0) + 1, 409, "The plan changed. Reload it and try again.");
            Guard.Require(!plans.Any(x => x.RequestId == revision.RequestId), 409, "That plan request was already recorded.");
            db.LabPlanRevisions.Add(LabPlanRevisionRow.From(revision));
            db.LabPlanRevisions.RemoveRange(plans.Where(x => x.Revision <= revision.Revision - LabPlanLimits.Revisions));
        }
        public async Task<int> CountPublishedLabItemsAsync(string ownerScope)
        {
            const int published = (int)LabDerivedItemStatus.Published;
            return (await OwnerItemsAsync(ownerScope, x => x.Status == published)).Count(x => x.Status == published);
        }
        public async Task<IReadOnlyList<LabDerivedItemRecord>> ListPublishedLabItemsAsync(string ownerScope, string sourceKey, int? versionSequence = null)
        {
            const int published = (int)LabDerivedItemStatus.Published;
            bool Match(LabDerivedItemRow x) => x.SourceKey == sourceKey && x.Status == published && (versionSequence == null || x.VersionSequence == versionSequence);
            return (await OwnerItemsAsync(ownerScope, x => x.SourceKey == sourceKey && x.Status == published)).Where(Match).OrderBy(x => x.Id).Select(x => x.Contract()).ToArray();
        }
        public async Task<LabDerivedItemRecord?> FindLabItemByPublishRequestAsync(string ownerScope, Guid publishRequestId) =>
            (await OwnerItemsAsync(ownerScope, x => x.PublishRequestId == publishRequestId)).SingleOrDefault(x => x.PublishRequestId == publishRequestId)?.Contract();
        public async Task<bool> PublishedLabPromptExistsAsync(string ownerScope, string promptHash) =>
            (await OwnerItemsAsync(ownerScope, x => x.PromptHash == promptHash)).Any(x => x.PromptHash == promptHash);
        // ADR 0046: the Lab-sources PIN. Revision is the concurrency token of the row, so a stale save fails the transaction.
        // Deletions are remembered here, not read from the change tracker: removing a row added in this transaction detaches it,
        // and removing an absent row tracks nothing, so the tracker alone can't say a PIN was deleted in this transaction.
        private readonly HashSet<string> deletedLabSourcePins = new(StringComparer.Ordinal);
        public async Task<LabSourcePinRecord?> ReadLabSourcePinAsync(string ownerScope)
        {
            if (deletedLabSourcePins.Contains(ownerScope)) return null;
            var row = db.LabSourcePins.Local.SingleOrDefault(x => x.OwnerScope == ownerScope) ?? await db.LabSourcePins.SingleOrDefaultAsync(x => x.OwnerScope == ownerScope, ct);
            return row?.Contract();
        }
        public async Task SaveLabSourcePinAsync(LabSourcePinRecord pin)
        {
            Guard.Require(!deletedLabSourcePins.Contains(pin.OwnerScope), 409, "The Lab-sources PIN changed at the same time. Try again.");
            var row = db.LabSourcePins.Local.SingleOrDefault(x => x.OwnerScope == pin.OwnerScope) ?? await db.LabSourcePins.SingleOrDefaultAsync(x => x.OwnerScope == pin.OwnerScope, ct);
            Guard.Require(pin.Revision == (row?.Revision ?? 0) + 1, 409, "The Lab-sources PIN changed at the same time. Try again.");
            if (row is null) { row = new() { OwnerScope = pin.OwnerScope }; db.LabSourcePins.Add(row); }
            row.Apply(pin);
        }
        public async Task DeleteLabSourcePinAsync(string ownerScope)
        {
            if (!deletedLabSourcePins.Add(ownerScope)) return;
            var row = db.LabSourcePins.Local.SingleOrDefault(x => x.OwnerScope == ownerScope) ?? await db.LabSourcePins.SingleOrDefaultAsync(x => x.OwnerScope == ownerScope, ct);
            if (row is not null) db.LabSourcePins.Remove(row);
        }
        public async Task SaveForgeProgrammeAsync(ForgeProgramme programme) {
            var row = db.ForgeProgrammes.Local.SingleOrDefault(x => x.OwnerScope == programme.OwnerScope && x.Id == programme.Id) ??
                await db.ForgeProgrammes.SingleOrDefaultAsync(x => x.OwnerScope == programme.OwnerScope && x.Id == programme.Id, ct);
            if (row is null) { row = new() { OwnerScope = programme.OwnerScope, Id = programme.Id }; db.ForgeProgrammes.Add(row); }
            row.Apply(programme);
            if (programme.DeletedAt is not null) {
                // A prior session write may already have flushed an appended revision inside this transaction.
                // Detach both staged and flushed immutable rows; SQL below performs the single physical purge.
                // Shared CLR shape: Entries<ForgeProtectedRow>() intentionally spans BOTH named tables here.
                foreach (var entry in db.ChangeTracker.Entries<ForgeProtectedRow>().Where(x =>
                    x.Entity.OwnerScope == programme.OwnerScope && x.Entity.ProgrammeId == programme.Id).ToList()) entry.State = EntityState.Detached;
                foreach (var rows in new[] { db.ForgeCheckIns, db.ForgeCapacity }) {
                    await rows.Where(x => x.OwnerScope == programme.OwnerScope && x.ProgrammeId == programme.Id).ExecuteDeleteAsync(ct);
                }
            }
        }
        private DbSet<ForgeProtectedRow> ProtectedRows(ForgeProtectedKind kind) => kind switch {
            ForgeProtectedKind.CheckIn => db.ForgeCheckIns, ForgeProtectedKind.Capacity => db.ForgeCapacity,
            _ => throw new DomainException(400, "Unknown protected Forge record kind.")
        };
        public async Task<ForgeProtectedRecord?> ReadForgeProtectedRecordAsync(ForgeProtectedKind kind, string ownerScope, Guid programmeId, Guid id) {
            if (await ReadForgeProgrammeAsync(ownerScope, programmeId) is not { DeletedAt: null }) return null;
            var rows = ProtectedRows(kind);
            var staged = LocalProtectedRows(rows).Where(x => x.OwnerScope == ownerScope && x.ProgrammeId == programmeId && x.Id == id).OrderByDescending(x => x.Revision).FirstOrDefault();
            var saved = await rows.AsNoTracking().Where(x => x.OwnerScope == ownerScope && x.ProgrammeId == programmeId && x.Id == id)
                .OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct);
            return (staged is not null && (saved is null || staged.Revision > saved.Revision) ? staged : saved)?.Record(kind);
        }
        public async Task<ForgeProtectedRecord?> ReadForgeProtectedRequestAsync(ForgeProtectedKind kind, string ownerScope, Guid programmeId, Guid requestId) {
            if (await ReadForgeProgrammeAsync(ownerScope, programmeId) is not { DeletedAt: null }) return null;
            var rows = ProtectedRows(kind);
            return (LocalProtectedRows(rows).SingleOrDefault(x => x.OwnerScope == ownerScope && x.ProgrammeId == programmeId && x.RequestId == requestId) ??
                await rows.AsNoTracking().SingleOrDefaultAsync(x => x.OwnerScope == ownerScope && x.ProgrammeId == programmeId && x.RequestId == requestId, ct))?.Record(kind);
        }
        // DbSet.Local includes rows of the shared CLR type; discriminate the named entity metadata.
        private IEnumerable<ForgeProtectedRow> LocalProtectedRows(DbSet<ForgeProtectedRow> rows) =>
            db.ChangeTracker.Entries<ForgeProtectedRow>().Where(x => x.Metadata == rows.EntityType && x.State != EntityState.Deleted).Select(x => x.Entity);
        public async Task AppendForgeProtectedRecordAsync(ForgeProtectedRecord record) {
            record.Validate(epoch);
            Guard.Require(await ReadForgeProgrammeAsync(record.OwnerScope, record.ProgrammeId) is { DeletedAt: null }, 404, "Forge programme not found.");
            var latest = await ReadForgeProtectedRecordAsync(record.Kind, record.OwnerScope, record.ProgrammeId, record.Id);
            Guard.Require((latest?.Revision ?? 0) == record.ExpectedRevision, 409, "Protected Forge record changed. Reload before editing.");
            Guard.Require(await ReadForgeProtectedRequestAsync(record.Kind, record.OwnerScope, record.ProgrammeId, record.RequestId) is null,
                409, "Protected Forge request ID is already committed.");
            ProtectedRows(record.Kind).Add(ForgeProtectedRow.From(record));
        }
        public async Task<DomainResolved?> ReadActiveDomainAsync(string key) => DomainRegistryProjection.Active(await PostgresDomainRegistryStore.Snapshot(db, ct), key);

        public Task<SessionAudioState?> ReadAudioStateAsync(Guid sessionId) =>
            PostgresSessionStore.ReadAudioStateAsync(db, sessionId, ct, lockSession: true);

        public async Task<ConversationSession?> UpdateSessionAsync(Guid sessionId, Func<ConversationSession, ConversationSession> update)
        {
            var changed = await PostgresSessionStore.UpdateInTransactionAsync(db, sessionId, update, ct);
            if (changed is { } completed) sessions.Add(completed);
            return changed?.After;
        }

        public Task<DeviceGrant> AddDeviceGrantAsync(DeviceGrant grant) => PostgresDeviceGrantStore.AddAsync(db, grant, ct);

        public Task<int> RevokeDeviceGrantsAsync(string deviceId, DateTimeOffset now) =>
            PostgresDeviceGrantStore.RevokeForDeviceAsync(db, deviceId, now, ct);

        public Task<DeviceGrant?> ReadDeviceGrantAsync(Guid id) => PostgresDeviceGrantStore.ReadLockedAsync(db, id, ct);

        public Task<DeviceCommand?> ReadDeviceCommandAsync(Guid id) => PostgresDeviceCommandStore.ReadLockedAsync(db, id, ct);

        public Task<DeviceCommand?> ReadDeviceDispatchAsync(string deviceId, string credentialHash, Guid requestId) =>
            PostgresDeviceCommandStore.ReadDispatchAsync(db, deviceId, credentialHash, requestId, ct);

        public Task<IReadOnlyList<DeviceCommand>> ReadPendingDeviceCommandsAsync(string deviceId, string credentialHash,
            DateTimeOffset now, DeviceCommand? after) =>
            PostgresDeviceCommandStore.ReadPendingAsync(db, deviceId, credentialHash, now, after, ct);

        public Task SaveDeviceCommandAsync(DeviceCommand command) => PostgresDeviceCommandStore.SaveAsync(db, command, ct);

        public Task<IReadOnlyList<DeviceReceiptView>> ReadDeviceReceiptsAsync(Guid commandId) =>
            PostgresDeviceReceiptStore.ListAsync(db, commandId, ct);

        public async Task AddDeviceReceiptAsync(DeviceReceiptView receipt)
        {
            db.DeviceReceipts.Add(DeviceReceiptRow.From(receipt));
            await db.SaveChangesAsync(ct);
        }

        public async Task<bool> HasHomeDispatchCapacityAsync(string deviceId, string entityId, DateTimeOffset since, int limit)
        {
            var recent = db.DeviceCommands.Where(x => x.HomeEntityId != null && x.DispatchedAt > since);
            return await recent.CountAsync(x => x.DeviceId == deviceId, ct) < limit &&
                await recent.CountAsync(x => x.HomeEntityId == entityId, ct) < limit;
        }
    }
}
