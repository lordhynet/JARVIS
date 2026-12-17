# ADR 0087: the Lab mistake library

Status: **proposed** (17 December 2026). This design needs review before the slices merge, and each slice needs its own exact-source
review.

## Context

- The Engineering Lab addendum (v1.2) names a Review mode for "mistakes and revision", and V12-13 requires that the "knowledge graph,
  mistake library, replay and cross-device handoff preserve owner scope and revision history". Replay and handoff exist. The audit of
  7 December lists the mistake library as missing, with no design. ADR 0082 left it for later.
- Every graded Lab attempt already stores which criteria were met and missed (`LabAttemptPayload.Criteria`, ADR 0055). The attempt
  list shows them one attempt at a time, newest first. Nothing says what is still wrong.

## Decision (proposed)

1. **The library is a read model over the canonical attempts.** For each current exercise version it lists the criteria the owner has
   missed and not yet put right. Nothing is stored, so there is no second history, migration, model call or cost.

2. **When a criterion is a mistake.** Attempts are read in order for one exercise version:
   - a graded attempt that misses the criterion makes it an open mistake, whether or not the attempt was assisted;
   - a later **unassisted** graded attempt that meets it closes it. An assisted one does not, because the solution had been shown;
   - a miss after that opens it again.

   A skipped attempt has no grade, so it neither opens nor closes anything.

3. **Each entry** has the exercise id, version, key and title, and its open criteria. Each criterion carries how many graded attempts
   missed it, when it was last missed, and that attempt's id, so the existing replay can be opened. Entries are ordered by the most
   recent miss, and then by the exercise's place in the catalogue. The authored set is small, so there is no paging.

4. **Versions.** Only attempts at the exercise's current version count. A new version may have different inputs and criteria, so an old
   miss says nothing about it. The old attempts stay in the attempt list and replay, which is where revision history is kept. Attempts
   graded under a rubric or calculator version other than the exercise's current one are left out for the same reason.

5. **During an exam.** An exercise whose current version is an open exam step is left out until the step closes, using
   `ExamPolicy.Withheld`. The library never includes a solution, a prediction or a hint. It only names authored criteria.

6. **Not a score.** It doesn't feed learning cards, mastery, the Forge skill map or the day plan. Lab grades stay diagnostic (ADR 0055).

7. **Route:** `GET /api/lab/v1/labs/mistakes`, with the same authority as the attempt list: the owner, or a phone granted Lab access.

## Not included

- **The knowledge graph.** It needs authored links between concepts and its own design. This library could be one of its inputs.
- **Mistakes in interview questions.** ADR 0082 covers those in the skill map.
- **An explanation of why a criterion was missed.** The grade doesn't say, and guessing would be dishonest.

## Checks the slices must carry

- A miss opens a criterion; an unassisted pass closes only the criteria it meets; an assisted pass closes nothing; a later miss reopens.
- The counts, last-missed time and attempt id are from graded attempts only, and a skip changes nothing.
- A deleted attempt no longer counts, whether it opened or closed a mistake.
- An attempt from a private interview's session, recorded or remembered, neither opens nor closes a mistake, and adds no count, time or id. That stays so after the interview is deleted, because its session stays retired.
- Another exercise version, rubric version or calculator version is ignored.
- An open exam step hides that exercise only, and it returns when the exam is cancelled or answered.
- No solution, prediction or task text is in the response. Ordinary interview attempts never appear.
- The route refuses a caller without Lab access, and works for a granted phone.

## Slices

1. Core: the read model and route, with tests.
2. Browser: a "To put right" list on the Lab exam page, with a link that starts the exercise again.

## Rejected

- **Storing mistakes:** they would need their own deletion, correction and version rules for something the attempts already say.
- **Letting an assisted pass close a mistake:** the addendum separates independent from assisted mastery.
