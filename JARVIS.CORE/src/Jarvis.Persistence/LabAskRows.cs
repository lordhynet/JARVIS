using Jarvis.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

// ADR 0050 §4: one select-and-ask request (content-free), keyed by its request id for replay. Its target is the notebook,
// incarnation and revision asked about; SelectionHash binds the sorted selection and question, so the same id with another
// target is a conflict.
public sealed class LabAskRequestRow
{
    public string OwnerScope { get; set; } = "";
    public Guid RequestId { get; set; }
    public Guid NotebookId { get; set; }
    public Guid Incarnation { get; set; }
    public long Revision { get; set; }
    public string SelectionHash { get; set; } = "";
    public int State { get; set; }
    public long Epoch { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public string? Origin { get; set; }
    public Guid? ReservationId { get; set; }
    public string? ModelRoute { get; set; }
    public bool Paid { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public Guid? OverlayId { get; set; }
    public LabAskRequestRecord Contract() => new(OwnerScope, RequestId, NotebookId, Incarnation, Revision, SelectionHash, (LabAskState)State, Epoch,
        StartedAt, Origin, ReservationId, ModelRoute, Paid, Reason, CompletedAt, OverlayId);
    public void Apply(LabAskRequestRecord r)
    {
        NotebookId = r.NotebookId; Incarnation = r.Incarnation; Revision = r.Revision; SelectionHash = r.SelectionHash; State = (int)r.State; Epoch = r.Epoch;
        StartedAt = r.StartedAt; Origin = r.Origin; ReservationId = r.ReservationId; ModelRoute = r.ModelRoute; Paid = r.Paid; Reason = r.Reason;
        CompletedAt = r.CompletedAt; OverlayId = r.OverlayId;
    }
    public static void Configure(ModelBuilder model) => model.Entity<LabAskRequestRow>(b =>
    {
        b.ToTable("LabAskRequests"); b.HasKey(x => new { x.OwnerScope, x.RequestId });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.RequestId).ValueGeneratedNever();
        b.Property(x => x.SelectionHash).HasMaxLength(64); b.Property(x => x.Origin).HasMaxLength(200);
        b.Property(x => x.ModelRoute).HasMaxLength(200); b.Property(x => x.Reason).HasMaxLength(300);
    });
}

// ADR 0050 §3: an AI note on a notebook, its own row and never part of the canvas. A rejected note's row is deleted (owner answer 3).
public sealed class LabNotebookOverlayRow
{
    public string OwnerScope { get; set; } = "";
    public Guid Id { get; set; }
    public Guid NotebookId { get; set; }
    public Guid Incarnation { get; set; }
    public Guid RequestId { get; set; }
    public long ProposedAgainstRevision { get; set; }
    public string Text { get; set; } = "";
    public float? AnchorX { get; set; }
    public float? AnchorY { get; set; }
    public float? AnchorWidth { get; set; }
    public float? AnchorHeight { get; set; }
    public int Status { get; set; }
    public int Revision { get; set; }
    public bool UndoUsed { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public LabOverlayRecord Contract() => new(OwnerScope, Id, NotebookId, Incarnation, RequestId, ProposedAgainstRevision, Text,
        AnchorX is null ? null : new LabOverlayAnchor(AnchorX.Value, AnchorY!.Value, AnchorWidth!.Value, AnchorHeight!.Value),
        (LabOverlayStatus)Status, Revision, UndoUsed, CreatedAt, UpdatedAt);
    public void Apply(LabOverlayRecord r)
    {
        NotebookId = r.NotebookId; Incarnation = r.Incarnation; RequestId = r.RequestId; ProposedAgainstRevision = r.ProposedAgainstRevision; Text = r.Text;
        AnchorX = r.Anchor?.X; AnchorY = r.Anchor?.Y; AnchorWidth = r.Anchor?.Width; AnchorHeight = r.Anchor?.Height;
        Status = (int)r.Status; Revision = r.Revision; UndoUsed = r.UndoUsed; CreatedAt = r.CreatedAt; UpdatedAt = r.UpdatedAt;
    }
    public static void Configure(ModelBuilder model) => model.Entity<LabNotebookOverlayRow>(b =>
    {
        b.ToTable("LabNotebookOverlays"); b.HasKey(x => new { x.OwnerScope, x.Id });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Text).HasMaxLength(LabAskLimits.NoteMax);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.HasIndex(x => new { x.OwnerScope, x.NotebookId });
        b.HasIndex(x => new { x.OwnerScope, x.RequestId }).IsUnique();
    });
}

// ADR 0050 §3 and owner answer 3: one owner decision on a note (accept, reject, undo), content-free, kept so a replayed decision
// returns the same outcome even after a rejected note's row is gone.
public sealed class LabOverlayDecisionRow
{
    public string OwnerScope { get; set; } = "";
    public Guid OperationId { get; set; }
    public Guid OverlayId { get; set; }
    public Guid NotebookId { get; set; }
    public int Decision { get; set; }
    public int ResultRevision { get; set; }
    public DateTimeOffset At { get; set; }
    public LabOverlayDecisionRecord Contract() => new(OwnerScope, OperationId, OverlayId, NotebookId, (LabOverlayDecision)Decision, ResultRevision, At);
    public static LabOverlayDecisionRow From(LabOverlayDecisionRecord r) => new()
    {
        OwnerScope = r.OwnerScope, OperationId = r.OperationId, OverlayId = r.OverlayId, NotebookId = r.NotebookId, Decision = (int)r.Decision,
        ResultRevision = r.ResultRevision, At = r.At
    };
    public static void Configure(ModelBuilder model) => model.Entity<LabOverlayDecisionRow>(b =>
    {
        b.ToTable("LabOverlayDecisions"); b.HasKey(x => new { x.OwnerScope, x.OperationId });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.OperationId).ValueGeneratedNever();
    });
}
