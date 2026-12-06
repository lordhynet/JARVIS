# ADR 0055: Deterministic capacity, algorithm and data-model labs

Status: **built** (6 December 2026 status update). The design was approved and merged in #192; the implementation was merged in reviewed slices: #195–#197, #209, #210, #217, #221, #222, #224–#230. Not deployed. Design history: **proposed, revision 2** (Engineering Lab Phase 3, V12-11). R2 answers design review E55-1 (one canonical path) and E55-2 (a bound lifecycle), and folds in the review's calculator rules.

## Context
- **The owner asked on 4 December 2026 to build every remaining area.**
- **The addendum (§20) asks for these labs:**
  - **architecture;**
  - **algorithms:** custom inputs, step controls, operation counts, and code visualisation for a supported subset, "no unrestricted execution";
  - **database:** ERD cardinality and keys, normalisation, and index and locking scenarios on synthetic data, "SQL execution only in approved isolated environment";
  - **capacity planning:** RPS, bandwidth, storage, workers, headroom and indicative cost, "show assumptions and formulas";
  - **incidents.**
- **Every lab has** a worked example, a manipulable exercise, a prediction, an independent task, a rubric and a replay.
- **V12-11:** "Capacity, algorithm and ERD labs. SQL and code execution blocked by §5."
- **The sandbox (supplement §5)** isn't approved. So nothing here runs owner code or SQL.
- **#43** (a payment simulator draft by another author) covers queue and payment failure simulation, and this ADR doesn't duplicate it. Architecture and incident labs are left to it, or to a later ADR.

## Decision (proposed)

### 1. Pure, deterministic calculators in Core
All three labs compute answers in Core from bounded inputs, with no model and no execution of anything the owner writes.
- **Capacity (`CapacityLab`):** from peak requests per second, mean payload bytes, a read and write mix, retention days, per-worker throughput, headroom percentage, replication factor and an optional unit price, it returns:
  - bandwidth (bytes/s, and Mbit/s);
  - storage per day and for the retention period, with replication;
  - workers needed (peak / per-worker × (1 + headroom), rounded up);
  - indicative monthly cost if a price is given.

  **Each output carries its formula as text and the inputs used,** and the response says "an estimate from your assumptions, not measured performance." Bounds: every input is finite and within a documented range, otherwise 400.
- **Algorithms (`AlgorithmLab`):** traces for a supported set:
  - insertion, merge and quick sort (last-element pivot);
  - binary search;
  - BFS and DFS on an adjacency list.

  Inputs are bounded: at most 32 integers, or at most 20 nodes and 60 edges. The trace is an ordered list of steps, each with the operation (compare, swap, split, merge, visit or enqueue), the indexes or nodes involved, the state after the step, and running counts of comparisons and swaps. **Core runs its own fixed implementations,** never code from the owner.
- **Data model (`DataModelLab`):** the owner's model as bounded JSON: at most 20 entities, 30 attributes each, 40 relationships, and optional declared functional dependencies. Core reports findings, each with the rule and the entity:
  - every entity has a primary key;
  - every foreign key points to an existing key;
  - every relationship has a cardinality on both ends;
  - a many-to-many relationship needs a junction entity;
  - repeating groups (`phone1`, `phone2`, …) break first normal form;
  - with declared dependencies, partial dependencies (second normal form) and transitive ones (third normal form) are flagged.

  **Without declared dependencies, Core says "normal form beyond 1NF can't be checked without your dependencies."** It never guesses them.

### 1a. Calculator rules (from the design review)
- **Units and exactness:**
  - every capacity figure names its unit;
  - write fraction, retention, replication and headroom are stated in the formula;
  - **workers are an integer by `ceil`, and graded exactly:** an under-required worker count is wrong even if it is within 5 per cent;
  - the ±5 per cent tolerance applies only to continuous quantities graded approximately (bandwidth, storage, cost), and it is shown with the unit.
- **Versions:** each calculator has a version (`capacity-v1`, `algorithms-v1`, `data-model-v1`). A replay runs the **pinned** version. A retired version that is no longer present makes the replay say "replay unavailable for this version", never a substitute.
- **Bounds cover the total work, not only top-level counts:**
  - string lengths: names at most 100 characters, attributes 100, notes 500;
  - declared dependencies at most 60, with at most 10 attributes per side;
  - traces at most 5,000 steps (refused above).
- **Data-model findings are labelled:**
  - `structural` (keys, cardinality, junctions);
  - `heuristic` (numbered names as a 1NF signal);
  - `from-declared-dependencies` (2NF and 3NF).

  Nothing beyond declared dependencies is inferred, so missing semantics stay unknown.

