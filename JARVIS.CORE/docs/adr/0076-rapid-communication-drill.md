# ADR 0076: the five-question rapid communication drill

Status: **proposed, revision 2** (8 December 2026). R2 answers ADR76-M1 (the pace guide), ADR76-M2 (the coach role) and ADR76-L1
(rubric markers). Requirement §4.5 ("Daily lifestyle drills … 5-question rapid communication drill") and the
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
2. **A communication rubric for it,** not the interview one. `CoachingScenarios.Score` only counts case-insensitive whole-word
   marker hits across the answers, so the dimensions and markers are chosen to be what that can actually find:
   - *Point* ("Say the point or the ask plainly."): markers such as "the point", "I need", "I'm working on", "my view".
   - *Reason* ("Give one reason or impact."): "because", "so that", "impact", "means".
   - *Example* ("Use one concrete example or plain comparison."): "for example", "for instance", "like", "such as".
   - *Close* ("End with a next step or ask."): "next", "I'll", "can you", "let's", "by".
   The description shown to the owner is coaching guidance; the score is only marker coverage. It remains "authored text checklist
   coverage; not an independent competence grade". Sentence length, filler and first-sentence position are not scored here.
3. **The area becomes data:** `CoachingScenario` gains an `Area` (default `Interview`); `scenario-presentation` and the new scenario
   are `Communication`. **Both** places that special-case `"scenario-presentation"` today derive from it instead:
   `CoachingScenarios.Exercises` (the exercise area) and `DomainPolicy.BuiltIn` (the coach role:
   `Communication` -> `AgentRole.CommunicationCoach`, otherwise `AgentRole.InterviewCoach`). Existing exercise ids, versions, areas
   and coach roles are unchanged.
4. **Per-turn target of 20 seconds** (the exercise's `seconds`), instead of the scenarios' fixed 90, set from the scenario.
5. **Pace:** the drill maps to the existing ADR 0071 **`PaceTargets.Social`** guide (`social`, 130–170 words per minute, the same guide as
   `small-talk`) through `PaceTargets.Scenarios["scenario-rapid-communication"]`. No new guide is added to `pace-targets-v1`.
6. **No model call or cost.**

## Checks the slice must carry

- The new scenario's five exercises exist with `Communication` area and 20-second targets; every existing scenario's exercise ids,
  areas and targets are unchanged.
- Its debrief scores against the communication rubric; the catalogue counts and the voice tool's scenario list include it.
- `PaceTargets.Scenarios["scenario-rapid-communication"]` is `PaceTargets.Social`.
- `DomainPolicy.BuiltIn` gives `AgentRole.CommunicationCoach` to `scenario-presentation` and `scenario-rapid-communication`, and leaves
  every existing interview scenario on `AgentRole.InterviewCoach`.
- Each rubric marker is found by `Score` in a sample answer that uses it.

## Slice

1. The scenario, its rubric, the `Area` and per-scenario `seconds`, pace mapping and tests.

## Rejected

- **Five separate single exercises:** the requirement is a five-question drill run as one sequence, which scenarios already do.
