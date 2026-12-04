# ADR 0056: Real-interview debrief without a recording

Status: **proposed** (master requirements §9.4). Not built. Each implementation slice needs its own exact-source review.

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
  - **Recorded interviews** (ADRs 0019–0021): import, transcription, private practice and recap. Owner-approved weak-question cards use the existing learning records with private source references, are excluded from general context, and are deleted with their source.
  - **The coaching exercise "interview-debrief"** ("Record the questions you remember, what you said, where you hesitated…") runs as a voice coaching scenario. Its answers are canonical captured turns (`VoiceCoaching`, `CoachingScenarioDebrief`). It doesn't produce a structured interview record or drills.
  - **The Story Bank** (`Story`, with `CvClaims`), and **CV-defence** exercises.
- **The gap:** with no recording, nothing ties a remembered interview into a record with questions, answers, weak spots and drills.

## Decision (proposed)

### 1. An interview record
- **`InterviewRecord`**, owner data, holds:
  - id, request id (idempotent), company, role, date, stage (screen, technical, system design, behavioural, final or other), and an optional note;
  - created and updated, a revision, and soft deletion.
- **Questions:** the record holds remembered questions (at most 30). Each has:
  - the question text as the owner said or typed it (at most 1,200 characters);
  - an optional reconstructed answer: a captured canonical voice turn id, or typed text;
  - optional links to Story Bank stories and CV claims;
  - **weak flags** (§3);
  - an optional "make a drill" decision (§4).
- **Storage:**
  - PostgreSQL tables (migration, export, erase), and in memory under the existing boundary;
  - at most 500 records;
  - excluded from general memory, agent context and the context selector, like ADR 0021's imports. It is private interview material.

### 2. Capturing it, by voice or on screen
- **Voice:** a `core_interview_debrief` tool, used only when the owner says the interview finished:
  - it starts the existing "interview-debrief" coaching scenario, bound to a new record;
  - it asks for the company and role if unknown;
  - then asks "What was the first question you remember?", and records each question and the answer the owner reconstructs as canonical captured turns, the same rule as ADR 0021 (typed, generated or restricted answers are refused on the voice path);
  - "That's all" ends the capture.
- **Screen:** the same record can be created and edited on the browser's interview page, with typed text.
- **No model is needed to capture anything.**

### 3. Comparison and weak spots, deterministic first
For each answered question, the record shows:
- **linked stories and claims:** the owner picks them, and Core suggests candidates by word overlap with story titles and claims, shown as suggestions only;
- **the existing text heuristics** (`CoachingAnalysis`: length, filler candidates, first-person ownership words, specificity markers such as numbers and named systems), each labelled as a text heuristic;
- **weak flags:**
  - the owner can mark "weak" or "generic";
  - Core pre-marks a question when its answer has no first-person ownership, no specific detail, or no linked story.

  The pre-marks are suggestions, and the owner confirms or clears them.
- **AI comparison is deliberately off,** as ADR 0021 left the optional AI debrief off. Adding one later goes through the shared paid path, with its own decision.

### 4. Drills from weak questions
- **For each question the owner approves,** Core creates a private weak-question card, using ADR 0021's mechanism unchanged:
  - the existing learning records;
  - the generic visible text "A question from your interview with <company>";
  - the private reference to the record and question;
  - excluded from general context, agent plans and the practice planner;
  - due through the existing scheduler.
- **If the answer had no linked story,** the card's practice prompt suggests adding one. Optionally it also opens a CV-defence exercise for a linked claim.
- **Deletion is full:** deleting the record, or a question, deletes its cards and their review history, as ADR 0021 does for recordings.

### 5. Performance history
- **`GET /api/interviews`** lists records by date, with counts of questions, answered questions, weak questions and drills made, and the stage.
- **Each record links** to its cards' review progress, shown as "n of m recalled", never as a percentage (the ADR 0053 convention).
- **No invented outcome:** an outcome (offer, rejection or unknown) is set only by the owner.

### 6. Recording
If a permitted recording exists, the existing import (ADR 0019) is used. The record can link to that recording's id, and its questions come from that flow instead. Nothing new is needed.

## Slices
1. **Core:** `InterviewRecord` storage, migration, routes, privacy export and erase, the caps, and exclusion from context.
2. **Core:** the deterministic comparison (links, suggestions, heuristics, pre-marks).
3. **Core:** drills through ADR 0021's weak-question cards, with deletion propagation.
4. **Voice:** `core_interview_debrief`, bound to the existing scenario and the record, with canonical-turn answers.
5. **Browser:** the interview page and the history list.

## Required tests (fixtures; no paid call)
- **Records:** create and edit with revisions; idempotent per request id; the caps.
- **Privacy:** export and erase; PostgreSQL round trip.
- **Never leaked:** the record is never in the context selector, agent context or general memory reads.
- **Voice capture:** answers must be canonical captured turns, and typed or generated ones are refused on voice; "that's all" ends the capture; company and role are asked once.
- **Weak flags:** pre-marks follow the stated rules; owner confirm and clear; suggestions never become links on their own.
- **Cards:** approved questions get private cards with the generic text; they are excluded from general readers; deleting a question or record deletes its cards and reviews.
- **History:** counts match the record, with no percentage fields.

## Consequences
- **The most common case is covered:** a remembered interview with no recording now becomes practice, using the same private-card rules as recorded interviews.
- **Nothing is sent to a model** unless a later decision adds it.
