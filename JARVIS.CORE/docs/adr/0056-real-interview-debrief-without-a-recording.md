# ADR 0056: Real-interview debrief without a recording

Status: **proposed, revision 2** (master requirements §9.4). Not built. Each implementation slice needs its own exact-source review. R2 answers design review E56-1 (one private interview source identity, mapped into every existing guard) and E56-2 (stable question identity and versions, and deletion that covers the canonical copies).

## Context
- **The owner asked on 4 December 2026 to build every remaining area,** including interview debriefs.
- **Master requirements §9.4:** right after an interview the owner says "Jarvis, interview just finished", and JARVIS should:
  1. ask for the company and role;
  2. capture the questions while memory is fresh;
  3. let the owner reconstruct rough answers;
  4. compare them with the Story Bank and technical knowledge;
  5. identify weak or generic answers;
  6. generate future drills;
  7. store the interview in the performance history.

  A permitted recording can be imported to the interview recorder.
- **What exists:**
  - **Recorded interviews** (ADRs 0019–0021): import, transcription, private practice and recap. Owner-approved weak-question cards use the existing learning records with private source references, are excluded from general context, and are deleted with their source (`RecordedPracticePrivacy.Purge` and `PurgeSession`).
  - **The coaching exercise "interview-debrief"** runs as a voice coaching scenario. Its answers are canonical captured turns (`VoiceCoaching`, `CoachingScenarioDebrief`). It doesn't produce a structured record or drills.
  - **The Story Bank** (`Story`, with `CvClaims`), and **CV-defence** exercises.
- **Today, privacy is keyed on `SourceRecordingId`.** A session is private when a `VoiceCoaching` has one, and a card is private when it has one. A remembered interview has no recording, so it would get none of those protections unless the identity is widened (E56-1).
- **The gap:** with no recording, nothing ties a remembered interview into a record with questions, answers, weak spots and drills.

## Decision (proposed)

### 1. An interview record with stable, versioned questions
- **`InterviewRecord`**, owner data, holds:
  - id, request id (idempotent), company, role, date, stage (screen, technical, system design, behavioural, final or other), an optional note (at most 2,000 characters);
  - company and role at most 120 characters each;
  - an optional owner-set outcome (offer, rejection or unknown; default unknown);
  - created and updated, a revision, and soft deletion.
- **Questions:** at most 30 per record. Each is an `InterviewQuestion` with:
  - **a stable id, never reused,** and a **content version** that starts at 1;
  - an order position, which can change without changing the version (a reorder is harmless);
  - the question text (at most 1,200 characters);
  - an optional reconstructed answer: a reference to a captured canonical voice turn (by id), or typed text (at most 4,000 characters), never both;
  - optional links to Story Bank stories and CV claims (owner-confirmed only);
  - weak flags (§3) and an optional drill decision (§4);
  - soft deletion.
- **What changes a question's version:** its text or its answer. A changed question has a new version, and nothing bound to the old version is silently rebound (§4, §5).
- **Storage:**
  - PostgreSQL tables (record and question rows, with a migration, export and erase), and in memory under the existing boundary;
  - at most 500 records per owner.

### 1a. One private interview source identity (E56-1)
- **`PrivateInterviewSource`** is the single typed identity for private interview material: either `Recording(id)` (the existing ADR 0019–0021 source, unchanged) or `Remembered(recordId)`.
- **Additive fields:**
  - `VoiceCoaching.InterviewRecordId?`;
  - `LearningItem.InterviewRecordId?`, `InterviewQuestionId?` and `InterviewQuestionVersion?`.

  `SourceRecordingId` keeps its meaning and values; nothing puts a record id into it, and nothing invents a recording.
