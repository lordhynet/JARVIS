# ADR 0075: a retention class for every store, enforced by a test

Status: **proposed, revision 2** (8 December 2026). R2 answers ADR75-M1 (Lab replay records), ADR75-M2 (the coverage boundary and
existing cascades) and ADR75-L1 (in-memory parity). The module item "Complete retention/deletion policy" (`ProductModules.cs`, sessions
module), `docs/IMPLEMENTATION_STATUS.md` ("complete retention/deletion") and the remaining-work audit ("Complete retention/deletion
policy: Partial"). Each implementation slice needs its own exact-source review.

## Context

- Retention today (`PostgresPrivacyStore.RetainAsync`, `PrivacyData.RetainRuntime`, `RecordingRetention`) ages: ended sessions,
  training and coaching answers, voice turns and tickets, provider results and attempts, workflow and agent artifacts, context
  memories, creation receipts, imported documents, recordings, generated practice, Forge realtime bindings, device grants and
  commands. It is off by default (`Privacy:Retention:Enabled`), previewed, and applied with a confirmation phrase.
- Stores added since then were never given an explicit retention decision. Some are already removed **indirectly**, when their parent
  is purged: `AiCoachAssessments` with their attempt, and `AgentActions` and `AgentToolInvocations` with their agent run. Those
  cascades are kept and recorded as such. Stores with **no** ageing at all today include:
  - **Runtime:** expired `AiCoachAssessmentClaims`, `PushDeliveries`, `WakeCandidateAttempts`, `CoachingOperations`,
    `TrainingOperations`, `TrainingBaselineReviews`, `SourceClaims`, `CvClaimStatuses`, `DeviceCredentials`, `PushSubscriptions`,
    `AgentToolGrants`, `RetiredReasoningScopes`, `TrainingManualSequences`, the accounting collections (`UsageReservations`,
    `UsageReconciliations`, `BudgetApprovals`, `BudgetReceipts`, `GbpCommitments`), and the owner's own records (`Stories`, `Goals`,
    `Learning`, `Reviews`, `Programmes`, `Devices`, `AgentSchedules`, `AgentTriggers`), plus orphaned rows whose parent is gone.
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
   - **`Cascade(<parent>)`:** removed when its named parent is purged (for example `AiCoachAssessments` with `CoachingAttempts` and `ImportedDocuments`),
     with a test that the parent's purge removes it.
   - **`ReplayRecord`:** a content-free receipt or decision that keeps an idempotent request from running twice. It is **never deleted
     before erasure**; at most it is retired to a tombstone (see §3).
   - **`Container`:** a table that holds runtime state (for example `RuntimeDocuments`, `RuntimeTrainingRows`); its contents are
     classified per `RuntimeState` property instead (added in slice 1).
   Erasure still clears everything regardless of class.
2. **A coverage test** fails if any store is missing from `RetentionCatalog` or listed twice. Its boundary is:
   - **Tables:** EF Core's compiled model, `IModel.GetEntityTypes()`, so `internal` sets and shared-type entities (the Forge protected
     tables and `ProtectedMarkers`) are included, not only public `DbSet` properties.
   - **Runtime:** **every persisted property** of `RuntimeState` (each property that is serialised, i.e. not `[JsonIgnore]`), not only
     collections; a scalar or composite holder (for example `AudioLease`, `BudgetEpoch`, `DomainRegistry`) is classified like any other.
   Adding a store without a retention decision fails CI.
3. **New ageing for stores that hold personal content or metadata and have none today** (each confirmed by reading the store in its
   slice):
   - Expired `AiCoachAssessmentClaims` and orphaned `AiCoachAssessments`: **`Aged(AnswerDays)`**. Assessments with a live attempt keep
     their existing cascade.
   - `PushDeliveries`: **`Aged(ProviderCacheDays)`** (delivery receipts only).
   - Orphaned `AgentActions` and `AgentToolInvocations` (run already purged): **`Aged(ArtifactDays)`**; otherwise their cascade applies.
   - **Lab records, by table:**
     - `LabMutationReceipts`, `LabOverlayDecisions`: **`ReplayRecord`**, kept until erasure. They are content-free and are what stop a
       retried mutation or decision from applying twice.
     - `LabAskRequests`, `LabDerivationRequests`, `LabIngestionRequests`: **`ReplayRecord` with tombstone retirement** after
       `ArtifactDays` once finished. Retirement scrubs the operational metadata (origin, reason, requested URL, route and similar) but keeps
       `(OwnerScope, RequestId)` and a retired state, so a retry of that request id returns **410** and never starts a second provider
       call, fetch or mutation. Retired tombstones keep counting toward the per-owner request limits (`LabAskLimits`,
       `LabDerivationLimits`), so retirement can't reopen a quota.
     - `LabValidationRecords` (numbers tied to a request id): **`Cascade(LabDerivationRequests)`**, removed when their request is
       retired.
     - `LabDiagnostics`: **`Ephemeral`** under its existing 500-row cap.
   - `CoachingOperations`, `TrainingOperations`, `TrainingBaselineReviews`, `SourceClaims`, `CvClaimStatuses`, `DeviceCredentials`,
     `PushSubscriptions`, `AgentToolGrants`, `RetiredReasoningScopes`, `TrainingManualSequences`: classified in slice 1 after reading
     them. Any idempotency record among them becomes a `ReplayRecord` as above.
4. **The preview and job counts** gain the newly aged and retired kinds, content-free as today. Defaults are unchanged and retention
   stays off until the owner enables it.
5. **Parity:** `InMemoryPrivacyStore` and `PostgresPrivacyStore` apply the same classes and preview counts. Stores that exist only in
   PostgreSQL (the Lab tables) are retired only there, and parity tests cover the shared runtime stores.

## Checks the slices must carry

- The coverage test fails for an unclassified or duplicated store, and passes for the current model.
- Each newly aged kind is removed only after its age, never before; the preview count equals what the sweep removes; erasure
  behaviour is unchanged.
- Each `Cascade` store is removed by its parent's purge (a test per cascade).
- Retrying a retired Lab request id returns 410 and never starts a provider call, fetch or mutation; `ReplayRecord` receipts are never
  deleted before erasure; retired tombstones still count toward the request limits.
- The coverage test uses the compiled EF model and every persisted `RuntimeState` property, and fails for an unclassified `internal`
  set, a shared-type table or a scalar holder.
- Owner records are never touched by the sweep.

## Slices

1. `RetentionCatalog`, the coverage test, and the classification of every store (no behaviour change).
2. Ageing for AI coach assessments, agent actions and tool invocations, and push deliveries, with preview counts.
3. Tombstone retirement for the Lab request tables, and the validation-record cascade.

## Owner question

1. Are the proposed classes right, in particular keeping job applications and interview records until you delete them rather than
   ageing them?

## Rejected

- **Ageing everything by one age:** owner records would disappear unexpectedly.
- **A per-store opt-out list:** without a positive class per store, new stores would silently fall through again.