### 2. One canonical path: lab exercises are questions, lab attempts are attempts (E55-1)
- **No second bank and no second attempt history.** Each authored lab exercise is a question with a stable id and version in the existing authored path. It sits beside `QuestionBank`, with a `Lab` descriptor as metadata: the kind (capacity, algorithm or data model), the exercise inputs, the worked example, the calculator version and the rubric version.
- **A lab attempt is a `TrainingAttempt`,** bound to that question id and version. It carries an additive, omitted-when-null `Lab` payload: the kind, the pinned calculator and rubric versions, the structured prediction, and the deterministic grade (each rubric criterion met or not). The answer text is the prediction in its canonical text form, so history, export, erase, retention and the privacy epoch cover it as for every attempt.
- **Assistance is ADR 0052's single `Assisted` flag** on the same attempt. There is no separate source.
- **Grades are diagnostic only.** A lab attempt never feeds `LearningItem` mastery, streak or schedule: `TrainingProjection` leaves out attempts with a `Lab` payload, as it leaves out practice turns and assisted attempts. The grade is shown as "criteria met: n of m", and no mastery is inferred from it.
- **Lab attempt lists and replays are read models** over `TrainingAttempt`s with a `Lab` payload. Nothing is stored for them separately.
- **Unchanged:** interview attempts, legacy serialisation, and `LearningItem`/`ReviewEvent` scheduling.

### 3. The lifecycle is ADR 0052's exam drill (E55-2)
- **Independent task:** an independent lab task is started as an **exam drill** on the lab question (ADR 0052 §1), which pins the question version. That pins the inputs, calculator and rubric before anything is disclosed.
- **While the step is open,** `ExamPolicy` withholds its solution on every egress:
  - the exercise detail shows the task and inputs, not the answer or trace;
  - the drill view and replay withhold it;
  - and the free calculators (§3a).
- **Predict:** submitting the attempt (ADR 0052's submit, with the `Lab` prediction) grades it deterministically in the same write and closes the step. Only then do the drill view and the attempt's replay show the full calculation or trace.
- **Reveal:** ADR 0052's reveal route on the same drill step marks the step and its attempt assisted for good, then shows the solution.
  - Reveal-first, then predict: the prediction is saved and graded as assisted.
  - Predict-first, then reveal: the attempt is marked assisted.
  - Either order gives the same final record.
  - A fresh request id can't clear assistance.
- **Request binding:** each mutation is bound by ADR 0052's request identity, drill revision and epoch rules. Replays return the bound result, and changed input is a 409.
- **Worked examples and free practice** use ordinary (non-exam) drills, where nothing is withheld and attempts are ordinary.

### 3a. Free calculation, outside the task boundary
- **Free exploration** (`POST /labs/capacity`, `/algorithm`, `/data-model`) is available, returns the full result, and stores nothing.
- **The exact inputs of an open independent lab task are refused** (409, "That's your open exam task. Finish or reveal it first"). Nothing is written, and nothing is marked. Any other input is answered normally.

### 4. Routes
- **Existing training routes** (ADR 0052) for drills, submit, reveal and history.
- **`GET /api/lab/v1/labs/exercises` and `/{key}`:** the catalogue and detail, projected by `ExamPolicy`.
- **The free calculators** under `/api/lab/v1/labs/…`.
- **Who can use them:** the owner key. The granted phone can read exercises and use the free calculators. Exam drills stay screen-only (ADR 0052).

### 5. Browser
- **Capacity:** a lab page with sliders and the formulas shown.
- **Algorithms:** a step player (step, back, play, reset) with the counts.
- **Data model:** an editor with labelled findings.
- **Exams:** a lab exam uses the exam screens of ADR 0052.

## Slices
1. **Calculators:** `CapacityLab`, `AlgorithmLab` and `DataModelLab`, already submitted as #195–#197. Each is revised to §1a (exact workers, wider bounds, labelled findings).
2. **Core:** the lab question descriptors (authored set), the additive `TrainingAttempt.Lab` payload, deterministic grading on submit, the fold exclusion, and lab attempt and replay read models.
3. **Core:** `ExamPolicy` coverage for lab solutions (exercise detail, drill view, replay), the free-calculator refusal on open task inputs, and the free-calculator and exercise routes.
4. **Browser.**

## Required tests (no model, no execution of owner input)
- **Calculators:**
  - hand-computed capacity outputs with units;
  - exact workers (an under-required count within 5 per cent is wrong);
  - traces and counts are exact and bounded (5,000 steps);
  - data-model rules, each labelled;
  - string and dependency bounds.
- **One path:**
  - a lab attempt is a `TrainingAttempt` with the question id and version and the `Lab` payload;
  - no new attempt table;
  - export and erase cover it;
  - it never changes a card.
- **Lifecycle,** covering:
  - reveal-first then predict, and predict-first then reveal, giving the same final record;
  - a same-request replay against changed input;
  - a fresh request id can't clear assistance;
  - stale receipts after erase are refused;
  - while open, the solution is absent from the catalogue, detail, free calculator (exact inputs refused), drill view and replay;
  - after submission, replay works without a new attempt.
- **Replay** runs the pinned calculator version, and an absent version is reported, not substituted.
- **Memory and PostgreSQL** are both covered once persistence lands.

## Consequences
- **Three useful labs ship without a sandbox,** because Core computes everything itself.
- **Code and SQL execution stay blocked** until the owner confirms a runner (supplement §5). That would add new exercise kinds, not change these.
