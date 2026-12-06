# ADR 0052: Exam mode and assisted attempts

Status: **built** (6 December 2026 status update). The design was approved and merged in #188; the implementation was merged in reviewed slices: #201, #202, #206, #211, #223. Not deployed. Design history: **proposed, revision 2** (Engineering Lab Phase 2, V12-04). R2 answers design review E52-1 (withholding scope) and E52-2 (canonical mastery evidence).

## Context
- **The owner asked on 4 December 2026 to build every remaining area** ("Build all no stopping till it finishes").
- **The addendum (§17, §19) requires:**
  - an **Examine** mode with no hints or solutions until submission;
  - "Switching from an exam to assisted mode permanently marks that attempt assisted";
  - independent mastery kept separate from assisted mastery;
  - exam mode freezes the question version and **hides answer and hints server-side until submission, with no leakage through client payloads or tutor context.**
- **V12-04 asks for:**
  - the exam answer absent from the payload;
  - the assisted switch flagged and never cleared;
  - "predict the next worked-example step before reveal" (deferred, §7).
- **What exists today:**
  - **`TrainingDrill`:** steps of `TrainingDrillStep(…, QuestionId, QuestionVersion, Title, Prompt, Reference, SourceUrl, …)`, where `Reference` is the model answer. `TrainingAttempt` pins `QuestionId` and `QuestionVersion`.
  - **Surfaces that return a reference or follow-ups:**
    - drill start, get, list and cancel (`TrainingEndpoints.cs:15–18`, `TrainingDrillService.View`), which return stored steps verbatim;
    - `GET /questions` (the whole bank);
    - `GET /learning` (card answers);
    - voice practice tools (`CoreVoiceTools`, `VoicePracticeService`), which find the session's active drill and can resume or answer it;
    - `AiCoach`, which runs only on a saved attempt.
  - **The mastery fold:** `TrainingProjection.ProjectEvents` folds every qualifying assessed attempt into the card's `MasteryScore`, `StrongStreak`, `Stability` and `DueAt`. The dashboard's weak-domain means (`TrainingHandlers.cs:49–59`) are computed **from those cards**. Practice turns are already excluded from that fold (`a.Practice is null`, PF-04).
  - **Version check:** `TrainingService.Prepare` refuses a submission whose `QuestionVersion` isn't the bank's current one.

## Decision (proposed)

### 1. An exam is a drill started in exam mode
- **The flag:** `StartTrainingDrillRequest` gains an optional `Exam` flag, omitted when false.
  - It is part of the start request's identity: a replay with a different flag is a 409.
  - Legacy fingerprints are unchanged because the flag is omitted when false.
- **The drill:** it records `Exam = new TrainingDrillExam(StartedAt, ClosedSteps, AssistedSteps)`, omitted when null.
- **Questions frozen at creation:**
  - **Authored questions only.** Generated and language drills refuse exam mode (400) with no write.
  - **Screen only.** The voice tools refuse to start, resume, answer or read an exam drill (409, "This exam is on the screen"), and nothing is written. Their responses still pass through §2.
- **Catalogue change during an exam:** the step keeps its pinned version, and a submission whose version is no longer current is refused (409, as today). It is never silently repinned. The owner can cancel the exam (§2).

### 2. Withholding: one owner-scoped rule, by question and version (E52-1)
- **Open step:** a step of an exam drill is **open** when:
  - the drill isn't cancelled or finished;
  - the step's index isn't in `ClosedSteps`;
  - it isn't in `AssistedSteps`.
- **`ClosedSteps` is monotonic.** A step joins it when its attempt is saved, whether answered or skipped, or when the drill is cancelled (all remaining steps). Nothing removes it:
  - deleting a submitted attempt doesn't reopen the step, because the reference may already have been shown;
  - cancelling never creates an attempt.
- **The withheld set** is the set of `(QuestionId, QuestionVersion)` with at least one open exam step. `ExamPolicy.Withheld(state)` computes it from the same runtime state read that builds the response, so the answer and the withholding come from one coherent read.
- **One projection on every egress.** `ExamPolicy.Project` removes `Reference`, follow-ups and card answers for **every item whose `(QuestionId, Version)` is in the withheld set**, whatever drill or route it comes from:
  - every drill view (start, get, list, cancel, resume, and request replays), for **exam and ordinary drills alike, old or new**;
  - `GET /questions`;
  - `GET /learning` (the card for that question shows the prompt only);
  - every voice result.

  A projected item carries `Withheld = true`, omitted otherwise.
- **Replays:** idempotent request replays return the **current** projection, never stored response bytes, so a replay can't re-expose a withheld answer.
- **Overlapping exams:** starting an exam whose question and version is already in an open exam step is refused (409), with no write. At most one open exam step per question and version, so there's no ambiguity about when it lifts.
- **Lifting:** withholding of a question lifts exactly when its last open step closes: a submit, a skip, a cancel or a reveal. No permanent bank or card lock can arise, because cancel closes every open step.
- **Legacy control:** with no open exam step, every response is byte-identical to today's.
- **Scope:** this is a forward server-egress guarantee. It doesn't claim to erase what the owner saw before starting an exam, and it doesn't change privacy export or erasure.

