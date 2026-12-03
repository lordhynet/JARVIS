# Practice persistence design (proposed, revised 3 December 2026)

Status: **PROPOSED, needs design review before implementation.** It accompanies the all-purpose realtime voice practice design (PR #58). This revision answers the design review of 28 November 2026 (P1 to P4). Nothing in it is built, and **language practice stays switched off and unactivated** until this is approved and the owner turns it on.

Source facts below were checked against `development` at `a56f238` (3 December 2026).

## Principles
- **One history:** canonical `TrainingAttempts`. No second attempt store and no second review state.
- **Unscored stays unknown:** never a score of 0, never a failed assessment, never a learning card or review step from an unscored turn.
- Interview coaching behaviour and statistics are unchanged.

## Technical topics: no new persistence
Unchanged from the reviewed revision. Realtime technical practice saves through the existing canonical write and needs nothing here. This now covers 64 authored questions and AI-generated questions.

## Language topics: the proposal

### The record
- `TrainingAttempt` gains one optional property, **`Practice: PracticeTurnRecord?`**, omitted from JSON when null. Every existing attempt and every interview write is byte-identical.
- `PracticeTurnRecord` holds:
  - `Kind`: `"language"`, the only value in this slice;
  - `Locale`, for example `fr-FR`;
  - `ItemKey` and `ItemVersion`, from `ForgeDrillCatalog`;
  - `CatalogueVersion` and `ProfilesVersion`, the two version constants in code;
  - `Outcome`: `"practice_only"`, the only value;
  - `CaptureId`: the captured utterance the turn was derived from.
- `QuestionId` is the catalogue item's id, which is derived from the locale and item key. `Answers[0]` is the captured transcript, with its accents exactly as captured. `Assessments` is empty and stays empty.

### P1: no new mode, no migration, and what rollback means
**Decision: option (b).** A language turn uses an existing `TrainingMode` value (the drill's mode) and is told apart by `Practice`. There is **no new enum value and no migration**.

Why this removes the migration problem the review found:
- Attempts are stored as JSON documents in `RuntimeTrainingRows` (`RuntimeTrainingRows.cs`). An optional property needs no schema change.
- Migration `20261127024702_CanonicalTrainingRows` has a Down validator that requires `Mode` between 0 and 8 and checks a fixed list of fields. It does **not** reject fields it doesn't name. A language attempt with an existing mode and an extra `Practice` object therefore passes it unchanged, and that migration is not touched.

That leaves two different rollbacks, and they are not the same thing:

| Rollback | What happens to practice-marked attempts | Supported? |
|---|---|---|
| **Database** downgrade past `CanonicalTrainingRows` and up again | The rows pass the Down validator, move into the runtime document with `Practice` intact, and come back on Up | Yes, and tested (below) |
| **Binary** rollback to a Core built before this slice | That Core ignores `Practice` when it reads the row, so it would treat a language turn as an interview attempt whose question isn't in the bank | **Only after a purge** |

Binary rollback procedure, stated plainly because old code can't be changed:
1. Language practice has an operator switch, `Forge:LanguagePractice:Enabled`, **off by default**. With it off, no practice-marked attempt is ever written, and a binary rollback needs nothing.
2. If it was ever on, the owner runs **"remove language practice history"** before rolling the binary back. It tombstones every practice-marked attempt through the existing deletion write, after an export.
3. I can't run an older binary against these rows in a test, so its behaviour with leftover rows is **unverified**. The procedure exists so that case never arises.

### P2: what every reader and writer does with a practice-marked attempt
Insertion alone guarantees nothing, as the review said. Each consumer of `TrainingAttempts` is listed here with its rule. "Excluded" means filtered by `Practice is not null`.

| Consumer | File | Rule for a practice-marked attempt |
|---|---|---|
| Canonical answer write | `TrainingService.Apply` | **Not used.** A separate `ApplyPracticeTurn` writes the attempt and its receipt only. It never touches `Learning`, `TrainingBaselines`, `TrainingBaselineReviews` or `Reviews` |
| History cap (10,000 attempts) | `TrainingService`, `GeneratedPracticeService` | Counts towards the shared cap, with its own lower cap of 3,000 so practice can't crowd out interview history |
| Replay of a captured answer | `VoicePracticeService`, `ForgeDrillWrites` | Same operation id and fingerprint returns the saved turn; a different fingerprint is 409; a removed turn can't be replayed |
| Assessment (self or AI) | `TrainingService.AssessAsync`, `AiCoach` | **Refused with 409 before any reservation or provider call** |
| Answer correction | `TrainingCorrection` | **Refused with 409.** A turn is a captured transcript, and correction needs a baseline, which a practice turn never has |
| Scoped deletion | `TrainingDeletion` | Allowed. It tombstones the attempt and **skips the projection rebuild**, since there is no card to rebuild |
| Card projection | `TrainingProjection`, `PostgresTrainingProjection` | Excluded from every projection input |
| Attempt by id | `TrainingHandlers` | Returned, with `Practice`, so a client can label it |
| Session list, dashboard, recent attempts, weak domains, practice days | `TrainingHandlers` | **Excluded.** Interview statistics don't change |
| Coaching session summary | `CoachingHandlers` | Excluded |
| Drill view | `TrainingDrillService.View` | Included in its own drill's view |
| Question choice for technical drills | `TrainingDrillService` | No effect: a catalogue item id is never a bank question id |
| "Authored questions exhausted" | `GeneratedPracticeService` | Excluded |
| Recording and generated-question privacy | `RecordedPracticePrivacy`, `GeneratedPracticePrivacy` | No effect: they select by question ids a language turn never has |
| Export | `DataPrivacy` | Included, with `Practice` |
| Retention | `DataPrivacy` | Same answer-age rule and the same tombstone |
| Erasure and counts | privacy stores | Removed with everything else; counted with training answers |
| Row codec | `RuntimeTrainingSnapshot` | Validates `Practice` when present: known kind, a starter locale, a catalogue item and version that exist |

### P3: who supplies what, and the guards
- **Nothing comes from the client.** The turn is derived inside one Core transaction from the conversation's latest unrestricted captured utterance, exactly as `ForgeDrillWrites.SubmitAnswerAsync` already does for Forge technical drills: the operation id is derived from the session and the capture, the text is the capture's text, and the item is the drill's current step.
- **The same fences, in the same transaction, before anything is written:** the active conversation and device; the current, unexpired, unlocked audio lease; not a retired session; not a restricted or private-interview conversation; Forge available; the drill's programme current (not paused, deleted or reconfigured); the binding and the Forge-attributed window continuous. A mismatch ends the drill with a recorded reason, as today.
- **Fingerprint:** computed in Core over the operation id, the item id and version, and the captured text.
- **Locale and content:** the drill's locale must be a starter profile and the item must belong to that locale and version. A mismatch is refused.

### P4: minutes stay unknown
- A practice turn records **no duration and no speaking rate**. Those fields are null on attempts today and stay null.
- Forge reports **turns** per locale only. "Minutes practised" isn't shown or derived until a measured, per-capture duration exists and is reviewed.

### What a saved turn means
A saved language turn means "practised". It never means "mastered", "passed" or "failed", and it carries no score. The realtime voice's own wording about the answer is conversation, not evidence: it isn't stored as an assessment and isn't pronunciation evidence.

## Tests required at implementation
- Interview JSON is byte-identical: an attempt with no `Practice` serialises exactly as before.
- A practice turn creates no card, baseline, baseline review or review, and leaves every existing card untouched.
- Each row of the P2 table, including the two refusals happening before any provider call.
- Replay, a conflicting replay, and replay of a removed turn.
- Every fence in P3, each with nothing written.
- A locale or content mismatch is refused.
- With the switch off, no practice-marked attempt can be written.
- The practice cap refuses at 3,000 and leaves interview writes working.
- "Remove language practice history" leaves no live practice-marked attempt and changes no interview attempt, card or statistic.
- PostgreSQL: a round trip preserves `Practice`; and with practice-marked rows present, migrating down past `CanonicalTrainingRows` and up again preserves every row unchanged.
- Dashboards, weak domains, practice days and the coaching summary are identical with and without practice turns present.
- Export includes practice turns; retention and erasure remove them.

## Not in this design
- Scoring, pronunciation assessment, or any use of the realtime voice's feedback as evidence.
- Review scheduling for language items.
- Spanish and English content. The catalogue has ten French items today and nothing else.
- Turning language practice on. That is the owner's decision, together with activating the French domain.

## Decisions asked of the reviewer
1. **P1:** existing mode plus the `Practice` discriminator, with no migration, and the binary-rollback procedure above.
2. **P2:** the table, in particular refusing assessment and correction outright.
3. **P3:** reusing the Forge drill fence unchanged.
4. **P4:** turns only.
