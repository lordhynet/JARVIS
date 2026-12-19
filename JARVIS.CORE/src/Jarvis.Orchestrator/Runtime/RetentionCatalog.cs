namespace Jarvis.Orchestrator.Runtime;

/// <summary>ADR 0075: how a store's data leaves Core. Erasure clears everything regardless of class.</summary>
public enum RetentionClass
{
    /// <summary>The owner's own material, kept until the owner deletes it or erases Core.</summary>
    OwnerRecord,
    /// <summary>Removed or purged by the retention sweep after a <c>RetentionPolicy</c> age.</summary>
    Aged,
    /// <summary>Content-free spend and privacy bookkeeping kept for the budget and audit rules.</summary>
    Accounting,
    /// <summary>Short-lived state that expires by its own named rule.</summary>
    Ephemeral,
    /// <summary>The ADR 0073 restore marker: never exported, cleared by erasure.</summary>
    Marker,
    /// <summary>ADR 0078 hosting state: no personal data, never exported, and kept through erasure so a retired host stays retired.</summary>
    Hosting,
    /// <summary>Removed when its named parent is purged.</summary>
    Cascade,
    /// <summary>A content-free receipt or tombstone that stops a request running twice; never deleted before erasure.</summary>
    ReplayRecord,
    /// <summary>A table holding runtime state that is classified per <see cref="RuntimeState"/> property instead.</summary>
    Container,
}

/// <summary>One store's class, the rule that applies it today, and the ADR 0075 slice that still has to build it, if any.</summary>
public sealed record RetentionRule(RetentionClass Class, string Rule, string? PendingSlice = null);

/// <summary>
/// ADR 0075 slice 1: exactly one retention class for every mapped table and every persisted <see cref="RuntimeState"/> property.
/// It records today's behaviour (no behaviour change); the coverage test fails for any store missing here.
/// </summary>
public static class RetentionCatalog
{
    private static RetentionRule Owner(string rule = "kept until the owner deletes it") => new(RetentionClass.OwnerRecord, rule);
    private static RetentionRule Aged(string rule, string? pending = null) => new(RetentionClass.Aged, rule, pending);
    private static RetentionRule Accounting(string rule = "content-free bookkeeping, kept") => new(RetentionClass.Accounting, rule);
    private static RetentionRule Ephemeral(string rule) => new(RetentionClass.Ephemeral, rule);
    private static RetentionRule Cascade(string parent, string? pending = null) => new(RetentionClass.Cascade, "removed with " + parent, pending);
    private static RetentionRule Replay(string rule, string? pending = null) => new(RetentionClass.ReplayRecord, rule, pending);
    private const string Sweep = "PrivacyData.RetainRuntime";

