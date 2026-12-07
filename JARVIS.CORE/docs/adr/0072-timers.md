# ADR 0072: timers (requirement §13)

Status: **proposed** (7 December 2026). Requirement §13 ("JARVIS should also support … Timers") and the remaining-work audit
("Timers: Missing"). Each implementation slice needs its own exact-source review.

## Context

- The notification outbox (`AgentNotification`) already supports a future delivery time (`DeliverAfter`), expiry, read state and
  browser push through `PushWorker`/`PushEligibility`; push delivery is idempotent per notice and subscription. Notices are gated by
  the agent pause and quiet hours (`PushEligibility.Allowed`), and travel notices have their own category and rule.
- There is no way to ask for a timer, by voice or in the browser. Android stays audio-only and has no notification surface of its own.
- §13 also says "Avoid unsafe unattended cooking/heating automation": a timer must never act on a device.

## Decision (proposed)

1. **A timer is an outbox notice** of a new category, `Timer`: title from the owner's label (bounded to 80 characters, plain text,
   default "Timer"), `DeliverAfter = set time + duration`, `ExpiresAt = DeliverAfter + 1 hour`, created by an owner request with a
   request id (replay returns the same timer; a reused id with different input is a 409).
2. **Bounds:** a duration from 10 seconds to 24 hours; at most 20 active (undelivered, unexpired, not cancelled) timers.
3. **Commands:** set, list active, cancel (marks it read before delivery so it never fires). Available as an owner browser route and
   a voice tool `core_timer` (`set` with seconds and label, `list`, `cancel` by id), the voice tool only from the latest unrestricted
   captured user speech, like the other voice writes.
4. **Delivery:** through the existing push path. A `Timer` notice **ignores quiet hours and the agent pause** (the owner set it
   explicitly and asked to be told), but is otherwise a normal notice: same push idempotency, read state and expiry. When the owner is
   in a live voice session as it falls due, the next voice turn's context includes "Timer done: <label>" once (the notice is then
   marked delivered there too). No sound or device action is triggered by Core.
5. **Never a device action:** a timer cannot turn anything on or off and isn't linked to Home Assistant or device commands.
6. **No model call, cost or new table:** the outbox is existing state; erased with Core data like other notices.

## Checks the slice must carry

- Bounds (10 s, 24 h, 20 active, label length), replay and the 409 on a reused id.
- A timer falls due exactly at its time, is pushed once per subscription, and fires during quiet hours and while agents are paused;
  other notices still respect both.
- Cancel before due stops it; cancel after delivery is a no-op that reports it already fired.
- The voice tool refuses without fresh captured speech and never accepts a device or automation argument.

## Slices

1. The timer category, commands, bounds and push rule, with tests.
2. The voice tool and the in-session "timer done" line.
3. The browser list and cancel.

## Rejected

- **Device-linked timers (for example "turn the oven off in 20 minutes"):** §13 forbids unattended cooking or heating automation.
- **Respecting quiet hours for timers:** a timer the owner explicitly set must fire when asked.
