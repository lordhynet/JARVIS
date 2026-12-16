# ADR 0080: CAREER skills on the Forge skill map (ADR 0064 slice 4, CAREER)

Status: **built** (15 December 2026 status update). The design was approved and merged in #355, and the catalogue in #356 after
review. Deployed to the live server on 16 December 2026 with development `50c3c5a`.
Design history: **proposed** (15 December 2026). This is the next division of ADR 0064's slice 4, after VOICE (ADR 0079). It needs design
review before any code, and the implementation slice needs its own exact-source review.

## Context

`forge.career` is "vacancy-specific interview preparation, CV defence, behavioural stories, coding and system design,
applications and interview debriefs". ADR 0079 placed the story exercises here.

All the evidence already exists as **Interview-area coaching**:
- 15 standalone `CoachingCatalog` exercises in the Interview area, plus `interview-debrief`;
- the 12 Interview-area scenarios in `CoachingScenarios`, each with three turns. Only `scenario-presentation` and
  `scenario-rapid-communication` are Communication, and those are VOICE.

ADR 0079 already scores `coaching-attempts` skills: eligibility, current AI assessment, fluency from uncorrected captured answers,
and the three additive fields. Its rules already cover the CAREER edge cases:
- a story-bound answer stops counting when its story changes (`SourceCurrent`);
- an answer about a CV claim is purged when that claim changes or goes (`CvClaims.Retire` → `CoachingService.Purge`), so it is
  deleted and counts nowhere;
- remembered-interview captures (`InterviewQuestionId`) and private recorded practice are excluded.

## Decision (proposed)

1. **CAREER skills use the `coaching-attempts` evidence type and the ADR 0079 read model unchanged.** No new score definition,
   field, route, state, migration, model call or cost. The browser already groups skills by division, so CAREER appears as its
   own group with the VOICE wording ("not measured" for independence and retention).
2. **Catalogue: every Interview-area exercise and scenario turn except `interview-debrief`, each in exactly one skill.**
   `interview-debrief` records what happened in a real interview. It is not practice, it has no pace guide, and its captures are
   remembered-interview evidence, so it is left out of the map. A scenario skill lists all three turns of each scenario.

   | Key | Title | Exercises | Prerequisites |
   |---|---|---|---|
   | `career.stories` | Telling real stories | `story-30`, `story-60` | none |
   | `career.screening` | Recruiter and phone screens | `recruiter`, `phone-screen`, `scenario-recruiter`, `scenario-phone-screen` | none |
   | `career.behavioural` | Behavioural answers | `behavioural`, `engineering-manager`, `scenario-engineering-manager` | `career.stories` |
   | `career.cv-defence` | Defending your CV | `cv-defence`, `technical-cv`, `scenario-cv-deep-dive` | `career.stories` |
   | `career.hiring-manager` | Hiring manager and panel | `hiring-manager`, `scenario-hiring-manager`, `scenario-panel` | `career.stories` |
   | `career.technical-depth` | Technical interview depth | `code-review`, `production-incident`, `payments`, `scenario-code-review`, `scenario-production-incident`, `scenario-payments` | `career.cv-defence` |
   | `career.design-leadership` | Senior design and leadership | `architecture`, `senior-engineer`, `staff-principal`, `scenario-senior-engineer`, `scenario-staff-principal` | `career.technical-depth` |
   | `career.pressure` | Answering under pressure | `scenario-hostile-qa` | `career.behavioural`, `career.hiring-manager` |

   That is 15 standalone exercises (all Interview-area ones except `interview-debrief`) and 36 scenario turns (all 12 Interview
   scenarios), 51 exercises in total.
3. **What the scores mean for CAREER**, from ADR 0079 §4:
   - accuracy is the mean of the current AI coaching assessment of each exercise's latest answer, labelled AI-assessed;
   - fluency is the share of uncorrected, timed, spoken answers within the ADR 0071 guide for the exercise's context (recruiter,
     technical or system design);
   - readiness is advice only.
   Rubric coverage from scenario debriefs (`CoachingScenarios.Score`) is a separate, text-heuristic view and is **not** an
   accuracy source. Mixing it in would add an unassessed signal to an AI-assessed number.

## Not in this ADR (stated)

- **Story Bank and CV claim readiness** (`STORY_READINESS.md`, `CvClaimStatuses`) as skill evidence. They describe the material,
  not how well the owner answers, and need their own definition.
- **Job applications and debriefs** (ADR 0056, ADR 0057) as evidence. Outcomes of real interviews are not practice scores.
- **Coding and system design questions** stay TECH skills, evidenced by training attempts.

## Checks the slice must carry

- Catalogue:
  - every CAREER exercise exists at its version through `ForgeSkills.FindExercise`, including every scenario turn;
  - the CAREER exercises are exactly the Interview-area standalone exercises except `interview-debrief`, plus every turn of the 12
    Interview scenarios;
  - no exercise is in two skills, or in both VOICE and CAREER;
  - the whole catalogue (TECH, VOICE, CAREER) still validates, with no cycles.
- Scores, proving that CAREER reuses the read model unchanged:
  - a CAREER answer is scored like a VOICE answer;
  - a story-bound answer stops counting after its story changes;
  - a cv-defence answer purged by `CvClaims.Retire` counts nowhere;
  - an `interview-debrief` answer counts toward no skill;
  - fluency uses the technical guide for a technical exercise.
- Route and browser: `GET /api/forge/skills` includes `career.*` skills with `coaching-attempts`, and a CAREER heading appears.

## Slice

1. The CAREER catalogue, with the catalogue and score tests above. It changes `ForgeSkills.cs` and tests only.

## Rejected

- **Counting rubric coverage or prep-pack topics as accuracy:** these are text heuristics, not assessments.
- **A CAREER-specific score model:** ADR 0079's definitions already fit, and a second model would duplicate them.
- **Including `interview-debrief`:** it records a real interview, not practice.

## Questions for the owner (not blocking)

1. Is this grouping of interview practice into eight CAREER skills right for how you prepare?