    /// <summary>Keyed by table name in the compiled EF Core model.</summary>
    public static IReadOnlyDictionary<string, RetentionRule> Tables { get; } = new Dictionary<string, RetentionRule>(StringComparer.Ordinal)
    {
        ["Checkpoints"] = Cascade("Sessions"),
        ["DeviceCommands"] = Aged("ArtifactDays, once finished (PostgresDeviceCommandStore.Prunable)"),
        ["DeviceGrants"] = Ephemeral("expired or revoked grants are pruned by the sweep"),
        ["DeviceReceipts"] = Cascade("DeviceCommands"),
        ["DomainApprovals"] = Owner(), ["DomainCapabilityBindings"] = Owner(), ["DomainDefinitions"] = Owner(), ["DomainVersions"] = Owner(),
        ["UserDomainState"] = Owner(),
        ["DomainAuditEvents"] = Accounting("domain change audit, kept"),
        ["LabSourceChanges"] = Accounting("append-only, content-free audit of source actions, kept"),
        ["ForgeProgrammes"] = Owner(), ["ForgeCheckIns"] = Owner(), ["ForgeCapacity"] = Owner(),
        ["ProtectedMarkers"] = new(RetentionClass.Marker, "never exported; cleared by erasure"),
        ["HostingState"] = new(RetentionClass.Hosting, "no personal data; never exported; kept through erasure (ADR 0078)"),
        ["GeneratedPracticeQuestions"] = Cascade("their retired conversation (text purged)"),
        ["InterviewRecords"] = Owner(), ["InterviewQuestions"] = Owner(), ["JobApplications"] = Owner(),
        ["HouseholdRoutines"] = Owner("kept until deleted; then only the ids and times, until erasure"),
        ["Recipes"] = Owner("kept until deleted; then only the ids, times and change number, until erasure"),
        ["MailAccounts"] = Owner("kept until the owner disconnects it or erases Core; the refresh token is protected and never exported (ADR 0094)"),
        ["WorkShifts"] = Aged("14 days after the shift ends, deleted or not: by every shift read or change, and by the retention sweep (ADR 0091)"),
        ["WorkoutPreferences"] = Owner("kept until the owner changes them or erases Core (ADR 0091)"),
        ["WorkoutEntries"] = Aged("14 days after the entry's date, removed or not: by every training log or plan read or change, and by the retention sweep (ADR 0091)"),
        ["InterviewRecordings"] = Aged("RecordingRetention: audio after 30 days"),
        ["RecordingChunks"] = Aged("RecordingRetention: audio after 30 days"),
        ["LabNotebooks"] = Owner(), ["LabNotebookOverlays"] = Owner(), ["LabPlanRevisions"] = Owner(), ["LabDerivedItems"] = Owner(),
        ["LabSources"] = Owner(), ["LabSourceTerms"] = Owner(), ["LabSourcePins"] = Owner(),
        ["LabSourceNotes"] = Owner(), ["LabSourceVersions"] = Owner("kept; stored page text purged under ADR 0047"),
        ["LabMutationReceipts"] = Replay("kept until erasure"),
        ["LabOverlayDecisions"] = Replay("kept until erasure"),
        ["LabAskRequests"] = Replay("finished requests retired to tombstones after ArtifactDays (PostgresLabRetention); a retry gets 410"),
        ["LabDerivationRequests"] = Replay("finished requests retired to tombstones after ArtifactDays (PostgresLabRetention); a retry gets 410"),
        ["LabIngestionRequests"] = Replay("finished requests retired to tombstones after ArtifactDays (PostgresLabRetention); a retry gets 410"),
        ["LabValidationRecords"] = Cascade("their derivation request's retirement (PostgresLabRetention)"),
        ["LabDiagnostics"] = Ephemeral("capped at 500 rows per owner"),
        ["PrivacyControls"] = Accounting("the privacy epoch and revision"),
        ["PrivacyJobs"] = Accounting("content-free job history"),
        ["RuntimeDocuments"] = new(RetentionClass.Container, "classified per RuntimeState property"),
        ["RuntimeLearningRows"] = new(RetentionClass.Container, "Learning and Reviews"),
        ["RuntimeLearningState"] = new(RetentionClass.Container, "NextTrainingSequence and learning counters"),
        ["RuntimeTrainingRows"] = new(RetentionClass.Container, "TrainingAttempts and TrainingOperations"),
        ["RuntimeAudioState"] = new(RetentionClass.Container, "AudioLease and audio fences"),
        ["RuntimeVoiceTickets"] = new(RetentionClass.Container, "VoiceTickets"),
        ["RuntimeVoiceTurns"] = new(RetentionClass.Container, "VoiceTurns"),
        ["Sessions"] = Aged("SessionDays, ended sessions only"),
        ["TravelRoutes"] = Owner(),
        ["TravelLineStates"] = Ephemeral("latest line status, replaced on each refresh"),
        ["TravelMonitorState"] = Ephemeral("monitor singleton, replaced on each refresh"),
        ["WorkflowRuns"] = Aged("ArtifactDays, finished runs purged"),
        ["WorkflowEvents"] = Accounting("content-free status history"),
    };

