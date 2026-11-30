# Engineering Lab: repository integration map (Phase 0)

Status: **proposed, for review**. Design only; no Lab code, routes, tables or credentials exist yet.
Source requirements: `claude-review/JARVIS_ENGINEERING_LAB_TABLET_ADDENDUM_V1_1_PERSONAL_FIRST.md` (v1.1, 22 November 2026, personal Phases 0–3B only), read with the owner rulings of 30 November 2026 and `CODEX_REVIEW_ENGINEERING_LAB_ADDENDUM_2026-11-30.md` (EL1–EL3).
Baseline: `development` at `743bdab` (tree `e2cacf1`), whose exact source passed CI run 46367217649 (backend Core plus PostgreSQL 1677 passed, 7 skipped; parity green; Android and browser path-skipped). **The Android build was not run for this baseline**; Phase 1 starts by recording it.

## 1. Owner decisions this plan is bound by
- **One Android app** with an audio-only mode (the companion, unchanged) and an Engineering Lab mode, selected by a switch. Business logic stays in Core (owner, 30 November 2026; workspace `AGENTS.md` and `CLAUDE.md` updated with that wording). See [ADR 0041](../adr/0041-one-android-app-audio-and-lab-modes.md).
- **The Lab runs alongside** the realtime voice and Forge caller line and doesn't replace it. It doesn't replace or reschedule the Forge programme (1 December 2026 – 18 August 2027) or the existing interview programme. It may become a Forge activity and an evidence source.
- **Personal only:** family, student, pilot, research, consent, public and commercial surfaces stay deferred. **No tables or endpoints for them are scaffolded.**
- **Phone Lab layout: undecided, but the phone is the first test device** (owner, 30 November 2026). The final phone layout stays open. Phase 1 makes the responsive Lab canvas usable on the owner's phone with touch (and stylus if present) as an **interim test surface**, so the owner can try each slice on the phone first. The tablet-first landscape layout is still built. Tablet acceptance remains required for Phase 3B (the addendum's "actual tablet"), and phone results are recorded as phone results, not tablet acceptance. Core stays device-type neutral.
- **Budgets unchanged:** development £10/month; production £100 target, with more than £100 needing explicit owner approval and £200 the maximum. Lab paid analysis is bounded by this global policy; there's no Lab sub-ledger.

## 2. Actual repository (not the addendum's illustrative names)
| Addendum name | Actual location | Note |
|---|---|---|
| JARVIS Core / Orchestrator | `JARVIS.CORE/src/Jarvis.Api` (host, endpoints, auth), `Jarvis.Orchestrator` (domain services), `Jarvis.Persistence` (EF Core, PostgreSQL), `Jarvis.Contracts` | Four projects. `Policy`, `Memory`, `TechnicalTrainer`, `Voice`, `AgentRuntime` and `Worker` are **folders and responsibilities inside these**, not assemblies. No new assemblies get created to match the diagram. |
| Policy, budgets | `Orchestrator/Workflows/UsageBudget.cs`, `GbpBudgetRules`, provider attempts and GBP commitments in `RuntimeState`; `ICoreTransaction.ReserveUsage` | Reused as-is (ADR 0044). |
| Auth | `Api/Security/CoreAuthorization.cs` (`CoreOwner`, `CoreCompanion`, `CoreOwnerOrCompanion`, owner step-up scopes); `ApiKeyMiddleware`; device credentials, grants and capabilities (`Orchestrator/Runtime/DeviceGrants.cs`, `IDeviceCapabilityCatalog`) | Lab access is a device capability grant (ADR 0042). |
| TechnicalTrainer | `Orchestrator/Training`: `TrainingDrillService`, `TrainingService`, `TrainingAttempt` and `TrainingAssessment`, `QuestionBank` and `DrillCatalog`, `GeneratedPracticeAuthority` | Challenge packs attach here; there's no parallel `AssessmentAttempt` ledger. |
| Recall, mastery | `LearningItem` and `ReviewEvent`, `LearningService`, indexed learning history (ADR 0037), creation receipts (ADR 0038) | No second `ReviewSchedule`. |
| Sessions, voice | `ConversationSession` and checkpoints, `SessionLifecycleService`, `AudioOwnership` (single lease), realtime gateway, `CompanionHandoffService` | `LabSession` = a reference to a canonical session plus notebook context, never its own audio lease. |
| Forge | `Orchestrator/Forge` (programmes, calendar, realtime admission) | The Lab may be a Forge TECH activity; no copied goals. |
| Agents, background work | `Orchestrator/Workflows` (AgentRuntime, `AgentToolGateway`), API-hosted workers, provider ports | Diagram analysis is a new provider adapter under the existing gateway (Phase 2). |
| Notifications | `StatusHub`, an epoch- and fingerprint-scoped notifier | REST stays the authority; SignalR only notifies. |
| Privacy | `Orchestrator/Runtime/DataPrivacy.cs` (privacy status `Epoch`, erasure boundary, retention), protected records | Notebook data joins export, erasure and retention (ADR 0043). |
| Windows | Windows agent, `DeviceCommandService` plus capabilities, grants and receipts, Core handoff | Phase 3; existing confirmation and grant path only. |
| Simulator | Draft PR #43 (pure payment-queue simulator, **authored by the reviewer**, unmerged) | Needs independent review and current integration before reuse; no second simulator. |
| Android | `JARVIS.MOBILE/app` (Kotlin, Compose BOM 2025.04.01, compileSdk and targetSdk 35, minSdk 29): `CoreApi`, `CredentialVault`, `PrivacyBoundary`, `CompanionRoutes` allowlist, generated `contracts/`, voice, audio and wake services | The audio-only mode is this app, unchanged. Lab mode is an added feature package. `legacy-rich-client-0.9-*` is archived and is **not** an implementation to revive. |

