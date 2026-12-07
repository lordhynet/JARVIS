# ADR 0069: a free, deterministic generic-answer flag (requirement §5.3)

Status: **proposed** (7 December 2026). Requirement §5.3 ("JARVIS should flag answers that only describe process") and the
remaining-work audit (item "a free generic-answer flag"). Each implementation slice needs its own exact-source review.

## Context

- §5.3 gives the example "I gathered requirements, coded it, tested it, worked with QA and deployed it." and asks JARVIS to push
  for: the exact feature or service, the problem, what the person owned, what was technically difficult, the decision, the trade-off
  accepted, and what changed because of the work.
- Today only paid AI feedback scores Specificity and Personal ownership (with consent). `TextCoach.Analyse` already returns free,
  deterministic **observations** (filler candidates, long sentences, "we" without "I", long answers, limited evidence) with
  `next` suggestions and the version `text-coach-v1`. It is computed when an answer is read (coaching attempts, the debrief
  pre-marks, speech delivery, the attempts list); nothing is stored.

## Decision (proposed)

1. **One new `TextCoach` observation, `process-only`** ("This answer mostly lists process steps. Add what you specifically did and
   why it mattered."), added when **both** hold:
   - **at least three distinct generic process phrases** from a fixed list (gathered or collected requirements; designed;
     coded, implemented, built or developed; tested; worked with QA or the team; reviewed; deployed, released or shipped; documented;
     attended or held meetings), matched case-insensitively on word boundaries; and
   - **no specificity signal** of any of these kinds: a number or measurement (a digit); a decision or trade-off word (the same list
     `StoryReadinessChecker` uses: instead, rather, alternative, trade-off, because, versus, chose, rejected…); an outcome word
     (reduced, increased, improved, cut, saved, fixed, prevented, so that, which meant, as a result); a problem word (problem, issue,
     bug, outage, incident, slow, failing, customers, users).
   The observation's evidence lists the matched process phrases (at most eight).
2. **Push questions:** `next` gains up to three of §5.3's questions, chosen in a fixed order by what's missing: the exact feature
   and problem when there's no problem word; the decision and trade-off when there's no decision word; what changed when there's no
   outcome word or number. Then "What did you personally own?" if the existing "we without I" observation also fired.
3. **Honest labelling:** it's a text heuristic about the answer's shape, never its truth or quality; no score, no stored state, no
   model call or cost. The version becomes `text-coach-v2` so a view can tell which rules ran. Answers already analysed are simply
   re-analysed on read, as today.
4. **Where it shows:** wherever `TextCoach` observations already appear (coaching attempt views, the debrief pre-marks, speech
   delivery). No new surface.

## Checks the slice must carry

- The §5.3 example is flagged, with its four process phrases and three push questions.
- Not flagged: an answer with fewer than three process phrases; the same steps plus a number, a decision word, an outcome word or
  a problem word.
- Matching is word-bounded (for example "untested" or "redesigned" don't count), case-insensitive, and has the same regex timeout
  as the other checks.
- The existing observations and their order are unchanged; the version is `text-coach-v2`.

## Slices

1. The observation, push questions and tests.

## Rejected

- **A numeric "genericness" score:** a word-list heuristic can't be calibrated; an observation with its evidence is honest.
- **Flagging every answer without a number:** many good answers have no metric (and the Story Bank rule prefers "not measured" to
  invented numbers), so a number is only one of four specificity signals.
