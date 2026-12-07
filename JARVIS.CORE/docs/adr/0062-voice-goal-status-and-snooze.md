# ADR 0062: changing a goal's status or review date by voice

Status: **proposed** (7 December 2026). Answers the Career & personal planning module's remaining item "Voice goal editing",
narrowly. Not built. Each implementation slice needs its own exact-source review.

## Context

Personal goals (`PersonalGoal`: title, brief, workflow, cloud consent, next review, deadline, status, revision) are created and
edited in the browser through `SaveAgentGoal`, with revision checks. Voice can read goals only through `core_context` section
`goals`, which returns **active goals that allow cloud processing**, because the realtime voice provider is a cloud service. Voice
cannot change a goal today.

Most goal fields carry weight a spoken request shouldn't change on its own: the **workflow** decides which agent runs (and can
spend), **cloud consent** decides what leaves Core, and the **brief** is free text a mis-heard sentence could corrupt.

## Decision (proposed)

1. **One new voice tool, `core_goal`,** with two actions:
   - `list`: cloud-consented goals that are **Active or Paused**, numbered 1 to 5 by next review date, with title, status and
     next review date. Paused goals are included so they can be resumed; they carry the same consent as the active goals
     `core_context` already gives voice. Nothing else is read.
   - `change`: one goal by its number from the latest `list`, and **one** of: pause (Active only), resume (Paused only),
     complete (Active or Paused), or snooze the next review by 1, 3, 7 or 14 days (Active only). Cancelled, deleted and expired
     goals are never listed or changed.
2. **Never by voice:** title, brief, workflow, cloud consent, deadline, Forge division, deletion, or creating a goal. Those stay in
   the browser. A request for any of them gets a spoken pointer to the browser.
3. **Confirmation bound to the owner's words,** as the existing voice actions do: a `change` needs the `utterance_id` of the
   owner's captured confirmation after JARVIS reads back the exact change ("Pause the goal 'Ship the payments demo'?"). The
   model cannot confirm on the owner's behalf.
4. **Through the existing command:** a change is an ordinary `SaveAgentGoal` with the goal's current revision as
   `ExpectedRevision` and every other field copied unchanged, so revision conflicts, audit and agent scheduling behave exactly
   as for a browser edit. A stale number (the list changed) or a revision conflict is refused and spoken as such.
5. **Privacy:** goals without cloud consent are never listed, named or changeable by voice; their existence is not revealed.
6. **No paid call of its own:** the tool runs inside the existing realtime session and its budget; it adds no model call.

## Checks the slices must carry

- `list` returns only cloud-consented goals that are Active or Paused, at most five, ordered by next review date.
- `change` without a confirmation `utterance_id`, with a stale list number, or naming a non-consented goal is refused, and
  nothing is written.
- Each allowed change alters only `Status` or `NextReviewAt`; a test compares every other field before and after.
- A revision conflict with a concurrent browser edit is refused, not overwritten.
- Requests for forbidden fields (consent, workflow, brief, delete) are refused with no write.

## Slices

1. Core: the tool, its handler over `SaveAgentGoal`, and the tests above.
2. Voice instructions: when to offer `core_goal` and how to read back a change before asking for confirmation.

## Rejected

- **Full goal editing by voice:** consent and workflow changes need the browser's explicit controls.
- **A separate goal store or history for voice:** the existing command already records revisions.

## Question for the owner

Are pause, resume, complete and snooze the right set, or should snoozing allow other periods?
