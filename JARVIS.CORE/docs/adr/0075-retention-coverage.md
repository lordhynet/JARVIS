# ADR 0075: a retention class for every store, enforced by a test

Status: **proposed** (8 December 2026). The module item "Complete retention/deletion policy" (`ProductModules.cs`, sessions
module), `docs/IMPLEMENTATION_STATUS.md` ("complete retention/deletion") and the remaining-work audit ("Complete retention/deletion
policy: Partial"). Each implementation slice needs its own exact-source review.

## Context

- Retention today (`PostgresPrivacyStore.RetainAsync`, `PrivacyData.RetainRuntime`, `RecordingRetention`) ages: ended sessions,
  training and coaching answers, voice turns and tickets, provider results and attempts, workflow and agent artifacts, context
  memories, creation receipts, imported documents, recordings, generated practice, Forge realtime bindings, device grants and
  commands. It is off by default (`Privacy:Retention:Enabled`), previewed, and applied with a confirmation phrase.
- Stores added since then were never given a retention decision. From `SessionDbContext` and `RuntimeState`, these are **not**
  touched by retention:
  - **Runtime:** `AiCoachAssessments`, `AiCoachAssessmentClaims`, `AgentActions`, `AgentToolInvocations`, `PushDeliveries`,
    `WakeCandidateAttempts`, `CoachingOperations`, `TrainingOperations`, `TrainingBaselineReviews`, `SourceClaims`,
    `CvClaimStatuses`, `UsageReservations`, `UsageReconciliations`, `BudgetApprovals`, `BudgetReceipts`, `GbpCommitments`, and the
    owner's own records (`Stories`, `Goals`, `Learning`, `Reviews`, `Programmes`, `Devices`, `AgentSchedules`, `AgentTriggers`).
  - **Tables:** every `Lab*` table, `InterviewRecords`, `InterviewQuestions`, `JobApplications`, `Forge*`, `ProtectedMarkers`,
    `Domain*`, `Travel*`.
- Some of these should be kept until the owner deletes them; some are content-free accounting that must be kept; some hold
  personal content or metadata that should age. Nothing today stops the next new store from being forgotten too.

## Decision (proposed)

1. **Every store gets exactly one retention class,** recorded in one Core catalogue, `RetentionCatalog`, keyed by the store's name
   (a `SessionDbContext` set or a `RuntimeState` property):
   - **`OwnerRecord`:** the owner's own material, kept until the owner deletes it or erases Core (stories, goals, learning cards
     and reviews, programmes, Forge programmes and protected records, Lab notebooks, sources and notes, job applications,
     interview records and questions, domains, devices, travel routes, agent schedules and triggers).
   - **`Aged(<policy field>)`:** removed or purged by the retention sweep after the named `RetentionPolicy` age (the existing
     `SessionDays`, `AnswerDays`, `VoiceDays`, `ProviderCacheDays`, `ArtifactDays`, `CreationReceiptDays`).
   - **`Accounting`:** content-free spend and privacy bookkeeping kept for the budget and audit rules (usage reservations and
     reconciliations, budget approvals and receipts, GBP commitments, privacy jobs and controls).
   - **`Ephemeral`:** short-lived state that expires by its own rule (hub and voice tickets, pairing codes, audio leases, wake
     candidate attempts), with that rule named.
   - **`Marker`:** the ADR 0073 restore marker (never exported; cleared by erasure).
   Erasure still clears everything regardless of class.
2. **A coverage test** reflects over every `SessionDbContext` set and every `RuntimeState` collection property and fails if any is
   missing from `RetentionCatalog` or listed twice. Adding a store without a retention decision fails CI.
3. **New ageing for stores that hold personal content or metadata and have none today** (proposed classes, each confirmed by
   reading the store in its slice):
   - `AiCoachAssessments` and `AiCoachAssessmentClaims`: **`Aged(AnswerDays)`**, removed with or after their attempt.
   - `AgentActions` and `AgentToolInvocations`: **`Aged(ArtifactDays)`** once finished.
   - `PushDeliveries`: **`Aged(ProviderCacheDays)`** (delivery receipts only).
   - Lab request and decision logs (`LabAskRequests`, `LabDerivationRequests`, `LabIngestionRequests`, `LabValidationRecords`,
     `LabDiagnostics`, `LabOverlayDecisions`, `LabMutationReceipts`): **`Aged(ArtifactDays)`** once finished, unless a row is still
     needed to replay an idempotent request inside its window.
   - `CoachingOperations`, `TrainingOperations`, `TrainingBaselineReviews`, `SourceClaims`, `CvClaimStatuses`: classified in
     slice 1 after reading them (they may already follow their parent record).
4. **The preview and job counts** gain the newly aged kinds, content-free as today. Defaults are unchanged and retention stays off
   until the owner enables it.

## Checks the slices must carry

- The coverage test fails for an unclassified or duplicated store, and passes for the current model.
- Each newly aged kind is removed only after its age, never before, and never while a live request still needs it; the preview
  count equals what the sweep removes; erasure behaviour is unchanged.
- Owner records are never touched by the sweep.

## Slices

1. `RetentionCatalog`, the coverage test, and the classification of every store (no behaviour change).
2. Ageing for AI coach assessments, agent actions and tool invocations, and push deliveries, with preview counts.
3. Ageing for the Lab request and decision logs.

## Owner question

1. Are the proposed classes right, in particular keeping job applications and interview records until you delete them rather than
   ageing them?

## Rejected

- **Ageing everything by one age:** owner records would disappear unexpectedly.
- **A per-store opt-out list:** without a positive class per store, new stores would silently fall through again.
