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
    DateTimeOffset UpdatedAt, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? DeletedAt = null,
    // ADR 0056 §3: owner-confirmed links to stories and CV claims, each bound to the story version it was confirmed against. Additive:
    // omitted when null, so earlier questions keep their exact shape. A link isn't content, so it never changes the question version.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<InterviewLink>? Links = null);

/// <summary>A confirmed link: a story, or one CV claim in it (by its hash), at the story version the owner confirmed.</summary>
public sealed record InterviewLink(string Kind, Guid StoryId, int StoryVersion, [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ClaimHash = null);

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
    IReadOnlyList<InterviewLinkSuggestion> Suggestions, string Label,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<InterviewLinkView>? Links = null);
/// <summary>An observation, not a judgement: the reasons the answer may be weak. The owner confirms or clears it.</summary>
public sealed record InterviewPreMark(bool SuggestWeak, IReadOnlyList<string> Reasons, string Version);
/// <summary>A suggested story or CV claim, by the words it shares with the question and answer. Shown only; never linked on its own.</summary>
public sealed record InterviewLinkSuggestion(string Kind, Guid StoryId, int StoryVersion, string Title,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ClaimHash,
    IReadOnlyList<string> SharedWords);
public sealed record MarkInterviewQuestionRequest(int ExpectedRecordRevision, string? Weak);
/// <summary>The owner's chosen links (replacing the current ones); Core binds each to the story's current version.</summary>
public sealed record LinkInterviewQuestionRequest(int ExpectedRecordRevision, IReadOnlyList<InterviewLinkChoice> Links);
public sealed record InterviewLinkChoice(string Kind, Guid StoryId, string? ClaimHash = null);
/// <summary>ADR 0056 §4: the owner approves a private drill card for one question, at the record revision and question version shown.</summary>
public sealed record ApproveInterviewDrillRequest(int ExpectedRecordRevision, int ExpectedQuestionVersion);
/// <summary>The record after approval, and the private card made for that question version.</summary>
public sealed record InterviewDrillResult(InterviewRecordView Interview, Guid CardId);
/// <summary>
/// ADR 0056 §5: one interview in the performance history: its live question count, how many have an answer, how many the owner marked
/// weak or generic, its live drill cards, and how many of those were last reviewed Good or Easy ("n of m recalled", never a percentage).
/// </summary>
public sealed record InterviewHistoryItem(InterviewRecord Record, int Questions, int Answered, int Weak, int Drills, int Recalled);
/// <summary>A page of the history, newest interview first; at most 50 per page.</summary>
public sealed record InterviewHistoryPage(IReadOnlyList<InterviewHistoryItem> Items, int Page, int PageSize, int Total);
/// <summary>ADR 0056 §2: start a voice debrief of a record at the revision shown, with consent to normal cloud voice processing.</summary>
public sealed record StartInterviewDebriefRequest(Guid RequestId, int ExpectedRecordRevision, bool ConfirmCloudVoice);
/// <summary>The debrief and its private session, which the voice joins.</summary>
public sealed record InterviewDebriefStart(Guid DebriefId, Guid SessionId, string Status);
/// <summary>A link as shown: current while the story is at the linked version (and still holds the claim), stale otherwise.</summary>
public sealed record InterviewLinkView(InterviewLink Link, bool Current);