### 3. Assisted, permanently, inside the canonical projection (E52-2)
- **Reveal:** `POST /api/training/drills/{id}/steps/{index}/reveal`, with `{ requestId, expectedRevision }`.
  - The request id is bound to the drill, step, input and revision; a replay with different input is a 409.
  - It checks the current epoch and retention authority, so a stale receipt can't restore erased content or clear assistance.
  - It adds the step to `AssistedSteps` and `ClosedSteps`, and returns that step's reference.
- **The attempt is marked:** an attempt for an assisted step gets `Assisted = true`, omitted when null.
  - Submitted after the reveal: it is saved marked.
  - Revealed after it was saved: the reveal marks it in the same transaction.
- **One canonical rule in the existing fold:**
  - `TrainingProjection.ProjectEvents` excludes `Assisted == true` attempts, exactly as it already excludes practice turns. An assisted score never changes `MasteryScore`, `StrongStreak`, `Stability` or `DueAt`.
  - Ordinary scheduling continues from reviews and unassisted attempts.
  - When a reveal marks an already-assessed attempt, the reveal calls `TrainingProjection.Rebuild` for that question in the same transaction, so derived values are recomputed deterministically.
- **Ordering and races:** reveal, submit and assessment all run as existing canonical writes under the drill's revision (`expectedRevision`), in one runtime-store transaction. On PostgreSQL, two hosts serialise on the row version.
  - If submit commits first, the reveal then marks the attempt and rebuilds.
  - If the reveal commits first, the submit saves the attempt already marked.
  - Either order gives the same final card.
- **Assistance never clears:**
  - corrections and self-assessments keep `Assisted`;
  - re-submission is refused for a closed step;
  - cancel doesn't touch it;
  - erasure deletes the attempt with everything else, and there is no route that takes `Assisted` as input.
- **Labels and counts, from the same data the cards use:**
  - attempts carry a provenance: `exam` (unassisted exam attempt), `assisted` or `ordinary` (every non-exam and legacy attempt);
  - **legacy attempts are `ordinary`, never relabelled as independent;**
  - the dashboard shows counts per provenance;
  - weak-domain means keep coming from the cards, which now exclude assisted evidence, so the counts, the card evidence and the means follow one policy;
  - a card shows "n assisted attempts not counted".

### 4. Confidence
An optional `Confidence` (1–5) on submission is stored with the attempt, omitted when null, and shown beside the assessed score as calibration evidence. Nothing is derived from it.

### 5. Browser
- "Start as exam".
- "Answer hidden until you submit" on withheld items, in any drill.
- **Reveal (marks this attempt assisted)**, with a confirmation.
- Provenance badges.
- "n assisted attempts not counted" on cards.

### 6. Slices
1. **Core:** `Exam` start flag (refusals, identity), `TrainingDrillExam`, `ClosedSteps`, cancel, `ExamPolicy.Withheld` and `Project` on every egress listed in §2, the overlap refusal, voice refusals, replay projection, and the version-change refusal.
2. **Core:** reveal (binding, epoch), `AssistedSteps`, `TrainingAttempt.Assisted`, the fold exclusion and rebuild on reveal, and the race tests.
3. **Core:** provenance counts on the dashboard and summaries; `Confidence`.
4. **Browser.**

### 7. Not in this ADR
- **"Predict the next worked-example step before reveal"** (V12-04, kept traceable): it needs worked examples, which belong with Teach-mode lessons in a later ADR.
- **Other modes,** and generated or Lab questions in exams.

## Required tests (fixtures; no paid call)
- **Byte-level absence:**
  - with exam A open on question Q, version v, the serialised responses of A, of a **pre-existing ordinary drill B containing Q, v**, and of a **new ordinary drill C started on Q** contain no reference, follow-up or card answer for Q;
  - this covers start, get, list, cancel, resume, request replay, `/questions`, `/learning` and voice results.
- **Overlap:** a second exam on Q, v is refused with no write.
- **Lifecycle:**
  - submit, skip, cancel and reveal each close the step, and withholding lifts after the last one;
  - deleting a submitted attempt doesn't reopen the step;
  - cancel creates no attempt;
  - no state leaves a permanent lock.
- **Voice:** start, resume, answer and read of an exam drill are refused with no write.
- **Version change:** a submission on an old version is refused, never repinned.
- **Assisted fold:**
  - an assisted high score leaves `MasteryScore`, `StrongStreak` and `DueAt` exactly as without it;
  - revealing after assessment rebuilds the card to that state;
  - correction, self-assessment, cancel, delete, re-submit and replay keep the distinction with no duplicate evidence.
- **Races:** reveal before submit and submit before reveal give the same card; two hosts on PostgreSQL give one consistent result.
- **Legacy:** with no exam, every drill, attempt, card, dashboard and request serialises byte-identically to today; legacy attempts count as `ordinary`.

## Consequences
- **One rule, keyed by question and version, decides withholding everywhere.**
- **One fold decides mastery,** with assisted evidence excluded the same way practice turns already are.
- **No new store, ledger or engine:** the additions are fields on existing drill and attempt documents.

## Decisions taken here (the owner may override)
- **Reveal is allowed in an exam** and permanently marks assisted.
- **Exam is screen-only,** and voice refuses exam drills.
- **Overlapping exams on the same question are refused,** rather than withheld until all close.
- **Assisted evidence doesn't move the schedule:** the card returns as if the assisted attempt hadn't happened.
