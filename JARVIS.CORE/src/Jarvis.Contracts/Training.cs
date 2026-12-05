namespace Jarvis.Contracts;

// Existing numeric values are retained for persisted runtime documents.
public enum TrainingMode { RapidDrill, ExplainSimply, SpacedReview, DeepDive, ArchitectureChallenge, FailureInjection, ProductionIncident, CodeReview, RandomMixedInterview }
public sealed record DrillModeInfo(TrainingMode Mode, string Title, string Description);
// Topic is optional and omitted when null, so legacy requests, drills and replays keep their exact JSON shape and meaning.
public sealed record StartTrainingDrillRequest(Guid RequestId, Guid SessionId, TrainingMode Mode, Guid? QuestionId = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] LearningDomain? Topic = null,
    // ADR 0052: true starts an exam. Omitted when null, so legacy requests and their fingerprints are unchanged.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Exam = null);
public sealed record CancelTrainingDrillRequest(int ExpectedRevision);
public sealed record TrainingDrillStep(int Index, Guid QuestionId, int QuestionVersion, string Title, string Prompt,
    string Reference, string SourceUrl, string? CodeSnippet = null, int? SuggestedSeconds = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? GeneratedQuestionId = null,
    // ADR 0052: set only on a response, when this step's question is in an open exam step and its reference is withheld. Never stored.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Withheld = null);
public sealed record TrainingDrill(Guid Id, Guid SessionId, TrainingMode Mode, Guid? RequestedQuestionId, int Revision,
    string Status, DateTimeOffset CreatedAt, IReadOnlyList<TrainingDrillStep> Steps, IReadOnlyList<Guid> AttemptIds,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] LearningDomain? RequestedTopic = null,
    // Request IDs that successfully resumed this drill, with their input fingerprint, so a replay stays bound here.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<Guid, string>? ResumedBy = null,
    // Present only for drills whose questions are generated; authored drills keep exactly their existing shape and behaviour.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] GeneratedDrillState? Generated = null,
    // Present only for a drill created by consuming an explicit Forge practice request: content-free programme identity, fixed at
    // creation (VC2). Every other drill keeps exactly its existing shape.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] TrainingDrillForge? Forge = null,
    // Present only for a language practice drill (PF-04): the locale and the content versions it was started under. Every other
    // drill keeps exactly its existing shape.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] TrainingDrillLanguage? Language = null,
    // ADR 0052: present only on an exam drill. Every other drill keeps exactly its existing shape.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] TrainingDrillExam? Exam = null);

// ADR 0052: an exam drill's state. ClosedSteps only ever grows: a step closes when its attempt is saved (answered or skipped) or the
// drill is cancelled; deleting an attempt never reopens it.
public sealed record TrainingDrillExam(DateTimeOffset StartedAt, IReadOnlyList<int> ClosedSteps,
    // ADR 0052 §3: steps revealed before or after their answer. Only ever grows; omitted when none.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<int>? AssistedSteps = null,
    // Each accepted reveal request id, bound to the step it revealed and the revision it expected, so only the identical request replays.
    // At most one per step: a fresh request for an already-revealed step is refused, so this never grows past the step count.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<Guid, ExamRevealReceipt>? RevealedBy = null);
public sealed record ExamRevealReceipt(int Step, int ExpectedRevision);
public sealed record RevealExamStepRequest(Guid RequestId, int ExpectedRevision);

// The language a practice drill is in, and the versions of the authored catalogue and profiles it was started under.
public sealed record TrainingDrillLanguage(string Locale, string CatalogueVersion, string ProfilesVersion);

// Marks a saved attempt as a language practice turn (PF-04). It is "practised", never scored: no assessment, no learning card
// and no review schedule ever comes from it, and it is left out of interview statistics. Omitted from JSON when null, so every
// other attempt keeps exactly its existing shape.
public sealed record PracticeTurnRecord(string Kind, string Locale, string ItemKey, int ItemVersion, string CatalogueVersion,
    string ProfilesVersion, string Outcome, Guid CaptureId)
{
    public const string Language = "language", PracticeOnly = "practice_only";
    // Structure only. Whether the locale, item and versions exist in the current code is never checked here: stored rows must
    // always load, whatever a later release does to the catalogue.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool WellFormed => Kind == Language && Outcome == PracticeOnly && !string.IsNullOrWhiteSpace(Locale) && !string.IsNullOrWhiteSpace(ItemKey) &&
        ItemVersion > 0 && !string.IsNullOrWhiteSpace(CatalogueVersion) && !string.IsNullOrWhiteSpace(ProfilesVersion) && CaptureId != Guid.Empty;
}

// EndedReason: set when a Forge write found the drill no longer continuable (wrong window or changed binding) and ended it.
public sealed record TrainingDrillForge(Guid ProgrammeId, string OwnerScope, int ConfigurationVersion,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? EndedReason = null);

// Core-owned binding for the next question a generated drill needs. Logical identity (drill revision, step, outline) plus the
// current capture/authority binding (trigger utterance, privacy epoch, prepared route) that a generator response must match.
public sealed record PendingNeed(int DrillRevision, int StepIndex, string OutlineKey, int OutlineVersion, Guid TriggerUtteranceId,
    long PrivacyEpoch, string RouteRevision);
public sealed record GeneratedDrillState(LearningDomain Topic, PendingNeed? Pending, int QuestionsPrepared,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? EndReason = null,
    // The capture that prepared the current question group and when; an answer must be a distinct, later capture.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? PreparedBy = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? PreparedAt = null);
public sealed record TrainingDrillView(TrainingDrill Drill, IReadOnlyList<TrainingAttempt> Answers);
public enum AssessmentDimension { TechnicalAccuracy, Specificity, PersonalOwnership, ArchitectureReasoning, TradeOffs, CommunicationStructure, RecallStability }
public sealed record TrainingQuestion(Guid Id, int Version, LearningDomain Domain, string Title,
    string Prompt, string Reference, IReadOnlyList<string> FollowUps, string SourceUrl,
    // ADR 0052: set only on a response, while this question version is in an open exam step. Never stored.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Withheld = null);
public sealed record SubmitTrainingAnswerRequest(Guid RequestId, Guid SessionId, Guid QuestionId,
    int QuestionVersion, TrainingMode Mode, string? Text, bool Skipped = false, Guid? DrillId = null, int? StepIndex = null,
    // ADR 0052 §4: how sure the owner was (1–5), stored as calibration evidence beside the assessed score. Nothing is derived from it.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? Confidence = null,
    // ADR 0055 (plan slice 3): the owner's structured prediction for a lab exercise step. Required there and refused anywhere else; Core
    // grades it with the pinned calculator. Omitted when null, so every other request keeps its exact shape and fingerprint.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] LabPrediction? Prediction = null);
/// <summary>The owner's structured prediction: capacity figures by criterion, or an algorithm's result and counts.</summary>
public sealed record LabPrediction(IReadOnlyDictionary<string, double>? Figures = null, IReadOnlyList<int>? Result = null, int? Comparisons = null,
    int? Swaps = null,
    // A data-model prediction: each finding as "rule@entity" (for example "2nf-partial-dependency@OrderLine"); order doesn't matter.
    IReadOnlyList<string>? Findings = null);
public sealed record DimensionScore(AssessmentDimension Dimension, int? Value, string? Evidence, string? Rationale);
public sealed record SelfAssessmentRequest(Guid RequestId, int ExpectedRevision, int TextRevision,
    IReadOnlyList<DimensionScore>? Scores, string TimeZone = "Europe/London");
public sealed record CorrectTrainingAnswerRequest(Guid RequestId, int ExpectedRevision, string Text);
public sealed record TrainingAnswerVersion(int Revision, string Text, string Source, DateTimeOffset At);
public sealed record TrainingAssessment(Guid Id, int Version, int TextRevision, string Source, string RubricVersion,
    IReadOnlyList<DimensionScore> Scores, double? ContentScore, string TimeZone, DateTimeOffset At);
// ADR 0055 §2: a lab attempt's structured result, carried on the canonical attempt. Kind is capacity, algorithm or data-model; the
// calculator and rubric versions are pinned when the attempt is graded; Prediction is the canonical text form of the owner's structured
// prediction (also the answer text); Criteria are the deterministic rubric results, shown as "criteria met: n of m".
public sealed record LabAttemptPayload(string Kind, string CalculatorVersion, string RubricVersion, string Prediction, IReadOnlyList<LabCriterionResult> Criteria)
{
    public int Met => Criteria.Count(c => c.Met);
}
public sealed record LabCriterionResult(string Criterion, bool Met);

public sealed record TrainingAttempt(Guid Id, Guid SessionId, Guid QuestionId, int QuestionVersion, TrainingMode Mode,
    long Sequence, int Revision, bool Skipped, DateTimeOffset SubmittedAt,
    IReadOnlyList<TrainingAnswerVersion> Answers, IReadOnlyList<TrainingAssessment> Assessments,
    Guid? CanonicalAssessmentId = null, DateTimeOffset? DeletedAt = null, Guid? DrillId = null, int? StepIndex = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] PracticeTurnRecord? Practice = null,
    // ADR 0052 §3: set by Core when the attempt's exam step was revealed (before or after it was saved). Never cleared, never input.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Assisted = null,
    // ADR 0055 §2: set by Core only, when the attempt answers a lab question. Diagnostic: it never feeds the card. Never input.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] LabAttemptPayload? Lab = null,
    // ADR 0052 §4: the owner's stated confidence at submission (1–5); omitted when not given.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? Confidence = null)
{
    public string CurrentAnswer => Answers.LastOrDefault()?.Text ?? "";
    public int TextRevision => Answers.LastOrDefault()?.Revision ?? 0;
    public TrainingAssessment? CanonicalAssessment => Assessments.FirstOrDefault(x => x.Id == CanonicalAssessmentId);
    public double? WordsPerMinute => null; // Text cannot establish audio pace.
    public long? AnswerDurationMs => null;
}
public sealed record TrainingAttemptSummary(Guid Id, Guid SessionId, Guid QuestionId, int Revision,
    bool Skipped, DateTimeOffset SubmittedAt, double? ContentScore, string AssessmentSource, string? Origin = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? Confidence = null,
    // ADR 0052 §3 (E211-1): "exam" or "assisted", computed by Core from the attempt and its drill; omitted (null) means ordinary, so legacy
    // and non-exam rows serialise as before and are never promoted. Never input.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Provenance = null);
public sealed record WeakDomain(LearningDomain Domain, double MeanScore, int RatedQuestions, string AssessmentSource = "self");
public sealed record TrainingDashboard(int CompletedAttempts, int SkippedAttempts, int PracticeDays,
    int DueQuestions, IReadOnlyList<WeakDomain> WeakDomains, IReadOnlyList<TrainingAttemptSummary> RecentAttempts,
    string TimeZone,
    // ADR 0052 §3: completed attempts by provenance. Present only once an exam or assisted attempt exists, so a dashboard without
    // exams serialises exactly as before; legacy and non-exam attempts are always ordinary.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] TrainingProvenanceCounts? Provenance = null);
public sealed record TrainingProvenanceCounts(int Exam, int Assisted, int Ordinary);
// ADR 0052 §3: a card shows how many of its attempts were assisted and so left out of its evidence.
public sealed record CardAssistance(Guid QuestionId, int AssistedNotCounted);
