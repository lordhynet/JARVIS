# ADR 0063: FG-00-Q, measured status, and moving everyday learning reads off full hydration

Status: **built** (16 December 2026 status update). The design (revision 2, 7 December 2026) was approved and merged in #287; slices 1 to 5 were merged after review in #290, #294, #296, #301, #302, #303 and #307, and were deployed to the live server with development `29c8e2e` on 8 December 2026. Revision 2 history: R2 answers design review ADR63-M1 (existing ports; one-transaction rating),
ADR63-M2 (paged due, Lab-scoped read), ADR63-M3 (batched reads, attempted-state query) and ADR63-L1 (test seam, query plans). Answers the scheduled FG-00-Q item in `docs/forge/SHARED_LEARNING_FOLLOWUPS.md`. Each implementation slice needed
its own exact-source review.

## Measurement (7 December 2026, development `56d2a46`)

The opt-in harness `Measure_training_correction_deletion_and_rebuild_with_unrelated_learning_state` was run against an isolated
PostgreSQL 17 (`JARVIS_PERF_TEST_POSTGRES`, test container on port 15499), pooled connections, no background workers, 200 unrelated
goals, 5 warm-up and 50 measured samples per size. Synthetic data only.

| Cards | Correction p50 / p95 | Deletion p50 / p95 | Full learning hydration p50 / p95 | Cohesive rebuild p50 / p95 |
|---|---|---|---|---|
| 1,000 | 81 / 147 ms | 127 / 241 ms | 229 / 373 ms | 507 / 784 ms |
| 2,000 | 57 / 128 ms | 74 / 145 ms | 286 / 810 ms | 606 / 1,368 ms |
| 10,000 | 53 / 87 ms | 69 / 125 ms | 1,259 / 1,751 ms | 2,586 / 3,288 ms |

**What this shows.**
- The FG-00-Q target for **isolated single-card updates (below 250 ms) is met** at every size. The 424 ms figure that scheduled
  FG-00-Q predates the canonical training extraction and row-backed learning writes.
- **Anything that hydrates the whole learning set grows with the card count**: about 1.75 s p95 at 10,000 cards. Learning, reviews
  and creation receipts load together on first access to any of them (`RuntimeState.LoadLearningProperties`), so one
  `s.Learning` read inside a store callback pays the full cost.

## Where the full hydration still happens on everyday paths

The HTTP learning list and overview and the Forge briefing already read rows directly (`ReadLearningItemsAsync`,
`ReadLearningOverviewAsync` in `PostgresRuntimeStore`). `ReadDueLearningPageAsync` exists on `IRuntimeStore` but has no production
caller. These everyday paths still read `s.Learning`/`s.Reviews` inside a runtime callback:

| Path | Use | Kind |
|---|---|---|
| `VoiceRecallService` (next card, rating check, result) | the first due general card; the current card by id; a review by operation id | read, then a row-backed review write |
| `CoreVoiceTools` `core_context` sections `overview` and `due` | due count; the first three due general cards | read only |
| `TrainingDrillService` (spaced review and priority) | due and mastery per candidate question; whether each was attempted (`s.TrainingAttempts`, training hydration: about 1.48 s p95 at 10,000) | read only (selection) |
| `LabRecall` (queue and evidence) | Lab cards and their reviews | read only |

Deletion, privacy erasure, rebuild, correction, generated-practice and Lab removal paths also hydrate, but they are rare, already
measured above and correct; they stay as they are.

## Decision (proposed, revision 2)

**Existing ports reused:** `ReadLearningItemAsync(id)`, `ReadLearningItemsAsync`, `ReadLearningOverviewAsync` and
`ReadDueLearningPageAsync` already exist on `IRuntimeStore`. Only the ports below are missing.

1. **New, narrow ports** (PostgreSQL implementations read `RuntimeLearningRows` and the canonical training rows directly; the
   in-memory store reads its dictionaries), each under the existing privacy gate, epoch and owner scope, one transaction each:
   - `ReadLearningItemsByIdsAsync(ids)`: the cards for a set of ids in **one** query (no per-card transactions).
   - `ReadLabLearningAsync()`: every card with `LabProvenance` and those cards' reviews, due or not (Lab recall needs non-due
     cards for its evidence), without reading general cards.
   - `ReadAttemptedQuestionIdsAsync(questionIds)`: which of the given questions have at least one non-deleted, non-skipped
     training attempt, so drill selection doesn't load all training attempts either.
   - **A voice-recall rating operation in the store** (see 3).
