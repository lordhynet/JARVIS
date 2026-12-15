# ADR 0079: VOICE skills on the Forge skill map (ADR 0064 slice 4)

Status: **proposed** (15 December 2026). This is ADR 0064's slice 4 for the VOICE division. It needs design review before any code,
and each implementation slice needs its own exact-source review.

## Context

ADR 0064 built the skill map for TECH only. TECH skills are evidenced by training attempts on authored bank questions. It reserved
**fluency** for VOICE, "where speech-delivery measurements exist", and said other divisions come one slice at a time.

VOICE (`forge.voice`: "English mastery, French, Spanish, public speaking, storytelling and negotiation") has different evidence, all
of it already recorded:

- **Coaching attempts** (`CoachingAttempt`), one per answer to an authored `CoachingCatalog` exercise or a scenario turn
  (`CoachingScenarios.Exercises`), pinned to the exercise id and version. They can be deleted (`DeletedAt`) and corrected (`Answers`,
  `Revision`).
- **AI coaching assessments** (`AiCoachAssessment`), with per-dimension scores, each null or an integer 0 to 4, and the answer version
  they assessed. `CoachingAttempt.AiAssessmentId` points at the current one. Coaching has **no self-rating** and **no assisted mode**.
- **Voice coaching records** (`VoiceCoaching`), linking a spoken answer turn (`AnswerUtteranceId`, `ScenarioAnswers`) to its exercise.
  ADR 0071 already uses this link (`PaceTargets.LinkedTurns`) to compare each turn's measured pace (`SpeechDelivery.Measure`) with
  the practice guide for its context.
- **No learning cards** come from coaching, so retention has nothing to measure.

French and Spanish drills are language practice turns. The owner decided on 27 November 2026 that they stay **unscored** until a
calibrated quality signal exists. There is no authored storytelling or negotiation content in the Communication area. The story
exercises (`story-30`, `story-60`) are Interview-area and tied to the Story Bank, so they belong to CAREER's later slice.

## Decision (proposed)

1. **A second evidence type, `coaching-attempts`.** A VOICE skill lists existing coaching exercise ids, each pinned to its version
   (`ForgeSkillExercise(ExerciseId, ExerciseVersion)`), instead of bank questions. The `ForgeSkill` record gains an additive
   `Exercises` list (empty for TECH), and TECH skills keep `Questions`. A skill has exactly one evidence type: TECH skills have
   questions and no exercises, VOICE skills the reverse.
2. **Validation is extended, not loosened.** The ADR 0064 rules still apply: unique keys, a known division and its key prefix
   (`voice.`), prerequisites in the same division, no cycles. In addition:
   - every listed exercise exists in `CoachingCatalog.Exercises` at its version;
   - each exercise belongs to at most one skill;
   - the evidence type matches what the skill lists (questions for `training-attempts`, exercises for `coaching-attempts`).
3. **First VOICE catalogue, from existing Communication content only** (no new content). Scenario skills list every turn of
   their scenario (`ExerciseId(key, i)`):

   | Key | Title | Exercises | Prerequisites |
   |---|---|---|---|
   | `voice.pace` | Calm pace and pauses | `slow-warmup`, `slower-repeat`, `daily-review` | none |
   | `voice.structure` | Point-first structure | `point-first`, `workplace-update`, `recovery` | none |
   | `voice.plain-words` | Explaining simply | `explain-simply` | `voice.structure` |
   | `voice.conversation` | Natural conversation | `small-talk` | none |
   | `voice.presenting` | Presenting a recommendation | `scenario-presentation` (3 turns) | `voice.structure` |
   | `voice.rapid` | Rapid communication | `scenario-rapid-communication` (5 turns) | `voice.plain-words`, `voice.conversation` |

   French, Spanish, storytelling and negotiation get **no VOICE skill yet**. The map doesn't pretend to measure them (see Gaps).
