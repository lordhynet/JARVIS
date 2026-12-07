# ADR 0063: FG-00-Q, measured status, and moving everyday learning reads off full hydration

Status: **proposed** (7 December 2026). Answers the scheduled FG-00-Q item in `docs/forge/SHARED_LEARNING_FOLLOWUPS.md`.
Not built. Each implementation slice needs its own exact-source review.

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
| `TrainingDrillService` (spaced review and priority) | due and mastery per candidate question | read only (selection) |
| `LabRecall` (queue and evidence) | Lab cards and their reviews | read only |

Deletion, privacy erasure, rebuild, correction, generated-practice and Lab removal paths also hydrate, but they are rare, already
measured above and correct; they stay as they are.

## Decision (proposed)

1. **A per-card async read port.** `IRuntimeStore.ReadLearningItemAsync(Guid id)` (PostgreSQL: one row by `(Kind, Id)`; memory:
   the dictionary) under the existing privacy gate and epoch, returning the canonical card or null. No new table, index, cache
   or history.
2. **Read-only paths move to the async ports, outside the runtime callback:**
   - `core_context` `overview` uses `ReadLearningOverviewAsync`; `due` uses `ReadDueLearningPageAsync` (size 3), filtered to general
     cards as now.
   - `LabRecall` reads Lab cards through a due page and per-card reads, and their reviews through the existing review reads.
   - `TrainingDrillService` reads due and mastery for the candidate questions through per-card reads before its write transaction,
     and re-checks inside it only what it writes.
3. **Voice recall** picks the next card from `ReadDueLearningPageAsync` (paging until the first general, non-private card) before
   its callback, and inside the callback compares the stored recall fingerprint with a per-card read taken just before, failing
   with the existing "card changed" refusal if it moved. Rating stays on the row-backed review write, whose row lock and replay
   semantics are unchanged.
4. **Preserved:** privacy epoch and owner scope, the shared transaction lock, request replay, assessment correction and atomic
   multi-map writes. Canonical JSON stays authoritative for due timestamps: the coarse index filter is rechecked exactly, as
   `LearningReadProjection` already does. No `Task.Run` around synchronous database work.
5. **Proof of the change:** each moved path gets a test asserting `RuntimeState.AreLearningPropertiesLoaded` stays false
   after the operation (with the in-memory store's deferred loader), and the measurement harness gains a hot-path case:
   `core_context due`, voice recall next and a spaced-review drill start at 1,000/2,000/10,000 cards, recorded like the table
   above, targeting p95 below 250 ms at 10,000.

## Slices

1. The per-card port (PostgreSQL and memory) with privacy-gate and epoch tests, and this ADR's measurement recorded in
   `docs/PERFORMANCE.md`.
2. `core_context` overview and due.
3. Voice recall next card and fingerprint check.
4. Drill selection and Lab recall.
5. The hot-path measurement case and its recorded results; FG-00-Q marked done in `SHARED_LEARNING_FOLLOWUPS.md` if the targets
   hold.

## Rejected

- **A cache of learning cards:** a second authority that privacy erasure and corrections would have to keep coherent.
- **Moving every `s.Learning` use at once:** the rare paths are correct and measured; churn without benefit.
- **Raising the hydration cost target instead:** the 10,000-card numbers would make voice tools feel slow as history grows.