    /// <summary>Keyed by persisted <see cref="RuntimeState"/> property name.</summary>
    public static IReadOnlyDictionary<string, RetentionRule> Runtime { get; } = new Dictionary<string, RetentionRule>(StringComparer.Ordinal)
    {
        ["DomainRegistry"] = Owner(),
        ["ProviderAttempts"] = Aged("ProviderCacheDays; completed attempts also pruned after 7 days (RuntimeMaintenance)"),
        ["ProviderResults"] = Aged("ProviderCacheDays; also pruned after 7 days (RuntimeMaintenance)"),
        ["RetiredReasoningScopes"] = Replay("stops late provider results publishing into a retired scope"),
        ["HubTickets"] = Ephemeral("expiry (RuntimeMaintenance)"),
        ["DeviceCredentials"] = Owner("kept until revoked"),
        ["DevicePairingCodes"] = Ephemeral("code expiry"),
        ["BudgetScopeId"] = Accounting(), ["FxRefresh"] = Accounting(), ["BudgetEpoch"] = Accounting(), ["BudgetRevision"] = Accounting(),
        ["GbpCommitments"] = Accounting(), ["BudgetApprovals"] = Accounting(), ["BudgetReceipts"] = Accounting(),
        ["UsageReservations"] = Accounting(), ["UsageReconciliations"] = Accounting(),
        ["VoiceCoachings"] = Aged(Sweep), ["VoiceRecalls"] = Aged(Sweep), ["ImportedDocuments"] = Aged(Sweep),
        ["TrainingDrills"] = Aged(Sweep), ["PracticeContextManifests"] = Aged(Sweep),
        ["ForgeRealtimeBindings"] = Aged(Sweep), ["ForgePendingStarts"] = Aged(Sweep), ["ForgeEndedStarts"] = Aged(Sweep),
        ["ForgeWindowAttributions"] = Aged(Sweep),
        ["AgentRuns"] = Aged("ArtifactDays (" + Sweep + ")"), ["AgentTasks"] = Aged(Sweep),
        ["AgentVoiceReviews"] = Aged(Sweep), ["GoalVoiceReviews"] = Aged(Sweep), ["RecipeVoiceRequests"] = Aged(Sweep), ["DeviceVoiceAuthorities"] = Aged(Sweep),
        ["ContextMemories"] = Aged(Sweep), ["Tools"] = Aged(Sweep),
        ["CoachingAttempts"] = Aged("AnswerDays (" + Sweep + ")"), ["TrainingAttempts"] = Aged("AnswerDays (" + Sweep + ")"),
        ["VoiceTurns"] = Aged("VoiceDays (" + Sweep + ")"),
        ["CreationReceipts"] = Aged("CreationReceiptDays, retired to tombstones (" + Sweep + ")"),
        ["RetiredSessions"] = Replay("tombstones of retired conversations"),
        ["CvClaimStatuses"] = Cascade("their CV claim"),
        ["SourceClaims"] = Cascade("ImportedDocuments and Stories"),
        ["PushSubscriptions"] = Owner("kept until unsubscribed or reported gone"),
        ["PushDeliveries"] = Ephemeral("removed with their expired notification (RuntimeMaintenance)"),
        ["AgentOutbox"] = Ephemeral("notification expiry (RuntimeMaintenance)"),
        ["Goals"] = Owner(), ["AgentTriggers"] = Owner(), ["AgentSchedules"] = Owner(), ["AgentControls"] = Owner("the owner's agent settings"),
        ["AgentToolGrants"] = Owner("kept until revoked"),
        ["AgentToolInvocations"] = Cascade("AgentRuns; orphans after ArtifactDays (" + Sweep + ")"),
        ["AgentActions"] = Cascade("AgentRuns; orphans after ArtifactDays (" + Sweep + ")"),
        ["AiCoachAssessments"] = Cascade("CoachingAttempts and ImportedDocuments; orphans after AnswerDays (" + Sweep + ")"),
        ["AiCoachAssessmentClaims"] = Ephemeral("claim expiry (RuntimeMaintenance)"),
        ["AudioLease"] = Ephemeral("lease expiry"), ["AudioDrainLease"] = Ephemeral("lease expiry"),
        ["AudioDrainUntil"] = Ephemeral("drain window"), ["NextAudioFence"] = Accounting("monotonic audio fence"),
        ["VoiceTickets"] = Ephemeral("ticket expiry (RuntimeMaintenance)"),
        ["WakeCandidateAttempts"] = Ephemeral("arbitration window (WakeCandidateArbiter)"),
        ["CoachingOperations"] = Replay("idempotency receipts for coaching saves"),
        ["TrainingOperations"] = Replay("idempotency receipts for training saves"),
        ["Programmes"] = Owner(), ["ActiveProgrammeId"] = Owner(),
        ["TrainingBaselines"] = Cascade("Learning"), ["TrainingBaselineReviews"] = Cascade("Learning"),
        ["TrainingManualSequences"] = Cascade("Reviews"),
        ["NextTrainingSequence"] = Accounting("monotonic sequence"),
        ["Stories"] = Owner(), ["Devices"] = Owner(), ["Learning"] = Owner(), ["Reviews"] = Owner(),
    };
}
