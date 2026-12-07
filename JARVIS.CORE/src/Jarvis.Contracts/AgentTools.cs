namespace Jarvis.Contracts;

public sealed record AgentActionProposal(Guid Id, Guid RunId, Guid ParentTaskId, Guid GrantId, Guid DeviceGrantId,
    string DeviceId, string CapabilityId, string CapabilityVersion, string ArgumentsJson, DateTimeOffset ExpiresAt, bool RequiresOwnerApproval = false);
public sealed record AgentActionView(AgentActionProposal Proposal, string Status, string ArgumentsHash, string Risk, string? ApprovedBy);
public sealed record GrantAgentToolRequest(Guid RequestId, string CapabilityId, bool PreApproved = false, decimal MaximumUsd = 0, int MaximumCalls = 4);
public sealed record ConfirmAgentActionRequest(string ArgumentsHash);
public sealed record RetryAgentRunRequest(Guid RequestId);
public sealed record AgentVoiceReview(IReadOnlyList<Guid> Actions, IReadOnlyList<Guid> Runs, DateTimeOffset At);
// ADR 0062: the goals a voice list read out (by number, with the revision it saw) and the captured utterances already used for a
// change. Used utterances are carried over when the list is read again, so one spoken request can change at most one goal.
public sealed record GoalVoiceReview(IReadOnlyList<Guid> Goals, IReadOnlyList<int> Revisions, DateTimeOffset At, IReadOnlyList<Guid> Used);

public sealed record AgentToolGrant(Guid Id, Guid RunId, Guid ScopeId, long ScopeRevision, string ScopeKind,
    string CapabilityId, string CapabilityVersion, string DescriptorHash, IReadOnlyList<ReasoningDataClass> DataClasses,
    decimal MaximumUsd, int MaximumCalls, bool PreApproved, string GrantedBy, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt = null);

// Audit metadata only: arguments, model input, credentials and tool output are not duplicated here.
public sealed record AgentToolInvocation(Guid Id, Guid GrantId, Guid RunId, Guid TaskId, string ClaimHash,
    string CapabilityId, string CapabilityVersion, string ArgumentsHash, ReasoningDataClass DataClass,
    string Status, DateTimeOffset At, DateTimeOffset ExpiresAt, string? ApprovedBy = null,
    string? ApprovedHash = null, Guid? ReservationId = null, string? OutputHash = null, DateTimeOffset? CompletedAt = null);
