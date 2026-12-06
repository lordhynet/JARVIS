# ADR 0053: Lab recall queue, topic evidence and diagnostic replanning

Status: **built** (6 December 2026 status update). The design was approved and merged in #189; the implementation was merged in reviewed slices: #198, #203, #204, #205, #212, #218. Not deployed. Design history: **proposed** (Engineering Lab Phase 2, V12-09).

## Context
- **The owner asked on 4 December 2026 to build every remaining area.**
- **The addendum (§17) requires:**
  - spaced review on a configurable scheduler based on actual recall, with due dates, rescheduling, and fake-clock tests;
  - a curriculum that starts from a baseline diagnostic and **replans weak topics without discarding history,** with owner override;
  - evidence-linked mastery that shows sample size, recency and uncertainty, with **no fabricated percentage,** and that tracks delayed retention.
- **V12-09:** "Diagnostic curriculum adapts to weak concepts; fake-clock spaced recall and independent mastery evidence verified."
- **What exists:**
  - Recall is `LearningItem` and `ReviewEvent` with `LearningService`.
  - Scheduling is `TrainingProjection.Manual` (`manual-interval-v1`: Again is 10 minutes; otherwise stability × 1.2, 2.5 or 3.5, capped at 10 years). Its fake-clock tests already exist.
  - Reviews are stored as `LearningReview(RequestId, Event, Result)`, behind `/api/learning` (owner).
  - **Lab cards (ADR 0049)** are `LearningItem`s with `LabProvenance`, and each source has one practice topic (a `LearningDomain`). They are reviewed by the same scheduler, and are deliberately left out of the general practice plan, voice recall and the context selector. Today the only place to review them is the browser's Lab practice view (#170).
  - **The Phase 0 supplement** maps `ReviewSchedule` to `LearningItem` and `ReviewEvent` ("no second scheduler"), and `CurriculumPlan` to the existing goals first, with an extension only if those can't express it.

## Decision (proposed)

### 1. One recall queue for Lab cards, from the existing schedule
- **`GET /api/lab/v1/recall?minutes=15|30|60|90|120`** (owner key) returns the Lab cards to review now.
  - **Due cards first,** ordered by the plan's topic order (§3), then by `DueAt`, then by difficulty.
  - **The number is sized to the session:** `minutes / 2` cards, capped at 60. The addendum's 60-minute template gives recall 5 of the 60 minutes; this queue is the recall part only, so the size is a default the owner can change.
- **Reviews go through the existing route and scheduler** (`LearningService`, `manual-interval-v1`). No second scheduler, bank or review store.
- **Nothing is generated or paid.** The queue is a deterministic read model.

### 2. Topic evidence, counts only
For each Lab topic, computed from the Lab cards and their stored reviews, **`GET /api/lab/v1/recall/evidence`** returns:
- **sample size:** cards, and reviews in the last 30 days;
- **recency:** the last review date;
- **recall:** the number of reviews rated Good or Easy out of all reviews in the last 30 days, shown as "n of m", never as a percentage;
- **delayed retention:** the same "n of m", over reviews made at least 7 days after the card's previous review;
- **struggling:** cards whose last two reviews were Again or Hard;
- **uncertainty:** with fewer than 5 reviews, the topic is labelled "too few reviews to say". No rating is derived from that.

All of this is self-rated recall. It is labelled as such and never presented as assessed mastery. Assessed attempts belong to exam mode (ADR 0052).

### 3. Diagnostic and replanning, with history
- **Diagnostic:** `POST /api/lab/v1/recall/diagnostic`, with `{ requestId, topic }`, returns up to 8 Lab cards of that topic. Never-reviewed cards come first, then the least recently reviewed.
  - The owner rates each through the normal review, so no new rating store is needed.
  - It is idempotent per request id.
  - It doesn't move due dates beyond what the reviews themselves do.
- **The plan's topic order** is computed deterministically from the evidence:
  1. topics with struggling cards, then those with the lowest delayed retention;
  2. then topics with the fewest reviews (unknown before known);
  3. then by name.
- **Owner override:** the owner can **pin** a topic to the top or **skip** it.
- **History is kept:** `POST /api/lab/v1/recall/plan` (owner "replan" or override), with `{ requestId, baseRevision, pins, skips }`, appends a **`LabPlanRevision`**. A revision records:
  - the owner scope and the revision number (monotonic);
  - when it was made;
  - the evidence counts it used;
  - the resulting order;
  - the pins and skips.
  - **Earlier revisions are never changed or deleted** except by privacy erasure, with at most 500 kept per owner, oldest first out.
  - A stale `baseRevision` is a 409.
- **`GET /api/lab/v1/recall/plan`** returns the latest revision and the current evidence. If no revision exists, it returns the computed order, marked "not saved".

### 4. Storage
- **One new owner-scoped record, `LabPlanRevision`:** on PostgreSQL a table (migration, indexes on owner and revision, privacy export and erase), and in memory under the existing boundary.
- **No content:** it holds topic keys and counts, never card text, so a card's removal (ADR 0049 §6) doesn't have to rewrite it.

### 5. Goals
- **The plan is not a second goal system.** Linking it to a goal and deadline (the Forge programme goals) is left to a later ADR, as the supplement asks: extend the existing goals only if they can't express it.
- **This ADR only orders Lab topics and sizes the recall queue.**

### 6. Browser
- **The Lab practice view gains:**
  - "Today's recall" for 15, 30, 60, 90 or 120 minutes;
  - the topic evidence table ("n of m", "too few reviews to say");
  - "Diagnose this topic";
  - "Replan", with pin and skip controls;
  - the plan history list.

## Slices
1. **Core:** the recall queue and topic evidence (read models only), with fake-clock tests.
2. **Core:** `LabPlanRevision` storage, its migration, privacy export and erase, the plan and replan routes, and the diagnostic.
3. **Browser:** the views above, packaged by `sync-frontend.ps1`.

## Required tests (fixtures, fake clock; no paid call)
- **The queue:**
  - only Lab cards are included, and only due ones;
  - ordered by plan topic order, then due date;
  - sized by minutes;
  - a removed card (ADR 0049) never appears;
  - advancing the fake clock makes reviewed cards due again exactly as `manual-interval-v1` says.
- **Evidence:**
  - "n of m" counts match hand-computed fixtures;
  - delayed retention counts only reviews 7 or more days after the previous one;
  - fewer than 5 reviews gives "too few reviews to say";
  - no percentage field exists in the response.
- **Diagnostic:** never-reviewed cards come first; at most 8; idempotent per request id; no due date moves without a review.
- **Replan:**
  - a weak topic moves up after Again reviews;
  - pins and skips are honoured;
  - each replan appends a revision and earlier ones are unchanged;
  - a stale base is a 409;
  - the 500-revision cap drops the oldest;
  - export and erase include revisions;
  - PostgreSQL round trip.
- **Legacy unchanged:** the general practice plan still excludes Lab cards, and non-Lab cards are untouched.

## Consequences
- **Recall for Lab material becomes a daily habit** with no paid call and no new scheduler.
- **Weak topics rise to the top on their own,** and the owner can still pin or skip them.
- **The plan's history is visible and append-only.**
