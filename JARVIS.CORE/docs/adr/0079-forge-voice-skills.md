# ADR 0079: VOICE skills on the Forge skill map (ADR 0064 slice 4)

Status: **built** (15 December 2026 status update). The design was approved and merged in #352. The slices were merged after
review: the catalogue and validation in #353, and the scores, fluency and grouped browser view in #354. Deployed to the live server on 16 December 2026 with development `50c3c5a`.
Design history: **proposed, revision 3** (15 December 2026). This is ADR 0064's slice 4 for the VOICE division. R2 answers design review
E352-1 (the exercise lookup), E352-2 (fluency from the current answer only) and E352-3 (the guide-version field). R3 answers the
remaining E352-2 case (an identical-text correction): fluency counts only answers that were never corrected. It needs design review
before any code, and each implementation slice needs its own exact-source review.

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
   - every listed exercise exists at its version, resolved the way `CoachingCatalog.Get` already resolves an id. That means the
     standalone exercises and scenario starters in `CoachingCatalog.Exercises`, then every scenario turn in
     `CoachingScenarios.Exercises` (E352-1). Validation uses a non-throwing lookup over those same two existing collections. It does
     not change what `CoachingCatalog.Exercises` lists for the exercise picker, and it adds no third catalogue;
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
     one answer, are not in a private or retired session (`RecordedPracticePrivacy.PrivateSession`, `RetiredSessions`), do not
     belong to a remembered interview (`InterviewQuestionId` is null) and whose attached story, if any, is still current
     (`CoachingService.SourceCurrent`). Nothing else counts anywhere below.
   - **Assessed:** an eligible attempt whose current AI assessment (`AiAssessmentId`) exists, assessed the attempt's latest answer
     version, and has at least one non-null dimension score. A corrected answer is unassessed until it is assessed again
     (`CoachingService.Correct` already clears `AiAssessmentId`). An attempt whose story changed is not eligible at all, so its
     earlier feedback never counts. This matches the existing coaching view, which withholds that feedback.
   - **Accuracy:** for each exercise, the latest assessed attempt, scored as the mean of its non-null dimension scores (0 to 4).
     The skill's accuracy is the mean over exercises that have one. It is null when none do.
   - **Accuracy provenance:** "AI-assessed", because coaching has no other source. The label comes from the records used, so if a
     self-rating is ever added, the ADR 0064 "self-rated" and "mixed" rules apply unchanged.
   - **Independence:** **not measured** (null). Coaching has no assisted mode, so there is nothing to compare.
   - **Retention:** **not measured** (null). Coaching creates no learning cards.
   - **Fluency:** first measured here. A turn counts only if it is the **captured current answer of an eligible attempt**
     (E352-2). The ADR 0071 delivery-context link (`PaceTargets.LinkedTurns`) is not used, because it gives context to raw link
     fields, which can still name superseded speech. Instead, read-only, over the existing voice coaching records:
     - **The pairs.** A scenario record (`ScenarioKey` set) pairs `ScenarioAttempts[i]` with `ScenarioAnswers[i]`. Its
       `AnswerUtteranceId` is ignored, because a scenario correction replaces the `ScenarioAnswers` entry but not that field. A
       standalone record (no `ScenarioKey`) pairs `AttemptId` with `AnswerUtteranceId`. A record with a missing side, or with lists
       of different lengths beyond the shorter one, contributes nothing for the unpaired entries.
     - **Admitting a pair.** The attempt must be eligible (above) for this skill: its exercise is in the skill at the pinned version.
       The attempt's session must be the record's session, and the record must not be recorded-interview practice
       (`SourceRecordingId` and `InterviewRecordId` are null). The turn must exist, be the owner's (`ChatRoles.User`), be
       unrestricted and be in the same session. **The attempt must never have been corrected**: it has exactly one answer version
       (`Answers.Count == 1`). The turn's text must equal that answer's text, which is the scenario debrief's existing check
       (`VoiceCoachingService.Debrief`), kept here as a consistency guard only.
     - **Why uncorrected answers only (R3).** Existing records can prove that a capture is the current answer only when there has
       been no correction. A correction (`CoachingService.Correct`) appends an answer version and may repeat identical words, while a
       spoken standalone correction leaves `AnswerUtteranceId` on the original capture. No existing record ties a capture to an
       answer version, so text equality cannot show which capture is current. Neither can turn timing, or a scenario's replaced
       `ScenarioAnswers` entry. So every corrected attempt, standalone or scenario, spoken or typed, with the same or different
       words, contributes **no fluency evidence**. Its accuracy rules are unchanged. This is conservative: some corrected answers
       that really are current go unmeasured, and that shows as fewer `FluencyTurns`, never as a guess. No replacement is inferred,
       no history is rewritten and the correction services are unchanged. Measuring corrected spoken answers would need new
       provenance linking each answer version to its capture. That would be a separate design with its own review, if wanted.
     - **Deduplication.** Each turn id is counted once, however many records name it.
     - **The context and labels.** The context comes from the record (`PaceTargets.ForCoaching`), and the existing
       `SpeechDelivery.Measure` and `Label` measure and label each turn.
     - **The number.** Take the admitted turns that are timed and have a pace guide, newest first by turn time, then turn id, and
       keep the **latest 20**. Fluency is the share of those whose pace label is "within the guide". It is null when there are
       none, so a skill made only of exercises without a guide (`voice.pace` today) shows "not measured".
   - **Confidence:** the ADR 0064 bands (0, 1–2, 3–9, 10+), counted on assessed eligible attempts. A skill with no eligible attempts
     and no fluency turns is "not started".
   - **Readiness:** the ADR 0064 rule unchanged. A skill is "ready" when every prerequisite has at least medium confidence and
     accuracy of at least 3 of 4. Readiness is advice, and nothing is locked.
