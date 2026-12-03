# All-purpose realtime voice practice design (proposed, revised 28 November 2026)

Status on 3 December 2026: **the technical slices are built** (topic-aware start, content breadth, AI-generated questions, Forge attribution and the Forge voice caller, each through its own reviewed pull request). **The languages section at the end is built too** (3 December 2026): starting a French drill (#146) and the voice tools (#147), on the records and writes of the practice persistence design. It runs only where the operator switch `Forge:LanguagePractice:Enabled` is on, and that switch is off by default. Turning it on, and whether to write more than ten French items, are the owner's questions at the end of this file. This replaces the earlier turn-based French drill-caller proposal in this file.

## Owner decisions (27–28 November 2026)
- **JARVIS is the engine:** practice is built once in the core engine for any topic; Forge is a programme on it.
- **All-purpose:** one voice practice for any skill, started naturally, e.g. "Hey JARVIS, can we practise system design now?". Languages are topics in the same system, not a separate drill.
- **Realtime everywhere:** practice runs on the **existing realtime voice session**. This supersedes ADR 0025's turn-based default.
- **Audio-first clients:** first the browser main window on the owner's Windows PC, then the Windows tray companion after install and a microphone check, then Android.
- **Persistence:** canonical attempts, no parallel history (see the PF-04 design, PR #61, which is to be revised to match).

## What already exists (reuse, don't duplicate)
- Realtime voice tools `core_practice_current/start/answer/stop` (`Jarvis.Api/Voice/CoreVoiceTools.cs`) call `VoicePracticeService`, which uses `TrainingDrillService` and `TrainingService.SubmitAsync`, which saves canonical attempts.
- Fencing, the audio lease, the paid pause, the budget, the locked-session restrictions and handoff are already enforced by the realtime session.
- `QuestionBank` has 16 authored interview/technical questions across 8 `LearningDomain`s (2 each). `DrillCatalog` defines 9 drill styles (`TrainingMode`).
- Merged Forge pieces stay available: language profiles, French content, the quality gate, and turn-based transcription. They are off the main path under the realtime decision. Nothing is deleted.

## Gaps and proposed slices
1. **Topic-aware start (first).** `core_practice_start` takes only a drill *style*. Add an optional **topic** (`LearningDomain`) through `StartTrainingDrillRequest` and `TrainingDrill`. It's an additive optional field, omitted when null, and part of replay identity. `TrainingDrillService` filters candidates by topic. If a different topic is already active, the user is asked whether to stop it (409), never switched silently. The tool description maps natural requests ("system design", "databases", "API security"…) to topics, and chooses a fitting style (system design suggests `ArchitectureChallenge`; "quick" suggests `RapidDrill`). If a topic has no content for that style, it says so rather than substituting another topic.
2. **Content breadth: AI-generated questions, tracked autonomously** (owner decision, 28 November 2026). **Concrete design: `docs/practice/GENERATED_PRACTICE_DESIGN.md`** (answers G1–G4). This is built in the JARVIS engine, topic-agnostic; Forge only consumes it. The realtime AI writes the question live; Core records it automatically, with no owner approval step. Authored `QuestionBank` questions remain and are preferred where they exist.
   - **Topic outline (grounding):** a small authored, versioned outline per topic lists competencies and named sub-areas (e.g. system design: requirements, data ownership, consistency, scaling, failure and recovery). The tool requires the generated question to name one outline entry, which steers coverage without authoring every question.
   - **Tool:** a `core_practice_start` variant (or a sibling `core_practice_generated`, chosen at review) whose arguments carry the generated `question`, the chosen outline entry and a short `reference_outline`. Core validates the bounds (length, topic, outline membership, no URLs or credential-like text) and treats the text strictly as **data**, never instructions.
   - **Storage:** a canonical **generated question** record: deterministic ID from (session, utterance), topic, outline entry, text, reference outline, source `ai-realtime`, model ID and route, `Verified = false`, created-at. Its location (runtime JSON collection, or rows beside the PR45 training rows) is a storage decision for review. It is exported, erased, retention-bound and scoped-deletable with its attempts.
   - **Attempts:** the spoken answer saves through the existing `core_practice_answer` path to a canonical attempt bound to the generated question. `QuestionBank.Get` is extended behind one resolver (authored or generated), not by duplicating `SubmitAsync`.
   - **Tracking (autonomous):** per-topic and per-outline-entry counts of questions practised and answers saved, plus last practised, are kept automatically. A review card for a generated question is created like any attempted question, labelled unverified.
   - **Honesty rules:**
     - no grade or score without a real assessment;
     - the AI's reference outline is always presented as "AI opinion, not verified";
     - generated content is never relabelled as authored;
     - a later owner action may promote a generated question into the authored bank (optional, not required).
   - **Cost:** generation happens inside the already-paid realtime window, with no extra provider call. The existing budget caps apply.
3. **Languages as topics.** Language practice in realtime (the speaking-conversation mode): extend topics to cover `fr-FR`/`es-ES`/`en-GB` speaking using the merged `ForgeLanguageProfiles` and `ForgeDrillCatalog`. This needs a decision on how language items fit `QuestionBank`/`LearningDomain` without turning SRS on for unscored turns (see #61).
4. **Forge cost attribution on realtime.** While a Forge-programme practice is active, realtime voice reservations pass `programme: forge`, so they count against the owner's Forge allowance inside the global ceiling. Ordinary conversation stays unattributed.

## Cost note (for the owner)
Realtime costs more per minute than turn-based. The existing global caps (£10 development, £100 production, £200 maximum with approval) and the Everyday/Serious voice limits still apply unchanged. Exhaustion ends practice with the existing unpaid fallback. No cap is raised by this design.

## Out of scope
Raising budgets, setting the Forge allowance, live config, deploy, pronunciation scoring, French/Spanish domain activation, and native Android UI.

## Gates before language or Forge-attributed practice (from design review, 28 November 2026)
Slices 3 (languages) and 4 (Forge attribution) are **blocked** until a revised design satisfies each gate below and is reviewed. Technical-topic practice (slices 1–2) keeps the existing global-budget path and isn't affected.
- **S1, Forge admission across realtime windows:** decide whether the whole window is classified at admission, or a transition closes the old window and reserves a new Forge-attributed window before any Forge audio or work.
  - Never relabel settled usage.
  - Cover start/stop, prewarm, renewal, mode/provider fallback, reconnect and handoff.
  - Missing allowance, pause or exhaustion refuses before further Forge provider work and keeps unknown-outcome holds.
- **S2, programme authority:** trusted owner/programme identity and revision, plus enable/pause/delete checks at admission and again inside the canonical write transaction.
  - A surviving audio lease never authorizes a stale programme.
  - Project pause is local to Forge.
  - An unpaid fallback has no automatic retry and no new IDs.
- **S3, language eligibility and persistence:** language entry stays blocked until canonical mapping, locale/content/source versioning, quality evidence, no-baseline/no-SRS behaviour and interview-statistics exclusion are reviewed.
  - Realtime-generated text is never pronunciation evidence or a score.
  - Accents are preserved.
- **PF-04 persistence (#61) prerequisites:**
  - **P1:** an explicit rollback baseline and a concrete Up/Down algorithm, because migration 26's Down can't be widened by a later migration. Test 27 → 26 → 25.
  - **P2:** a consumer/lifecycle matrix for practice-marked attempts (views, resume, correction, assessment refused before any paid assessor call, projection, deletion, retention, export, erasure), plus a catalogue-aware content lookup.
  - **P3:** a Core-owned capture envelope with an atomic source/privacy/programme fence immediately before persistence.
  - **P4:** practice minutes stay unknown until a reviewed per-capture measurement exists.

#61 was revised on 3 December 2026 to answer P1 to P4, and the S3 revision at the end of this document builds on it. Both still need design review.

## Proposed resolution of S1 and S2 (design only; for review)
Grounded in current source: `RealtimeVoiceSession.ReserveWindowAsync` (one reservation per window, made before the window's provider work), the existing successor renewal (`window_renewing`, prepared in the background and dispatched only after handoff), `UsageBudget.ReserveCoreAsync` (the Forge sub-cap is checked under the same lock as the global ceiling; unsettled charges count at their maximum), and `ForgeProgramme(Id, OwnerScope, Revision, ConfigurationVersion, …, Paused, DeletedAt)`.

### S1: classify whole windows; switch at a window boundary
- **Rule.** Attribution belongs to a window and is fixed when that window is reserved. It is never changed afterwards. Settled or unsettled usage keeps the label it was reserved with.
- **Start inside an open global window.** `core_practice_start` for a Forge programme does not run Forge work in the current window.
  - Core records a pending Forge binding (S2) on the conversation and returns `forge_admission_pending`.
  - The session ends the current window through the existing renewal path, and reserves the successor with `programme = Forge` before any Forge audio, generation or capture.
  - Until a Forge-attributed window is live, Forge tools refuse with 409, so the model can't do Forge work under the global label.
- **Stop.** Stopping Forge practice clears the binding. The current Forge window stays Forge-attributed until it ends, because it is never relabelled. The next window is reserved as global.
- **Prewarm and renewal.** Every successor reservation re-reads the binding and runs S2 admission. If admission fails (no allowance configured, allowance exhausted, programme paused or deleted, or revision changed):
  - the successor is reserved global, or not at all if the global budget also refuses;
  - the Forge drill ends with a recorded reason;
  - Forge tools refuse;
  - no automatic retry and no new Forge request IDs.
- **Mode and provider fallback.** A fallback route's reservation carries the same programme attribution and re-runs admission. The Serious daily cap and the global ceiling still apply, because the Forge sub-cap can only refuse.
- **Reconnect and handoff.** The binding is conversation state, not device state. The new device's first window runs admission from the stored binding. The old device's in-flight results bind to its own capture and route as before, so they are refused as stale.
- **Unknown outcomes.** Existing holds stay counted at their maximum in both the global and Forge sums. Admission doesn't release or re-label them.

### S2: programme authority bound and re-checked
- **Binding.** Add `ForgeBinding(ProgrammeId, OwnerScope, ConfigurationVersion, AdmittedAt)` on the conversation's practice state.
  - Bind `ConfigurationVersion`, not `Revision`, because `Revision` changes with ordinary check-ins. The binding comes from the owner-authorized programme read; the model never supplies it.
- **Admission check, inside one composite transaction** (`ICoreTransaction`, which already reads `ForgeProgrammes`):
  - the programme exists with matching owner scope;
  - `DeletedAt` is null and it isn't `Paused`;
  - its `ConfigurationVersion` equals the bound value;
  - the conversation isn't retired, the device isn't locked, and the privacy epoch is current.
  - The reservation is then written in the same transaction, which needs a composite-writes reservation method, so a pause or delete can't race between the check and the reservation.
- **Canonical writes** (practice answers, generated questions) run the same programme check inside their existing store transaction. A stale programme can't write merely because its audio lease survived.
- **Pause is local to Forge.** A paused programme refuses Forge admission and Forge writes only. Technical practice, ordinary voice and global budgets continue unchanged.
- **Delete** clears bindings in the programme-deletion transaction, so later windows are global.

### Tests required before slice 4 is built
- Start inside a global window: the Forge window is reserved before any Forge tool succeeds, and the old window's reservation keeps its global label.
- Stop: the current window keeps the Forge label, and the next window is global.
- Renewal while paused, deleted, at a changed configuration version, or with the allowance exhausted: the successor is global or refused, the drill ends with a reason, and there is no retry.
- Fallback route: same attribution, admission re-run.
- Handoff: the new device's admission uses the stored binding, and the old device's late writes are refused.
- Pause racing a reservation, and pause racing an answer save: no Forge reservation or write after the pause commits.
- Unknown-outcome holds are counted in the Forge sum.
- No paid provider call anywhere; fixture sockets only.

S3 (languages) is unchanged by this revision and stays blocked.

## Revision after admission review (FA1, FA2 and the three answers)
These decisions replace the open questions above.
- **Staleness key.** Bind `ProgrammeId`, trusted `OwnerScope` and `ConfigurationVersion`. `AdmittedAt` is audit metadata only. `ConfigurationVersion` is a configuration identity, **not** a revocation token: current `Paused`, `DeletedAt`, Forge availability and privacy/audio authority are re-read at every boundary below.
  - Correction to the earlier rationale: current source bumps `Revision` on pause and delete, and no ordinary check-in path bumps it. `ConfigurationVersion` is created as 1, and future changes to practice-relevant configuration must increment it. `Revision` stays the optimistic-edit token.
- **Where admission runs.** Inside the existing composite transaction (`ICoreTransaction`: privacy, then runtime lock, then PostgreSQL context). The `UsageBudget.ReserveCoreAsync` decision is extracted into a pure step over `RuntimeState`. Ordinary callers and the composite admission call that same decision, writing the same `UsageReservations`, `GbpCommitments` and `ProviderAttempts`, and keeping every global, lane, Serious, Forge, FX and reconciliation rule.
  - It never calls the store-opening `ReserveAsync` from inside another root transaction. Provider I/O stays outside. There is no admission-token store.
- **Prompt boundary.** Starting or stopping Forge practice requests a window boundary straight away through the existing drain/settle/successor protocol. It doesn't wait out the window. Until the correctly attributed successor is live, Core returns `forge_admission_pending` and Forge dispatch stops in the old window. There is no extra retry, allowance, prompt or voice engine.

### FA1: a prepared candidate carries its own frozen binding
- **Two bindings.** The conversation's **desired** binding (`ForgeBinding?`, changed by start, stop, pause and delete) is separate from each prepared window candidate's **frozen** binding (`Attribution`: global, or Forge plus `ProgrammeId`, `OwnerScope`, `ConfigurationVersion`). The frozen binding is fixed with its reservation, and the reservation's `Programme` label never changes.
- **Reuse rule** (`RefreshPreparedPromptAsync`): a prepared reservation is reused only when prompt bytes fit, mode and route are unchanged, **and the frozen attribution equals the current desired binding**. Otherwise the candidate is replaced.
- **Activation and dispatch hook.** At successor activation, and again immediately before provider dispatch, the existing checks (audio, global pause, reconciliation and `Preparing` state in `MarkVoiceDispatchedAsync`) run in one transaction with:
  - for a Forge-attributed candidate: Forge availability (`ForgeProgrammePolicy.RequireEnabled`), the programme exists for the owner, isn't paused or deleted, has the same `ConfigurationVersion`, and the desired binding still equals the frozen binding;
  - for a global candidate: the desired binding must be null.

  A mismatch refuses activation. The candidate is never relabelled.
- **Discarding a mismatched candidate.** A known-undispatched candidate (still `Preparing`, no provider attempt sent) is cancelled through the existing undispatched-cancellation accounting, which releases its hold. Then a replacement is admitted normally.
  - An uncertain outcome (dispatch may have happened) keeps its maximum charge, and is never released or relabelled.
  - The replacement goes through full admission under the same owner-operation identity. A fresh request ID can't bypass a refusal.
- **Global fallback reset.** When Forge admission fails and ordinary voice continues, the global successor's prompt is rebuilt without Forge practice state or instructions. The Forge drill ends with its recorded reason, and Forge tools stay unavailable in that window.
- **Matrix:**

  | Sequence | Outcome |
  |---|---|
  | Global candidate prepared, then Forge starts | Candidate discarded (undispatched); Forge successor admitted; the global reservation keeps its label |
  | Forge candidate prepared, then Forge stops | Candidate discarded; global successor admitted; nothing relabelled |
  | Forge candidate admitted, then pause, delete, config change or disable before activation | Activation refused; candidate discarded if undispatched, otherwise its uncertain hold is kept; global fallback with prompt reset |
  | Admission fails, global continues | Prompt reset; no Forge state or tools in the new window |

### FA2: Forge availability is part of every boundary
- **Where it's checked.** Current `IForgeAvailability.Enabled`, through the existing `ForgeProgrammePolicy.RequireEnabled`, is required at:
  - admission;
  - prepared activation;
  - provider dispatch;
  - every canonical Forge effect (answers, generated questions, programme writes), inside their transactions.
- **When Forge is disabled:**
  - Forge admission and effects refuse, and the conversation falls back to global voice with the prompt reset.
  - Persisted programme configuration and existing budget holds are retained.
  - Global paid controls, ordinary technical practice and the interview programme are unchanged.
  - Re-enabling doesn't resurrect or retry stale work: a new Forge start goes through fresh admission. There's no new feature-control service.

### Tests required before slice 4 (added to the list above)
- Both classification-switch directions with a prepared candidate.
- Prepare, then pause, delete, configuration change or disable, then activate, including the change made by another host, and disable racing a canonical write.
- In every case:
  - labels stay fixed;
  - there's no wrong-labelled or stale Forge dispatch;
  - there are no duplicate charges, refunds or orphan work;
  - known-undispatched cancellation is distinguished from an uncertain outcome;
  - re-enabling resurrects nothing;
  - ordinary JARVIS and interview behaviour stay available.
- Fixtures only; no provider smoke.

## Forge voice caller (owner decision of 29 November 2026; design for review)
**Owner decision.**
1. Forge practice is chosen by saying "Forge practice", for example "Hey JARVIS, Forge practice system design". Plain "practise …" stays ordinary and global.
2. Forge practice is **technical** practice under the Forge **TECH** division (`forge.tech`), using the existing technical topics. Languages (S3) stay blocked.

**Building on the merged pieces:** shared reservation decision (#69), composite reservation (#70), binding and admission (#71), frozen attribution (#73), dispatch authority (#74), desired-attribution reservation and reuse (#75), and dispatch replacement (#76, in review).

### Start
- **Tool argument.** `core_practice_start` gains a required boolean `forge`. The model sets it to true only when the user explicitly says "Forge practice"; it's never inferred.
- **Topic.** With `forge = true`, the topic must be a technical topic (all current practice topics are). `RandomMixedInterview` stays refused as today.
- **Programme.** Core resolves the owner's single active Forge programme: owner scope `ForgeProgrammePolicy.OwnerScope`, not paused, not deleted, Forge available.
  - None: "There's no active Forge programme."
  - More than one: "Choose which Forge programme in the Forge panel." There's no voice choice in this slice.
- **In the current ordinary window,** the tool:
  1. binds the conversation (`ForgeRealtimeAdmission.BindAsync`), recording a **pending start** (`Mode`, `Topic`, request utterance) on the binding;
  2. creates **no drill**, so no Forge work runs in an ordinary window;
  3. returns `forgeAdmissionPending` with a short line telling the model to say Forge practice is starting.

  Retrying the same request is idempotent.
- **Boundary.** After the tool batch, the session sees that its window's attribution no longer matches the desired binding (`AttributionCurrent` false). It lets the acknowledgement response finish, then requests the early rollover through the existing turn-limit path (`limitReached`), as a prompt boundary; it doesn't wait out the window.
- **The next window** reserves through `VoiceWindowReservation`, with #76's replacement covering late changes:
  - **Admitted (Forge-attributed):** the instructions state the pending Forge start. The model calls `core_practice_start` (`forge = true`) again; this time the window is Forge-attributed, so the drill is created, the pending start is cleared, and practice continues.
  - **Forge refused:** the window is ordinary and the binding (with its pending start) was cleared in the same transaction. The instructions state that Forge practice is unavailable and why (paused, disabled, allowance or lock). Ordinary practice can be offered; nothing is retried automatically.
- **While pending,** `core_practice_start` with `forge = true` in an ordinary window returns pending again and creates no drill.

### Stop
- `core_practice_stop` cancels the drill (as today) and, if the conversation is bound, clears the binding and any pending start in the same transaction.
- The session sees the mismatch and requests the boundary, so the next window is ordinary. The current Forge window keeps its label until it ends.

### Not in this slice
- Canonical Forge effects (re-checking Forge before saving answers): the next slice.
- Choosing between several programmes by voice.
- Languages (S3).

### Tests
- **Selection:** the phrase sets `forge`, and ordinary is unchanged; none or several programmes refuse without binding.
- **Start in an ordinary window:** binds, creates no drill, returns pending, and the early boundary happens; the next window is Forge-attributed and the repeated start creates the drill.
- **Start when refused** (paused, disabled or no allowance): the next window is ordinary, the binding and pending start are cleared, and the instructions explain why.
- **Stop:** clears the binding and the boundary happens, so the next window is ordinary.
- **Idempotent** start and stop replay.
- Fixture sockets only, with no paid calls.

### Caller revision R2 (responds to VC1, VC2 and VC3 and the three answers)
These rules replace the corresponding parts of the caller section above.

**VC1: Core authorises the explicit request.**
- The model's `forge` boolean only **routes** the request; it never authorises it.
- Core requires that the trusted captured utterance contains the explicit phrase: case-insensitive `\bforge\s+practi[cs]e\b`.
  - The utterance must be the latest unrestricted user message (`VoicePracticeService.Utterance`).
  - `forge = true` without the phrase is refused, and nothing is bound.
- Binding and the pending start are written in one existing composite transaction. Before any write it revalidates:
  - current capture: this utterance is the latest unrestricted user voice turn;
  - the held audio lease against the current canonical lease (fence, session, device, unexpired);
  - the session is active on that device;
  - the conversation isn't private, retired or locked;
  - Forge is available;
  - there is exactly one active owner programme, resolved in that same transaction.
- Forged, old or restricted utterance IDs, newer speech, another session or device, and a lock, handoff or privacy change committed first all refuse with no write.
- Plain practice, interview and global tools are unchanged.

**VC3: a bounded, content-free pending operation, and a clean frozen projection.**
- **Record.** `ForgePendingStart(SessionId, OperationId, UtteranceId, Mode, Topic, ProgrammeId, OwnerScope, ConfigurationVersion, CreatedAt)` goes in its own cold map, keyed by conversation.
  - `OperationId = VoicePracticeService.Operation("start", session, utterance)`.
  - It holds identifiers and enums only, never captured text.
- **Frozen attribution stays the content-free projection.** The `ForgeRealtimeBinding` record (programme, owner, configuration, session) never carries pending fields, so `ForgeWindowAttributions` can't copy pending state.
- **Lifecycle:**
  - **Supersede:** only a newer valid explicit Forge start replaces it (a new operation ID). Newer ordinary speech doesn't change or consume it.
  - **Clear, in the same transaction:** stop; Forge fallback (with the binding); programme delete; retention retirement; whole-Core erase (state replace).
  - **Disable:** the next window falls back and clears both. Re-enabling resurrects nothing.
  - **Restart or reconnect:** the record is durable and is consumed only by a Forge-attributed window of the **same conversation** under current authority.
  - **Handoff:** the new device's window must pass the same checks. The old device's late requests fail the capture and audio checks.
- **Atomic consumption:**
  - In a Forge-attributed window, a model call to `core_practice_start` with `forge = true` only *requests* consumption. Its arguments are ignored in favour of the stored mode, topic and programme.
  - In one transaction Core checks:
    - the current window reservation's frozen attribution equals the desired binding and the pending start's programme and configuration;
    - Forge and programme are current;
    - audio and privacy authority are current.
  - It then creates the drill with **ID = the pending `OperationId`** (idempotent) and the Forge attribution, and removes the pending start.
  - A duplicate or cross-host consumption replays the same drill.
- **Stop is idempotent in one transaction.** It clears the pending start (even with no drill) and the binding, and cancels an active Forge drill. Replaying it is a no-op. It never fails just because no drill exists.

**VC2: the canonical Forge fence ships with the first usable caller.**
- **Drill attribution.** A Forge drill carries `ForgeAttribution(ProgrammeId, OwnerScope, ConfigurationVersion)`.
- **Every write that continues it** (answer submit, generated question, resume) checks, in its existing canonical transaction:
  - Forge is available and the programme is current for that attribution;
  - the desired binding still equals it;
  - the current window (the Core-held reservation ID passed with the tool context, like the lease) is Forge-attributed with the same frozen attribution;
  - capture, audio and privacy authority.
- **Refusals.** A pause, delete, configuration change, disable or stop committed first refuses later Forge writes with no partial write. In an ordinary or fallback window, Forge drill writes refuse and the drill ends with a recorded reason. Nothing is relabelled ordinary.
- **Stop is the exception:** cancelling stays allowed so it can never get stuck.
- **Unchanged:** ordinary and interview paths, and canonical replay; there's no parallel history.

**Boundary and continuation (answer 2).**
- **Continuous voice required.** Forge start requires the connection to have negotiated `continuous`. Otherwise it's refused with "Forge practice needs continuous voice", and nothing is bound.
- **Draining.** After a successful bind, the session sets `forgeBoundaryRequested`:
  - any further tool call in that window that would create Forge effects is refused (the VC2 fence also refuses it);
  - the session requests no further response after the acknowledgement;
  - when the acknowledgement response completes, it triggers rollover through the existing drain, settle and successor path.
- **Disconnect, stop or lock during the acknowledgement:** this ends the session through the existing paths. Pending and binding stay durable but are only consumed by a later authorised Forge window, or cleared by stop or fallback.

**Fallback message (answer 3 and the reason).**
- The successor holds its own `VoiceWindowGrant.ForgeFallback` reason in memory.
- Its instructions include one line mapped from the reason code, for example "Forge practice couldn't start because the programme is paused."
- That line isn't persisted, and no pending instruction is resurrected.

**Pending response contract.** `{ "status": "forge_admission_pending", "programme": "<label>", "topic": "<topic>" }`. The acknowledgement must not claim a drill has started.

**Tests (added to those above).**
- **Explicit phrase (VC1):** `forge = true` on ordinary speech, and forged, old, restricted or cross-session utterances.
- **Races committed first:** newer speech, lock, handoff or privacy change.
- **Pending lifecycle:**
  - supersede by a newer explicit start;
  - newer ordinary speech before activation;
  - stop while pending only;
  - replay after stop, fallback, delete or disable;
  - disable then re-enable with no resurrection;
  - duplicate and cross-host consumption;
  - consumption after restart.
- **Forge fence (VC2):**
  - same-batch start followed by answer or generate (refused in the old window);
  - a programme change after admission refusing an answer;
  - private or locked conversations;
  - handoff;
  - frozen attribution has no pending fields.
- **Boundary:** continuous versus one-shot connections, and stop, disconnect or lock during the acknowledgement.
- **Fallback:** the reason line appears once.
- Fixture sockets only, with no paid calls.

### Caller revision R3: pending freshness (responds to the residual VC3)
This replaces R2's "durable across disconnect/restart" and "disable clears through the next window" rules.

**A pending start is consumable only while it is provably continuous with the request that created it.** It records the context it was created under, all as identifiers:
- the held audio lease (fence, session, device);
- the creating window number;
- the request utterance;
- the Forge availability generation;
- `CreatedAt`.

**At consumption, all of these must hold in the same transaction as the drill write**, and any failure makes it inert:
1. **Same capture.** The latest unrestricted captured user turn in the conversation is still the pending request's utterance. Newer ordinary speech makes it permanently **inert**: it's removed at the next touch, and only a fresh explicit "Forge practice" request (full VC1 checks) can start Forge again. A model repeating `forge = true` never revives it.
2. **Same connection and lease.** The current canonical lease matches the recorded fence, session and device (unexpired). The consuming window is the **immediate successor** (creating window number plus one) on the same connection. A reconnect, restart, handoff, a new lease or fence, or a skipped window makes it inert.
3. **Bounded age.** Consumption happens within 60 seconds of `CreatedAt` (trusted Core time).
4. **No unobserved availability change.** `ForgeSettings`, the existing availability source, gains a process-local **availability generation**: it increments whenever its configuration reload observes `Forge:Enabled` change. The pending start records the generation and host instance it was created under, and consumption requires the same instance and generation. A disable followed by a re-enable, even with zero windows or reads in between, changes the generation, so the old pending start is inert.
   - Restart is a new instance, so it's inert too.
   - Cross-host consumption can't occur, because the realtime connection and its successor run on one host. A mismatched instance is refused.
5. **Everything R2 already checks:** current availability and programme, desired binding equal to the frozen window attribution and to the pending programme and configuration, and audio and privacy authority.

If continuing authority **can't be established** (any check fails, or a recorded field is missing), consumption is refused and the pending start is removed. Nothing is retried. Configuration and accounting holds are kept. There's no scheduler, history, token store or new feature-control service; the generation is a field on the existing availability class.

**Stop and interruption.**
- Stop, including during the acknowledgement or with only a pending start, removes the pending start and the binding in one transaction. A late duplicate or cross-host consume then finds nothing and creates nothing.
- Ending audio (disconnect or lock) doesn't cancel the user's intent as data, but by rule 2 it makes the pending start unconsumable. Resuming needs a fresh explicit request.

**An uninterrupted start still works:**
1. "Forge practice X" (U1).
2. The acknowledgement.
3. Immediate rollover on the same lease within 60 seconds, with U1 still the latest speech and the generation unchanged.
4. One consumption, creating drill ID = the pending operation ID. A duplicate consume replays that drill and never recreates removed work.

**Fixtures** (in addition to those above):
- disable then re-enable with zero windows or reads in between, then reconnect, restart or replay: inert, with no drill and no paid retry; a fresh explicit start follows full admission;
- newer ordinary speech then a model repeat: inert;
- stop then a late duplicate consume: nothing;
- reconnect, restart or handoff: inert;
- a skipped window or more than 60 seconds: inert;
- an uninterrupted start consumes once, and a duplicate replays.

### Caller revision R4: continuity governs paid admission, not only consumption (responds to the R3 residual VC3)
R3's continuity proof now runs **before any new paid Forge reservation and again at activation and dispatch**, not only when the drill is consumed.

**Binding state.** The desired `ForgeRealtimeBinding` gains these identifier fields:
- `AvailabilityGeneration` and `HostInstance`: from `ForgeSettings`, recorded at bind;
- `PendingOperationId`: non-null while the binding is **pending-owned**, meaning created by an explicit start not yet consumed.

The frozen per-window attribution becomes an explicit content-free projection, `ForgeWindowAttribution(SessionId, ProgrammeId, OwnerScope, ConfigurationVersion)`. It never copies generation, host or pending fields.

**Continuity check (`RequireBindingContinuity`)** runs inside the same composite transaction as:
- `VoiceWindowReservation.ReserveAsync` (before choosing Forge);
- `RequireDispatchableAsync` (activation and dispatch).

The session passes its held lease and window number (Core-held, like the lease today).

For **any** binding:
- the current availability generation and host instance must equal the recorded ones. An unobserved disable then re-enable, or a restart, fails this; a missed observation can't prove continuity, so it fails.

For a **pending-owned** binding, additionally:
- the pending record with the same `PendingOperationId` exists;
- the latest unrestricted captured turn is still its utterance;
- the current canonical lease matches the recorded fence, session and device;
- the window is the immediate successor of the creating window on that connection;
- age is at most 60 seconds.

For an **active** binding (its pending start already consumed, so a Forge drill exists): continuity across a reconnect on the same host and generation is allowed, because the drill's own canonical write fence (VC2) still governs every effect.

**On failure: an atomic compare-and-delete, never a blind clear.**
- In the same transaction, remove the pending record **and** the binding only if the binding is unchanged since it was read: same `PendingOperationId` (or the same active generation) and the same programme and configuration.
- A newer valid explicit start (a different operation ID) is never cleared by an older invalidation.
- **Reservation** then proceeds as an ordinary, independently authorized global window (the #75 path), or refuses if global admission refuses.
- **Dispatch** refuses with a replaceable code. #76's conditional known-undispatched discard applies: a `Preparing` attempt is released at zero and replaced by a global window, while `Dispatched` or `Uncertain` keeps its maximum and isn't replaced. Labels are never changed.

**Consumption (R3) is unchanged except for one step:** the atomic consume also clears `PendingOperationId`, so the binding becomes active. It still re-runs the continuity proof.

**Availability generation implementation constraint.**
- `ForgeSettings` increments the generation from its `IConfiguration` reload change token whenever the effective `Forge:Enabled` value differs from the last observed value.
- Startup sets a fresh host instance ID.
- For configuration paths with no reload token, the generation can't prove continuity, so pending-owned and active bindings fail closed until a fresh start.
- Tests cover coalesced reloads (disable then enable within one reload) and direct in-memory configuration changes.

**Acceptance fixtures** (in addition to R3's):
- **Stale pending before paid admission:** reconnect, restart, handoff, expired age, newer speech, and disable then re-enable with no reads. No new Forge reservation or attempt from that stale request; the binding and pending record are removed by compare-and-delete; an ordinary window passes normal global admission; a fresh explicit start passes full admission.
- **A Forge candidate prepared before continuity is lost:** dispatch refuses; a `Preparing` attempt is discarded at zero and replaced by a global window; a `Dispatched` or `Uncertain` attempt keeps its maximum and isn't replaced; there's no relabel.
- **A late invalidation of P racing a newer valid start Q:** Q survives.
- **An active Forge drill after a reconnect on the same host and generation:** it continues, with effects fenced by VC2. After a generation change it requires a fresh start.
- **An uninterrupted immediate successor** consumes once; a duplicate replays read-only; ordinary and interview voice stay ordinary; all budget checks stay shared.

### Caller revision R5: the availability generation never certifies an unknown history (responds to the R4 residual)
This replaces R4's "increments … whenever the effective `Forge:Enabled` value differs from the last observed value".

- **Every reload invalidates.** `ForgeSettings` increments its availability generation on **every** configuration reload callback, whatever the resulting value. A disable then re-enable coalesced into one reload therefore changes the generation, and the old pending-owned **and** active bindings fail the before-admission, activation and dispatch continuity checks. Only authority metadata is invalidated; programme configuration and accounting are kept.
- **Supported change paths are observable ones only:**
  - a reloadable configuration source that publishes the root reload token (any reload increments the generation);
  - a process restart (a new host instance).
- **Non-notifying writes fail closed:**
  - **No production writer:** no production code writes `Forge:Enabled` at runtime. An architecture test asserts this; in-memory configuration indexer writes are test-only.
  - **Defence in depth:** `ForgeSettings` also increments the generation whenever any read observes a value different from the previous read. A non-notifying toggle that goes unobserved isn't a supported path; the architecture test keeps it out of production.
- **Implementation realization (from the review):**
  - Compare-and-clear checks against the full current binding identity, including the host-qualified generation.
  - Where the plan promises a persistent invalidation alongside a refusal, the transaction **commits the cleanup and returns a refused outcome**. The caller then raises the refusal outside the transaction, so the removal isn't rolled back.
  - The existing global-refusal rollback and conservative-hold contracts are unchanged.
- **Fixtures:**
  - one coalesced reload after true → false → true invalidates both pending and active bindings at every check;
  - a same-value reload invalidates;
  - the architecture test finds no production writer of `Forge:Enabled`;
  - a read-observed in-memory toggle increments the generation;
  - committed cleanup plus refusal persists the removal;
  - a fresh explicit request after the new snapshot passes normal admission;
  - with no reload, an uninterrupted request consumes once.

## S3 revision: languages as topics (3 December 2026, second revision; design only; for review)
This answers gate S3 and the design review of 3 December 2026 (S3-1 to S3-3). It depends on the persistence design in PR #61 (`PF04_DRILL_PERSISTENCE_DESIGN.md`, as revised on 3 December) and **must not be built before both documents are approved**. Nothing here is built, and language practice stays switched off. Source facts were checked against `development` at `a56f238`.

### Scope
- **French only.** `ForgeDrillCatalog` holds ten authored `fr-FR` items and nothing else. Spanish and English have profiles but no content, so they aren't offered.
- Speaking practice in the existing realtime voice session. No new session type, provider call or transport.

### Canonical mapping
- **A language is not a `LearningDomain` and not a `QuestionBank` topic.** `LearningDomain.French` exists, but `TrainingDrillService.Topics` is built from the bank and doesn't include it. Language practice doesn't use that value and creates no card under it.
- **The topic is a locale.** `ForgeLanguageProfiles` is the single authority for which locales exist. A locale can be practised only if it's a starter profile **and** the catalogue has items for it.
- **The item is a catalogue item.** Its id is derived from the locale and the item key (`ForgeLanguageProfiles.ReviewItemId`), so it never collides with a bank question or a generated question.
- **The programme is the owner's Forge programme.** `forge.voice` is only the division this practice is classified under. `ForgeProgramme` has no division field, and `forge.voice` is a Domain Registry draft template; neither is read at run time.

### The gates, stated exactly (S3-3)
Language practice runs only when **both** hold, and they are the only run-time gates:
1. the operator switch `Forge:LanguagePractice:Enabled` is on (it is off by default);
2. the Forge fences of the caller design above pass: Forge available on a provable host, and the owner's programme current (not paused, deleted or reconfigured), with the frozen attribution and continuity.

**There is no Domain Registry check in any transaction.** "Turning French on" means the owner asking for the switch to be turned on. Activating a French or Spanish domain in the Domain Registry is a different thing, stays out of scope, and isn't needed for this.

**The switch is part of Forge availability.** `ForgeSettings` reads it into the same snapshot as the rest of Forge availability. By revision R5, every configuration reload produces a new availability generation and invalidates proofs made under the old one, so turning the switch off invalidates pending starts and active bindings like any other Forge setting. On top of that, the switch is read from the current snapshot **inside the transaction at all three boundaries**:

| Boundary | With the switch off |
|---|---|
| `ForgePracticeStart.RequestAsync` with a language | Refused; nothing written |
| `ForgePracticeStart.ConsumeAsync` for a pending language start | The pending start is ended and the binding invalidated, committed; no drill is created |
| `ForgeDrillWrites.SubmitAnswerAsync` on a language drill | The drill is ended with a recorded reason, committed; nothing is saved |

Technical Forge practice ignores the switch.

### Start
- `core_practice_start` gains one optional argument, `language`, whose allowed values are exactly the practisable locales (today `fr-FR`).
- It's accepted only together with `forge: true`, never together with `topic`, and **only with the mode `RapidDrill`**. Any other mode with a language is a bad request (400): the other modes are engineering exercises.
- **`ForgePendingStart` gains an optional `Language`** (the locale), omitted from JSON when null and never set together with `Topic`.
- **Replay of a start:** the same capture returns the stored pending start, as today. If the replay's mode, topic or language differs from what was stored, it's a conflict (409) and nothing changes.
- **`ConsumeAsync` creates a language drill from the catalogue, never through `TrainingDrillService.Create`,** which reads the bank. The existing checks in `ConsumeAsync` run first, unchanged (programme currency, private conversation, the idempotent replay and collision rules, no other active practice).

### The drill
- An ordinary `TrainingDrill` with mode `RapidDrill`, the Forge attribution as today, and the optional `Language` binding defined in PR #61 (locale, catalogue version, profiles version).
- **Exactly three steps**, or all of the locale's items if it has fewer than three. Each step is a catalogue item, pinned by id and version.
- **Item choice is deterministic and has no schedule:** the locale's items ordered by the number of that owner's **live** practice turns for the item (tombstoned turns, where `DeletedAt` is set, don't count), then by item key. The first three are taken. No due dates and no review cards.

### A drill never outlives its content (S3-3)
The earlier text said a drill in progress keeps its items across a catalogue change. That was wrong, and it contradicted PR #61. The rule is:
- The catalogue and profiles are code. Changing either means a new build and a host restart, which changes the availability host. By R5, continuity then fails closed for every active Forge binding, language or not, and a fresh start is needed.
- Independently, PR #61's content check at each answer and on resume ends a language drill with `language_content_changed` if its recorded versions or its step item no longer match the running code.
- **Saved turns are different:** they stay readable, exportable and deletable unchanged across every upgrade, because the stored-row check in PR #61 is structural only.

### Tool results (S3-2)
None of these calls `QuestionBank`. A language drill's material is looked up in `ForgeDrillCatalog` by the drill's locale and the step's item id and version. Today `core_practice_answer` calls `QuestionBank.Get` on the saved attempt for every Forge drill, which would fail for a catalogue item; the language branch replaces that lookup.

| Tool | Language result |
|---|---|
| `core_practice_start`, pending | The existing pending result, plus `Language` (the locale) |
| `core_practice_start`, consumed, and `core_practice_current` | `DrillId`, `Language`, `Step` and `Steps`, `InstructionLocale`, `Instruction`, `AcceptedRegions`, `Outcome: "practice_only"`. **No model answer and no hints before the learner has answered** |
| `core_practice_answer` | `AnswerId`, `CapturedAnswer`, `ModelAnswer`, `Hints`, `AcceptedRegions`, `Outcome: "practice_only"`, the progress, the next step's instruction if there is one, and the fixed line "Authored model answer only. No score, and no judgement of pronunciation or accent." |
| `core_practice_stop` | Unchanged |

The voice may say the instruction, and after an answer the model answer and hints. It's told not to score the answer, not to judge the accent, and not to invent other corrections. A capture with no text isn't saved, and the voice asks again.

### Versions
Each drill and each saved turn records the locale, the item key and version, the catalogue version and the profiles version. A later catalogue version never changes a saved turn.

### Quality evidence
- **There is none, and the design doesn't pretend otherwise.** A realtime transcript is the provider's text for what was said. It isn't evidence of pronunciation, fluency or correctness.
- Every saved turn has the outcome `practice_only`. No score, no pass or fail, and no assessment is stored. `ForgeTurnQuality` already reports pronunciation as not assessable, and nothing here changes that.
- What the voice says about an answer is conversation. It isn't stored as an assessment.

### Accents
- The captured text is stored exactly as captured, including accented characters. It isn't normalised, transliterated or corrected.
- A profile's accepted regions are given to the voice as variants that aren't errors.
- **Open question for the reviewer:** whether the realtime session's transcription language hint should be set from the profile for the length of the drill. I haven't examined what changing it mid-session does, so this design doesn't change it.

### No baseline, no review schedule, no interview statistics
These follow from the rules table in PR #61: a practice turn creates no card, baseline or review; it's excluded from every projection, the dashboard, weak domains, practice days and the coaching summary; and it can't be assessed or corrected.

### Cost
No new paid path. The turn happens inside a realtime window that the Forge attribution rules above have already admitted and reserved. No cap is raised.

### Not in this slice
- Spanish and English content.
- Scoring, pronunciation assessment and review scheduling.
- A way for the owner to choose the correction timing. Every profile uses its default.
- Any Domain Registry change.
- Turning the switch on. That is the owner's.

### Tests required before the language slice is built
- `language` is refused without `forge: true`, with `topic`, with any mode but `RapidDrill`, for a locale with no content, and with the switch off, each with nothing written.
- A start replay with a different mode, topic or language is a conflict.
- **The switch turned off between start and consume, and between consume and an answer:** the pending start or the drill is ended, committed, and nothing else is written. A configuration reload that leaves the switch on still invalidates by R5.
- Each Forge fence refuses a language start, consume and answer, with nothing written.
- `ConsumeAsync` builds a language drill of exactly three catalogue items of that locale, pinned by version, in the deterministic order, and tombstoned turns don't affect the order. `TrainingDrillService.Create` and `QuestionBank` are never reached.
- `core_practice_start`, `core_practice_current` and `core_practice_answer` return the shapes above for a language drill without touching `QuestionBank`, and the model answer never appears before an answer.
- A drill doesn't continue after a host restart, and ends with `language_content_changed` when its versions or item no longer match.
- A saved turn has the recorded versions and the captured text unchanged, including accented characters, and still loads after its item's version changes.
- An empty capture saves nothing.
- Every test listed in PR #61.
- Technical practice (`topic`) behaves exactly as before, with the switch on and off.

### Questions for the owner (when both designs are approved)
1. Turn French speaking practice on?
2. Ten French items is a very small set. Should more be written before it's turned on?
