# ADR 0085: "say it again, 20% slower" compares the repeat with the first answer

Status: **proposed** (17 December 2026). This design needs review before the slice merges, and the slice needs its own exact-source
review.

## Context

- The master requirements list "'Say it again, 20% slower' repetition" among the communication drills. TRN-13 adds: "The slower
  exercise is a relative comparison with the user's previous attempt, not a universal ideal WPM."
- The exercise exists: `slower-repeat`, "Say it again, slower". The comparison does not. ADR 0071 gives this exercise no pace guide
  (correctly, because a guide is an absolute range), so after the repeat the owner is told nothing about whether it was slower.
- Everything needed is already stored. Each captured voice answer is a `VoiceTurn` with its speech duration, `VoiceCoaching` links the
  turn to its coaching attempt, and `SpeechDelivery.Measure` gives words per minute.

## Decision (proposed)

1. **Compare a spoken `slower-repeat` answer with the practice answer given just before it** in the same conversation. The result is
   computed on read. There is no model call, cost, new stored state, migration or setting.

2. **Which answer is the original.** It is the latest practice answer in that session, coaching or technical, saved before the repeat
   was started and no more than 30 minutes before it. Answers to `slower-repeat` and `slow-warmup` are passed over: a second repeat is
   compared with the same original, not with the first repeat, and a warm-up is slow on purpose.
   Core never falls back to an older answer when the latest one can't be used. The owner is repeating the latest one, so an older one
   would be the wrong comparison.

3. **When the two are compared.** Both answers must:
   - be coaching answers linked to captured, unrestricted user speech in that session, with the attempt and turn paired as in ADR 0079
     (by position for a scenario);
   - never have been corrected or deleted, and have text equal to the captured turn, so the timing belongs to those words;
   - have a measured duration of at least 5 seconds and at least 20 words, because a shorter answer gives an unstable pace.

   The repeat's word count must also be between half and double the original's. Outside that, it is not plausibly the same
   explanation.

4. **The label** comes from the change in words per minute relative to the original, rounded to one decimal place:

   | Reduction | Label |
   |---|---|
   | under 5% (including faster) | `not slower` |
   | 5% to under 15% | `a little slower` |
   | 15% to 25% | `about 20% slower` |
   | over 25% | `more than 25% slower` |

   Pauses count towards slowness, because the duration includes them. When a comparison isn't possible the label is `not compared`,
   with one authored reason.

5. **What the owner sees.** One authored sentence, for example: "149 words a minute in 'Point first', then 118 in the repeat: 20.8%
   slower." It names the original exercise, so a wrong match is visible. It appears:
   - in the voice result of the `slower-repeat` answer, for the coach to say;
   - beside that turn in the existing speech delivery view.

6. **Contracts.** `SpeechDeliveryTurn` gains one nullable field, `repeat`. `VoiceCoachingView` gains the same. The voice tool
   returns the sentence as `slowerRepeat`, null for every other exercise. The version is `slower-repeat-v1`.

7. **Not a grade.** It doesn't change the Forge skill map, the daily plan, learning cards or any score. The exercise text and version
   stay as they are.

## Limits

- Core can't tell whether the words explain the same thing. It relies on the owner choosing the exercise, the order, the 30 minutes
  and the length check, and it names the original.
- An explanation given in ordinary conversation, not as a practice answer, isn't found. The comparison then uses the latest practice
  answer, if it is recent enough, and names it.
- Words per minute comes from the transcript and the provider's speech detection, so small changes are noise. That is why under 5% is
  `not slower`.

## Privacy

Private recorded-interview and remembered-interview sessions are never compared. Retired sessions are already excluded from the delivery
view. The comparison holds numbers, an authored title and turn ids, never the words spoken. Because it is computed on read, deleting or
correcting either answer removes the comparison.

## Checks the slice must carry

- Each label boundary: 4.9, 5, 14.9, 15, 25 and 25.1 percent, and a faster repeat.
- The original is the latest eligible answer: a scenario answer pairs by position; a second repeat uses the same original; a warm-up is
  passed over; an answer from another session is never used.
- No fallback: a typed, corrected, deleted, untimed, too short or technical latest answer gives `not compared` with its reason, even
  when an older answer would qualify.
- The 30-minute, 20-word, 5-second and half-to-double limits, at and just past each one.
- A corrected repeat isn't compared, a private session has no comparison, and other exercises have none.
- The voice tool returns the sentence for `slower-repeat` and null for every other exercise; the delivery endpoint carries it; the
  browser shows it on desktop and mobile widths.

## Slices

1. The comparison, the two read models, the voice result and the browser line, with tests.

## Rejected

- **A pace guide for `slower-repeat`:** it would be the universal ideal the requirement rules out.
- **Judging whether the words match:** text overlap would be an uncalibrated guess, and a shorter, clearer repeat is a good outcome.
- **Storing the comparison:** it would need deletion and correction rules of its own for something that costs nothing to recompute.
