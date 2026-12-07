using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jarvis.Orchestrator.Forge;
using Jarvis.Orchestrator.Runtime;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

/// <summary>Content-free results of the two ADR 0073 command-line modes. No nonce, payload or ciphertext is ever reported.</summary>
public sealed record ProtectedMarkerWritten(int Revision, string KeyId);
public sealed record ProtectedKindCount(string Kind, int Revisions, IReadOnlyList<string> KeyIds);
public sealed record ProtectedVerification(bool Passed, IReadOnlyList<ProtectedKindCount> Kinds, IReadOnlyList<string> Failures);

/// <summary>
/// ADR 0073 slice 1: the D1 synthetic marker and the read-only verification of every protected revision in a restored copy.
/// The marker is one owner-run CLI write of a random nonce and a time (no personal data) into its own table, with no foreign key to
/// Forge programmes and its own AAD purpose. It is never exported or shown; full erasure clears it with the Forge protected tables.
/// </summary>
public static partial class ProtectedMarkers
{
    public const string Table = "ProtectedMarkers";
    public const string OwnerScope = "jarvis.restore-marker";
    public const string Purpose = "protected.marker";
    public static readonly Guid ScopeId = Guid.Parse("6a7e0000-0073-4d31-8000-000000000001");
    public static readonly Guid RecordId = Guid.Parse("6a7e0000-0073-4d31-8000-000000000002");
    private const int NonceBytes = 32;

    [GeneratedRegex("^jarvis_restore_[a-z0-9_]{1,40}$", RegexOptions.CultureInvariant)] private static partial Regex RestoreName();
    public static bool IsRestoreDatabase(string? name) => name is not null && RestoreName().IsMatch(name);

    public static ProtectedRecordContext ValueContext(long epoch, int revision) => new(Purpose + ".value", OwnerScope, ScopeId, RecordId, epoch, revision);
    public static ProtectedRecordContext RetryContext(long epoch, int revision) => new(Purpose + ".save", OwnerScope, ScopeId, RecordId, epoch, revision);
    private static byte[] Canonical(Guid requestId) => requestId.ToByteArray();

