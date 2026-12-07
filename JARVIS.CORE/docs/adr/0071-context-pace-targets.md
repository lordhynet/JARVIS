# ADR 0071: context-sensitive pace targets (requirement §4.4)

Status: **proposed** (7 December 2026). Requirement §4.4 ("The target speaking pace must depend on context") and the remaining-work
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

2. **Context comes from what's being practised**, never guessed from the words: recruiter screen and mock phone screen scenarios are
   `recruiter`; presentation rehearsal is `presentation`; the technical drill modes and the code-review, production-incident and
   payments scenarios are `technical`; the system-design drill and the senior and staff scenarios are `system-design`; other
   interview scenarios are `technical`; social practice is `social`. Anything else has **no target** (shown as "no pace target for
   this practice").
3. **The comparison is a label, never a grade:** for each timed turn and session, `slower than the guide`, `within the guide` or
   `faster than the guide`, plus the same for the quiet share when Core timing exists. Untimed speech shows "pace unknown"; text-only
   answers show nothing. Shown wherever delivery metrics already appear (scenario debriefs and the delivery view).
4. **No model call, stored state or cost**; computed on read from existing measurements.

## Checks the slice must carry

- Each context's boundaries: exactly at the minimum and maximum are `within`; one below and above are `slower` and `faster`.
- Context mapping for every scenario key and drill mode; unknown practice has no target.
- Untimed speech is `pace unknown`; quiet share is compared only with Core PCM timing.
- The table and its version are exposed with the labels so a view can say which guide was used.

## Slices

1. The table, the mapping and the labels on existing delivery views, with tests.

## Owner question

1. Are these guide ranges right for you, or would you like different numbers (for example a faster recruiter pace)?

## Rejected

- **Inferring the context from the words spoken:** unreliable; the practice the owner chose is the honest signal.
- **A pace score:** a range can't be calibrated to the owner yet; a labelled comparison is honest.
