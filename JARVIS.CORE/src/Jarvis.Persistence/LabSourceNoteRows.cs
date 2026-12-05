using Jarvis.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

// ADR 0054: an owner's note on a source. Owner text and anchor metadata only; no source text. Unique request id per owner.
public sealed class LabSourceNoteRow
{
    public string OwnerScope { get; set; } = "";
    public Guid Id { get; set; }
    public Guid RequestId { get; set; }
    public string SourceKey { get; set; } = "";
    public string Text { get; set; } = "";
    public int? VersionSequence { get; set; }
    public int? Start { get; set; }
    public int? Length { get; set; }
    public string? ContentHash { get; set; }
    public string? VideoUrl { get; set; }
    public int? TimestampSeconds { get; set; }
    public Guid? NotebookId { get; set; }
    public bool QuestionForLater { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int Revision { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public LabSourceNoteRecord Contract() => new(OwnerScope, Id, RequestId, SourceKey, Text, VersionSequence, Start, Length, ContentHash, VideoUrl,
        TimestampSeconds, NotebookId, QuestionForLater, CreatedAt, UpdatedAt, Revision, DeletedAt);
    public void Apply(LabSourceNoteRecord r)
    {
        OwnerScope = r.OwnerScope; Id = r.Id; RequestId = r.RequestId; SourceKey = r.SourceKey; Text = r.Text; VersionSequence = r.VersionSequence;
        Start = r.Start; Length = r.Length; ContentHash = r.ContentHash; VideoUrl = r.VideoUrl; TimestampSeconds = r.TimestampSeconds;
        NotebookId = r.NotebookId; QuestionForLater = r.QuestionForLater; CreatedAt = r.CreatedAt; UpdatedAt = r.UpdatedAt; Revision = r.Revision; DeletedAt = r.DeletedAt;
    }
    public static void Configure(ModelBuilder model) => model.Entity<LabSourceNoteRow>(b =>
    {
        b.ToTable("LabSourceNotes"); b.HasKey(x => new { x.OwnerScope, x.Id });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.SourceKey).HasMaxLength(80); b.Property(x => x.Text).HasMaxLength(LabSourceNoteLimits.TextMax);
        b.Property(x => x.ContentHash).HasMaxLength(128); b.Property(x => x.VideoUrl).HasMaxLength(2_000);
        b.HasIndex(x => new { x.OwnerScope, x.RequestId }).IsUnique();
        b.HasIndex(x => new { x.OwnerScope, x.SourceKey });
    });
}
