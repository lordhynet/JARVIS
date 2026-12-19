# ADR 0091a: Forge day plans around shifts and training (ADR 0091 slice 5)

Status: **proposed, revision 3** (19 December 2026). R2 answered review E413-1 (fences and freshness for the new inputs) and
E413-2 (the buffer and the no-room case). R3 answers E413-3 (the dependency range covers the whole training week) and E413-4. This is the addendum that ADR 0091 §3a, §6 and slice 5 require before any code. It depends
on ADR 0091 (shifts and training) and on ADR 0065 (Forge saved day plans) being built. It changes no ADR 0065 decision except the
narrow points marked **Amendment**.

## Owner request

- ADR 0091 owner answer 4 ("the rest yes") accepted Forge practice fitted around shifts and training.

## Context

- `ForgeDayAllocator.Plan` places practice only inside open windows of an already-authorised `ForgeCapacityProjection`. It never
  invents capacity for unknown, zero or paused days. All its types refuse JSON.
- `ForgeCapacityProjection.WithPolicyQuietHours` already unions JARVIS quiet hours into a projection's fixed blocks, inside the same
  request, without changing the owner's stored capacity. This addendum reuses that pattern.
- ADR 0091 §3a fixed the direction: training never reads Forge, and Forge may read training. The training plan is worked out from
  owner facts only and is never stored.

## Decision (proposed)

### 1. One new composition step, the same shape as quiet hours

- New `ForgeCapacityProjection.WithOwnerCommitments(programme, capacity, commitments)`. It has the same scope guards as
  `WithPolicyQuietHours` (owner scope, programme id and revision, time zone). Its own input is capped at 64 intervals, each
  validated and clipped to the local day by the same rules. It then unions them with the projection's blocks (the owner's blocks
  and quiet hours, up to 128 intervals already). The union may hold up to 192 intervals; that internal limit applies to this
  composition only, public owner input stays at 64, and no interval is ever dropped to fit a limit.
- `commitments` holds intervals only: start and end instants, with no label, place, activity name or kind. They are built in the
  same request from:
  - each stored shift, widened by the owner's work travel and shift buffer (ADR 0091 §2);
  - each training item that the ADR 0091 planner places on that local day: main sessions widened by gym travel, timed slots the
    owner gave, and home sets.
- **Order is fixed:** the owner's stored capacity is read, then quiet hours are unioned, then owner commitments are unioned, then
  the result goes to the allocator. The training plan is worked out with the same `now` and the same day as the Forge request.

### 2. Unknown stays unknown; capacity is never raised; the buffer stays reserved

- If the stored capacity for the day is unknown, zero or paused, the result is the same `CapacityUnknown`, `NoCapacity` or
  `ProgrammePaused` plan as today, and those statuses are decided first. Shifts and training never make a day known, never create
  a capacity record, and never write to one.
- **The formula (R2, E413-2).** `UsableMinutes` is already net: fixed blocks and the buffer are excluded. For the local day:
  - B = the minutes covered by the union of all blocks (the owner's, quiet hours and the commitments), each minute counted once;
  - room = DayMinutes − B − BufferMinutes, so the buffer is still kept back and is never allocated;
  - if room ≥ 0, allocatable = min(UsableMinutes, room). It can only go down, never up;
  - if room < 0, that is, the commitments leave less free time than the buffer, the day's result is the existing `NoCapacity` status
    with zero allocatable minutes. No window is invented and nothing comes out of the buffer.
  The owner's stored capacity, usable minutes and buffer are never changed. Example (a 1,440-minute day, net usable 120,
  buffer 60): blocks totalling 1,330 minutes leave room 50, so 50 is allocatable; blocks totalling 1,400 minutes leave room −20,
  so the result is `NoCapacity`.
- **Amendment (this composition only):** the existing quiet-hours step still refuses when quiet hours *alone* leave no room for the
  buffer, because that is a policy misconfiguration. Only when the owner's commitments are what removes the room does the result
  become `NoCapacity` instead of a refusal. This is the one place the new behaviour differs, and it lives in the composition
  result, not in the public validator or the allocator, whose logic is reused unchanged.

### 3. Privacy: inside Forge's existing protected request only

- Shift and training intervals enter only the private, JSON-refusing projection, inside the request that already holds the
  decrypted capacity. They are not stored in the capacity record or in a new table. The saved `ForgeDayPlan` record (ADR 0065 §3)
  holds placed items as it does now: it gets no copy of shifts or training.
- No label, place or activity crosses into Forge. A Forge item's owner view never says what blocked a time: it shows the existing
  reasons only.
- Nothing new goes to logs, events, push, providers, agents or unattended snapshots.

### 4. Which owner facts a day depends on, fences and freshness (R2, E413-1; R3, E413-3)

