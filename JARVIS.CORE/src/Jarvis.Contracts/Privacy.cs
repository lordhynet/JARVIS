namespace Jarvis.Contracts;

// ADR 0094 §3: only the erase reply sets UnconfirmedMailRevocations, when Google could not confirm that a Gmail sign-in deleted by the
// erasure was revoked; it is never stored.
public sealed record PrivacyStatus(long Epoch, int Revision, bool Erased, DateTimeOffset? ErasedAt, Guid? ErasureRequestId,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? UnconfirmedMailRevocations = null);
public sealed record EraseCoreRequest(Guid RequestId, int ExpectedRevision, string Confirmation);
public sealed record ReopenCoreRequest(int ExpectedRevision, string Confirmation);
public sealed record RetentionPolicy(bool Enabled = false, int SessionDays = 180, int AnswerDays = 180, int VoiceDays = 30,
    int ProviderCacheDays = 7, int ArtifactDays = 30, int SweepMinutes = 60, int CreationReceiptDays = 30);
public sealed record PrivacyCounts(int Sessions, int TrainingAnswers, int CoachingAnswers, int VoiceTurns, int ProviderResults,
    int WorkflowArtifacts, int AgentArtifacts, int Imports = 0, int DeviceGrants = 0, int DeviceCommands = 0, int DeviceReceipts = 0, int ContextMemories = 0,
    int InterviewRecordings = 0, int RecordingChunks = 0, long RecordingAudioBytes = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int ForgeProgrammes = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int CreationReceipts = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int LabNotebooks = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int LabSources = 0,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int LabSourceVersions = 0,
    // ADR 0075 slice 2: AI assessments, agent actions and tool invocations whose parent record no longer exists.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int OrphanedRecords = 0,
    // ADR 0075 slice 3: finished Lab requests retired to tombstones.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] int LabRequestsRetired = 0);
public sealed record RetentionPreview(DateTimeOffset AsOf, string PolicyFingerprint, RetentionPolicy Policy, PrivacyCounts Eligible);
public sealed record ApplyRetentionRequest(Guid RequestId, DateTimeOffset AsOf, string PolicyFingerprint, string Confirmation);
public sealed record PrivacyJob(Guid Id, string Kind, string Fingerprint, DateTimeOffset CompletedAt, PrivacyCounts Removed);
public sealed record AgentTaskExport(Guid Id, Guid RunId, AgentRole Role, AgentTaskStatus Status, string Input,
    string? Output, string? ErrorCode, IReadOnlyList<AgentSourceRef> SourceRefs);
public sealed record CoreDataExport(int SchemaVersion, DateTimeOffset ExportedAt, PrivacyStatus Privacy,
    IReadOnlyList<ConversationSession> Sessions, IReadOnlyList<Story> Stories, IReadOnlyList<LearningItem> Learning,
    IReadOnlyList<LearningReview> Reviews, IReadOnlyList<TrainingAttempt> Training, IReadOnlyList<TrainingDrill> Drills,
    IReadOnlyList<CoachingAttempt> Coaching, IReadOnlyList<AiCoachAssessment> AiAssessments, IReadOnlyList<ImprovementProgramme> Programmes,
    IReadOnlyList<RegisteredDevice> Devices, IReadOnlyList<VoiceTurn> VoiceTurns, IReadOnlyList<AuditedTool> ToolAudit,
    IReadOnlyList<WorkflowRunView> Workflows, IReadOnlyList<WorkflowEvent> WorkflowEvents, IReadOnlyList<AgentRun> AgentRuns,
    IReadOnlyList<AgentTaskExport> AgentTasks, IReadOnlyList<AgentSchedule> AgentSchedules, AgentControls AgentControls,
    IReadOnlyList<AgentNotification> Notifications, IReadOnlyList<ProviderResult> ProviderResults, IReadOnlyList<UsageReservation> Usage,
    IReadOnlyList<PrivacyJob> PrivacyJobs, IReadOnlyList<PersonalGoal> Goals, IReadOnlyList<DurableAgentTrigger> Triggers,
    IReadOnlyList<UsageReconciliation> Reconciliations, IReadOnlyList<ImportedDocument> Imports, IReadOnlyList<SourceClaim> SourceClaims,
    IReadOnlyList<VoiceRecall>? VoiceRecalls = null, IReadOnlyList<GbpCommitment>? GbpCommitments = null,
    IReadOnlyList<BudgetApproval>? BudgetApprovals = null, IReadOnlyList<BudgetManagementReceipt>? BudgetReceipts = null,
    IReadOnlyList<VoiceCoaching>? VoiceCoachings = null, IReadOnlyList<ProviderAttempt>? ProviderAttempts = null, DomainRegistryExport? Domains = null,
    IReadOnlyList<AgentToolGrant>? AgentToolGrants = null, IReadOnlyList<AgentToolInvocation>? AgentToolInvocations = null,
    IReadOnlyList<AgentActionProposal>? AgentActions = null, IReadOnlyDictionary<Guid, DeviceVoiceAuthority>? DeviceVoiceAuthorities = null,
    IReadOnlyList<ContextMemoryItem>? ContextMemories = null,
    IReadOnlyList<TravelRoute>? TravelRoutes = null, IReadOnlyList<TravelLineState>? TravelLineStates = null,
    IReadOnlyList<InterviewRecording>? InterviewRecordings = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ForgeProgramme>? ForgeProgrammes = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ForgeProtectedRevisionExport>? ForgeProtectedRecords = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ExportSensitivity = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? ExportStorageAdvice = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LearningCreationExport>? CreationReceipts = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CvClaimStatus>? CvClaimStatuses = null,
    // Engineering Lab notebooks, including tombstones (content already purged). Receipts are content-free and not exported.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LabNotebook>? LabNotebooks = null,
    // The Lab source registry (ADR 0045): sources, their terms checks and the content-free change history.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LabSourceRecord>? LabSources = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LabSourceTermsRecord>? LabSourceTerms = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LabSourceChangeRecord>? LabSourceChanges = null,
    // ADR 0047: stored source versions as content-free manifests (Text is never exported) and the fetch request records.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LabSourceVersionRecord>? LabSourceVersions = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LabIngestionRequestRecord>? LabIngestionRequests = null,
    // ADR 0048: derivation requests (content-free), validation records (numbers only) and derived items with their content.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LabDerivationRequestRecord>? LabDerivationRequests = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LabValidationRecord>? LabValidationRecords = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LabDerivedItemRecord>? LabDerivedItems = null,
    // ADR 0050: ask requests (content-free), AI notes with their text, and content-free note decisions.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LabAskRequestRecord>? LabAskRequests = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LabOverlayRecord>? LabNotebookOverlays = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LabOverlayDecisionRecord>? LabOverlayDecisions = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LabPlanRevisionRecord>? LabPlanRevisions = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LabSourceNoteRecord>? LabSourceNotes = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<LabDiagnosticRecord>? LabDiagnostics = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<InterviewRecord>? InterviewRecords = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<InterviewQuestion>? InterviewQuestions = null,
    // ADR 0057 §2: job applications are owner data and go with export and erasure.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<JobApplication>? JobApplications = null,
    // ADR 0086 §7: household routines are owner data and go with export and erasure.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<HouseholdRoutine>? HouseholdRoutines = null,
    // ADR 0089 §8: recipes are owner data and go with export and erasure.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Recipe>? Recipes = null,
    // ADR 0091 §1: work shifts are owner data and go with export and erasure.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<WorkShift>? WorkShifts = null,
    // ADR 0091 slice 2: training preferences are owner data too.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<StoredWorkoutPreferences>? WorkoutPreferences = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<WorkoutEntry>? WorkoutEntries = null,
    // ADR 0094 §3: connected Gmail accounts, as metadata only: never a token.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<MailAccountExport>? MailAccounts = null);

public sealed record LearningCreationExport(Guid RequestId, long Epoch, string Status,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? CreatedAt,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Guid? CardId,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] LearningItem? Result,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? RetiredAt);

// Explicit authorized owner export only; not a display, agent, event or cache projection.
// Payload uses the versioned protected codec's property names and preserves historical values.
public sealed record ForgeProtectedRevisionExport(string Kind, string OwnerScope, Guid ProgrammeId, Guid Id,
    long Epoch, int Revision, Guid RequestId, int ExpectedRevision, DateTimeOffset CreatedAt, System.Text.Json.JsonElement Payload)
{
    public const string Sensitivity = "private-plaintext";
    public const string StorageAdvice = "This export contains plaintext private data. Store the downloaded file encrypted.";
}