**Not found in the maintained source:** `LabNotebook`, `CanvasDocument`, `DiagramInterpretation`, `EngineeringGraph`, `LabSession`, any `/api/lab` route, any ink or notebook sync, or a Jetpack Ink dependency. These are new content entities, justified only where this map shows no existing record fits.

## 3. New versus reused, by phase
| Phase | Reused unchanged | New (bounded) | Requirement IDs |
|---|---|---|---|
| 1: canvas and notebook sync | auth plus device grants, privacy epoch and erasure, `ICoreTransaction`, generated contracts, `CredentialVault` | Capability `jarvis.lab.personal@1` (ADR 0042); `LabNotebook` and `LabNotebookRevision` (incarnation, revision, tombstone) plus an idempotent mutation receipt (ADR 0043); a Lab mode shell, a local encrypted ink store and a Lab-only sync queue in the app; the mode switch (ADR 0041) | LAB-01, 02, 03, 12, 13 |
| 2: interpretation and tutoring | `UsageBudget`, `AgentToolGateway` and provider ports, `TrainingDrillService` and `TrainingService`, learning items | A diagram-analysis provider adapter with its own reviewed accounting contract (ADR 0044); `DiagramInterpretation` bound to (notebook, incarnation, revision); confirmation fence; challenge-pack content | LAB-04, 14 (partial) |
| 3: simulation, defence, Windows | Reviewed simulator (#43 after independent review), canonical sessions and audio ownership, `DeviceCommandService` | Simulation runs referencing a confirmed graph version; notebook handoff artefact with provenance | LAB-05, 12, 14 |
| 3B: personal validation | everything above | Owner device acceptance: a 7-day practice log with recorded defects, latency and AI cost | LAB-01–05, 12–14 |

LAB-06–11 and LAB-15 are pilot gates and are **deferred**. Phase 1 adds a test asserting that no pilot routes exist.

## 4. Codex findings EL1–EL3: how the plan closes them
- **EL1, authorization mapping:** see [ADR 0042](../adr/0042-lab-access-as-a-device-capability-grant.md). Owner-granted device capability; a new `CoreLabDevice` policy; owner scope derived by the server; mode switch never an enforcement point; endpoint matrix and denial tests listed there.
- **EL2, deletion and privacy fences:** see [ADR 0043](../adr/0043-lab-notebook-incarnation-and-effect-fences.md). Notebook incarnation plus tombstone, envelopes bound to (notebook, incarnation, privacy epoch, device), checks at every boundary (sync, analysis dispatch, result write, confirmation, later effects), no paid replay on reconnect, local encrypted store invalidated on epoch change or revoke.
- **EL3, uncertain charges:** see [ADR 0044](../adr/0044-lab-paid-analysis-uses-existing-usage-accounting.md). Lab analysis uses existing reservations, attempts and commitments. A release happens only on proven non-dispatch under its own reviewed state machine. Dispatched or uncertain work keeps the maximum until reconciliation. No time-based refund worker, and no reuse of the voice-only discard.

## 5. Dependency and device investigation (to do in Phase 1, nothing chosen yet)
- **Jetpack Ink:** check its stability and API level against minSdk 29 with an actual build; the fallback is Compose `Canvas` plus `Path` with a recorded latency test. No version is chosen in this document.
- **ML Kit Digital Ink:** optional, Phase 2; check its licence, model size and offline behaviour.
- **Device matrix:** **the owner's phone first: Samsung Galaxy S24 Ultra** (owner, 30 November 2026), which has a built-in S Pen. Touch and S Pen input are both tested. Pressure, tilt and hover support, the Android and One UI version, and stroke latency are **measured on the device at first test, not assumed**. then the owner's Samsung S Pen tablet (SKU to be recorded, not assumed), a generic stylus, and touch only. Pressure and hover are optional capabilities, never assumed.
- **Measured goals, not claims:** stroke p95 25 ms or less, 10k strokes, a 60-minute session with no unbounded memory growth, and zero confirmed stroke loss offline. These are recorded per device, OS and build.

## 6. First implementation slices after this plan is reviewed (each its own draft PR)
1. **Core:** capability `jarvis.lab.personal@1`, the `CoreLabDevice` policy and the endpoint matrix tests, with **no data routes yet** (EL1 proven first).
2. **Core:** `LabNotebook` storage with incarnation, revision and tombstone, an idempotent mutation receipt, privacy export, erasure and retention, and a reversible migration (Up and Down), plus EL2 fixtures for sync.
3. **Android:** the mode switch and Lab shell (no canvas yet), with audio-only mode regression tests and Compose build and parity.
4. **Android:** pen canvas, local encrypted ink store and Lab-only sync queue; offline kill and restart tests (emulator), device acceptance recorded separately.

Phase 1's exit (30-minute offline sketch survival on the real tablet) is an owner device check, not a CI claim.