- **Dependency range of local day D.** The training plan for D reads the night before (sleep and cross-midnight shifts), the next
  morning (sleep before the next shift) and the whole Monday-to-Sunday training week: the rest day is the week's day with the most
  shift minutes, and the weekly targets count every session done that week. Which waking day a late session belongs to depends on
  the shifts of the night before. So, with W the Monday of D's week, D depends on:
  - every shift, live or deleted, whose widened interval (travel and buffer) touches local days W−1 through W+7 (the Sunday before
    the week to the Monday after it, which always includes D−1 to D+1);
  - the owner's training preferences;
  - every training report (done or skipped) and tired mark in the same days, W−1 through W+7.
  That is at most nine local days, bounded by the existing 60-future-shift cap. A wider range only makes the stamp change more
  often (a needless stale notice); a narrower one would let a stale plan through, so the range errs wide.
- **Facts stamp.** Every one of those facts already has an id and a revision (shifts: id, revision, deletion; preferences: their
  revision; reports and tired marks: id and revision). The stamp is a SHA-256 over the canonical, sorted list of (kind, id,
  revision) for the facts in D's range. It holds no times, places or names.
- **Stored only in the protected plan.** **Amendment (ADR 0065 §3 payload):** the stamp is one more field in the existing protected
  `ForgeDayPlan` payload, with its existing purpose, owner, programme, epoch and revision binding. There is no plaintext table, no
  per-day tracking row and no second history.
- **Fence at save.** **Amendment (ADR 0065 §1 fences):** inside the existing save transaction, Core recomputes D's stamp from the
  current facts, alongside the programme revision, capacity revision and privacy epoch. A difference refuses the save ("your shifts
  or training changed; plan again"), and the automatic turn retries once under the existing bounded policy. Missing or unknown
  capacity behaves as before.
- **Stale after save.** An owner view of D recomputes the current stamp and compares it with the saved one. If they differ, it shows
  "your shifts or training changed since this plan; plan again tomorrow or ask to replan". The comparison is read-only: reads never
  write, and the notice survives a restart because the stamp is in the protected record.
- **Amendment (ADR 0065 §4 triggers):** a change inside D's dependency range is a significant change for D. It still falls under the
  owner's **three replans a day**. At the limit the saved plan stays as it is and the stale notice shows (no automatic fourth replan).
- Items already marked done are kept, as ADR 0065 §5 says.

### 5. Determinism and no feedback

- The Forge plan for a day is a function of: stored capacity, quiet-hours policy, the ADR 0091 owner facts in D's range, the
  candidates, `now` and the next confirmed interview. Identical fenced inputs give identical canonical allocation content, whatever
  was asked first. That doesn't extend to ciphertext, nonces or stored revision timestamps, which keep their existing protection.
- Training reads nothing from Forge, so a Forge plan can never block a training session, and no refresh order changes either plan.
- Interviews keep their existing Forge rules (`nextInterviewAt`, the 24-hour and 7-day ordering). Date-only interviews stay as ADR
  0091 §3a says.

## Slices

1. `WithOwnerCommitments` with its guards and union, plus the training plan's interval projection (intervals only), as pure code
   with tests. It is wired only where ADR 0065's plan command composes quiet hours, and only once ADR 0065's plan command exists.
2. The facts stamp in the protected payload, the save fence, the replan triggers over D's range and the read-only stale notice.

## Checks the slices must carry

- With unknown, zero or paused capacity, adding shifts gives the same status and the same deferred reasons as without them.
- Allocatable minutes never rise. Net 120 with buffer 60 gives 50 with 1,330 blocked minutes and `NoCapacity` with 1,400. Overlapping
  blocks count once. Unknown, zero and paused baselines are unchanged, and nothing is ever allocated from the buffer. 23- and 25-hour
  days are covered, and so is a union of 192 intervals with none dropped.
- Barrier tests: a shift, preference, report or tired mark changes between preparing and saving, and the save refuses, then retries
  once. Include a previous-day cross-midnight shift, a next-day early shift, an earlier report in the same week and a preference
  change.
- Week-range tests (E413-3): planning Monday, adding a longer shift on Friday of the same week changes Monday's stamp, so the save
  fence refuses and a saved plan shows the stale notice (the rest day moves off Monday). Planning Wednesday, adding a late shift on
  the Sunday before the week changes Wednesday's stamp (it decides which week a Monday 00:20 session counts in). A shift in the
  following week, after its Monday, leaves D's stamp unchanged.
- A change after saving shows the stale notice, also at the three-replan limit and after a restart, with no write on read. The stamp
  never reaches a generic DTO, log, provider context or unattended snapshot.
- No Forge item overlaps a shift (travel and buffer included) or a training item. Overlapping and cross-midnight shifts are
  covered, and the 25 October and 28 March clock changes are covered.
- The saved plan record and every owner view contain no shift, place or activity data. The projection still refuses JSON.
- The same facts in either refresh order give identical canonical allocation content. The training plan is unchanged by any Forge state.
- The replan limit holds at three a day, with shift and training changes counted.

## Owner questions

None. The owner already asked for this (ADR 0091 answer 4). The amendments narrow behaviour and don't widen it. The ADR 0065
prerequisites (owner step-up and capacity entry, protected export and retention, recovery, the protected plan kind and the plan
command) are still separate and unbuilt. This addendum doesn't make them implemented.
