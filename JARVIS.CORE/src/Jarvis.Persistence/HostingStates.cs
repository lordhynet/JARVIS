using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

/// <summary>ADR 0078 §5: the single hosting-state row. No personal data: a recovery-set identity, two times and a retirement time.</summary>
public sealed class HostingStateRow
{
    public int Id { get; set; }
    public string? RestoredSetId { get; set; }
    public DateTimeOffset? RestoredAt { get; set; }
    public DateTimeOffset? RetiredAt { get; set; }
}

/// <summary>What the hosting gate needs to know about this database.</summary>
public sealed record HostingStateSnapshot(string? RestoredSetId, DateTimeOffset? RetiredAt)
{
    public static readonly HostingStateSnapshot Legacy = new(null, null);
    public bool Restored => RestoredSetId is not null;
    public bool Retired => RetiredAt is not null;
}

/// <summary>Content-free result of an owner-run hosting mode.</summary>
public sealed record HostingStateChange(string Action, bool Restored, bool Retired);

/// <summary>
/// ADR 0078 slice 2: the restored identity and the retirement marker, read at startup and written only by owner-run command-line
/// modes (the restore tooling marks a restored copy; the cutover runbook retires the old host and clears the new host's identity).
/// </summary>
public static class HostingStates
{
    public const string Table = "HostingState";
    public const int RowId = 1;
    private const int MaxSetId = 80;

    public static void Configure(ModelBuilder model) => model.Entity<HostingStateRow>(b =>
    {
        b.ToTable(Table, t => t.HasCheckConstraint("CK_" + Table + "_Single", "\"Id\"=1"));
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.RestoredSetId).HasMaxLength(MaxSetId);
    });

    public static async Task<HostingStateSnapshot> ReadAsync(SessionDbContext db, CancellationToken ct = default)
    {
        var row = await db.HostingState.AsNoTracking().SingleOrDefaultAsync(x => x.Id == RowId, ct);
        return row is null ? HostingStateSnapshot.Legacy : new(row.RestoredSetId, row.RetiredAt);
    }

    /// <summary>A recovery-set identity: 1 to 80 characters of letters, digits, dot, dash or underscore.</summary>
    public static bool IsSetId(string? value) => value is { Length: > 0 and <= MaxSetId } && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_');

    public static Task<HostingStateChange> MarkRestoredAsync(SessionDbContext db, string setId, TimeProvider clock, CancellationToken ct = default)
    {
        if (!IsSetId(setId)) throw new ArgumentException("Give a recovery-set identity of letters, digits, dot, dash or underscore, at most 80 characters.", nameof(setId));
        return ChangeAsync(db, "mark-restored", row => { row.RestoredSetId = setId; row.RestoredAt = clock.GetUtcNow(); }, ct);
    }

    public static Task<HostingStateChange> ClearRestoredAsync(SessionDbContext db, CancellationToken ct = default) =>
        ChangeAsync(db, "clear-restored", row => { row.RestoredSetId = null; row.RestoredAt = null; }, ct);

    public static Task<HostingStateChange> RetireAsync(SessionDbContext db, TimeProvider clock, CancellationToken ct = default) =>
        ChangeAsync(db, "retire", row => row.RetiredAt ??= clock.GetUtcNow(), ct);

    public static Task<HostingStateChange> UnretireAsync(SessionDbContext db, CancellationToken ct = default) =>
        ChangeAsync(db, "unretire", row => row.RetiredAt = null, ct);

    private static async Task<HostingStateChange> ChangeAsync(SessionDbContext db, string action, Action<HostingStateRow> change, CancellationToken ct)
    {
        var row = await db.HostingState.SingleOrDefaultAsync(x => x.Id == RowId, ct);
        if (row is null) { row = new HostingStateRow { Id = RowId }; db.HostingState.Add(row); }
        change(row);
        await db.SaveChangesAsync(ct);
        return new(action, row.RestoredSetId is not null, row.RetiredAt is not null);
    }
}
