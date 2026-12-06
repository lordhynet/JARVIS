namespace Jarvis.Contracts;

/// <summary>How a tool may be used. Anything with a side effect defaults to RequiresConfirmation.</summary>
public enum ToolPermission
{
    Allowed,
    RequiresConfirmation,
    Denied
}

public enum ToolInvocationStatus
{
    Pending,
    AwaitingConfirmation,
    Succeeded,
    Failed,
    Rejected,
    Running,
    Uncertain
}

/// <summary>
/// An audited request to run a tool (e.g. "turn on desk lamp").
/// ArgumentsJson is stored verbatim for the audit log.
/// </summary>
public sealed record ToolInvocation(
    Guid Id,
    Guid SessionId,
    string ToolName,
    string ArgumentsJson,
    ToolPermission Permission,
    ToolInvocationStatus Status,
    // True when the request came from email/web content rather than the user's own voice.
    bool TriggeredByExternalContent,
    DateTimeOffset RequestedAt,
    // ADR 0056 §4a R3: the remembered-interview question this capture belongs to, so deleting the question finds it. Omitted when null.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? InterviewQuestionId = null);