    public static void Configure(ModelBuilder model) => model.SharedTypeEntity<ForgeProtectedRow>(Table, b => {
        b.ToTable(Table, table => table.HasCheckConstraint("CK_" + Table + "_Envelope", """
            "Revision">0 AND "ExpectedRevision">=0 AND "ExpectedRevision"::bigint+1="Revision" AND "Epoch">=0
            AND "Version"=1 AND "RetryVersion"=1 AND octet_length("Nonce")=12 AND octet_length("Tag")=16
            AND octet_length("Ciphertext")<=65536 AND octet_length("RetryMac")=32
            """));
        b.HasKey(x => new { x.OwnerScope, x.ProgrammeId, x.Id, x.Revision });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.KeyId).HasMaxLength(64); b.Property(x => x.RetryKeyId).HasMaxLength(64);
        b.HasIndex(x => new { x.OwnerScope, x.ProgrammeId, x.RequestId }).IsUnique();
        // No foreign key: the marker belongs to no Forge programme.
    });

    /// <summary>Writes the next marker revision with the active key, under the privacy SHARE lock and the runtime writer lock.</summary>
    public static async Task<ProtectedMarkerWritten> WriteAsync(IDbContextFactory<SessionDbContext> factory, IProtectedRecordProtector protector,
        TimeProvider clock, CancellationToken ct = default)
    {
        Guard.Require(protector.Ready, 503, "Protected data key is not configured or available.");
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var privacy = await PostgresPrivacyGate.LockAsync(db, ct);   // refuses an erased Core
        await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM \"RuntimeDocuments\" WHERE \"Id\"=1 FOR UPDATE", ct);
        var rows = db.ProtectedMarkers;
        var latest = await rows.Where(x => x.OwnerScope == OwnerScope && x.ProgrammeId == ScopeId && x.Id == RecordId)
            .MaxAsync(x => (int?)x.Revision, ct) ?? 0;
        var revision = checked(latest + 1); var requestId = Guid.NewGuid();
        var at = clock.GetUtcNow(); at = new DateTimeOffset(at.UtcTicks - at.UtcTicks % 10, TimeSpan.Zero);
        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { nonce, writtenAt = at });
        try {
            var envelope = protector.Protect(ValueContext(privacy.Epoch, revision), payload);
            var proof = protector.CreateRetryProof(RetryContext(privacy.Epoch, revision), Canonical(requestId));
            var record = new ForgeProtectedRecord(ForgeProtectedKind.CheckIn, OwnerScope, ScopeId, RecordId, privacy.Epoch, revision, requestId,
                revision - 1, at, envelope, proof);   // the kind is unused for the marker's own table
            rows.Add(ForgeProtectedRow.From(record));
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new(revision, envelope.KeyId);
        } finally { CryptographicOperations.ZeroMemory(nonce); CryptographicOperations.ZeroMemory(payload); }
    }

    /// <summary>
    /// Read-only: refuses a database not named <c>jarvis_restore_*</c>, then decrypts every marker, check-in and capacity revision with
    /// the given (retained) keys at the restored epoch. Fails with no marker, a missing or wrong key, or an epoch or AAD mismatch.
    /// </summary>
    public static async Task<ProtectedVerification> VerifyAsync(SessionDbContext db, IProtectedRecordProtector protector, CancellationToken ct = default)
    {
        Guard.Require(IsRestoreDatabase(db.Database.GetDbConnection().Database), 400,
            "Verification runs only against a restored copy named jarvis_restore_ followed by lowercase letters, digits or underscores.");
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", ct);
        var epoch = (await db.PrivacyControls.AsNoTracking().SingleAsync(x => x.Id == 1, ct)).Epoch;
        var failures = new List<string>(); var kinds = new List<ProtectedKindCount>();
        bool Opens(ProtectedRecordContext context, ProtectedRecordEnvelope envelope)
        {
            try { return protector.Unprotect(context, envelope, plaintext => plaintext.Length > 0); }
            catch (DomainException) { return false; }
        }
        var markers = await db.ProtectedMarkers.AsNoTracking().OrderBy(x => x.Revision).ToArrayAsync(ct);
        var markersOpened = 0;
        foreach (var row in markers)
        {
            var record = row.Record(ForgeProtectedKind.CheckIn);
            var ok = row.OwnerScope == OwnerScope && row.ProgrammeId == ScopeId && row.Id == RecordId && row.Epoch == epoch &&
                Opens(ValueContext(epoch, row.Revision), record.Envelope) &&
                Matches(protector, RetryContext(epoch, row.Revision), record.RetryProof, Canonical(row.RequestId));
            if (ok) markersOpened++; else failures.Add($"marker revision {row.Revision} did not verify");
        }
        kinds.Add(new("marker", markers.Length, markers.Select(x => x.KeyId).Distinct().Order(StringComparer.Ordinal).ToArray()));
        if (markersOpened == 0) failures.Add("no marker revision was present and decrypted");
        foreach (var (name, kind, set) in new[] { ("check-in", ForgeProtectedKind.CheckIn, db.ForgeCheckIns), ("capacity", ForgeProtectedKind.Capacity, db.ForgeCapacity) })
        {
            var rows = await set.AsNoTracking().ToArrayAsync(ct);
            foreach (var row in rows)
            {
                var record = row.Record(kind);
                // Retry proofs for Forge rows have no defined canonical request until an entry slice exists; their key must still resolve.
                if (row.Epoch != epoch || !Opens(record.ValueContext, record.Envelope) || !KeyKnown(protector, record))
                    failures.Add($"{name} revision did not verify");
            }
            kinds.Add(new(name, rows.Length, rows.Select(x => x.KeyId).Concat(rows.Select(x => x.RetryKeyId)).Distinct().Order(StringComparer.Ordinal).ToArray()));
        }
        return new(failures.Count == 0, kinds, failures.Distinct().ToArray());
    }

    private static bool Matches(IProtectedRecordProtector protector, ProtectedRecordContext context, ProtectedRetryProof proof, byte[] request)
    {
        try { return protector.MatchesRetryProof(context, proof, request); }
        catch (DomainException) { return false; }
    }

    // A proof made with an unknown key throws 503 in MatchesRetryProof; any other key returns false for this probe request.
    private static bool KeyKnown(IProtectedRecordProtector protector, ForgeProtectedRecord record)
    {
        try { protector.MatchesRetryProof(record.RetryContext, record.RetryProof, [0]); return true; }
        catch (DomainException) { return false; }
    }
}
