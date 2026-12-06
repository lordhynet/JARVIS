namespace Jarvis.Contracts;

// ADR 0056 §1: a remembered real interview. Private owner material: nothing here is exposed by a route, tool or reader until the
// private-source classifier and purge (slice 2) land. Revision advances on each change; DeletedAt marks a soft delete.
public sealed record InterviewRecord(string OwnerScope, Guid Id, Guid RequestId, string Company, string Role, DateOnly Date, string Stage,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Note, string Outcome, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int Revision,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? DeletedAt = null);

// A remembered question. Id is stable and never reused; Version starts at 1 and advances only when the text or the answer changes
// (a reorder moves Position alone). The answer is a captured canonical voice turn (AnswerTurnId) or typed text, never both.
public sealed record InterviewQuestion(string OwnerScope, Guid RecordId, Guid Id, int Version, int Position, string Text,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? AnswerTurnId, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? AnswerText, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? StoryIds, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Weak, bool Drill,
    DateTimeOffset UpdatedAt, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? DeletedAt = null);

public static class InterviewLimits
{
    public const int Records = 500, Questions = 30, QuestionRows = 200, Company = 120, Role = 120, Note = 2_000, QuestionText = 1_200,
        AnswerText = 4_000, Stories = 10;
    public static readonly IReadOnlyList<string> Stages = ["screen", "technical", "system-design", "behavioural", "final", "other"];
    public static readonly IReadOnlyList<string> Outcomes = ["unknown", "offer", "rejection"];
    public static readonly IReadOnlyList<string> WeakMarks = ["weak", "generic"];
}

// ADR 0056 slice 3: the owner's interview page. A create is idempotent by request id; a question's id is chosen by the caller, stable and
// never reused; every write names the record revision it changes and moves it on. Answers typed here are text; voice-captured answers
// arrive only through the private voice capture.
public sealed record CreateInterviewRecordRequest(Guid RequestId, string Company, string Role, DateOnly Date, string Stage, string? Note = null,
    string Outcome = "unknown");
public sealed record UpdateInterviewRecordRequest(int ExpectedRevision, string Company, string Role, DateOnly Date, string Stage, string? Note = null,
    string Outcome = "unknown");
public sealed record SaveInterviewQuestionRequest(int ExpectedRecordRevision, string Text, string? AnswerText = null, int? Position = null);
public sealed record InterviewRecordView(InterviewRecord Record, IReadOnlyList<InterviewQuestion> Questions);

// ADR 0056 §3: the deterministic comparison for each question. Every part is labelled for what it is: text heuristics, a pre-mark the
// owner confirms or clears, and suggestions by word overlap that never become links on their own. Nothing judges correctness.
public sealed record InterviewComparisonView(Guid RecordId, int RecordRevision, IReadOnlyList<InterviewQuestionComparison> Questions);
public sealed record InterviewQuestionComparison(Guid QuestionId, int Version, string AnswerSource, string? Weak,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] CoachingAnalysis? TextHeuristics,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] InterviewPreMark? PreMark,
    IReadOnlyList<InterviewLinkSuggestion> Suggestions, string Label);
/// <summary>An observation, not a judgement: the reasons the answer may be weak. The owner confirms or clears it.</summary>
public sealed record InterviewPreMark(bool SuggestWeak, IReadOnlyList<string> Reasons, string Version);
/// <summary>A suggested story or CV claim, by the words it shares with the question and answer. Shown only; never linked on its own.</summary>
public sealed record InterviewLinkSuggestion(string Kind, Guid StoryId, int StoryVersion, string Title,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ClaimHash,
    IReadOnlyList<string> SharedWords);
public sealed record MarkInterviewQuestionRequest(int ExpectedRecordRevision, string? Weak);
