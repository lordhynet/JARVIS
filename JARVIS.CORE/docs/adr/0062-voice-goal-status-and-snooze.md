# ADR 0062: changing a goal's status or review date by voice

Status: **built** (7 December 2026). Design approved and merged in #282; slices 1 and 2 merged after review in #283 (slice 2,
the voice guidance, is the tool's own description); follow-up tests in this change. Not deployed. Design history: proposed,
revision 2 (7 December 2026). R2 answers design review ADR62-M1 (Core-parsed confirmation),
ADR62-M2 (snooze anchor and deadline) and ADR62-L1 (scheduling effects and snapshot expiry). Answers the Career & personal planning module's remaining item "Voice goal editing",
narrowly. Not built. Each implementation slice needs its own exact-source review.

## Context

Personal goals (`PersonalGoal`: title, brief, workflow, cloud consent, next review, deadline, status, revision) are created and
edited in the browser through `SaveAgentGoal`, with revision checks. Voice can read goals only through `core_context` section
`goals`, which returns **active goals that allow cloud processing**, because the realtime voice provider is a cloud service. Voice
cannot change a goal today.

Most goal fields carry weight a spoken request shouldn't change on its own: the **workflow** decides which agent runs (and can
spend), **cloud consent** decides what leaves Core, and the **brief** is free text a mis-heard sentence could corrupt.

## Decision (proposed, revision 2)

1. **One new voice tool, `core_goal`, shaped like `core_runs`** (`AgentActions.cs`). It takes only `action` (`list` or
   `change`) and `utterance_id`. The model never passes a goal, an operation or a period: **Core reads those from the owner's
   own captured words.**
   - `list` (empty `utterance_id`): cloud-consented goals that are **Active or Paused**, at most five, ordered by next review
     date, numbered 1 to 5, with title, status and next review date. Core stores a per-session snapshot of
     `(GoalId, Revision)` for those numbers, valid for **two minutes**, as `core_runs` does. Paused goals are listed so they can
     be resumed; they carry the same consent as the active goals `core_context` already gives voice.
   - `change`: requires a **separate** captured user turn after the `list`: same session, unrestricted, at most 90 seconds old,
     not the turn that asked for the list, and **used at most once** (Core records the utterance id on the snapshot and refuses
     a reuse). Core parses its text against fixed patterns only, for example "pause goal two", "resume the first goal",
     "complete goal 3", "snooze goal one for three days" (a day, three days, a week, two weeks). Anything else is refused with
     no write. The owner's spoken command is the confirmation; no model-supplied value can choose the goal or the operation.
2. **Allowed operations:** pause (Active only), resume (Paused only), complete (Active or Paused), snooze 1, 3, 7 or 14 days
   (Active only). Cancelled, deleted and expired goals are never listed or changed.
3. **Snooze rule:** the new review is `max(now, NextReviewAt) + days`, so an overdue goal is really pushed back. If that time
   is at or after the goal's `Deadline`, or the deadline has already passed, the snooze is **refused**; the deadline is never
   changed by voice.
4. **Never by voice:** title, brief, workflow, cloud consent, deadline, Forge division, deletion, or creating a goal. A request
   for any of them gets a spoken pointer to the browser.
5. **Through the existing command:** a change is an ordinary `SaveAgentGoal` with the snapshot's revision as
   `ExpectedRevision` and every other field copied unchanged. A number outside the snapshot, an expired snapshot or a revision
   conflict is refused and spoken as such.
6. **Scheduling effects, as for a browser edit:** any change supersedes the goal's last run (`SaveGoalAsync` supersedes
   `LastRunId`). Pausing or completing stops further runs. Resuming a goal whose next review has already passed lets the
   planner schedule its configured workflow on the next tick, under that workflow's existing consent and budget; JARVIS says
   so when it confirms a resume.
7. **Access:** the same gate as `core_runs`: a live, unlocked audio window owned by this session, and refused in restricted
   sessions such as a private interview debrief (`VoiceAccessRules.ToolRestricted`).
8. **Privacy:** goals without cloud consent are never listed, named or changeable by voice; their existence is not revealed.
9. **No paid call of its own:** the tool runs inside the existing realtime session; it adds no model call.

## Checks the slices must carry

- `list` returns only cloud-consented goals that are Active or Paused, at most five, ordered by next review date, and stores a
  two-minute snapshot.
- `change` is refused with no write when: there is no snapshot or it has expired; the utterance is the list request, older than
  90 seconds, restricted, from another session, already used, or doesn't match a fixed pattern; the number is outside the
  snapshot; the operation doesn't fit the goal's status; the goal's revision changed.
- A model-supplied `utterance_id` for an unrelated turn ("never mind") changes nothing.
- Each allowed change alters only `Status` or `NextReviewAt`; a test compares every other field before and after.
- Snooze on an overdue goal lands `days` after now; a snooze that would reach or pass the deadline is refused and the deadline
  is unchanged.
- Locked audio, no audio window, or a restricted session refuses both actions.
- Requests for forbidden fields (consent, workflow, brief, delete) are refused with no write.

## Slices

1. Core: the tool, its handler over `SaveAgentGoal`, and the tests above.
2. Voice instructions: when to offer `core_goal`, to list first, and that the owner must say the change themselves.

## Rejected

- **Full goal editing by voice:** consent and workflow changes need the browser's explicit controls.
- **A separate goal store or history for voice:** the existing command already records revisions.

## Question for the owner

Are pause, resume, complete and snooze (a day, three days, a week, two weeks) the right set?
