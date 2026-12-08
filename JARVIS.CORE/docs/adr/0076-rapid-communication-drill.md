# ADR 0076: the five-question rapid communication drill

Status: **proposed** (8 December 2026). Requirement §4.5 ("Daily lifestyle drills … 5-question rapid communication drill") and the
remaining-work audit ("Daily lifestyle drills … Partial … the full nine-drill set … aren't complete"). Each implementation slice needs
its own exact-source review.

## Context

- Eight of the nine §4.5 drills exist as single-prompt communication exercises in `CoachingCatalog` (slow-speech warm-up, point first,
  explain simply, small talk, workplace update, say it again slower, recover your structure, end-of-day review) plus the 30- and
  60-second story retellings. The **5-question rapid communication drill** is the one missing.
- `CoachingScenarios` already runs a fixed sequence of prompts as one scenario: each turn becomes its own exercise
  (`ExerciseId(key, i)`), the voice and browser flows step through the turns, the answers are scored against an authored text
  checklist, and the debrief links speech delivery (ADR 0071 pace labels included). Scenario area is hard-coded today:
  `scenario-presentation` is `Communication`, every other scenario `Interview`.

## Decision (proposed)

1. **One new scenario, `scenario-rapid-communication`, "Rapid communication",** with one persona ("Colleague", friendly and quick)
   and **five short everyday prompts**, each answered in about 20 seconds:
   1. "In one sentence, what are you working on today?"
   2. "Something has slipped. Tell me the impact and what you need, briefly."
   3. "Explain what you do to someone outside tech in two sentences."
   4. "Disagree politely with a plan you think is too risky."
   5. "Close the conversation with a clear next step."
2. **A communication rubric for it,** not the interview one: *Point first* (the first sentence carries the point), *Brevity* (short
   sentences, no filler), *Clarity* (plain words, one example) and *Close* (a next step or ask). Markers are authored text checks
   like the existing rubrics; it remains "authored text checklist coverage; not an independent competence grade".
3. **The area becomes data:** `CoachingScenario` gains an `Area` (default `Interview`); `scenario-presentation` and the new scenario
   are `Communication`. Existing exercise ids, versions and areas are unchanged.
4. **Per-turn target of 20 seconds** (the exercise's `seconds`), instead of the scenarios' fixed 90, set from the scenario.
5. **Pace:** the drill's turns use the ADR 0071 **conversation** guide for pace labels.
6. **No model call or cost.**

## Checks the slice must carry

- The new scenario's five exercises exist with `Communication` area and 20-second targets; every existing scenario's exercise ids,
  areas and targets are unchanged.
- Its debrief scores against the communication rubric; the catalogue counts and the voice tool's scenario list include it.

## Slice

1. The scenario, its rubric, the `Area` and per-scenario `seconds`, pace mapping and tests.

## Rejected

- **Five separate single exercises:** the requirement is a five-question drill run as one sequence, which scenarios already do.
