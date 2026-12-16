# ADR 0082: questions to revisit on the Forge skill map

Status: **proposed** (16 December 2026). This design needs review before any code, and the implementation slice needs its own
exact-source review.

## Context

The skill map (ADR 0064) gives each TECH skill a mean accuracy over its questions, but not *which* questions pull it down. The
Engineering Lab addendum names a "Review (mistakes and revision)" mode and a mistake library (V12-13). The 7 December audit lists
the mistake library as missing, with no design. The training overview has `WeakDomains`, which are domain means, and recent
attempts, but nothing lists the individual questions the owner last answered weakly.

The Lab mistake library itself is not designed here. Lab attempts stay diagnostic only (ADR 0055), and misconceptions over Lab
work need their own design. This ADR covers the general practice history only.

## Decision

1. **Each TECH skill lists up to three questions to revisit.** It adds a new field,
   `ForgeSkillScore.Revisit: IReadOnlyList<ForgeSkillRevisit>`, where each entry is
   `ForgeSkillRevisit(Guid QuestionId, int QuestionVersion, string Title, double Score, string Provenance, DateTimeOffset AnsweredAt)`.
   `Score` is the assessment's `ContentScore`, the mean of its content dimensions, so it can be fractional (for example 2.5).
   A question is listed when its **latest eligible, unassisted, assessed** attempt has a `ContentScore` **below 3 of 4** (the
   "strong" threshold already used by readiness and `TrainingProjection`). These are exactly the per-question values that feed
   the skill's accuracy, so the list and the accuracy can never disagree.
2. **Order and bound:** lowest score first. Ties go to the older answer first (it has waited longest), then to the question's
   position in the skill. At most **three** per skill, the same bound as the briefing's top three, so the response stays small.
3. **Content is authored text only:** the question's authored title and its pinned version, the score, `self-rated` or
   `AI-assessed` for that one assessment, and when it was answered. It never includes the owner's answer text, the reference
   answer, follow-ups or any private-session material. Provenance is `self-rated` for a `self` source, `AI-assessed` for an `ai:`
   source, and `other` for anything else, never guessed. The eligibility rules already exclude deleted, skipped, practice-turn,
   Lab, generated and private-session attempts (ADR 0064 §4).
4. **Revisiting clears it naturally.** A newer unassisted assessed answer at 3 or 4 replaces the latest one, and the question
   leaves the list. A corrected answer is unassessed until re-rated, so the latest assessed attempt is then the one before it, if any,
   the same rule accuracy uses. Assisted attempts never add or remove an entry.
5. **Coaching skills (VOICE, CAREER) get an empty list in this ADR.** Their evidence is exercises and scenario turns, with titles
   and privacy rules of their own. Listing them is a possible later revision, not assumed here.
6. **Browser:** under each TECH skill with entries, one short "Revisit" line per question, for example "Revisit: Retries that
   make it worse (1 of 4, self-rated)". A fractional score shows one decimal place, such as "2.5 of 4". It is rendered as text,
   with no button and no new action. Practising it uses the existing practice views.
7. **No new state, history, model call or cost.** The list is computed in the same request and read as the scores.

## Checks the slice must carry

- A question is listed at a latest score of 0, 1 or 2, and not at 3 or 4.
- A newer strong answer removes it. A newer *assisted* weak answer does not add it. Correcting the latest assessed answer leaves
  it unassessed, so the entry falls back to the previous assessed attempt or disappears.
- Deleted, skipped, practice-turn, Lab, generated and private-session attempts never produce an entry.
- An attempt at a question version the skill does not pin never counts.
- Order: score, then older first, then skill position. The bound is three.
- Provenance per entry is taken from that assessment's source.
- The JSON carries no answer text: a fixture answer string must not appear in the response.
- Coaching skills give an empty list.
- In the browser, entries render as text (an injected title stays text), and a skill without entries shows no line.

## Slices

1. Contract, read model, route field and browser line, with the checks above.

## Rejected

- **Listing every weak question:** a long list is a report, not a next step; three per skill keeps it actionable and the response
  small.
- **Showing the owner's past answer:** that is private practice text, and the practice views already show it when the owner asks.
- **A stored mistake list:** the list is fully derived from the canonical history, so storing it would only add drift and erasure
  work.
