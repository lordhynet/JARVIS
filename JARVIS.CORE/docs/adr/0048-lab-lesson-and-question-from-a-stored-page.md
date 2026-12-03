# ADR 0048: A cited lesson and one original question from a stored page

Status: **accepted** (Engineering Lab Phase 2). Proposed and design-reviewed on 3 December 2026 (PR #132); the owner answered the four questions below on 3 December 2026 and accepted ADR 0044 at the same time. **Not built yet.** Each implementation slice still needs its own reviewed pull request.

## Context
- ADR 0047 is implemented: the owner can fetch one page of an approved source and see it stored with its provenance. Nothing reads the stored text.
- The Phase 0 supplement's first proposed use is: one SRE-book chapter, "then a cited lesson and one original question kept private" (V12-06).
- The supplement already fixes several rules for this step:
  - fetched text reaches a model only as quoted data in a fixed frame, with no tool access, and the output is validated against a schema (§4.4). `SourceFrame` is merged;
  - AI is used only for synthesis and validation, under an atomic worst-case reservation (§4.7, ADR 0044);
  - no private notebook content is sent (§4.5);
  - generated items stay draft until checks pass (C3), and there is no second question bank (§2);
  - a `ValidationRecord` holds each check's type, result and evidence (§2).
- The registry records, per source, whether its terms allow `DeriveExercise` and whether derived material is for private use only.

## Decision (proposed)

### 1. Owner-requested, one stored page at a time
- The owner picks one stored version in the browser and asks for a lesson. There's no schedule, batch or automatic run.
- The route needs browser owner step-up with a new scope, `lab.derive`, and the data epoch.
- An operator switch, `Lab:Derivation:Enabled`, is off by default. With it off the route answers 503 and no provider is called.
- The phone can't request a lesson in this step.

### 2. What may be used
Checked when the request is recorded, and again before anything is stored:
- the source is **Approved**;
- its current terms check allows **DeriveExercise**;
- the version is **Stored**: not purged, not quarantined;
- the version was stored under the source's current terms, or under terms that differ only in ways ADR 0045 treats as immaterial.

If the terms say private use only, every derived item carries that flag. It is never cleared.

### 3. What the model receives
- Only the stored text of that one version, inside `SourceFrame`, cut to a fixed bound. For an excerpt-mode version that is the excerpt.
- A fixed instruction, the same for every request. Nothing from a notebook, a conversation, memory or another source.
- No tools. The provider-neutral routing chooses the model, and the route used is recorded.

### 4. What comes back, and the checks on it
The answer must match a schema with exactly:
- **a lesson:** a title, and three to six key points. Each key point has a short supporting quote;
- **one question:** a prompt, a reference outline and two follow-ups.

Deterministic checks, each written as a validation record, and any failure rejects the whole answer:

| Check | Rule |
|---|---|
| Schema and bounds | Every field present, within its length limit, plain text |
| Citation | Each supporting quote appears in the stored text with the **same wording and punctuation**, and is at least 20 characters and three words, and at most 200 characters |
| Originality | No run of 12 or more consecutive words from the stored text appears in the lesson's own wording, the question or the outline |
| Frame integrity | The answer contains none of the frame's markers or instruction text |

How the two text checks compare:
- **Citation** compares after collapsing every run of whitespace (spaces, tabs, line breaks) to one space on both sides. Letters, case and punctuation must match exactly. A line break inside a quote therefore doesn't cause a false rejection, and a one-word quote can't pass.
- **Originality** compares word tokens: text is lower-cased, punctuation and hyphens are removed, and whitespace is collapsed, on both sides, before looking for a shared run of 12 tokens. Changing capitals or punctuation in a copied sentence doesn't get past it. Text inside the supporting quotes is excluded, since quoting is the point of them.

A second model's opinion isn't used in this step.

### 5. Storage
Three owner-scoped tables, all additive:

- **`LabDerivationRequests`**, one content-free row per request, as for fetches.
  - It is bound to its target, `(source key, version sequence)`, and records the state and outcome: stored, rejected by a check (and which), discarded at the fence, refused, or failed.
  - **Replay:** the same request id for the same target returns the recorded outcome and never calls the provider again.
  - **Conflict (409), with nothing dispatched:** the same request id for a different target; or the same request id while its earlier attempt is still preparing or dispatched, or was interrupted with an unknown outcome. This is ADR 0047's request-row contract.
- **`LabValidationRecords`**, one row per check, **keyed to the request**. Each holds the check type, pass or fail, and bounded diagnostic evidence such as a count, a position or a length. It has a nullable link to a derived item, filled only when every check passed.
- **`LabDerivedItems`**: the lesson and its question together, with the source key, version sequence, content hash, terms sequence, licence, the attribution line, the private-use flag, the model route, and a status.
  - A row is created **only when every check passed**.
  - Statuses: `Draft` (passed the checks, not yet looked at), `Accepted`, `Rejected` (by the owner) and `Withdrawn` (the source was excluded or the version purged).

**An answer that fails a check is never stored.** No `LabDerivedItems` row is written, and its text isn't kept anywhere, including in the validation evidence: copied or injected text must not be persisted by the very check that caught it. The rejection is recorded on the request row, with the failing check rows under that request.

**Bounds, refused before any spend is reserved:**

| Bound | Limit |
|---|---|
| Derived items per stored version | 5 |
| Derived items per owner | 2,000 |
| Derivation request rows per owner | 10,000 |

- **The question does not enter practice.** It isn't added to `QuestionBank`, the generated-question store, review cards or drills. Moving an accepted question into practice is the validated-lifecycle work (V12-08) and needs its own record.

### 6. Spend (ADR 0044)
- **Prerequisite:** ADR 0044 is still marked proposed. It must be accepted, before this step or together with it when the owner answers question 2, before any paid Lab adapter is written.
- One worst-case reservation per request through the existing composite path, under the owner's existing global policy. No Lab ledger and no Lab sub-cap.
- The adapter has its own state machine: `Preparing`, `Dispatched`, settled. A reservation is released only on proven non-dispatch. A crash or timeout after dispatch keeps the hold until reconciliation.
- The global paid pause refuses. Nothing is queued or retried automatically.
- A rejected answer has still been paid for. The request row records that.

### 7. Fences
1. **Decide and record** in one transaction: authority, the switch, the replay and conflict rules, eligibility (section 2), the bounds in section 5, and then the reservation.
2. **Call the provider** outside any transaction.
3. **Store** in one transaction that re-checks the epoch and eligibility:
   - an erasure in between: nothing is written;
   - a pause, exclusion, purge or material terms change in between: the answer is discarded and the request records why.

### 8. Showing it
- Browser only, under the source's stored pages.
- Every lesson shows the source's name, the page address, the licence with a link, and the label "AI-written from this page; not verified".
- Quotes are shown as quotes. The owner can accept or reject an item.

### 9. Privacy and removal
- Derived items and validation records are in the owner's export and are deleted by whole-Core erasure.
- Excluding a source withdraws its derived items and deletes their text, as ADR 0047 does for stored pages.

## Required tests (all on fixtures; no paid call)
- Each refusal in section 2, at request time and at the store fence.
- Each check in section 4, with an answer built to fail only that check. Each such answer creates **no** derived item, records the rejection on the request row, writes its check rows under that request id, and leaves none of the rejected text in storage.
- Citation: a one-word quote fails; a quote split by a line break in the stored text passes; a quote with changed punctuation fails.
- Originality: a 12-word copy with altered capitals and punctuation fails; the same words inside a supporting quote don't count.
- A source text containing instructions: the frame holds, and an answer that follows them fails a check.
- A request id reused for a different source or version, or while its earlier attempt is in flight or interrupted, is 409 and nothing is dispatched.
- Each bound in section 5 refuses before any spend is reserved.
- The ADR 0044 list: non-dispatch release, crash before and after dispatch, unknown usage held, duplicate retry, concurrent requests at the ceiling, the global pause.
- Replay by request id never calls the provider twice.
- Export, erasure and exclusion.
- Route policy: step-up scope exact; a companion and a Lab device are refused.

## Not in this step
- Entering practice, drills or the review schedule.
- Lessons on the phone, batches, schedules, PDF.
- Validation by a second model, and any score.
- Languages.

## Consequences
- The first use of paid AI in the Lab, behind a switch that is off, a step-up, and the existing budget.
- Three new tables (requests, validation records, derived items), all additive.
- An accepted lesson is a private study note with its citations. It isn't yet practice content.

## Questions for the owner
**Answered on 3 December 2026: yes to all four.** (1) Proceed on the private-personal-use basis for the SRE books. (2) The per-request worst-case reservation is accepted, including that a rejected answer is still paid for. (3) Excluding a source deletes its lessons. (4) The first step is one lesson and one question per request, for the owner to accept or reject, not yet usable as practice.

1. **Licence.** The SRE book is under CC BY-NC-ND 4.0, which doesn't permit sharing adapted material. The supplement recorded deriving exercises from it as acceptable for **private personal use only**. This design keeps every derived item private and never exports it to anyone but you. Are you content to proceed on that basis for the SRE books? This isn't legal advice. If you'd rather be stricter, the fallback is quotes and one original question only, with no key points in the lesson's own words.
2. **Spend.** Each request reserves its worst-case cost from your existing budget before it runs, and a rejected answer is still paid for. The cost per request isn't known until the model route is chosen; the build would show the reservation before you confirm. Is that acceptable?
3. **Excluding a source deletes its lessons.** The default proposed is yes, matching stored pages.
4. **Scope of the first step.** One lesson and one question per request, shown for you to accept or reject, and not yet usable as practice. Is that the right first step, or would you rather wait and have the question enter practice in the same release?