5. **Contract and surfaces.** `GET /api/forge/skills` returns TECH and VOICE skills in one map, with the same owner policy and
   `Forge.Enabled` 404. `ForgeSkillScore` gains **three additive fields** (E352-3), and every existing field keeps its meaning:
   - `EvidenceType`: `training-attempts` or `coaching-attempts`, always set;
   - `FluencyTurns`: how many turns the fluency share used. It is 0 when fluency is null;
   - `FluencyGuideVersion`: `PaceTargets.Version` (today `pace-targets-v1`) when fluency is non-null, otherwise null. It comes
     from the same projection as the share and its denominator. The map's `RubricVersion` (`forge-skill-scores-v1`) keeps its
     meaning.

   A TECH skill serialises with `EvidenceType: "training-attempts"`, `Fluency: null`, `FluencyTurns: 0` and
   `FluencyGuideVersion: null`. A VOICE skill, for example:
   `{"key":"voice.structure", …, "evidenceType":"coaching-attempts", "accuracy":2.8, "accuracyProvenance":"AI-assessed",
   "independence":null, "retention":null, "fluency":0.6, "fluencyTurns":10, "fluencyGuideVersion":"pace-targets-v1", …}`.
   The browser view groups skills by division. For a `coaching-attempts` skill it says "not measured" (rather than "no evidence")
   for independence and retention. It shows fluency as "N% of the last T timed answers within the pace guide (version)". That
   makes clear this is a comparison with an authored practice guide, not a calibrated fluency grade or a competence score
   (ADR 0071).
6. **No new state, history, migration, model call or cost.** Reading coaching attempts, assessments, voice coaching records and the
   linked turns loads those parts of the runtime document, like the TECH attempt read (ADR 0064 implementation notes). This is
   acceptable while the route is occasional.

## Gaps (stated, not built)

- **French and Spanish:** language drills stay unscored (owner, 27 November 2026), so the map does not show a language skill yet.
  A later slice could show practice counts only, if the owner wants that before a quality signal exists.
- **Storytelling:** belongs with CAREER's Story Bank skills (a later ADR 0064 slice).
- **Negotiation:** no authored content exists. Adding a negotiation scenario is content work with its own review.

## Checks the slices must carry

- Catalogue tests: every VOICE exercise exists at its version, including all eight scenario turn ids
  (`scenario-presentation`, `-turn-2`, `-turn-3`, and `scenario-rapid-communication` through `-turn-5`); a wrong version fails; an unknown exercise, an exercise in two skills, a question on a
  `coaching-attempts` skill and an exercise on a `training-attempts` skill each fail validation; the existing TECH rules still pass.
- Score fixtures:
  - deleted, private-session, remembered-interview and other-version attempts are excluded everywhere;
  - an answer corrected after its assessment counts as eligible but not assessed;
  - accuracy is the mean of non-null dimensions, and an assessment with every dimension null does not count as assessed;
  - independence and retention are null;
  - fluency uses only admitted, timed turns that have a guide, at most the latest 20 by the stated order, and is null without them;
  - fluency transitions, driven through the existing correction and deletion services:
    - an uncorrected spoken answer (standalone and scenario) is counted once;
    - after a text-only correction with **different** text, and after one with **identical** text (with and without a changed
      reported duration), no turn of that attempt is counted, for standalone and scenario attempts;
    - after a spoken correction with **different** words, and after one repeating the **same words at a different pace**, neither
      the original nor the replacement turn is counted, for standalone and scenario attempts. This includes the review's
      counterexample: 80 words, first at 120 wpm (within the guide), then at 80 wpm (slower), gives no fluency evidence, not "within";
    - a turn named by two records is counted once;
    - a session mismatch, a missing turn, a restricted turn, a retired session, a recorded-interview record and a deleted attempt
      are all excluded;
  - an attempt whose attached story changed or was deleted supplies no accuracy and no fluency;
  - `FluencyTurns` and `FluencyGuideVersion` agree with the share (0 and null when it is null);
  - "not started" with no evidence;
  - confidence bands at 0, 1, 3 and 10;
  - TECH scores are byte-identical in meaning (the existing TECH fixtures pass unchanged).
- The route keeps its 401/403-before-404 ordering. A browser test shows both division groups and "not measured" for a VOICE skill.

## Slices

1. The contract (`ForgeSkillExercise`, `EvidenceType` checks), the VOICE catalogue and its validation tests.
2. The `coaching-attempts` score read model, the three additive fields, and the browser grouping, with the fixtures above.

## Rejected

- **Scoring French drills from model feedback now:** the owner chose to keep them unscored until a calibrated signal exists.
- **A fluency number made from filler counts or words per minute directly:** without a guide the number has no meaning. The
  share "within the guide" reuses ADR 0071's labelled comparison and says which guide was used.
- **Putting the story exercises in VOICE:** they test interview evidence from the Story Bank, which is CAREER's skill.
- **A separate VOICE route:** one map, one route, one owner policy.

## Questions for the owner (not blocking)

1. Should French and Spanish appear on the map with **practice counts only** (no score) until a quality signal exists?
2. Would you like a negotiation scenario authored, so VOICE can cover it?
