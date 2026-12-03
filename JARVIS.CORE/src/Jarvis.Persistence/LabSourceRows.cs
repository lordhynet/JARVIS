using Jarvis.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

// The Engineering Lab source registry (ADR 0045). One row per source per owner; roots unique per owner case-insensitively (on
// NormalizedRoot); Revision guards concurrent writers.
public sealed class LabSourceRow
{
    public string OwnerScope { get; set; } = "";
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string Root { get; set; } = "";
    public string NormalizedRoot { get; set; } = "";
    public int State { get; set; }
    public int Requested { get; set; }
    public bool NeverFetch { get; set; }
    public long Revision { get; set; }
    public int NextSequence { get; set; }
    public int NextVersionSequence { get; set; } = 1;
    public int? PracticeDomain { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public LabSourceRecord Contract() => new(OwnerScope, Key, Name, Root, NormalizedRoot, State, Requested, NeverFetch, Revision, NextSequence, CreatedAt, UpdatedAt, NextVersionSequence,
        (LearningDomain?)PracticeDomain);
    public void Apply(LabSourceRecord s)
    {
        Name = s.Name; Root = s.Root; NormalizedRoot = s.NormalizedRoot; State = s.State; Requested = s.Requested; NeverFetch = s.NeverFetch;
        Revision = s.Revision; NextSequence = s.NextSequence; CreatedAt = s.CreatedAt; UpdatedAt = s.UpdatedAt; NextVersionSequence = s.NextVersionSequence;
        PracticeDomain = (int?)s.PracticeDomain;
    }
    public static void Configure(ModelBuilder model) => model.Entity<LabSourceRow>(b =>
    {
        b.ToTable("LabSources"); b.HasKey(x => new { x.OwnerScope, x.Key });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Key).HasMaxLength(64);
        b.Property(x => x.Name).HasMaxLength(200); b.Property(x => x.Root).HasMaxLength(2048); b.Property(x => x.NormalizedRoot).HasMaxLength(2048);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.HasIndex(x => new { x.OwnerScope, x.NormalizedRoot }).IsUnique();
        b.Property(x => x.NextVersionSequence).HasDefaultValue(1);
    });
}

// Append-only terms checks; the current one is the highest Sequence for the source.
public sealed class LabSourceTermsRow
{
    public string OwnerScope { get; set; } = "";
    public string Key { get; set; } = "";
    public int Sequence { get; set; }
    public DateOnly CheckedOn { get; set; }
    public string TermsUrl { get; set; } = "";
    public string Reviewer { get; set; } = "";
    public string Licence { get; set; } = "";
    public string Evidence { get; set; } = "";
    public int Allowed { get; set; }
    public bool PrivateUseOnly { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
    public LabSourceTermsRecord Contract() => new(OwnerScope, Key, Sequence, CheckedOn, TermsUrl, Reviewer, Licence, Evidence, Allowed, PrivateUseOnly, RecordedAt);
    public static LabSourceTermsRow From(LabSourceTermsRecord t) => new()
    {
        OwnerScope = t.OwnerScope, Key = t.Key, Sequence = t.Sequence, CheckedOn = t.CheckedOn, TermsUrl = t.TermsUrl, Reviewer = t.Reviewer,
        Licence = t.Licence, Evidence = t.Evidence, Allowed = t.Allowed, PrivateUseOnly = t.PrivateUseOnly, RecordedAt = t.RecordedAt
    };
    public static void Configure(ModelBuilder model) => model.Entity<LabSourceTermsRow>(b =>
    {
        b.ToTable("LabSourceTerms"); b.HasKey(x => new { x.OwnerScope, x.Key, x.Sequence });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Key).HasMaxLength(64);
        b.Property(x => x.TermsUrl).HasMaxLength(2048); b.Property(x => x.Reviewer).HasMaxLength(200);
        b.Property(x => x.Licence).HasMaxLength(200); b.Property(x => x.Evidence).HasMaxLength(4000);
    });
}

// Append-only, content-free audit of owner actions, ordered by the same per-source Sequence as terms checks.
public sealed class LabSourceChangeRow
{
    public string OwnerScope { get; set; } = "";
    public string Key { get; set; } = "";
    public int Sequence { get; set; }
    public string Action { get; set; } = "";
    public int FromState { get; set; }
    public int ToState { get; set; }
    public long Revision { get; set; }
    public DateTimeOffset At { get; set; }
    public string? Origin { get; set; }
    public LabSourceChangeRecord Contract() => new(OwnerScope, Key, Sequence, Action, FromState, ToState, Revision, At, Origin);
    public static LabSourceChangeRow From(LabSourceChangeRecord c) => new()
    {
        OwnerScope = c.OwnerScope, Key = c.Key, Sequence = c.Sequence, Action = c.Action, FromState = c.FromState, ToState = c.ToState,
        Revision = c.Revision, At = c.At, Origin = c.Origin
    };
    public static void Configure(ModelBuilder model) => model.Entity<LabSourceChangeRow>(b =>
    {
        b.ToTable("LabSourceChanges"); b.HasKey(x => new { x.OwnerScope, x.Key, x.Sequence });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Key).HasMaxLength(64); b.Property(x => x.Action).HasMaxLength(40);
        b.Property(x => x.Origin).HasMaxLength(128);
    });
}

