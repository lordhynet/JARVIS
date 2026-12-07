# Shared learning query backlog

JARVIS owns one learning/replay history; Forge adds project, skill and locale tags to it (PF-04). Keep LearningDomain stable. Divisions and locales are not new enum entries or new card stores.

FG-00-Q is required before PF-05 bulk review volume when either the card count exceeds 2,000 or isolated learning-update p95 exceeds 250 ms at 1,000 cards. The current 424.4127 ms synthetic measurement already triggers this work; it is scheduled, not deferred until after launch growth.

Acceptance for that slice:

- Async per-card and bounded due-page reads use the existing rows and (Kind, DueAt) index without hydrating unrelated learning history. Record returned/read counts and query plans on synthetic 1,000/2,000/10,000-card fixtures.
- Preserve the existing privacy epoch, owner scope, transaction lock, request replay and assessment-correction semantics. Multi-map writes remain atomic; no second scheduler, cache authority or history.
- Canonical JSON remains authoritative for timestamp offsets/ticks. Recheck the exact due timestamp after the coarser PostgreSQL index filter, including boundary cases.
- Existing learning/replay/privacy regressions pass. The controlled hot-runtime p95 remains below 50 ms; target isolated single-card updates below 250 ms on the same measured fixture. Record mixed-workload/maintenance contention separately.
- Replace synchronous lazy reads together with these async query ports (review L4); do not move sync database work to Task.Run or weaken the shared transaction boundary.

The existing cold/learning callback API remains compatible until those ports are adopted. Missing baselines stay unknown; project pause must be honoured by future Forge dispatch.

## FG-00-Q evidence (ADR 0063), 7 December 2026

- **Single-card updates** are below 250 ms p95 up to 10,000 cards (see `docs/PERFORMANCE.md`); full learning hydration reaches
  1.75 s p95 at 10,000, so the remaining work moves everyday paths onto narrow reads.
- **Query plans** for the slice 1 ports on the 10,000-card fixture (`EXPLAIN (ANALYZE, BUFFERS)`):
  - cards by id: index scan on `PK_RuntimeLearningRows`, 0.26 ms;
  - Lab cards: bitmap index scan on `IX_RuntimeLearningRows_Kind_DueAt` with a JSONB filter, 6.9 ms;
  - Lab reviews: bitmap index scan on `IX_RuntimeLearningRows_ReviewCard` (lower-case card id), 1.2 ms;
  - attempted questions: bitmap index scan on `IX_RuntimeTrainingRows_Attempt_QuestionId`, 34.1 ms.
- **Hot paths after ADR 0063 slices 2 to 4** (`Measure_learning_hot_paths`, every card due, 1% Lab and 1% private cards to page past),
  p95 at 10,000 cards: core_context due 34.3 ms, recall next card 32.9 ms, recall rating (one-card operation) 57.0 ms, spaced-review
  drill start 209.3 ms (246.6 ms at 2,000, the closest to the target). All are below the 250 ms target, which the harness asserts at 10,000.
- **FG-00-Q is done** (7 December 2026) for the moved everyday paths. Rare paths that still read the whole learning store (privacy
  export and erasure, the learning list and the training history) are unchanged by design (ADR 0063, Rejected).
