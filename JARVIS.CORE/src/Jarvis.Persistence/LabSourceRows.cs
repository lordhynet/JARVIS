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
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public LabSourceRecord Contract() => new(OwnerScope, Key, Name, Root, NormalizedRoot, State, Requested, NeverFetch, Revision, NextSequence, CreatedAt, UpdatedAt);
    public void Apply(LabSourceRecord s)
    {
        Name = s.Name; Root = s.Root; NormalizedRoot = s.NormalizedRoot; State = s.State; Requested = s.Requested; NeverFetch = s.NeverFetch;
        Revision = s.Revision; NextSequence = s.NextSequence; CreatedAt = s.CreatedAt; UpdatedAt = s.UpdatedAt;
    }
    public static void Configure(ModelBuilder model) => model.Entity<LabSourceRow>(b =>
    {
        b.ToTable("LabSources"); b.HasKey(x => new { x.OwnerScope, x.Key });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Key).HasMaxLength(64);
        b.Property(x => x.Name).HasMaxLength(200); b.Property(x => x.Root).HasMaxLength(2048); b.Property(x => x.NormalizedRoot).HasMaxLength(2048);
        b.Property(x => x.Revision).IsConcurrencyToken();
        b.HasIndex(x => new { x.OwnerScope, x.NormalizedRoot }).IsUnique();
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
    public LabSourceChangeRecord Contract() => new(OwnerScope, Key, Sequence, Action, FromState, ToState, Revision, At);
    public static LabSourceChangeRow From(LabSourceChangeRecord c) => new()
    {
        OwnerScope = c.OwnerScope, Key = c.Key, Sequence = c.Sequence, Action = c.Action, FromState = c.FromState, ToState = c.ToState,
        Revision = c.Revision, At = c.At
    };
    public static void Configure(ModelBuilder model) => model.Entity<LabSourceChangeRow>(b =>
    {
        b.ToTable("LabSourceChanges"); b.HasKey(x => new { x.OwnerScope, x.Key, x.Sequence });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Key).HasMaxLength(64); b.Property(x => x.Action).HasMaxLength(40);
    });
}
