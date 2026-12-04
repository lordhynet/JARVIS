# ADR 0052: Exam mode and assisted attempts

Status: **proposed** (Engineering Lab Phase 2, V12-04). Not built. Each implementation slice needs its own exact-source review.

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
  - "predict the next worked-example step before reveal".
- **What exists today:**
  - **`TrainingDrill`:** steps of `TrainingDrillStep(Index, QuestionId, QuestionVersion, Title, Prompt, Reference, SourceUrl, CodeSnippet, …)`. `Reference` is the model answer, and every route returning a drill view carries it. `TrainingAttempt` already pins `QuestionId` and `QuestionVersion`.
  - **Surfaces that expose a reference or hints:**
    - `GET /api/training/drills/{id}` and `GET /api/training/sessions/{id}/drills` (the drill view);
    - `GET /api/training/questions` (the whole authored bank, with references);
    - `GET /api/training/learning`, whose cards carry the answer, created after an attempt;
    - the voice practice tools (`core_practice_*` in `CoreVoiceTools` and `VoicePracticeService`), which return the reference after an answer;
    - the AI assessment (`AiCoach`), which uses the reference only after submission;
    - the follow-ups in `TrainingQuestion.FollowUps`.
  - **No worked examples exist yet,** so "predict the next step" has nothing to attach to (§6).

## Decision (proposed)

### 1. An exam is a drill started in exam mode
- **The request:** `StartTrainingDrillRequest` gains an optional `Exam` flag, omitted when false. Legacy requests, drills and replays keep their exact JSON shape, as `Topic` did.
- **The drill:** it records `Exam = new TrainingDrillExam(StartedAt)`, also omitted when null, so every other drill keeps its exact shape.
- **Frozen questions:** an exam drill's steps are frozen at creation. Each step already pins `QuestionId` and `QuestionVersion`, and an exam never regenerates or swaps a step.
- **Authored questions only, in this ADR.** Generated (AI) drills and language practice can't start in exam mode (400), because their questions are made during the drill. Lab cards aren't drill steps.
- **Screen only.** Voice can't start an exam: `core_practice_start` has no exam argument. A voice tool asked about an open exam drill gets the withheld view (§2), so no tutor sees the answer.

### 2. Withheld until submission, server-side
- **Open step:** a step of an exam drill is open until its attempt is saved (`POST /attempts` with that `DrillId` and `StepIndex`), or until it's revealed (§3).
- **One projection, `ExamView.Withhold(drill, attempts)`, used by every route that returns a drill.** For each open step it returns `Reference = ""`, and adds `Withheld = true` (omitted when false) so a client can say why.
- **Every other surface that could leak, while any step is open:**
  - `GET /questions` returns that question with `Reference` and `FollowUps` emptied (`Withheld = true`);
  - `GET /learning` leaves out the card for that question;
  - the voice tools (`core_practice_*`, review and recall) get the withheld projection, and refuse to read the reference or follow-ups of an open exam step;
  - the AI assessment runs only on a saved attempt, so it is after submission by construction; a test pins that.
- **A test enumerates the surfaces:** it calls each one with an open exam step and asserts that the reference text, the follow-ups and the card answer appear nowhere in the serialised response. A guard test fails if a new endpoint returns `TrainingDrillView` without going through `ExamView`.
- **Once submitted:** after the step's attempt is saved, the step is shown in full, as today. A correction or self-assessment afterwards is ordinary.

### 3. Assisted, permanently
- **Reveal:** `POST /api/training/drills/{id}/steps/{index}/reveal`, with `{ requestId, expectedRevision }`, reveals one open step's reference and follow-ups and marks that step **assisted**.
  - It is idempotent per request id; a replay returns the same result.
  - The drill records `Exam.AssistedSteps`, a set of step indexes that is only ever added to.
- **The attempt is marked too:** an attempt saved for an assisted step gets `Assisted = true` on `TrainingAttempt`, omitted when null.
  - If the reveal comes after the attempt was saved, the attempt is marked at the reveal.
  - **Nothing clears it:** not a correction, a self-assessment, a replay, a re-submission or a drill cancel. No route takes `Assisted` as input; Core sets it.
  - Erasure deletes the attempt as today; it doesn't produce an unassisted copy.
- **Independent versus assisted** (the separation the addendum requires):
  - the dashboard's `WeakDomains` and `TrainingAttemptSummary` gain an `Independent` count and flag;
  - weak-domain means are computed on unassisted exam attempts and on ordinary attempts, as today;
  - assisted attempts are shown, but counted separately and labelled "assisted";
  - no percentage is invented, and the sample size stays visible.

### 4. Timing and confidence
- **Already recorded:** each attempt records `SubmittedAt`, and the drill records `StartedAt`.
- **New:** an optional `Confidence` (1–5, owner-entered before submitting) is added to `SubmitTrainingAnswerRequest` and the attempt, omitted when null. It is shown next to the assessed score, which is calibration evidence. No new score is derived from it.

### 5. Browser and phone
- **Browser,** a separate slice:
  - "Start as exam" on the drill screen;
  - an open step shows "Answer hidden until you submit";
  - a **Reveal (marks this attempt assisted)** button asks for confirmation first;
  - assisted attempts carry a badge.
- **Phone:** out of this ADR. The phone has no drill screen.

### 6. Not in this ADR
- **"Predict the next worked-example step before reveal":** there are no worked examples yet. It belongs with the Teach mode lessons, and is a later ADR.
- **The other modes** (Teach, Guide, Challenge, Review) and their own hint ladders.
- **Generated or Lab questions in exam mode:** they need a frozen, validated version first (§19's lifecycle).

## Slices
1. **Core:** `Exam` start flag, `TrainingDrillExam`, `ExamView.Withhold` on the drill routes, the `/questions` and `/learning` redaction, the voice-tool redaction, and the surface-enumeration and guard tests.
2. **Core:** the reveal route, `AssistedSteps`, `TrainingAttempt.Assisted`, and its never-clears tests (correction, self-assessment, replay, cancel, re-submit).
3. **Core:** the `Independent` counts on the dashboard and summaries, and `Confidence` on submission.
4. **Browser:** the exam start, withheld display, reveal confirmation and assisted badge, packaged by `sync-frontend.ps1`.

## Required tests (fixtures; no paid call)
- **Absent from payloads:** with an open exam step, none of the drill routes, `/questions`, `/learning` or the voice tools' JSON contains the step's reference, follow-ups or card answer. The comparison is made on the serialised bytes, not on a property.
- **Guard:** every endpoint returning a `TrainingDrillView` or `TrainingQuestion` goes through `ExamView` (a reflection or source test).
- **Shown after submission:** the reference appears once the step's attempt is saved.
- **Assisted is sticky:** reveal marks the step and the attempt; the mark survives correction, self-assessment, replay, re-submission and cancel; there's no input that clears it.
- **Exam refusals:** a generated drill, a language drill and a voice start of an exam are refused, and nothing is created.
- **Independent counts:** they exclude assisted attempts, and the dashboard shows both counts.
- **Legacy unchanged:** drills, attempts and requests without the new fields serialise byte-identically to today.

## Consequences
- **No new store or table.** The fields are additive JSON on the existing drill and attempt documents, and are omitted when unused.
- **One projection decides withholding.** It is the single place to extend when a new surface appears.

## Decisions taken here (the owner may override)
- **Reveal is allowed in an exam,** and permanently marks the attempt assisted. The addendum describes it as a switch, not a ban.
- **Exam is screen-only.** Voice can't start one or read an open step.
- **`/questions` and `/learning` withhold only the questions in an open exam step,** not the whole bank.