// ADR 0047: one fetched version of one page. Append-only except for purging Text when the source is excluded. TextBytes lets
// the storage cap be summed in SQL without loading text; the (owner, source, page, sequence) index finds a page's newest version.
public sealed class LabSourceVersionRow
{
    public string OwnerScope { get; set; } = "";
    public string SourceKey { get; set; } = "";
    public int Sequence { get; set; }
    public string Url { get; set; } = "";
    public string UrlHash { get; set; } = "";
    public string ContentHash { get; set; } = "";
    public string Title { get; set; } = "";
    public int StoredMode { get; set; }
    public string? Text { get; set; }
    public long TextBytes { get; set; }
    public DateTimeOffset RetrievedAt { get; set; }
    public int TermsSequence { get; set; }
    public string Licence { get; set; } = "";
    public bool PrivateUseOnly { get; set; }
    public int Status { get; set; }
    public string? QuarantineReason { get; set; }
    public DateTimeOffset? TextPurgedAt { get; set; }
    public LabSourceVersionRecord Contract() => new(OwnerScope, SourceKey, Sequence, Url, UrlHash, ContentHash, Title, (LabStoredMode)StoredMode, Text,
        TextBytes, RetrievedAt, TermsSequence, Licence, PrivateUseOnly, (LabSourceVersionStatus)Status, QuarantineReason, TextPurgedAt);
    public static LabSourceVersionRow From(LabSourceVersionRecord v) => new()
    {
        OwnerScope = v.OwnerScope, SourceKey = v.SourceKey, Sequence = v.Sequence, Url = v.Url, UrlHash = v.UrlHash, ContentHash = v.ContentHash,
        Title = v.Title, StoredMode = (int)v.StoredMode, Text = v.Text, TextBytes = v.TextBytes, RetrievedAt = v.RetrievedAt,
        TermsSequence = v.TermsSequence, Licence = v.Licence, PrivateUseOnly = v.PrivateUseOnly, Status = (int)v.Status,
        QuarantineReason = v.QuarantineReason, TextPurgedAt = v.TextPurgedAt
    };
    public void Purge(DateTimeOffset at) { Text = null; TextBytes = 0; Status = (int)LabSourceVersionStatus.Purged; TextPurgedAt = at; }
    public static void Configure(ModelBuilder model) => model.Entity<LabSourceVersionRow>(b =>
    {
        b.ToTable("LabSourceVersions"); b.HasKey(x => new { x.OwnerScope, x.SourceKey, x.Sequence });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.SourceKey).HasMaxLength(64);
        b.Property(x => x.Url).HasMaxLength(2048); b.Property(x => x.UrlHash).HasMaxLength(64); b.Property(x => x.ContentHash).HasMaxLength(64);
        b.Property(x => x.Title).HasMaxLength(1000); b.Property(x => x.Licence).HasMaxLength(200); b.Property(x => x.QuarantineReason).HasMaxLength(200);
        b.HasIndex(x => new { x.OwnerScope, x.SourceKey, x.UrlHash, x.Sequence });
    });
}

// ADR 0047: one owner fetch request (content-free), keyed by its request id for replay.
public sealed class LabIngestionRequestRow
{
    public string OwnerScope { get; set; } = "";
    public Guid RequestId { get; set; }
    public string SourceKey { get; set; } = "";
    public string RequestedUrl { get; set; } = "";
    public int State { get; set; }
    public int StorageMode { get; set; }
    public int TermsSequence { get; set; }
    public long Epoch { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public LabIngestionRequestRecord Contract() => new(OwnerScope, RequestId, SourceKey, RequestedUrl, (LabIngestionState)State, (LabStoredMode)StorageMode,
        TermsSequence, Epoch, StartedAt, Reason, CompletedAt);
    public void Apply(LabIngestionRequestRecord r)
    {
        SourceKey = r.SourceKey; RequestedUrl = r.RequestedUrl; State = (int)r.State; StorageMode = (int)r.StorageMode; TermsSequence = r.TermsSequence;
        Epoch = r.Epoch; StartedAt = r.StartedAt; Reason = r.Reason; CompletedAt = r.CompletedAt;
    }
    public static void Configure(ModelBuilder model) => model.Entity<LabIngestionRequestRow>(b =>
    {
        b.ToTable("LabIngestionRequests"); b.HasKey(x => new { x.OwnerScope, x.RequestId });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.RequestId).ValueGeneratedNever();
        b.Property(x => x.SourceKey).HasMaxLength(64); b.Property(x => x.RequestedUrl).HasMaxLength(2048); b.Property(x => x.Reason).HasMaxLength(300);
    });
}

// ADR 0046: the Lab-sources PIN, one row per owner. Only the slow salted hash and the guessing state; Revision guards writers so a
// counted wrong PIN can never be lost to a concurrent write.
public sealed class LabSourcePinRow
{
    public string OwnerScope { get; set; } = "";
    public byte[] Hash { get; set; } = [];
    public byte[] Salt { get; set; } = [];
    public int Iterations { get; set; }
    public int Failures { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public bool Enabled { get; set; }
    public DateTimeOffset SetAt { get; set; }
    public long Revision { get; set; }
    public LabSourcePinRecord Contract() => new(OwnerScope, Hash, Salt, Iterations, Failures, LockedUntil, Enabled, SetAt, Revision);
    public void Apply(LabSourcePinRecord p)
    {
        Hash = p.Hash; Salt = p.Salt; Iterations = p.Iterations; Failures = p.Failures; LockedUntil = p.LockedUntil; Enabled = p.Enabled;
        SetAt = p.SetAt; Revision = p.Revision;
    }
    public static void Configure(ModelBuilder model) => model.Entity<LabSourcePinRow>(b =>
    {
        b.ToTable("LabSourcePins"); b.HasKey(x => x.OwnerScope);
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Hash).HasMaxLength(64); b.Property(x => x.Salt).HasMaxLength(64);
        b.Property(x => x.Revision).IsConcurrencyToken();
    });
}
