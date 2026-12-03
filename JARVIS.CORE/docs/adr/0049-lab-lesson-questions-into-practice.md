# ADR 0049: An accepted lesson's question becomes a practice card

Status: **accepted** (Engineering Lab Phase 2, V12-08). Proposed and design-reviewed on 3 December 2026 (PR #163); the owner answered the four questions below on 3 December 2026. **Not built yet.** Each implementation slice still needs its own reviewed pull request.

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
- **It is reviewed only where its label is shown (ADR49-1).** Two existing readers of the card store would otherwise pick it up unlabelled, and both must exclude any card with `LabProvenance` set, as they already exclude recorded and generated cards:
  - `ContextSelector.Select`, so a Lab card is never put into a paid prompt as context;
  - `VoiceRecallService`, which serves due cards in voice recall and labels only generated ones.

  Voice recall of Lab cards, with its own spoken label, would be a later record.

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
  4. create the card through `LearningService`'s existing create path, with a new optional provenance record `LabProvenance` (§7; like `GeneratedQuestionId`, omitted from JSON when null, so existing cards serialise exactly as before);
  5. the item becomes `Published`, revision + 1.
- **Additive columns on `LabDerivedItems` (ADR49-L1):**
  - `CardId`;
  - `PublishRequestId`;
  - `PublishedDomain`;
  - `NormalizedPromptHash`, the SHA-256 of the normalised prompt, indexed for the duplicate check among `Published` items;
  - `PublishedAt`;
  - `RemovedReason`, a fixed code for retirement or quarantine (for example `source-paused`, `permission-removed`, `terms-changed`, `version-purged`).

  The scheduling-rule version is already on the card.
- **Replay:** the same request id returns the same card while it is published. After removal it is refused (410), never re-created. A different request for an already published item is 409.

### 4. Version pinning
- **A card is pinned to the item's id and the revision at publishing,** and the item's content is immutable after it passes the checks (ADR 0048), so the card's text never changes under it.
- **Reviews of the card belong to the card, as today.** Retiring or quarantining removes the card and its future schedule. The question of whether past review events stay is the owner's (question 3).

### 5. Quarantine
**The invariant (ADR49-3):** a card stays in practice only while its source would still allow the lesson to be made. In the same transaction as the source action that breaks this, Core moves each `Published` item from that source to `Quarantined` and removes its card. That covers:
- any source action after which the source is not `Approved` with `DeriveExercise` permitted. Today those are pause, restore to proposed, narrowing the requested operations to exclude `DeriveExercise`, and never-fetch. Exclusion **withdraws** instead (ADR 0048 §9);
- a **material** terms change (`SourceRegistryActions.IsMaterial`, ADR 0045);
- purging the version the item came from.

**An immaterial terms change does not quarantine published cards,** even though it stops *new* lessons from being asked for or published on the old terms (ADR 0048 §2's re-check refuses on any later terms sequence). That difference is deliberate: an immaterial change keeps what was agreed for existing material.

The owner sees the reason (`RemovedReason`). Re-publishing a quarantined item isn't allowed: the source must be approved again and a new lesson asked for, since the old version is no longer the basis.

### 6. Privacy and removal
- **A Lab card is the owner's data** like any card. It is exported and erased with Core, and retention applies to its review history as today.
- **Removal removes every copy (ADR49-2),** modelled on `GeneratedPracticePrivacy.Purge` and found through `LabProvenance.ItemId`. Every durable card copy is found in:
  - the live card;
  - the projection baseline;
  - review results, since each `LearningReview.Result` is a full card snapshot;
  - creation receipts.

  On **every** removal (retirement, quarantine, withdrawal), in the same transaction, Core:
  - removes the card, its baseline and baseline reviews, and its voice recalls;
  - invalidates agent sources for it;
  - retires its creation receipt (`LearningCreationReceipt.Retire`), so replaying the publish request is refused, never re-created or echoed.
- **Review history:**
  - **On withdrawal** (the source excluded), the card's reviews and manual sequences are always deleted, so none of the lesson's text remains anywhere, export included (ADR 0048 §9).
  - **On retirement or quarantine,** what happens to the reviews is owner question 3. Keeping history must not keep text: kept reviews would be stored content-free (dates, ratings, response times, no card snapshot). Deleting them is the same as withdrawal.
- **Export carries the item's status and card id,** so the link is visible in the owner's data.

### 7. Showing it
- **In the Lessons view:** an accepted lesson gets "Add to practice" with a domain picker. A published one shows "In practice (domain)" and "Take out of practice". A quarantined one shows its reason.
- **In practice,** a Lab card shows the same "AI-written from <source>; checked by Core's rules; accepted by you" label, the source and licence links, and the private-use flag. It is reviewed like any card.
- **How the practice view gets this (ADR49-4):** `LearningItem` gains one optional record, `LabProvenance(Guid ItemId, string SourceName, string Attribution, string Licence, bool PrivateUseOnly)`, omitted from JSON when null, so a non-Lab card serialises byte-identically.
  - It is copied from the item when publishing, since the item's content and the source's terms on it are fixed by then.
  - It is removed with the card.
  - `GET /api/learning` needs no extra call, and the browser shows the label and links from it.
  - "`LabDerivedItemId`" elsewhere in this record means `LabProvenance.ItemId`, not a second field.

## Required tests (all on fixtures; no paid call)
- **Moves:** each allowed move, each refused one, and the revision rule.
- **Publish:**
  - only from `Accepted` with the expected revision;
  - eligibility re-checked: a paused source, an excluded source, a purged version or a changed terms check each refuse;
  - a duplicate prompt refuses;
  - the bound refuses;
  - replay returns the same card;
  - a second request for a published item is 409.
- **The card:** its prompt, answer, domain and label; `LabProvenance` set; an existing card's JSON unchanged.
- **Retire and quarantine** each remove the card in the same transaction, and the item can't be published again.
- **Quarantine triggers:** pause, restore to proposed, narrowing out `DeriveExercise`, never-fetch, a material terms change and a version purge each quarantine. An immaterial terms change doesn't.
- **Exclusion of the source** withdraws the item and removes the card.
- **All copies:** after any removal, nothing of the card's prompt or answer is in the live cards, baselines, reviews, creation receipts, voice recalls or the Core export. After withdrawal, no reviews of the card remain. Replaying the publish request after removal is refused.
- **Excluded from unlabelled readers:** a due Lab card is never chosen by `ContextSelector` and never served by `VoiceRecallService`.
- **Contract:** `LabProvenance` is present on a Lab card in `GET /api/learning` and absent on every other card.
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
**Answered on 3 December 2026.**
1. **Yes:** a recall card first. Drills and voice practice are later records.
2. **One topic per source, set once, not each time.** Each source gets an optional practice topic (a `LearningDomain`), set by the owner as a source action under the existing owner controls and recorded with the source's other settings. Publishing uses it, and `domain` leaves the publish request. Publishing from a source with no topic set is refused (409, "set this source's practice topic first"). Changing the topic later doesn't move cards already published.
3. **Delete it.** When a card is retired or quarantined, its reviews and manual sequences are deleted, the same as withdrawal (§6). No review history of a removed card is kept.
4. **Yes:** at most 500 Lab cards in practice.

1. **Recall card first?** This record publishes a Lab question as a recall card only, not as a drill or voice-practice question. Is that the right first step, or do you want Lab questions in drills or voice practice in the same release (which needs a bigger design)?
2. **Topic.** When you add a lesson to practice you pick its topic (for example SRE material under "Production and DevOps"). Is picking it each time right, or should each source have a default topic you set once?
3. **When you take a card out of practice, or its source changes,** should its past review history be kept (dates and ratings only, no text) or deleted with it? If you exclude the source, the history is always deleted.
4. **Limit.** The proposal allows at most 500 Lab cards in practice. Is that right?
