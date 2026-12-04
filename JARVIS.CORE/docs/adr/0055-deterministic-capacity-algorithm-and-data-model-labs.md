# ADR 0055: Deterministic capacity, algorithm and data-model labs

Status: **proposed** (Engineering Lab Phase 3, V12-11). Not built. Each implementation slice needs its own exact-source review.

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

### 2. Exercises, prediction and grading
- **Authored exercises:** each is a `LabExercise` with a stable key and version, a lab kind, a worked example, the exercise inputs and a prompt. They are versioned in code like `QuestionBank`.
- **The question types:**
  - **capacity:** "how many workers?";
  - **algorithms:** "what is the array after step k?", or "how many comparisons?";
  - **data model:** "which rule does this model break?", or "fix the model".
- **Prediction before reveal:**
  - the owner submits a prediction first;
  - Core grades it against its own calculator deterministically: exact for counts and arrays, a stated tolerance for capacity (±5 per cent), and the set of findings for data models;
  - only then does Core return the full trace or calculation.
- **Assisted:** revealing before predicting marks the attempt assisted, the same rule as ADR 0052, and it never clears.
- **Rubric:** each exercise lists its criteria (for example "workers rounded up", "replication counted"), and the grade shows which ones were met. There is no single invented score.

### 3. Attempts and replay
- **`LabExerciseAttempt`**, owner-scoped, holds:
  - id and request id (idempotent);
  - exercise key and version (pinned);
  - inputs, prediction and grade;
  - `Assisted`;
  - created at.

  It lives in a new table on PostgreSQL (migration, export and erase), and in memory under the boundary. At most 10,000 attempts per owner.
- **Replay** is a read model: an attempt's trace is recomputed from its pinned exercise version and inputs. Because the calculators are pure and versioned, the replay is exact, and nothing large is stored.
- **Independent tasks** are exercises with no worked example shown, and they're counted separately from assisted attempts.

### 4. Routes (owner key; the phone reads exercises and makes attempts with the Lab grant)
- `GET /api/lab/v1/labs/exercises`, `GET /api/lab/v1/labs/exercises/{key}`.
- `POST /api/lab/v1/labs/capacity`, `/algorithm` and `/data-model`: free calculation, unsaved, for exploring.
- `POST /api/lab/v1/labs/exercises/{key}/attempts`: a prediction, which is graded, saved and then revealed.
- `POST /api/lab/v1/labs/exercises/{key}/reveal`: reveals now and marks assisted.
- `GET /api/lab/v1/labs/attempts`, and `GET /api/lab/v1/labs/attempts/{id}` (with its replay).

### 5. Browser
- **Capacity:** a lab page with sliders and the formulas shown.
- **Algorithms:** a step player (step, back, play, reset) with the counts.
- **Data model:** a JSON or form editor with the findings list.
- **Attempts:** the attempt list with replay.
- **The phone** comes later, since a step player on a small screen needs its own design.

## Slices
1. **Core:** `CapacityLab` with formulas and bounds, and tests against hand-computed examples.
2. **Core:** `AlgorithmLab` traces and counts for the supported set, and tests against known traces.
3. **Core:** `DataModelLab` findings, and tests for each rule including "can't check without dependencies".
4. **Core:** `LabExercise` authored set, the attempts table, prediction-before-reveal, assisted, replay, the routes, export and erase.
5. **Browser:** the lab pages.

## Required tests (no model, no execution of owner input)
- **Hand-computed examples:** capacity outputs match them, and every output carries its formula.
- **Bounds:** out-of-range input is a 400, and NaN or infinity is a 400.
- **Algorithms:** traces match known step sequences; the counts are exact; bounds hold (32 elements, 20 nodes); the same input gives byte-identical traces.
- **Data model:** each rule flags its example and passes its fixed version; with no dependencies, only the 1NF and structural rules run, plus the "can't check" notice.
- **Prediction:** a prediction is graded before anything is revealed (the response has no trace or answer until it's graded); reveal-first marks assisted, and that never clears; the exercise version is pinned on the attempt.
- **Replay** reproduces the original trace exactly from the pinned version.
- **Storage:** caps, export and erase, PostgreSQL round trip, and Lab device policy for the phone.

## Consequences
- **Three useful labs ship without a sandbox,** because Core computes everything itself.
- **Code and SQL execution stay blocked** until the owner confirms a runner (supplement §5). That would add new exercise kinds, not change these.