2. **`core_context`:** `overview` uses `ReadLearningOverviewAsync`. `due` **pages** `ReadDueLearningPageAsync` until three
   general cards are collected or the pages end, skipping Lab cards and private cards with the same rule as today
   (`RecordedPracticePrivacy.PrivateCard`: `SourceRecordingId`/`InterviewRecordId` and the private-session checks). A page of
   three alone could miss general cards behind earlier Lab or private ones.
3. **Voice recall:**
   - **Next card:** pages `ReadDueLearningPageAsync` before the callback, with the same general and non-private filter, and
     hands the chosen card id and fingerprint into the existing recall write.
   - **Rating stays one transaction.** A store operation, under the existing `RuntimeDocuments` writer lock, locks the single
     card row and its review row in `RuntimeLearningRows`, checks the recall fingerprint **under that lock**, applies the
     existing `LearningService` scheduling, writes the review, and updates `VoiceRecalls`, all in the **same** transaction,
     without touching `s.Learning` or `s.Reviews`. Replay by operation id and the "card changed" refusal are unchanged. No
     check outside the lock decides the write.
4. **Drill selection** (`TrainingDrillService`, and `ForgePracticeStart` through the same selection helper): before the write
   transaction, read the candidates' cards with `ReadLearningItemsByIdsAsync` and their attempted state with
   `ReadAttemptedQuestionIdsAsync`, then choose. The write transaction re-checks only what it writes (the drill and its first
   step), so a card that changed between selection and write changes priority at most, never correctness.
5. **Lab recall** (`LabRecall`, and `LabPlanService` where it uses the queue) reads through `ReadLabLearningAsync`; inside its
   unit of work it uses only the Lab rows that read returned, never `s.Learning`.
6. **Preserved:** privacy epoch and owner scope, the shared transaction lock, request replay, assessment correction, atomic
   multi-map writes. Canonical JSON stays authoritative for due timestamps: the coarse index filter is rechecked exactly, as
   `LearningReadProjection` already does. No `Task.Run` around synchronous database work.
7. **Proof, per moved path:**
   - **The test seam:** an in-memory `RuntimeState` whose `DeferLearningProperties` and `DeferTrainingProperties` loaders
     throw ("hydration not allowed in this path"), so any `s.Learning`, `s.Reviews` or `s.TrainingAttempts` access fails the
     test; and on PostgreSQL, `AreLearningPropertiesLoaded` and `AreTrainingPropertiesLoaded` stay false after the operation.
   - **The hot-path measurement** case in the harness: `core_context due`, voice recall next and rate, and a spaced-review drill
     start, at 1,000/2,000/10,000 cards, targeting p95 below 250 ms at 10,000, with returned and read counts.
   - **Query plans:** `EXPLAIN (ANALYZE, BUFFERS)` for each new query on the 10,000-card fixture, kept in
     `docs/forge/SHARED_LEARNING_FOLLOWUPS.md` as FG-00-Q evidence, as that file requires.

## Slices

1. The four ports (PostgreSQL and memory), with privacy-gate, epoch and query-plan evidence, and this ADR's measurement recorded in
   `docs/PERFORMANCE.md`.
2. `core_context` overview and due (paged, filtered).
3. Voice recall: paged next card, and the one-transaction rating operation.
4. Drill selection (with `ForgePracticeStart`) and Lab recall.
5. The hot-path measurement case and results; FG-00-Q marked done in `SHARED_LEARNING_FOLLOWUPS.md` if the targets hold.

## Rejected

- **A cache of learning cards:** a second authority that privacy erasure and corrections would have to keep coherent.
- **Moving every `s.Learning` use at once:** the rare paths are correct and measured; churn without benefit.
- **Raising the hydration cost target instead:** the 10,000-card numbers would make voice tools feel slow as history grows.
