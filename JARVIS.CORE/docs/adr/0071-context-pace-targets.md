# ADR 0071: context-sensitive pace targets (requirement §4.4)

Status: **proposed, revision 2** (7 December 2026). R2 answers ADR71-M1 (how turns get a context, mixed sessions) and ADR71-M2
(an exhaustive mapping). Requirement §4.4 ("The target speaking pace must depend on context") and the remaining-work
audit ("Context-sensitive pace targets … no per-context target table found"). Each implementation slice needs its own exact-source
review.

## Context

- `SpeechDelivery.Measure` already computes, per captured user turn, words per minute from provider VAD duration and, when Core's PCM
  quiet-frame timing is present, the quiet share of the audio; sessions aggregate both. Nothing compares them with a target, and the
  one target that exists isn't context-specific.
- §4.4's contexts: recruiter call (concise, conversational), technical explanation (slower, deliberate, structured), system design
  (high level before detail), social conversation (natural), presentation (controlled pacing, intentional pauses).

## Decision (proposed)

1. **An authored table, `PaceTargets`, version `pace-targets-v1`**, labelled as **practice guidance, not a measured norm**:

   | Context | Words per minute guide | Quiet share guide | Note shown |
   |---|---|---|---|
   | `recruiter` | 140–170 | 0.10–0.25 | Concise and conversational. |
   | `technical` | 120–150 | 0.15–0.30 | Slower and structured; pause between steps. |
   | `system-design` | 120–150 | 0.15–0.30 | High level before detail; pause before going deeper. |
   | `social` | 130–170 | 0.10–0.30 | Natural, not rehearsed. |
   | `presentation` | 110–140 | 0.20–0.35 | Controlled pace with intentional pauses. |

2. **Context comes from what's being practised**, never guessed from the words. The exhaustive mapping (a test asserts every
   scenario key, catalogue exercise and drill mode is listed):

   | Context | Coaching scenarios | Catalogue exercises | Drill modes |
   |---|---|---|---|
   | `recruiter` | `scenario-recruiter`, `scenario-phone-screen` | `recruiter`, `phone-screen` | — |
   | `technical` | `scenario-hiring-manager`, `scenario-engineering-manager`, `scenario-cv-deep-dive`, `scenario-code-review`, `scenario-production-incident`, `scenario-payments`, `scenario-panel`, `scenario-hostile-qa` | `explain-simply`, `story-30`, `story-60`, `cv-defence`, `hiring-manager`, `engineering-manager`, `technical-cv`, `behavioural`, `code-review`, `production-incident`, `payments` | `RapidDrill`, `ExplainSimply`, `SpacedReview`, `DeepDive`, `FailureInjection`, `ProductionIncident`, `CodeReview`, `RandomMixedInterview` |
   | `system-design` | `scenario-senior-engineer`, `scenario-staff-principal` | `senior-engineer`, `staff-principal`, `architecture` | `ArchitectureChallenge` |
   | `social` | — | `small-talk` | — |
   | `presentation` | `scenario-presentation` | `point-first`, `workplace-update` | — |
   | **no target** | — | `slow-warmup`, `slower-repeat`, `recovery`, `daily-review`, `interview-debrief` | any **Forge language drill** (`TrainingDrill.Language` set), whatever its mode |

   The warm-ups are pace exercises in their own right, and the debrief and language practice aren't comparable to an English
   speaking guide; a new scenario, exercise or mode has no target until it is added here.
2a. **How a turn gets its context on read:** a captured voice turn is linked to practice when it is the `AnswerUtteranceId` of a
   `VoiceCoaching` record (its exercise id) or one of its `ScenarioAnswers` (its scenario key). Linked turns take that practice's
   context; unlinked turns (ordinary conversation, and technical drill answers until they carry a captured-turn link) get **no
   target**. Private recorded-interview practice (`SourceRecordingId` or `InterviewRecordId` set) gets no target: it's the owner's real
   interview, not authored practice.
2b. **Sessions:** a `SpeechDeliverySession` shows a session-level comparison **only when every timed turn in it resolves to the same
   single context** (as in a scenario debrief). Mixed or partly unlinked sessions show per-turn labels only, never a blended target.
2c. **Contracts:** the new fields on `SpeechDeliveryTurn` and `SpeechDeliverySession` (context, pace label, quiet-share label, guide
   version) are additive and nullable, so existing JSON callers are unaffected.
3. **The comparison is a label, never a grade:** for each timed turn and session, `slower than the guide`, `within the guide` or
   `faster than the guide`, plus the same for the quiet share when Core timing exists. Untimed speech shows "pace unknown"; text-only
   answers show nothing. Shown wherever delivery metrics already appear (scenario debriefs and the delivery view).
4. **No model call, stored state or cost**; computed on read from existing measurements.

## Checks the slice must carry

- Each context's boundaries: exactly at the minimum and maximum are `within`; one below and above are `slower` and `faster`.
- The mapping lists every `CoachingScenarios` key, every `CoachingCatalog` exercise and every `TrainingMode`; a Forge language drill
  has no target.
- In `GET /api/coaching/delivery`: a linked turn carries its context and label; an unlinked turn has none; a mixed-context session
  has per-turn labels and no session-level target; a recorded-interview turn has none.
- Untimed speech is `pace unknown`; quiet share is compared only with Core PCM timing.
- The table and its version are exposed with the labels so a view can say which guide was used.

## Slices

1. The table, the mapping and the labels on existing delivery views, with tests.

## Owner question

1. Are these guide ranges right for you, or would you like different numbers (for example a faster recruiter pace)?

## Rejected

- **Inferring the context from the words spoken:** unreliable; the practice the owner chose is the honest signal.
- **A pace score:** a range can't be calibrated to the owner yet; a labelled comparison is honest.
