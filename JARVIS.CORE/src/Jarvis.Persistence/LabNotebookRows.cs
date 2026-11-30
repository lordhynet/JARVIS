using Jarvis.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

// Engineering Lab notebooks (ADR 0043). A deleted notebook keeps its row as a tombstone with content purged.
public sealed class LabNotebookRow
{
    public string OwnerScope { get; set; } = "";
    public Guid Id { get; set; }
    public Guid Incarnation { get; set; }
    public long Revision { get; set; }
    public string Title { get; set; } = "";
    public string? Canvas { get; set; }
    public string CanvasChecksum { get; set; } = "";
    public long CreatedEpoch { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public LabNotebook Contract() => new(Id, OwnerScope, Incarnation, Revision, Title, Canvas, CanvasChecksum, CreatedEpoch, CreatedAt, UpdatedAt, DeletedAt);
    public void Apply(LabNotebook n)
    {
        Incarnation = n.Incarnation; Revision = n.Revision; Title = n.Title; Canvas = n.Canvas; CanvasChecksum = n.CanvasChecksum;
        CreatedEpoch = n.CreatedEpoch; CreatedAt = n.CreatedAt; UpdatedAt = n.UpdatedAt; DeletedAt = n.DeletedAt;
    }
    // The header projection, applied in SQL: identity, revision, title, update time and deletion only, never Canvas.
    public static IQueryable<LabNotebookHeader> Headers(IQueryable<LabNotebookRow> rows, string ownerScope) =>
        rows.AsNoTracking().Where(x => x.OwnerScope == ownerScope)
            .Select(x => new LabNotebookHeader(x.Id, x.Incarnation, x.Revision, x.Title, x.UpdatedAt, x.DeletedAt != null));
    public static void Configure(ModelBuilder model) => model.Entity<LabNotebookRow>(b =>
    {
        b.ToTable("LabNotebooks"); b.HasKey(x => new { x.OwnerScope, x.Id });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Title).HasMaxLength(120); b.Property(x => x.CanvasChecksum).HasMaxLength(64);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.HasIndex(x => new { x.OwnerScope, x.UpdatedAt });
    });
}

// The durable result of one Lab mutation operation (content-free). Kept with its notebook; removed only by whole-Core erase.
public sealed class LabMutationReceiptRow
{
    public string OwnerScope { get; set; } = "";
    public Guid OperationId { get; set; }
    public Guid NotebookId { get; set; }
    public Guid Incarnation { get; set; }
    public int Kind { get; set; }
    public string InputFingerprint { get; set; } = "";
    public long ResultRevision { get; set; }
    public DateTimeOffset At { get; set; }
    public LabMutationReceipt Contract() => new(OperationId, OwnerScope, NotebookId, Incarnation, (LabMutationKind)Kind, InputFingerprint, ResultRevision, At);
    public static LabMutationReceiptRow From(LabMutationReceipt r) => new()
    {
        OwnerScope = r.OwnerScope, OperationId = r.OperationId, NotebookId = r.NotebookId, Incarnation = r.Incarnation, Kind = (int)r.Kind,
        InputFingerprint = r.InputFingerprint, ResultRevision = r.ResultRevision, At = r.At
    };
    public static void Configure(ModelBuilder model) => model.Entity<LabMutationReceiptRow>(b =>
    {
        b.ToTable("LabMutationReceipts"); b.HasKey(x => new { x.OwnerScope, x.OperationId });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.OperationId).ValueGeneratedNever();
        b.Property(x => x.InputFingerprint).HasMaxLength(64);
        b.HasIndex(x => new { x.OwnerScope, x.NotebookId });
    });
}
