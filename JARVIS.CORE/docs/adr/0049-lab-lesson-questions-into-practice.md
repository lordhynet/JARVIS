# ADR 0049: An accepted lesson's question becomes a practice card

Status: **proposed** (Engineering Lab Phase 2, V12-08). Date: 3 December 2026. **Needs design review and the owner's answers below before any code.** Nothing in this record is built.

## Context
- ADR 0048 is built (#155–#161), switched off: the owner can ask for a lesson and one original question from a stored page, and accept or reject it. An accepted question **does not enter practice**; ADR 0048 §5 left that to "the validated-lifecycle work (V12-08)", which needs its own record. This is that record.
- The owner chose this next on 3 December 2026.
- The Phase 0 supplement (§1, §2) fixes the frame:
  - **no second question bank** and **no second review schedule**: recall is `LearningItem` and `ReviewEvent` with `LearningService`;
  - questions get a validation **status**, and **nothing is relabelled as verified**.
- What exists:
  - `LabDerivedItemRecord`: one lesson and its question, `Draft`, `Accepted`, `Rejected` or `Withdrawn`, with a revision, the source key and version, the licence, the attribution and the private-use flag. Its question has a prompt, a reference outline and two follow-ups.
  - `LabValidationRecord`: four deterministic checks per request, numbers only.
  - `LearningItem`: a recall card with a prompt, an answer, scheduling state, and optional provenance links. `SourceRecordingId`, `RecordedQuestionId` and `GeneratedQuestionId` are set when a card comes from those places, and purges find every copy through them.
  - Generated practice questions (`GeneratedPracticeQuestion`) are **scoped to one conversation**. A Lab question is owner-wide, so it doesn't fit that store without changing what it means.

## Decision (proposed)

### 1. What "into practice" means in this step: one recall card
- **The smallest correct step is a recall card,** not a drill question. Publishing an accepted Lab question creates **one `LearningItem`** in the existing card store:
  - prompt = the question's prompt;
  - answer = the reference outline, followed by the two follow-ups;
  - domain = a `LearningDomain` the owner picks when publishing (see the questions).
- **It is then reviewed by the existing scheduler,** with no new scheduler, bank or review store.
- **It never becomes a drill step,** a voice-practice question or a `QuestionBank` entry in this step. Drills need a session-scoped question or an authored one, and widening either is a separate decision (see "Not in this step").

### 2. The lifecycle, on the existing lesson item
`LabDerivedItemStatus` gains three values. Existing values keep their meaning, so nothing stored changes.

| Status | Meaning | Set by |
|---|---|---|
| `Draft` | Passed the four deterministic checks (ADR 0048 §4): "checked" in the supplement's words | the lesson service |
| `Accepted` | The owner read it and kept it: "verified" by the owner, not by anyone else | the owner |
| `Published` (new) | A practice card exists for it | the owner, from `Accepted` only |
| `Retired` (new) | Taken out of practice by the owner; its card is removed; it can't be published again | the owner, from `Published` |
| `Quarantined` (new) | Taken out of practice because its source or version changed (§5); its card is removed | Core |
| `Rejected` | The owner didn't keep it | the owner |
| `Withdrawn` | The source was excluded; text deleted (ADR 0048 §9) | Core |

- **Allowed moves:**
  - `Draft` to `Accepted` or `Rejected`;
  - `Accepted` to `Rejected` or `Published`;
  - `Rejected` to `Accepted`;
  - `Published` to `Retired` or `Quarantined`;
  - any status but `Withdrawn` to `Withdrawn`.

  Nothing else, and every move advances the revision by one.
- **Labels are never upgraded.** The card and the lesson say "AI-written from <source>; checked by Core's rules; accepted by you". Nothing says "verified" without that qualification, and no status claims an expert checked it.

### 3. Publishing
- **The owner action:** `POST /api/lab/v1/lessons/{id}/publish` with `{ requestId, expectedRevision, domain }`, under the owner policy and the data epoch. No step-up: it spends nothing, and the owner already accepted the lesson.
- **In one transaction:**
  1. the item exists, is `Accepted` and at the expected revision, and its source is still `Approved` with its version still `Stored` (the ADR 0048 eligibility, re-checked);
  2. **deduplication:** no other `Published` item has the same normalised question prompt (lower-cased, punctuation removed, whitespace collapsed, as in the originality check). A duplicate refuses with 409 and names nothing of the other item's text;
  3. **bounds:** at most 500 published Lab cards per owner, and the existing card-store bounds;
  4. create the card through `LearningService`'s existing create path, with a new optional provenance link `LabDerivedItemId` (like `GeneratedQuestionId`, omitted from JSON when null, so existing cards serialise exactly as before);
  5. the item becomes `Published`, revision + 1, and records the card id and the `LearningService` scheduling-rule version.
- **Replay:** the same request id returns the same card. A different request for an already published item is 409.

### 4. Version pinning
- **A card is pinned to the item's id and the revision at publishing,** and the item's content is immutable after it passes the checks (ADR 0048), so the card's text never changes under it.
- **Reviews of the card belong to the card, as today.** Retiring or quarantining removes the card and its future schedule. The question of whether past review events stay is the owner's (question 3).

### 5. Quarantine
Core moves a `Published` item to `Quarantined`, and removes its card in the same transaction, when its source:
- is paused or excluded (exclusion also withdraws it, ADR 0048 §9);
- has its terms change materially (ADR 0045);
- or has the version it came from purged.

The owner sees the reason. Re-publishing a quarantined item isn't allowed: the source must be approved again and a new lesson asked for, since the old version is no longer the basis.

### 6. Privacy and removal
- **A Lab card is the owner's data** like any card. It is exported and erased with Core, and retention applies to its review history as today.
- **Removing the item** (withdrawal, retirement, quarantine) removes its card in the same transaction, found through `LabDerivedItemId`, the same way generated purge finds cards through `GeneratedQuestionId`.
- **Export carries the item's status and card id,** so the link is visible in the owner's data.

### 7. Showing it
- **In the Lessons view:** an accepted lesson gets "Add to practice" with a domain picker. A published one shows "In practice (domain)" and "Take out of practice". A quarantined one shows its reason.
- **In practice,** a Lab card shows the same "AI-written from <source>; checked by Core's rules; accepted by you" label, the source and licence links, and the private-use flag. It is reviewed like any card.

## Required tests (all on fixtures; no paid call)
- **Moves:** each allowed move, each refused one, and the revision rule.
- **Publish:**
  - only from `Accepted` with the expected revision;
  - eligibility re-checked: a paused source, an excluded source, a purged version or a changed terms check each refuse;
  - a duplicate prompt refuses;
  - the bound refuses;
  - replay returns the same card;
  - a second request for a published item is 409.
- **The card:** its prompt, answer, domain and label; `LabDerivedItemId` set; an existing card's JSON unchanged.
- **Retire and quarantine** each remove the card in the same transaction, and the item can't be published again.
- **Exclusion of the source** withdraws the item and removes the card.
- **Export and erasure;** PostgreSQL round trip for the new statuses and the card link.
- **The scheduler:** a published card is due and reviewed through `LearningService` like any other.

## Not in this step
- Lab questions as **drill steps** or **voice-practice questions**. That needs either an owner-wide generated-question kind or authored-bank publishing, and a separate decision.
- **A second reviewer's check** (another model or a person) before publishing. The owner's acceptance is the only verification.
- **Spaced-recall tuning** for Lab cards. V12-09's fake-clock recall and diagnostic replanning is a later record.
- **Phone publishing.**

## Consequences
- An accepted Lab question becomes useful practice with no new scheduler, bank or review store, and no paid call.
- Three new item statuses and one optional card link, all additive.
- Practice stays honest about where a card came from and who checked it.

## Questions for the owner
1. **Recall card first?** This record publishes a Lab question as a recall card only, not as a drill or voice-practice question. Is that the right first step, or do you want Lab questions in drills or voice practice in the same release (which needs a bigger design)?
2. **Topic.** When you add a lesson to practice you pick its topic (for example SRE material under "Production and DevOps"). Is picking it each time right, or should each source have a default topic you set once?
3. **When a card is taken out of practice** (by you, or because its source changed), should its past review history be kept or deleted with it? The proposal keeps nothing of the card itself; the history question is yours.
4. **Limit.** The proposal allows at most 500 Lab cards in practice. Is that right?
