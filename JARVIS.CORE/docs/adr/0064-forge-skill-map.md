# ADR 0064: the Forge skill map (F2), starting with TECH

Status: **built** (16 December 2026 status update; see the status update under Slices). Revision 2 (7 December 2026) history: R2 answers design review ADR64-M1 (0–4 scale), ADR64-M2 (assessment
provenance), ADR64-M3 (pinned eligibility and denominators) and ADR64-L1 (implementation notes). Forge stage F2 (`docs/forge/F0_INVENTORY.md`: "a skill graph with prerequisites, rubric
version and evidence type" and "separate accuracy, fluency, independence and retention scores with confidence"). Each
implementation slice needed its own exact-source review.

## Context

Forge has divisions (`ForgeDivisions`, 16 keys such as `forge.tech`), a programme, check-ins and day planning, but no notion of a
*skill*: what the owner is learning, in what order, and how far along they are. The evidence already exists in JARVIS's one learning
history: canonical training attempts (with `TrainingAssessment`s from the owner's own rating (`self`) or AI feedback (`ai:…`), the `Assisted` flag from exam mode, the owner's stated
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
4. **Scores are a read model, computed on request from existing records, never stored.** Definitions, pinned:
   - **Eligible attempts** for a skill: training attempts on the skill's questions that are not deleted, not skipped, not a voice
     or language practice turn (`Practice` is null), not in a private session, not generated and not Lab. Nothing else counts
     anywhere below.
   - **Assessed:** an eligible attempt whose canonical assessment exists, has a `ContentScore`, and matches the attempt's current
     text revision (the rule `TrainingProjection` already uses; a corrected answer is unassessed until re-rated).
   - **Accuracy:** for each question, the latest eligible, **unassisted, assessed** attempt's `ContentScore` (scale **0–4**); the
     mean over questions that have one. Null when there are none.
   - **Accuracy provenance, from the sources actually used:** "self-rated" when every contributing assessment's source is the
     owner's own rating, "AI-assessed" when every one is an `ai:` assessment, "mixed" otherwise. Never a hard-coded label.
   - **Independence:** of the eligible attempts, assessed or not, the share that were not assisted. Null when there are none.
   - **Retention:** over the skill's **general** learning cards (not private, no `LabProvenance`) for its questions: the share
     not overdue, and the mean strong streak. Null when the skill has no such cards, never zero or a division by zero.
   - **Fluency:** **not measured for TECH** (null, shown as "not measured"); reserved for VOICE, where speech-delivery measurements
     exist, in a later slice.
   - **Confidence:** from the number of **unassisted, assessed** eligible attempts: *none* (0), *low* (1–2), *medium* (3–9),
     *high* (10+). A skill with no eligible attempts shows "not started", never a zero score.
   No calibrated or model-made score is added: these summarise existing assessments, labelled with where they came from.
5. **Readiness, not gating:** a skill whose prerequisites all have at least *medium* confidence and accuracy **at or above 3 of 4**
   (the same "strong" threshold `TrainingProjection` uses) is "ready"; others are "ahead". It's a suggestion shown to the owner;
   nothing is locked.
6. **Surfaces:** an owner route `GET /api/forge/skills` (behind `Forge.Enabled`, like every Forge route) returning the graph with
   scores, and later a browser view in the Forge panel. Lab attempts stay diagnostic only (ADR 0055) and are excluded, as are
   private, generated and deleted attempts, matching the existing training-statistics rules.
7. **No new state, history, model call or cost.**

## Checks the slices must carry

- The graph validation above, as a catalogue test that fails on a cycle, a missing prerequisite or a missing question version.
- Score fixtures: assisted attempts excluded from accuracy and confidence and counted against independence; deleted, skipped,
  practice-turn, private, generated and Lab attempts excluded everywhere; a corrected (unassessed) answer counts for independence
  but not accuracy or confidence; confidence bands at 0, 1, 3 and 10; "not started" for no evidence; retention null with no cards;
  provenance "self-rated", "AI-assessed" and "mixed" from `self` and `ai:` assessments.
- The route: an authenticated owner gets 404 when `Forge.Enabled` is off; a non-owner or unauthenticated caller gets 401/403
  first (the disabled Forge catch-all requires the owner policy before returning 404).

## Implementation notes

- Cards are read by id through ADR 0063's ports. Reading attempts through `s.TrainingAttempts` still loads the whole training
  history (about 1.48 s p95 at 10,000 attempts); acceptable while this route is occasional. If it becomes hot, add a
  question-scoped attempt read behind the same read model without changing these definitions.

## Slices

1. The skill contract, the TECH catalogue and its validation tests.
2. The score read model and `GET /api/forge/skills`.
3. The browser view in the Forge panel.
4. Later, one per division: VOICE (with fluency from speech delivery), CAREER, and the rest as authored content allows.

**Status update, 15 December 2026.** Slices 1 to 3 were merged in #291, #292 and #295. In slice 4:
- VOICE is built (ADR 0079, #352 to #354);
- CAREER is built (ADR 0080, #355 and #356);
- the other divisions have no scorable authored practice yet, so they have no skills.
Deployed to the live server on 16 December 2026 with development `50c3c5a`.

## Rejected

- **A `ForgeSkills` table now:** nothing edits skills yet; a table adds a migration, export and erasure for no benefit today.
- **Model-scored mastery:** not calibrated; the owner's ratings, clearly labelled, are honest.
- **Locking skills behind prerequisites:** the owner decides what to practise; readiness is advice.

## Questions for the owner

1. Is TECH first right, or should CAREER (stories, CV claims) come first?
2. Are the readiness thresholds (medium confidence, accuracy at least 3 of 4) sensible starting points?
