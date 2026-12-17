using System.Text.Json;
using Jarvis.Contracts;
using Microsoft.EntityFrameworkCore;

namespace Jarvis.Persistence;

// ADR 0057 §2: job applications. Owner-scoped; unique request id per owner; the status history and interview links as bounded JSON.
public sealed class JobApplicationRow
{
    public string OwnerScope { get; set; } = "";
    public Guid Id { get; set; }
    public Guid RequestId { get; set; }
    public Guid GoalId { get; set; }
    public string Company { get; set; } = "";
    public string Role { get; set; } = "";
    public string? Link { get; set; }
    public string Status { get; set; } = "";
    public string HistoryJson { get; set; } = "[]";
    public DateOnly? AppliedOn { get; set; }
    public DateOnly? NextFollowUp { get; set; }
    public string? Contact { get; set; }
    public string? Notes { get; set; }
    public string? InterviewRecordIdsJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public int Revision { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public DateOnly? InterviewOn { get; set; }
    public JobApplication Contract() => new(OwnerScope, Id, RequestId, GoalId, Company, Role, Link, Status,
        JsonSerializer.Deserialize<JobApplicationStatusChange[]>(HistoryJson) ?? [], AppliedOn, NextFollowUp, Contact, Notes,
        InterviewRecordIdsJson is null ? null : JsonSerializer.Deserialize<Guid[]>(InterviewRecordIdsJson), CreatedAt, UpdatedAt, Revision, DeletedAt, InterviewOn);
    public void Apply(JobApplication a)
    {
        OwnerScope = a.OwnerScope; Id = a.Id; RequestId = a.RequestId; GoalId = a.GoalId; Company = a.Company; Role = a.Role; Link = a.Link; Status = a.Status;
        HistoryJson = JsonSerializer.Serialize(a.History); AppliedOn = a.AppliedOn; NextFollowUp = a.NextFollowUp; Contact = a.Contact; Notes = a.Notes;
        InterviewRecordIdsJson = a.InterviewRecordIds is null ? null : JsonSerializer.Serialize(a.InterviewRecordIds);
        CreatedAt = a.CreatedAt; UpdatedAt = a.UpdatedAt; Revision = a.Revision; DeletedAt = a.DeletedAt; InterviewOn = a.InterviewOn;
    }
    public static void Configure(ModelBuilder model) => model.Entity<JobApplicationRow>(b =>
    {
        b.ToTable("JobApplications"); b.HasKey(x => new { x.OwnerScope, x.Id });
        b.Property(x => x.OwnerScope).HasMaxLength(80); b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Company).HasMaxLength(JobApplicationLimits.Company); b.Property(x => x.Role).HasMaxLength(JobApplicationLimits.Role);
        b.Property(x => x.Link).HasMaxLength(JobApplicationLimits.Link); b.Property(x => x.Status).HasMaxLength(40);
        b.Property(x => x.HistoryJson).HasMaxLength(JobApplicationLimits.History * 120 + 2);
        b.Property(x => x.Contact).HasMaxLength(JobApplicationLimits.Contact); b.Property(x => x.Notes).HasMaxLength(JobApplicationLimits.Notes);
        b.Property(x => x.InterviewRecordIdsJson).HasMaxLength(JobApplicationLimits.Interviews * 40 + 2);
        b.HasIndex(x => new { x.OwnerScope, x.RequestId }).IsUnique();
        b.HasIndex(x => new { x.OwnerScope, x.NextFollowUp });
    });
}