- **One classifier, used by every current guard.** `RecordedPracticePrivacy` gains `PrivateCard(LearningItem)` (true for a recording source **or** a record source), and its `PrivateSession(state, session)` becomes true for a `VoiceCoaching` with either. These call sites move to the classifier. The rule itself is unchanged; it only also recognises the new source:

  | Current guard | File |
  |---|---|
  | General voice tools refused in a private session | `Jarvis.Api/Voice/CoreVoiceTools.cs:211` |
  | Context memory leaves out private-session turns | `Intelligence/ContextMemory.cs:59` |
  | Context selector leaves out private cards | `Intelligence/ContextSelector.cs:47` |
  | Agent source eligibility for learning items and voice turns | `Workflows/AgentRuntime.cs:218, 221` |
  | The practice planner leaves out private cards | `Workflows/PracticePlanProcessor.cs:12` |
  | Ordinary voice recall leaves out private cards | `Runtime/VoiceRecallService.cs:39` |
  | Forge drills, practice start and realtime admission refused in a private session | `Forge/ForgeDrillWrites.cs:74`, `Forge/ForgePracticeStart.cs:81, 229`, `Forge/ForgeRealtimeAdmission.cs:150` |
  | Generated practice refused in a private session | `Training/GeneratedPracticeAuthority.cs:17` |
  | The privacy status's private-practice count | `Runtime/DataPrivacy.cs:107` |

  Each implementation slice re-greps for `SourceRecordingId` and `PrivateSession` before exposure. A new guard added later must use the classifier.
- **Cards are opaque references with neutral text.** A remembered-interview card's visible text is a fixed generic string ("A question from a real interview"). It carries no company, role, question or answer. Those resolve only in the owner's private interview view, as ADR 0021 resolves its source page.
- **Capture runs in a dedicated private session,** not in the owner's ordinary conversation. `core_interview_debrief` creates a new generic session, bound by `VoiceCoaching.InterviewRecordId`. So unrelated conversation is never exposed with the interview, and is never erased with it.
- **Consent and budgets are the existing rules.** Deterministic capture and comparison need no model. Voice capture is still realtime voice, so it uses the configured provider, the existing voice consent, the audio lease and the global budgets, and the ADR does not claim that cloud voice transmits nothing.
  - **Replaying private material into voice:** reading stored questions or answers back aloud needs the ADR 0021 private-practice consent (`RecordedCloudConsentAt`), given for this source and its current revision. Creating a record doesn't imply that consent.
- **No second permission, privacy, card, memory or scheduler service.** The existing owner and unlocked checks, the tool allowlist and private-source processing are extended.

### 2. Capturing it, by voice or on screen
- **Voice:** `core_interview_debrief`, used only when the owner says the interview finished:
  - it creates the record and its dedicated private session (§1a);
  - it starts the existing "interview-debrief" coaching scenario there;
  - it asks for the company and role if unknown;
  - it asks "What was the first question you remember?", and records each question, and the answer the owner reconstructs, as canonical captured turns referenced by id (typed, generated or restricted answers are refused on the voice path, as ADR 0021);
  - "That's all" ends the capture.
- **Each capture write is bound** to the record id, its revision and the privacy epoch. A capture that arrives after the record or question was deleted, or after erase, is refused (the retired-session fence in §4a).
- **Screen:** the same record can be created and edited on the browser's interview page, with typed text.
- **No model is needed to capture anything.**

### 3. Comparison and weak spots, deterministic first
For each answered question, the record shows:
- **linked stories and claims:** the owner picks them, and Core suggests candidates by word overlap, shown as suggestions only; a suggestion never becomes a link on its own, and a confirmed link is bound to the story's current version;
- **the existing text heuristics** (`CoachingAnalysis`), each labelled as a text heuristic;
- **weak flags:** the owner can mark "weak" or "generic", and Core pre-marks a question when its answer has no first-person ownership, no specific detail, or no linked story. Pre-marks are labelled observations, not a judgement of correctness, and the owner confirms or clears them.
- **AI comparison is deliberately off,** as ADR 0021 left the optional AI debrief off.
- **Not delivered here: technical-answer verification.** §9.4's "compare with technical knowledge" needs factual checking that word overlap can't give. It stays an explicit later item, so §9.4 is not claimed complete.

### 4. Drills from weak questions
- **For each question the owner approves,** Core creates a private weak-question card through ADR 0021's mechanism:
  - the existing learning records, with `InterviewRecordId`, `InterviewQuestionId` and the **approved `InterviewQuestionVersion`**;
  - the neutral visible text (§1a);
  - excluded from every general reader by the classifier;
  - due through the existing scheduler.
