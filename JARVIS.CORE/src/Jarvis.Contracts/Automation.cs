namespace Jarvis.Contracts;

public enum AgentRole { InterviewCoach, TechnicalTrainer, CommunicationCoach, Research, Review, CareerPlanner, PersonalPlanner, FinanceCoach, HealthCoach }
public enum AgentTaskStatus { Queued, Running, RetryScheduled, Succeeded, Failed, Cancelled, NeedsReconciliation, AwaitingApproval, AwaitingReceipt }
public sealed record AgentSourceRef(string Kind, Guid Id, string Version);
public sealed record AgentSchedule(Guid Id, string Title, string Workflow, string TimeZone, string LocalTime,
    bool Enabled, bool AllowCloudProcessing, int Revision, DateTimeOffset CreatedAt, string? LastOccurrence = null);
public sealed record SaveAgentScheduleRequest(Guid RequestId, int? ExpectedRevision, string Title, string Workflow,
    string TimeZone, string LocalTime, bool Enabled, bool AllowCloudProcessing);
public sealed record WorkflowPolicySnapshot(string Revision, bool RequiresCloud, bool UsesPersonalContext, bool Deterministic, string? DomainContext, string? DomainKey = null, Guid? DomainVersionId = null, int? DomainVersion = null, DomainPracticeTemplate? PracticeTemplate = null);
public sealed record AgentRun(Guid Id, Guid? ScheduleId, string Occurrence, string Workflow, int Version, bool AllowCloudProcessing,
    DateTimeOffset CreatedAt, DateTimeOffset Deadline, string Status, IReadOnlyList<Guid> TaskIds, DateTimeOffset? DeletedAt = null,
    WorkflowPolicySnapshot? WorkflowPolicy = null);
public sealed record AgentTask(Guid Id, Guid RunId, Guid? ParentId, AgentRole Role, int SchemaVersion, string Input,
    AgentTaskStatus Status, int Attempt, DateTimeOffset AvailableAt, DateTimeOffset? LeaseExpiresAt = null, Guid? ClaimToken = null,
    string? Output = null, string? ErrorCode = null, DateTimeOffset? CompletedAt = null, IReadOnlyList<AgentSourceRef>? SourceRefs = null);
public sealed record AgentTaskView(Guid Id, Guid RunId, AgentRole Role, AgentTaskStatus Status, int Attempt, string? Output, string? ErrorCode);
public sealed record AgentRunView(AgentRun Run, IReadOnlyList<AgentTaskView> Tasks);
public sealed record StartAgentRunRequest(Guid RequestId, string Workflow, bool AllowCloudProcessing, string? Brief = null, bool HoldForSetup = false);
public sealed record AgentNotification(Guid Id, Guid RunId, string Title, DateTimeOffset CreatedAt, DateTimeOffset DeliverAfter,
    DateTimeOffset ExpiresAt, bool Delivered = false, bool Read = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Category = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? PublicSummary = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] TravelNoticeAuthority? TravelAuthority = null,
    // ADR 0072: a cancelled timer is never released or pushed; a released timer is announced in a live voice session once. Omitted when
    // null, so every other notice serialises exactly as before.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? CancelledAt = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? VoiceAnnouncedAt = null);
public sealed record AgentControls(bool Paused = false, IReadOnlyList<string>? PausedWorkflows = null, string QuietStart = "22:00", string QuietEnd = "08:00", string TimeZone = "Europe/London", bool? PaidAiPaused = null, bool? AgentsPaused = null)
{
    // Null retains the meaning of historical persisted Paused values and old clients.
    [System.Text.Json.Serialization.JsonIgnore] public bool EffectivePaidAiPaused => PaidAiPaused ?? Paused;
    [System.Text.Json.Serialization.JsonIgnore] public bool EffectiveAgentsPaused => AgentsPaused ?? Paused;
}
