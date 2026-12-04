namespace Jarvis.Contracts;

public enum TextCapability { Conversation, JsonReasoning, GroundedPublicSearch }
public enum ReasoningDataClass { Public, Personal }
public sealed record ReasoningMessage(string Role, string Text);
// ADR 0051: an image sent with the last user message. Held in memory for the call only; never serialised, stored or logged.
public sealed record ReasoningImage(string MediaType, byte[] Data);
public sealed record TextReasoningTask(Guid OperationId, Guid ScopeId, string Profile, TextCapability Capability,
    ReasoningDataClass DataClass, bool AllowCloudProcessing, string Instructions, IReadOnlyList<ReasoningMessage> Messages,
    UsageLane Lane = UsageLane.Background, int? OutputLimit = null,
    // True when the caller keeps its own record and must not have the raw provider reply stored (ADR 0048: a rejected answer's text
    // is kept nowhere). Omitted from the serialised task when false, so every existing task's fingerprint is unchanged.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool DoNotCacheResult = false,
    // ADR 0051 §1: never part of the serialised task (so never in fingerprints' text, attempts, logs or replay records, and a
    // text-only task is byte-identical). The fingerprint carries the image's SHA-256 instead.
    [property: System.Text.Json.Serialization.JsonIgnore] IReadOnlyList<ReasoningImage>? Images = null);
public sealed record ModelRoute(string Provider, string Model, string Profile, string PolicyVersion, string RateCardRevision,
    DateOnly ReviewedAt, decimal InputUsdPerMillion, decimal OutputUsdPerMillion, int OutputLimit,
    TextCapability Capability = TextCapability.JsonReasoning, ReasoningDataClass DataClass = ReasoningDataClass.Personal, bool CloudConsent = false,
    decimal? CacheWriteUsdPerMillion = null, decimal? CacheReadUsdPerMillion = null,
    // ADR 0051 §3: the reviewed most input tokens this model bills for one image of up to 1,024 x 1,024 (at the adapter's pinned
    // detail level). Absent means the route takes no images. Omitted when null, so existing routes serialise unchanged.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? ImageInputTokensMax = null);
public sealed record GroundingCitation(string Url, string Title, int StartIndex, int EndIndex);
public sealed record TextReasoningResult(string Text, IReadOnlyList<GroundingCitation> Citations, ModelRoute Route);
public sealed record ProviderAttempt(Guid Id, Guid ScopeId, string Fingerprint, ModelRoute Route, Guid ReservationId,
    string Outcome, DateTimeOffset StartedAt, DateTimeOffset? CompletedAt = null, bool SourceDeleted = false,
    VoiceMode? VoiceMode = null, ModelRoute? ServedRoute = null, IReadOnlyList<ProviderModelUsage>? ModelUsage = null);
public sealed record ProviderModelUsage(ModelRoute Route, int InputTokens, int OutputTokens, int CacheWriteTokens,
    int CacheReadTokens, decimal CostUsd);