- **Version binding:** approval, private practice, story and claim evidence, and replay check the current record revision and question version, under the owner, revision and epoch rules.
  - When a question's text or answer changes, its existing card is **retired** (its review history is removed as in §4a) and nothing is rebound to the new text.
  - The owner can approve the new version as a new card.
  - A reorder changes nothing.
- **If the answer had no linked story,** the card's private practice prompt suggests adding one.

### 4a. Deletion covers every copy (E56-2)
`RecordedPracticePrivacy.Purge` is extended with a remembered-source root, reusing `PurgeSession` and the composite session redaction (no new purge engine). It runs in the same transaction pattern:
- **Deleting a question:**
  - its cards and their baselines, reviews, recalls, creation receipts and attempts are removed or retired;
  - agent sources are invalidated;
  - the canonical voice turns referenced by its answer are removed.

  Other questions, and the rest of the session, are untouched.
- **Deleting a record:** every question as above, then `PurgeSession` on each of its dedicated private sessions:
  - voice turns, coaching attempts, tools, provider results, voice authorities and leases, and reasoning;
  - the session marked retired;
  - the session redacted: messages, summaries, checkpoints and handoff.
- **Fences:** a retired session refuses later capture. A stale read, write, publish or replay against a deleted record or question, or after erase or reopen, is refused.
- **Erase** removes records and questions with everything else.
- **A linked recording keeps its own ADR 0019–0021 source and deletion.** Deleting the record unlinks it and does not delete the recording or its transcript. No transcript is copied into the record.

### 5. Performance history
- **`GET /api/interviews`** lists records by date, paged (at most 50 per page), with counts of questions, answered questions, weak questions and drills made, and the stage.
- **Each record links** to its cards' review progress, shown as "n of m recalled", never as a percentage.
- **No invented outcome:** an outcome is set only by the owner, and is unknown otherwise.
- **The existing interview programme stays available outside Forge.**

### 6. Recording
If a permitted recording exists, the existing import (ADR 0019) is used. The record can link to that recording's id. Its source and deletion stay as ADR 0021 (§4a).

## Slices
Nothing is exposed (no route, tool or browser page that creates or shows a record) before slice 2 lands.
1. **Core:** storage for records and questions (stable ids, versions, caps, idempotency, revisions), the migration, export and erase. No routes yet.
2. **Core:** the classifier (§1a), moving every guard in the table to it, and the remembered-source purge (§4a), with the leak and deletion tests below.
3. **Core:** routes, and the deterministic comparison (links, suggestions, heuristics, pre-marks).
4. **Core:** drills through the private cards, with version binding.
5. **Voice:** `core_interview_debrief` in a dedicated private session.
6. **Browser:** the interview page and the history list.

## Required tests (fixtures; no paid call)
- **Records and questions:**
  - create and edit with revisions, idempotent per request id, and the caps;
  - a reorder keeps the ids and versions;
  - a text or answer change bumps the version;
  - deleted ids are never reused.
- **Never leaked:** a remembered record with distinctive company, question and answer sentinels, canonical turns and an approved card, with no recording present. Every guard in the §1a table must leave out the source and all its copies:
  - general memory reads and creation;
  - the context selector;
  - agent source eligibility and planning;
  - ordinary recall;
  - unrelated voice tools in the private session.

  Card storage holds only the neutral text and the identity. The authorised private view still works.
- **Unchanged:** the existing recording-backed private tests and ordinary coaching tests still pass.
- **Version binding:** a changed question can't reuse an old approval or evidence; the old card is retired.
- **Deletion:** sentinels are placed in canonical turns, coaching answers, messages, summaries, checkpoints, handoff, tool results, receipts, baselines and reviews.
  - Deleting one question removes its copies, and only its copies.
  - Deleting the record removes all of them; unrelated conversations remain.
  - A delayed capture, publish or replay after deletion, erase or reopen is refused.
  - A linked recording survives the record's deletion.
- **Memory and PostgreSQL,** with two-host and in-flight ordering tests, are implementation gates.

## Consequences
- **The most common case is covered:** a remembered interview with no recording becomes practice, under the same private-source rules as recorded interviews, through one identity rather than a parallel one.
- **Nothing is sent to a model** for capture or comparison. Voice capture uses realtime voice under the existing consent and budgets.
- **PR #200** (the pre-mark helper) is reviewed on its own source, and is not exposed before slice 2.
