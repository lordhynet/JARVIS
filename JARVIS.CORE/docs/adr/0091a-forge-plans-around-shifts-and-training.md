# ADR 0091a: Forge day plans around shifts and training (ADR 0091 slice 5)

Status: **proposed** (18 December 2026). This is the addendum that ADR 0091 §3a, §6 and slice 5 require before any code. It depends
on ADR 0091 (shifts and training) and on ADR 0065 (Forge saved day plans) being built. It changes no ADR 0065 decision except the
two narrow points marked **Amendment**.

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
  `WithPolicyQuietHours` (owner scope, programme id and revision, time zone) and the same 64-interval limit. It uses the same
  validation and clipping of each interval to the local day, then a union with the existing blocks.
- `commitments` holds intervals only: start and end instants, with no label, place, activity name or kind. They are built in the
  same request from:
  - each stored shift, widened by the owner's work travel and shift buffer (ADR 0091 §2);
  - each training item that the ADR 0091 planner places on that local day: main sessions widened by gym travel, timed slots the
    owner gave, and home sets.
- **Order is fixed:** the owner's stored capacity is read, then quiet hours are unioned, then owner commitments are unioned, then
  the result goes to the allocator. The training plan is worked out with the same `now` and the same day as the Forge request.

### 2. Unknown stays unknown; capacity is never raised

- If the stored capacity for the day is unknown, zero or paused, the result is the same `CapacityUnknown`, `NoCapacity` or
  `ProgrammePaused` plan as today. Shifts and training never make a day known, never create a capacity record, and never write
  to one.
- **Amendment (allocatable minutes, this composition only):** when the union leaves fewer open minutes than the owner's net usable
  minutes, allocatable minutes become the open minutes left. The request isn't refused ("capacity exceeds the available local
  day"). The value can only go down, never up. The day's plan then records `NoOpenWindow` or `BudgetExhausted` reasons as today.

### 3. Privacy: inside Forge's existing protected request only

- Shift and training intervals enter only the private, JSON-refusing projection, inside the request that already holds the
  decrypted capacity. They are not stored in the capacity record or in a new table. The saved `ForgeDayPlan` record (ADR 0065 §3)
  holds placed items as it does now: it gets no copy of shifts or training.
- No label, place or activity crosses into Forge. A Forge item's owner view never says what blocked a time: it shows the existing
  reasons only.
- Nothing new goes to logs, events, push, providers, agents or unattended snapshots.

### 4. Replans

- **Amendment (ADR 0065 §4 triggers):** a change to that day's shifts, a training preference change, or a training report (done,
  skipped or tired) for that day counts as a significant change.
- It still falls under the owner's **three replans a day** limit. If the limit is reached, the saved plan stays as it is and the
  owner view says "your shifts or training changed since this plan; plan again tomorrow or ask to replan" (no automatic fourth
  replan).
- Items already marked done are kept, as ADR 0065 §5 says.

### 5. Determinism and no feedback

- The Forge plan for a day is a function of: stored capacity, quiet-hours policy, the ADR 0091 owner facts, the candidates, `now`
  and the next confirmed interview. Identical inputs give the identical plan whatever was asked first.
- Training reads nothing from Forge, so a Forge plan can never block a training session, and no refresh order changes either plan.
- Interviews keep their existing Forge rules (`nextInterviewAt`, the 24-hour and 7-day ordering). Date-only interviews stay as ADR
  0091 §3a says.

## Slices

1. `WithOwnerCommitments` with its guards and union, plus the training plan's interval projection (intervals only), as pure code
   with tests. It is wired only where ADR 0065's plan command composes quiet hours, and only once ADR 0065's plan command exists.
2. The replan triggers and the owner-view notice.

## Checks the slices must carry

- With unknown, zero or paused capacity, adding shifts gives the same status and the same deferred reasons as without them.
- Allocatable minutes never rise. Fewer open minutes than net usable gives a smaller budget, not a refusal and not an invented
  window.
- No Forge item overlaps a shift (travel and buffer included) or a training item. Overlapping and cross-midnight shifts are
  covered, and the 25 October and 28 March clock changes are covered.
- The saved plan record and every owner view contain no shift, place or activity data. The projection still refuses JSON.
- The same facts in either refresh order give byte-identical saved plans. The training plan is unchanged by any Forge state.
- The replan limit holds at three a day, with shift and training changes counted.

## Owner questions

None. The owner already asked for this (ADR 0091 answer 4). The two amendments narrow behaviour and don't widen it.
