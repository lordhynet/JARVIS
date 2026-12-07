# ADR 0064: the Forge skill map (F2), starting with TECH

Status: **proposed** (7 December 2026). Forge stage F2 (`docs/forge/F0_INVENTORY.md`: "a skill graph with prerequisites, rubric
version and evidence type" and "separate accuracy, fluency, independence and retention scores with confidence"). Not built. Each
implementation slice needs its own exact-source review.

## Context

Forge has divisions (`ForgeDivisions`, 16 keys such as `forge.tech`), a programme, check-ins and day planning, but no notion of a
*skill*: what the owner is learning, in what order, and how far along they are. The evidence already exists in JARVIS's one learning
history: canonical training attempts (with self-rated `TrainingAssessment`s, the `Assisted` flag from exam mode, the owner's stated
`Confidence`) and the learning cards they feed (`MasteryScore`, `StrongStreak`, `DueAt`). F0 sketched a `ForgeSkills` table and said
**no Forge attempt or review table**: attempts and reviews reuse the existing history.

## Decision (proposed)

1. **Skills are authored code content, like `QuestionBank` and `LabExercises`,** not a database table, for this stage. Each
   `ForgeSkill` has a stable key (`tech.async-await`), a division key, a version, a title, prerequisite skill keys, a rubric version,
   an evidence type (`training-attempts` for now), and the existing question ids that evidence it. Changing a skill's questions or
   prerequisites is a new version. A table is deferred until the owner edits skills themselves (then F0's `ForgeSkills` sketch, one
   additive migration).
2. **First catalogue: TECH only,** mapped onto the eight existing technical domains and their 65 authored questions. About 12–16
   skills, for example *async and threads* → *cancellation*; *transactions and isolation* → *deadlocks* → *concurrency control*;
   *queues and delivery* → *idempotency* → *outbox and sagas*. Other divisions get skills later, one division per slice.
3. **The graph is checked at build time:** keys unique, every prerequisite exists in the same division, no cycles, every mapped
   question exists at its version, each question maps to at most one skill.
4. **Scores are a read model, computed on request from existing records, never stored:**
   - **Accuracy:** the mean of the latest canonical assessment's content score over the skill's questions, **unassisted attempts
     only**, labelled "self-rated".
   - **Independence:** the share of the skill's attempts that were not assisted.
   - **Retention:** from the skill's learning cards: the share not overdue and the mean strong streak.
   - **Fluency:** **not measured for TECH** (null, shown as "not measured"); reserved for VOICE, where speech-delivery measurements
     exist, in a later slice.
   - **Confidence:** from how much evidence there is, not from a model: *none* (0 unassisted attempts), *low* (1–2), *medium* (3–9),
     *high* (10+). A skill with no evidence shows "not started", never a zero score.
   No calibrated or AI score: these are honest summaries of the owner's own ratings, labelled as such.
5. **Readiness, not gating:** a skill whose prerequisites all have at least *medium* confidence and accuracy at or above 3 of 5 is
   "ready"; others are "ahead". It's a suggestion shown to the owner; nothing is locked.
6. **Surfaces:** an owner route `GET /api/forge/skills` (behind `Forge.Enabled`, like every Forge route) returning the graph with
   scores, and later a browser view in the Forge panel. Lab attempts stay diagnostic only (ADR 0055) and are excluded, as are
   private, generated and deleted attempts, matching the existing training-statistics rules.
7. **No new state, history, model call or cost.**

## Checks the slices must carry

- The graph validation above, as a catalogue test that fails on a cycle, a missing prerequisite or a missing question version.
- Score tests with fixture attempts: assisted attempts excluded from accuracy and counted against independence; deleted, private,
  generated and Lab attempts excluded; confidence bands at 0, 1, 3 and 10 attempts; "not started" for no evidence.
- The route returns 404 when `Forge.Enabled` is off and refuses non-owner callers.
- The scores read existing rows without hydrating the whole learning set where ADR 0063's ports apply (cards read by id).

## Slices

1. The skill contract, the TECH catalogue and its validation tests.
2. The score read model and `GET /api/forge/skills`.
3. The browser view in the Forge panel.
4. Later, one per division: VOICE (with fluency from speech delivery), CAREER, and the rest as authored content allows.

## Rejected

- **A `ForgeSkills` table now:** nothing edits skills yet; a table adds a migration, export and erasure for no benefit today.
- **Model-scored mastery:** not calibrated; the owner's ratings, clearly labelled, are honest.
- **Locking skills behind prerequisites:** the owner decides what to practise; readiness is advice.

## Questions for the owner

1. Is TECH first right, or should CAREER (stories, CV claims) come first?
2. Are the readiness thresholds (medium confidence, 3 of 5) sensible starting points?