4. **Scores for `coaching-attempts` skills.** These are computed on request from existing records and never stored, like TECH:
   - **Eligible attempts:** coaching attempts on the skill's exercises at the pinned version that are not deleted, have at least
     one answer, are not in a private session (`RecordedPracticePrivacy.PrivateSession`) and do not belong to a remembered
     interview (`InterviewQuestionId` is null). Nothing else counts anywhere below.
   - **Assessed:** an eligible attempt whose current AI assessment (`AiAssessmentId`) exists, assessed the attempt's latest answer
     version, and has at least one non-null dimension score. A corrected answer is unassessed until it is assessed again.
   - **Accuracy:** for each exercise, the latest assessed attempt, scored as the mean of its non-null dimension scores (0 to 4).
     The skill's accuracy is the mean over exercises that have one. It is null when none do.
   - **Accuracy provenance:** "AI-assessed", because coaching has no other source. The label comes from the records used, so if a
     self-rating is ever added, the ADR 0064 "self-rated" and "mixed" rules apply unchanged.
   - **Independence:** **not measured** (null). Coaching has no assisted mode, so there is nothing to compare.
   - **Retention:** **not measured** (null). Coaching creates no learning cards.
   - **Fluency:** first measured here. Take the spoken answer turns linked to the skill through the existing ADR 0071 link
     (`AnswerUtteranceId`, `ScenarioAnswers`). A voice coaching record belongs to the skill by its `ScenarioKey` for a scenario
     (whose `ExerciseId` moves on with each step), or else by its `ExerciseId`. Leave out restricted turns, retired or private sessions, and
     recorded-interview practice (`ForCoaching` gives it no context). Measure and label each turn with the existing
     `SpeechDelivery.Measure` and `Label`. Of the **latest 20 timed turns that have a pace guide**, fluency is the share whose
     pace label is "within the guide". It is null when there are none, so a skill made only of exercises without a guide
     (`voice.pace` today) shows "not measured". The response carries `FluencyTurns` (how many turns it used) and the guide version
     (`pace-targets-v1`), so a view can say what it was compared with.
   - **Confidence:** the ADR 0064 bands (0, 1–2, 3–9, 10+), counted on assessed eligible attempts. A skill with no eligible attempts
     and no fluency turns is "not started".
   - **Readiness:** the ADR 0064 rule unchanged. A skill is "ready" when every prerequisite has at least medium confidence and
     accuracy of at least 3 of 4. Readiness is advice, and nothing is locked.
5. **Contract and surfaces.** `GET /api/forge/skills` returns TECH and VOICE skills in one map, with the same owner policy and
   `Forge.Enabled` 404. `ForgeSkillScore` gains two additive fields: `EvidenceType` and `FluencyTurns`. Every existing field keeps
   its meaning, so the TECH JSON only gains the two new fields. The browser view groups skills by division and says
   "not measured" (rather than "no evidence") for independence and retention on a `coaching-attempts` skill.
6. **No new state, history, migration, model call or cost.** Reading coaching attempts, assessments, voice coaching records and the
   linked turns loads those parts of the runtime document, like the TECH attempt read (ADR 0064 implementation notes). This is
   acceptable while the route is occasional.

## Gaps (stated, not built)

- **French and Spanish:** language drills stay unscored (owner, 27 November 2026), so the map does not show a language skill yet.
  A later slice could show practice counts only, if the owner wants that before a quality signal exists.
- **Storytelling:** belongs with CAREER's Story Bank skills (a later ADR 0064 slice).
- **Negotiation:** no authored content exists. Adding a negotiation scenario is content work with its own review.

## Checks the slices must carry

- Catalogue tests: every VOICE exercise exists at its version; an unknown exercise, an exercise in two skills, a question on a
  `coaching-attempts` skill and an exercise on a `training-attempts` skill each fail validation; the existing TECH rules still pass.
- Score fixtures:
  - deleted, private-session, remembered-interview and other-version attempts are excluded everywhere;
  - an answer corrected after its assessment counts as eligible but not assessed;
  - accuracy is the mean of non-null dimensions, and an assessment with every dimension null does not count as assessed;
  - independence and retention are null;
  - fluency uses only linked, unrestricted, timed turns that have a guide, at most the latest 20, and is null without them;
  - "not started" with no evidence;
  - confidence bands at 0, 1, 3 and 10;
  - TECH scores are byte-identical in meaning (the existing TECH fixtures pass unchanged).
- The route keeps its 401/403-before-404 ordering. A browser test shows both division groups and "not measured" for a VOICE skill.

## Slices

1. The contract (`ForgeSkillExercise`, `EvidenceType` checks), the VOICE catalogue and its validation tests.
2. The `coaching-attempts` score read model, the two additive fields, and the browser grouping, with the fixtures above.

## Rejected

- **Scoring French drills from model feedback now:** the owner chose to keep them unscored until a calibrated signal exists.
- **A fluency number made from filler counts or words per minute directly:** without a guide the number has no meaning. The
  share "within the guide" reuses ADR 0071's labelled comparison and says which guide was used.
- **Putting the story exercises in VOICE:** they test interview evidence from the Story Bank, which is CAREER's skill.
- **A separate VOICE route:** one map, one route, one owner policy.

## Questions for the owner (not blocking)

1. Should French and Spanish appear on the map with **practice counts only** (no score) until a quality signal exists?
2. Would you like a negotiation scenario authored, so VOICE can cover it?
