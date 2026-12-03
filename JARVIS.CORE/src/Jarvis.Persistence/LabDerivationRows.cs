using Jarvis.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

// ADR 0048: one owner request for a lesson from one stored version (content-free), keyed by its request id for replay.
public sealed class LabDerivationRequestRow
{
    public string OwnerScope { get; set; } = "";
    public Guid RequestId { get; set; }
    public string SourceKey { get; set; } = "";
    public int VersionSequence { get; set; }
    public int State { get; set; }
    public long Epoch { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public Guid? ReservationId { get; set; }
    public string? ModelRoute { get; set; }
    public bool Paid { get; set; }
    public string? RejectedCheck { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public LabDerivationRequestRecord Contract() => new(OwnerScope, RequestId, SourceKey, VersionSequence, (LabDerivationState)State, Epoch, StartedAt,
        ReservationId, ModelRoute, Paid, RejectedCheck, Reason, CompletedAt);
    public void Apply(LabDerivationRequestRecord r)
    {
        SourceKey = r.SourceKey; VersionSequence = r.VersionSequence; State = (int)r.State; Epoch = r.Epoch; StartedAt = r.StartedAt;
        ReservationId = r.ReservationId; ModelRoute = r.ModelRoute; Paid = r.Paid; RejectedCheck = r.RejectedCheck; Reason = r.Reason; CompletedAt = r.CompletedAt;
    }
    public static void Configure(ModelBuilder model) => model.Entity<LabDerivationRequestRow>(b =>
    {
        b.ToTable("LabDerivationRequests"); b.HasKey(x => new { x.OwnerScope, x.RequestId });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.RequestId).ValueGeneratedNever();
        b.Property(x => x.SourceKey).HasMaxLength(64); b.Property(x => x.ModelRoute).HasMaxLength(200);
        b.Property(x => x.RejectedCheck).HasMaxLength(40); b.Property(x => x.Reason).HasMaxLength(300);
    });
}

// ADR 0048: one deterministic check of one request's answer. Numbers only, never text.
public sealed class LabValidationRecordRow
{
    public string OwnerScope { get; set; } = "";
    public Guid RequestId { get; set; }
    public string Check { get; set; } = "";
    public bool Passed { get; set; }
    public int? Count { get; set; }
    public int? Position { get; set; }
    public int? Length { get; set; }
    public Guid? DerivedItemId { get; set; }
    public LabValidationRecord Contract() => new(OwnerScope, RequestId, Check, Passed, Count, Position, Length, DerivedItemId);
    public static LabValidationRecordRow From(LabValidationRecord r) => new()
    {
        OwnerScope = r.OwnerScope, RequestId = r.RequestId, Check = r.Check, Passed = r.Passed, Count = r.Count, Position = r.Position, Length = r.Length,
        DerivedItemId = r.DerivedItemId
    };
    public static void Configure(ModelBuilder model) => model.Entity<LabValidationRecordRow>(b =>
    {
        b.ToTable("LabValidationRecords"); b.HasKey(x => new { x.OwnerScope, x.RequestId, x.Check });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Check).HasMaxLength(40);
    });
}

// ADR 0048: a lesson and its question that passed every check. Content (the lesson and question as JSON) is removed on withdrawal.
public sealed class LabDerivedItemRow
{
    public string OwnerScope { get; set; } = "";
    public Guid Id { get; set; }
    public Guid RequestId { get; set; }
    public string SourceKey { get; set; } = "";
    public int VersionSequence { get; set; }
    public string ContentHash { get; set; } = "";
    public int TermsSequence { get; set; }
    public string Licence { get; set; } = "";
    public string Attribution { get; set; } = "";
    public bool PrivateUseOnly { get; set; }
    public string ModelRoute { get; set; } = "";
    public int Status { get; set; }
    public string? Content { get; set; }
    public long ContentBytes { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public int Revision { get; set; }
    public DateTimeOffset? WithdrawnAt { get; set; }
    public Guid? CardId { get; set; }
    public Guid? PublishRequestId { get; set; }
    public int? PublishedDomain { get; set; }
    public string? PromptHash { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public string? RemovedReason { get; set; }
    public LabDerivedItemRecord Contract() => new(OwnerScope, Id, RequestId, SourceKey, VersionSequence, ContentHash, TermsSequence, Licence, Attribution,
        PrivateUseOnly, ModelRoute, (LabDerivedItemStatus)Status, Content, ContentBytes, CreatedAt, Revision, WithdrawnAt,
        CardId, PublishRequestId, (LearningDomain?)PublishedDomain, PromptHash, PublishedAt, RemovedReason);
    public void Apply(LabDerivedItemRecord r)
    {
        RequestId = r.RequestId; SourceKey = r.SourceKey; VersionSequence = r.VersionSequence; ContentHash = r.ContentHash; TermsSequence = r.TermsSequence;
        Licence = r.Licence; Attribution = r.Attribution; PrivateUseOnly = r.PrivateUseOnly; ModelRoute = r.ModelRoute; Status = (int)r.Status;
        Content = r.Content; ContentBytes = r.ContentBytes; CreatedAt = r.CreatedAt; Revision = r.Revision; WithdrawnAt = r.WithdrawnAt;
        CardId = r.CardId; PublishRequestId = r.PublishRequestId; PublishedDomain = (int?)r.PublishedDomain; PromptHash = r.PromptHash;
        PublishedAt = r.PublishedAt; RemovedReason = r.RemovedReason;
    }
    public void Withdraw(DateTimeOffset at)
    {
        Status = (int)LabDerivedItemStatus.Withdrawn; Content = null; ContentBytes = 0; WithdrawnAt = at; PromptHash = null;
        Revision = checked(Revision + 1);
    }
    public static void Configure(ModelBuilder model) => model.Entity<LabDerivedItemRow>(b =>
    {
        b.ToTable("LabDerivedItems"); b.HasKey(x => new { x.OwnerScope, x.Id });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.SourceKey).HasMaxLength(64); b.Property(x => x.ContentHash).HasMaxLength(64); b.Property(x => x.Licence).HasMaxLength(200);
        b.Property(x => x.Attribution).HasMaxLength(500); b.Property(x => x.ModelRoute).HasMaxLength(200);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.HasIndex(x => new { x.OwnerScope, x.SourceKey, x.VersionSequence });
        b.HasIndex(x => new { x.OwnerScope, x.RequestId }).IsUnique();
        // ADR 0049: a prompt hash is held only while Published, so this enforces one published card per normalised prompt.
        b.Property(x => x.PromptHash).HasMaxLength(64); b.Property(x => x.RemovedReason).HasMaxLength(40);
        b.HasIndex(x => new { x.OwnerScope, x.PromptHash }).IsUnique().HasFilter("\"PromptHash\" IS NOT NULL");
        b.HasIndex(x => new { x.OwnerScope, x.PublishRequestId }).IsUnique().HasFilter("\"PublishRequestId\" IS NOT NULL");
    });
}
