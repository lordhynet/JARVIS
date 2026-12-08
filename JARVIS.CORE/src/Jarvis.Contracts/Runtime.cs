namespace Jarvis.Contracts;

public sealed record RegisterDeviceRequest(string DeviceId, string Name, DeviceKind Kind, DeviceCapabilities Capabilities);
public sealed record RegisteredDevice(DeviceRegistration Registration, DateTimeOffset LastSeenAt, bool CapabilitiesVerified,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] RecordingAudioBlock? Recording = null);
public sealed record DeviceView(RegisteredDevice Device, bool Online, string OwnerDisplayName = "");
public sealed record SessionTransitionRequest(SessionStatus Status);
public sealed record StartHandoffRequest(string FromDeviceId, string ToDeviceId, string Summary,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? RequestId = null);
public sealed record HandoffActionRequest(Guid HandoffId, string DeviceId);
public sealed record SessionHandoff(Guid Id, string FromDeviceId, string ToDeviceId,
    HandoffState State, DateTimeOffset RequestedAt, DateTimeOffset ExpiresAt,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? RequestHash = null);
public sealed record ChatMessage(Guid RequestId, string Role, string Text, DateTimeOffset At, bool IsVoice = false, double? SpeechSeconds = null, bool Restricted = false,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SpeechTiming? Timing = null,
    // ADR 0056 §4a R3: the remembered-interview question this capture belongs to, so deleting the question finds it. Omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? InterviewQuestionId = null);
public sealed record ChatRequest(Guid RequestId, string Text);
public sealed record CreateLearningRequest(LearningDomain Domain, string Prompt, string Answer,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? RequestId = null);
public sealed record ReviewLearningRequest(Guid RequestId, ReviewRating Rating, double ResponseSeconds);
public sealed record LearningReview(Guid RequestId, ReviewEvent Event, LearningItem Result);
public sealed record HomeActionRequest(Guid RequestId, Guid SessionId, string EntityId, string Action, bool TriggeredByExternalContent = false);
public sealed record AuditedTool(ToolInvocation Invocation, string? Result, DateTimeOffset? CompletedAt);
public sealed record CalendarEntry(string Id, string Title, string Start, string End, bool AllDay, string Provider);
public sealed record TransitLine(string Id, string Name, IReadOnlyList<string> Status);
public sealed record IntegrationStatus(string Name, bool Configured, string Detail);
public sealed record BriefingSection(string Name, bool Available, object? Data, string? Error);
public sealed record DailyBriefing(DateTimeOffset GeneratedAt, IReadOnlyList<BriefingSection> Sections);
/// <summary>ADR 0077 slice 1: one due or overdue job follow-up in the owner's briefing.</summary>
public sealed record BriefingFollowUp(Guid ApplicationId, string Company, string Role, DateOnly Due, int DaysOverdue);
