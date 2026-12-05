using System.Text.Json;
using Jarvis.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

// ADR 0056 §1: remembered interview records and questions. Owner-scoped; unique request id per owner.
public sealed class InterviewRecordRow
{
    public string OwnerScope { get; set; } = "";
    public Guid Id { get; set; }
    public Guid RequestId { get; set; }
    public string Company { get; set; } = "";
    public string Role { get; set; } = "";
    public DateOnly Date { get; set; }
    public string Stage { get; set; } = "";
    public string? Note { get; set; }
    public string Outcome { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int Revision { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public InterviewRecord Contract() => new(OwnerScope, Id, RequestId, Company, Role, Date, Stage, Note, Outcome, CreatedAt, UpdatedAt, Revision, DeletedAt);
    public void Apply(InterviewRecord r)
    {
        OwnerScope = r.OwnerScope; Id = r.Id; RequestId = r.RequestId; Company = r.Company; Role = r.Role; Date = r.Date; Stage = r.Stage; Note = r.Note;
        Outcome = r.Outcome; CreatedAt = r.CreatedAt; UpdatedAt = r.UpdatedAt; Revision = r.Revision; DeletedAt = r.DeletedAt;
    }
    public static void Configure(ModelBuilder model) => model.Entity<InterviewRecordRow>(b =>
    {
        b.ToTable("InterviewRecords"); b.HasKey(x => new { x.OwnerScope, x.Id });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Company).HasMaxLength(InterviewLimits.Company); b.Property(x => x.Role).HasMaxLength(InterviewLimits.Role);
        b.Property(x => x.Stage).HasMaxLength(40); b.Property(x => x.Outcome).HasMaxLength(40); b.Property(x => x.Note).HasMaxLength(InterviewLimits.Note);
        b.HasIndex(x => new { x.OwnerScope, x.RequestId }).IsUnique();
    });
}

public sealed class InterviewQuestionRow
{
    public string OwnerScope { get; set; } = "";
    public Guid Id { get; set; }
    public Guid RecordId { get; set; }
    public int Version { get; set; }
    public int Position { get; set; }
    public string Text { get; set; } = "";
    public Guid? AnswerTurnId { get; set; }
    public string? AnswerText { get; set; }
    public string? StoryIdsJson { get; set; }
    public string? LinksJson { get; set; }
    public string? Weak { get; set; }
    public bool Drill { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public InterviewQuestion Contract() => new(OwnerScope, RecordId, Id, Version, Position, Text, AnswerTurnId, AnswerText,
        StoryIdsJson is null ? null : JsonSerializer.Deserialize<Guid[]>(StoryIdsJson), Weak, Drill, UpdatedAt, DeletedAt,
        LinksJson is null ? null : JsonSerializer.Deserialize<InterviewLink[]>(LinksJson));
    public void Apply(InterviewQuestion q)
    {
        OwnerScope = q.OwnerScope; Id = q.Id; RecordId = q.RecordId; Version = q.Version; Position = q.Position; Text = q.Text; AnswerTurnId = q.AnswerTurnId;
        AnswerText = q.AnswerText; StoryIdsJson = q.StoryIds is null ? null : JsonSerializer.Serialize(q.StoryIds); LinksJson = q.Links is null ? null : JsonSerializer.Serialize(q.Links);
        Weak = q.Weak; Drill = q.Drill;
        UpdatedAt = q.UpdatedAt; DeletedAt = q.DeletedAt;
    }
    public static void Configure(ModelBuilder model) => model.Entity<InterviewQuestionRow>(b =>
    {
        b.ToTable("InterviewQuestions"); b.HasKey(x => new { x.OwnerScope, x.Id });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Text).HasMaxLength(InterviewLimits.QuestionText); b.Property(x => x.AnswerText).HasMaxLength(InterviewLimits.AnswerText);
        b.Property(x => x.StoryIdsJson).HasMaxLength(InterviewLimits.Stories * 40 + 2);
        b.Property(x => x.LinksJson).HasMaxLength(InterviewLimits.Stories * 200 + 2); b.Property(x => x.Weak).HasMaxLength(20);
        b.HasIndex(x => new { x.OwnerScope, x.RecordId });
    });
}
