namespace Jarvis.Contracts;

public enum LearningDomain
{
    LeetCode,
    SystemDesign,
    French,
    InterviewStory,
    Communication,
    CSharpDotNet,
    DistributedSystems,
    Databases,
    ApiSecurity,
    ProductionDevOps,
    PaymentsFintech
}

/// <summary>One thing to remember, scheduled by the spaced-repetition engine.</summary>
public sealed record LearningItem(
    Guid Id,
    LearningDomain Domain,
    string Prompt,
    string Answer,
    double Stability,
    double Difficulty,
    DateTimeOffset DueAt,
    DateTimeOffset CreatedAt,
    double? MasteryScore = null,
    int StrongStreak = 0,
    string SchedulingRuleVersion = "manual-interval-v1", string MasterySource = "unknown",
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? SourceRecordingId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? RecordedQuestionId = null,
    // Set when the card comes from an AI-generated, unverified practice question; purge finds every copy through it.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? GeneratedQuestionId = null,
    // ADR 0049: set only on a card published from an accepted Lab lesson; carries the practice label and links. Removal finds every
    // copy through LabProvenance.ItemId. Omitted when null, so every other card serialises exactly as before.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] LabProvenance? LabProvenance = null,
    // ADR 0057 §1a: a needs-work card made from one saved CV claim; retired with that claim (an edit or the story's deletion).
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? CvClaimStoryId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? CvClaimHash = null,
    // ADR 0056 §1a: a private card from a remembered interview question, bound to the question version the owner approved. Neutral text
    // only; the company, question and answer resolve in the private view. Never put into SourceRecordingId.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? InterviewRecordId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? InterviewQuestionId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? InterviewQuestionVersion = null);

/// <summary>Where a Lab card came from (ADR 0049 section 7), copied from the lesson when it was published.</summary>
public sealed record LabProvenance(Guid ItemId, string SourceName, string Attribution, string Licence, bool PrivateUseOnly);

/// <summary>How well a review went, on the standard 4-point scale used by FSRS/Anki.</summary>
public enum ReviewRating
{
    Again = 1,
    Hard = 2,
    Good = 3,
    Easy = 4
}

public sealed record ReviewEvent(
    Guid Id,
    Guid LearningItemId,
    ReviewRating Rating,
    TimeSpan ResponseTime,
    DateTimeOffset ReviewedAt, string TimingSource = "user_reported");

// Stores references only; captured words remain in the canonical session/voice history.
public sealed record VoiceRecall(Guid Id, Guid SessionId, Guid CardId, string CardFingerprint, string Status,
    Guid StartUtteranceId, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    Guid? AnswerUtteranceId = null, Guid? RatingUtteranceId = null, ReviewRating? Rating = null);
