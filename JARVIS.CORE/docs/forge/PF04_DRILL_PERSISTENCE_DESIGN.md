# Practice persistence design (proposed, revised 3 December 2026)

Status: **design approved and built on 3 December 2026**, through reviewed pull requests: the receipt-based replay fix (#141), the practice-turn and language-drill records with a rule for every reader (#142), the switch and the practice-turn write (#143), the fenced Forge write with receipt clearing on deletion and retention (#144), "Remove language practice history" (#145), and the PostgreSQL, migration, export and erasure tests (#148). **Language practice stays switched off** (`Forge:LanguagePractice:Enabled` is off by default) until the owner turns it on. It accompanies the all-purpose realtime voice practice design (PR #58). This revision answers the design reviews of 28 November 2026 (P1 to P4) and 3 December 2026 (PF04-1 to PF04-3).

Source facts below were checked against `development` at `a56f238` (3 December 2026).

## Principles
- **One history:** canonical `TrainingAttempts`. No second attempt store and no second review state.
- **Unscored stays unknown:** never a score of 0, never a failed assessment, never a learning card or review step from an unscored turn.
- Interview coaching behaviour and statistics are unchanged.

## Technical topics: no new persistence
Unchanged from the reviewed revision. Realtime technical practice saves through the existing canonical write and needs nothing here. This now covers 64 authored questions and AI-generated questions.

## Language topics: the proposal

### The attempt record
- `TrainingAttempt` gains one optional property, **`Practice: PracticeTurnRecord?`**, omitted from JSON when null. Every existing attempt and every interview write is byte-identical.
- `PracticeTurnRecord` holds:
  - `Kind`: `"language"`, the only value in this slice;
  - `Locale`, for example `fr-FR`;
  - `ItemKey` and `ItemVersion`, from `ForgeDrillCatalog`;
  - `CatalogueVersion` and `ProfilesVersion`, the two version constants in code;
  - `Outcome`: `"practice_only"`, the only value;
  - `CaptureId`: the captured utterance the turn was derived from.
- `QuestionId` is the catalogue item's id, which is derived from the locale and item key. `QuestionVersion` is the item's version. `Answers[0]` is the captured transcript, with its accents exactly as captured. `Assessments` is empty and stays empty.

### The drill record
- `TrainingDrill` gains one optional property, **`Language: TrainingDrillLanguage?`**, omitted from JSON when null, holding `Locale`, `CatalogueVersion` and `ProfilesVersion`. It sits on the drill, not on `TrainingDrillForge`, so the Forge attribution record is unchanged.
- Each step's `QuestionId` and `QuestionVersion` are a catalogue item's id and version. The item key is found by looking the id up in the catalogue for the drill's locale.
- **How a write tells the two kinds of Forge drill apart:** `ForgeDrillWrites.SubmitAnswerAsync` runs every existing fence first, then branches on the drill:
  - `Language` is null: the existing path, unchanged, ending in `TrainingService.Apply`;
  - `Language` is set: the new `ApplyPracticeTurn`, which never calls `TrainingService.Apply` or `TrainingService.Prepare`.
- The ordinary (non-Forge) answer path refuses a drill whose `Language` is set.
- **Content changed between start and answer.** At each answer, and when a language drill is resumed, Core checks that the drill's `CatalogueVersion` and `ProfilesVersion` equal the current constants, that the locale is still a starter profile, and that the step's item id and version exist in the current catalogue for that locale. If any check fails, the drill is ended with the recorded reason `language_content_changed`, that end is committed, nothing is saved, and the request is refused with 409. This is the same shape as today's window-mismatch ending.

### P1: no new mode, no migration, and what rollback means
**Decision: option (b).** A language turn uses an existing `TrainingMode` value (the drill's mode) and is told apart by `Practice`. There is **no new enum value and no migration**.

Why this removes the migration problem the first review found:
- Attempts are stored as JSON documents in `RuntimeTrainingRows` (`RuntimeTrainingRows.cs`). An optional property needs no schema change.
- Migration `20261127024702_CanonicalTrainingRows` has a Down validator that requires `Mode` between 0 and 8 and checks a fixed list of fields. It does **not** reject fields it doesn't name. A language attempt with an existing mode and an extra `Practice` object passes it unchanged, and that migration is not touched.

**What the stored-row codec checks (PF04-1).** `RuntimeTrainingSnapshot` decodes and validates every training row on every runtime load, and today it checks structure only; it never consults `QuestionBank`. It stays that way. For a row with `Practice` it checks only:
- `Kind` is `"language"` and `Outcome` is `"practice_only"`;
- `Locale`, `ItemKey`, `CatalogueVersion` and `ProfilesVersion` are non-empty;
- `ItemVersion` is greater than zero and `CaptureId` isn't the empty id.

**It never looks at the live catalogue or profiles.** Whether a locale is a starter profile and whether an item and version exist are checked only when a turn is written and when a language drill is resumed. So a later release that changes an item's version, or retires an item, can never stop stored rows from loading.

That leaves two different rollbacks:

| Rollback | What happens to language rows | Supported? |
|---|---|---|
| **Database** downgrade past `CanonicalTrainingRows` and up again | The rows pass the Down validator, move into the runtime document with `Practice` intact, and come back on Up | Yes, and tested (below) |
| **Binary** rollback to a Core built before this slice | That Core ignores `Practice` and `Language`, so it would treat a language turn as an interview attempt, and a language drill as a technical drill, whose questions aren't in the bank | **Only after "remove language practice history"**, defined next |

### "Remove language practice history" (PF04-1)
One owner action, behind browser owner step-up, run **after an export** and with the operator switch off. In **one Core transaction** it **hard-removes**, leaving no tombstone:
- every `TrainingAttempt` whose `Practice` is set, live or already tombstoned;
- every `TrainingOperations` receipt whose kind is `practice-submit` (see P3);
- every `TrainingDrill` whose `Language` is set, whatever its status, including an active one;
- any pending Forge start that asked for a language;
- any Forge realtime binding owned by a removed pending language start, or belonging to a session whose active Forge drill was a removed language drill. Bindings of technical Forge practice are left alone.

Afterwards the store holds no language row of any kind, the removed rows no longer count towards any cap, and an older Core sees nothing it doesn't understand. It changes no interview attempt, card, baseline, review or statistic.

Binary rollback, stated plainly because old code can't be changed:
1. With the operator switch `Forge:LanguagePractice:Enabled` never turned on, no language row exists and a binary rollback needs nothing.
2. If it was ever on, the owner runs the removal above first. **A binary rollback with language rows still present is unsupported.**
3. I can't run an older binary in a test. What is tested instead is that after the removal, the whole remaining training state deserialises into copies of the pre-slice `TrainingAttempt` and `TrainingDrill` shapes with nothing lost and no language row among them.

### P2: what every reader and writer does with a language row
Insertion alone guarantees nothing, as the first review said. Each consumer is listed with its rule. "Excluded" means filtered by `Practice is not null`. This table was corrected after the second review (PF04-2).

| Consumer | File | Rule |
|---|---|---|
| Canonical answer write | `TrainingService.Apply`, `Prepare` | **Never used for a language turn.** `ApplyPracticeTurn` writes the attempt and its receipt only. It never touches `Learning`, `TrainingBaselines`, `TrainingBaselineReviews` or `Reviews`. It refuses if the operation id already holds an attempt whose `Practice` is null |
| Ordinary voice answer | `VoicePracticeService.AnswerAsync` | **Refuses** when the operation id already holds an attempt whose `Practice` is set, and refuses a drill whose `Language` is set. A language turn can never be returned through the path without Forge fences |
| Replay | `VoicePracticeService`, `ForgeDrillWrites`, `ApplyPracticeTurn` | Replay is decided from the **`TrainingOperations` receipt**, not from the attempt alone: the kind and fingerprint must match (409 otherwise), and a purged receipt is refused with `training_operation_purged`. Today both voice paths return an existing attempt without consulting the receipt; the language slice must not copy that, and closing it on the two existing paths is listed under "Before the language slice" |
| History caps | `TrainingService`, `GeneratedPracticeService`, `ApplyPracticeTurn` | The shared cap is unchanged: 10,000 rows, counting tombstoned rows, as today. Language turns have their own cap of 3,000 rows, **counted the same way (live and tombstoned)**. A language write is refused when either cap is reached. An interview write is refused only by the shared cap, so at least 7,000 rows always remain available to interview history. Hard removal frees its rows from both counts |
| Assessment, self or AI | `TrainingService.AssessCoreAsync`, `AiCoach.TechnicalAsync` | **Refused with 409.** The check on `Practice` comes **first**, before the generated-question check, any reservation and any provider call, so the refusal names the real reason |
| Answer correction | `TrainingCorrection.Decide` | **Refused with 409 inside `Decide`**, so the in-memory path and `PostgresRuntimeStore.CorrectTrainingAnswerAsync` both refuse before `RequireBaseline` and before reading the projection |
| Scoped deletion | `TrainingDeletion`, `PostgresTrainingDeletion` | Allowed. It tombstones the attempt, clears its receipt's fingerprint, and **skips the projection rebuild** |
| Origin label | `TrainingProjection.Origin`, `Summary` | Today any question id not in the bank is labelled `ai-generated-unverified`. A language turn is authored content, so `Origin` returns a distinct value, `language-practice`, when `Practice` is set, and never the generated label |
| Card projection | `TrainingProjection`, `PostgresTrainingProjection` | Excluded from every projection input |
| Attempt by id | `TrainingHandlers` | Returned as a `TrainingAttempt`, which carries `Practice`. The `language-practice` origin appears on the summary type, `TrainingAttemptSummary` |
| Session list, dashboard, recent attempts, weak domains, practice days | `TrainingHandlers` | **Excluded.** Interview statistics don't change |
| Coaching session summary | `CoachingHandlers` | Excluded |
| Drill view | `TrainingDrillService.View` | Included in its own drill's view |
| Question choice for technical drills | `TrainingDrillService` | No effect: a catalogue item id is never a bank question id |
| "Authored questions exhausted" | `GeneratedPracticeService` | Excluded |
| Generated-question purge | `GeneratedPracticePrivacy.Purge` | Today it guards only against bank ids. It must **also skip any attempt whose `Practice` is set and any drill whose `Language` is set**, so a catalogue id passed to it can never tombstone a language turn or overwrite a language drill's steps |
| Recorded-practice privacy | `RecordedPracticePrivacy` | Selects by recording card ids. It must skip attempts whose `Practice` is set, for the same reason |
| Export | `DataPrivacy` | Included, with `Practice`; language drills included with `Language` |
| Retention | `DataPrivacy` | Same answer-age rule and the same tombstone; the receipt's fingerprint is cleared |
| Erasure and counts | privacy stores | Removed with everything else; counted with training answers |
| Row codec | `RuntimeTrainingSnapshot` | Structure only, as described under P1 |

### P3: who supplies what, the receipt, and the guards
- **Nothing comes from the client.** The turn is derived inside one Core transaction from the conversation's latest unrestricted captured utterance, exactly as `ForgeDrillWrites.SubmitAnswerAsync` does today: the operation id is derived from the session and the capture, the text is the capture's text, and the item is the drill's current step.
- **The same fences, in the same transaction, before anything is written:** the active conversation and device; the current, unexpired, unlocked audio lease; not a retired session; not a restricted or private-interview conversation; Forge available; the drill's programme current; the binding and the Forge-attributed window continuous. A mismatch ends the drill with a recorded reason, as today. Then the content check described under "The drill record".
- **The receipt** is a `TrainingOperation` with its own kind, **`practice-submit`**, distinct from `submit` and `generated-submit`.
- **The fingerprint** is computed in Core over all of: session id, drill id, step index, mode, locale, item key, item version, catalogue version, profiles version, capture id and the captured text. A replay that differs in any of them is a conflict (409).
- **When a receipt is purged:**

  | Event | Receipt |
  |---|---|
  | Scoped deletion or retention tombstones the turn | Kept, with its fingerprint cleared, so a replay is refused with `training_operation_purged` |
  | "Remove language practice history" | Removed |
  | Whole-Core erasure | Removed |

### P4: minutes stay unknown
- A practice turn records **no duration and no speaking rate**. Those fields are null on attempts today and stay null.
- Forge reports **turns** per locale only. "Minutes practised" isn't shown or derived until a measured, per-capture duration exists and is reviewed.

### What a saved turn means
A saved language turn means "practised". It never means "mastered", "passed" or "failed", and it carries no score. The realtime voice's own wording about the answer is conversation, not evidence: it isn't stored as an assessment and isn't pronunciation evidence.

## Before the language slice
One change to existing behaviour comes out of the second review and should be its own reviewed slice first, because it touches the technical paths:
- `VoicePracticeService.AnswerAsync` and `ForgeDrillWrites.SubmitAnswerAsync` return an existing attempt for a repeated capture without consulting its `TrainingOperations` receipt. They should decide replay from the receipt, as `TrainingService.Replay` does: matching kind and fingerprint, and a purged receipt refused.

## Tests required at implementation
- Interview JSON is byte-identical: an attempt with no `Practice` and a drill with no `Language` serialise exactly as before.
- A practice turn creates no card, baseline, baseline review or review, and leaves every existing card untouched.
- **Stored rows always load:** a stored language turn whose item version, item key or locale no longer exists in the current catalogue or profiles still loads, exports and can be deleted.
- Each row of the P2 table, including:
  - assessment and AI feedback refused for the right reason before any provider call;
  - correction refused on the in-memory and PostgreSQL paths before any baseline read;
  - the origin label is `language-practice`, never the generated label;
  - the generated-question purge, given a catalogue item id, changes no language turn and no language drill;
  - the ordinary voice path refuses a language operation id and a language drill, and the language path refuses a technical one.
- Replay: the same input; a conflict in each fingerprint field in turn; a purged receipt (`training_operation_purged`); a removed turn.
- Every fence in P3, each with nothing written.
- Content changed between start and answer, for a catalogue version, a profiles version, a missing item and a changed item version: the drill is ended with `language_content_changed`, committed, and nothing is saved.
- With the switch off, no language turn or language drill can be written.
- Caps: a language write is refused at 3,000 language rows, counting tombstoned ones; an interview write still succeeds then; both are refused at 10,000.
- "Remove language practice history": no language attempt (live or tombstoned), no `practice-submit` receipt, no language drill (including an active one) and no pending language start remains; no interview attempt, card or statistic changes; the remaining state deserialises into copies of the pre-slice record shapes with nothing lost.
- PostgreSQL: a round trip preserves `Practice` and `Language`; and with language rows present, migrating down past `CanonicalTrainingRows` and up again preserves every row unchanged.
- Dashboards, weak domains, practice days and the coaching summary are identical with and without language turns present.
- Export includes language turns and drills; retention and erasure remove them.

## Not in this design
- Scoring, pronunciation assessment, or any use of the realtime voice's feedback as evidence.
- Review scheduling for language items.
- Spanish and English content. The catalogue has ten French items today and nothing else.
- Turning language practice on. That is the owner's decision, and it means the operator switch only. No Domain Registry activation is involved.

## Decisions asked of the reviewer
1. **P1:** existing mode plus the `Practice` discriminator, no migration, a structure-only codec, and hard removal as the only supported route to a binary rollback.
2. **P2:** the table, in particular the cross-kind refusals and the explicit skips in the two privacy purges.
3. **P3:** the `practice-submit` receipt, its fingerprint and its purge events, and the `Language` binding on the drill.
4. **P4:** turns only.
5. **Order:** the receipt-based replay fix on the existing voice paths as a separate slice before any language code.
