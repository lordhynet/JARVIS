# ADR 0072: timers (requirement §13)

Status: **proposed, revision 3** (7 December 2026). R3 pins *when* the voice announcement happens (slice 2b), after inspecting
the realtime pipeline. Slices 1, 2a and 3 are unchanged. R2 answers ADR72-M1 (the outbox lifecycle) and ADR72-M2 (content-free push). Requirement §13 ("JARVIS should also support … Timers") and the remaining-work audit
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
4. **Lifecycle, through the existing outbox code** (`AgentEligibility.HasTickWork`, `AgentRuntime.TickAsync`, `PushEligibility.Allowed`
   and `GET /api/agents/notifications`):
   - **Created** with `Delivered = false`, `Read = false`, plus a new additive `CancelledAt` (null) and `VoiceAnnouncedAt` (null),
     omitted from JSON when null so existing notices serialise as before.
   - **Cancelled** before `DeliverAfter`: `CancelledAt` is set. `HasTickWork` and `TickAsync` skip cancelled timers, so they never become
     `Delivered`, never reach the inbox and are never pushed. Cancelling after release is a no-op that reports it already fired.
   - **Released** when `DeliverAfter <= now` and not expired: `TickAsync` sets `Delivered = true` for a `Timer` **even during quiet
     hours and while agents are paused** (the owner set it explicitly), and `PushEligibility.Allowed` admits `Timer` regardless of both.
     Every other category keeps today's rules.
   - **Announced by voice:** the realtime model's context is fixed per **voice window** (`RealtimeVoiceSession.ReadInstructionsAsync`,
     windows of `Voice:WindowSeconds`, 300 seconds by default), the way public travel context is added today. So the announcement
     is a line in the instructions of the **next voice window** of that conversation after release: "Timer done: <label>. Tell the
     owner once, briefly." It is marked `VoiceAnnouncedAt` only when a window carrying it is **actually configured with the
     provider**; a window that is prepared and then discarded (renewal not used, locked, interrupted) does not mark it, so the next
     configured window carries it instead. A locked window never carries labels. It is independent of push (which is immediate and
     unchanged), never repeats, and drops once the timer expires (one hour after due). The voice delay is therefore up to one window.
   - **Read** works as for any notice; expiry (one hour after due) removes it from the inbox as today.
5. **Push privacy:** the browser push payload for a `Timer` is **content-free**: title "JARVIS timer" and a generic body, never the
   owner's label (push travels through third-party relays). The label appears only in the authenticated inbox and the live voice
   session. No sound or device action is triggered by Core.
6. **Never a device action:** a timer cannot turn anything on or off and isn't linked to Home Assistant or device commands.
7. **No model call, cost or new table:** the outbox is existing state; erased with Core data like other notices.

## Checks the slice must carry

- Bounds (10 s, 24 h, 20 active, label length), replay and the 409 on a reused id.
- A timer falls due exactly at its time, is pushed once per subscription, and fires during quiet hours and while agents are paused;
  other notices still respect both.
- Cancel before due stops it: after `DeliverAfter` it is not `Delivered`, not in `/api/agents/notifications` and not pushed; cancel
  after release is a no-op that reports it already fired.
- A released timer appears in the next window's instructions and is marked announced only when that window is configured; a
  discarded prepared window leaves it unmarked; a configured window marks it and later windows omit it; a locked window carries
  no label; an expired timer is never announced; push still happens either way.
- The push payload for a `Timer` never contains its label.
- Existing notices serialise unchanged (the new fields are omitted when null).
- The voice tool refuses without fresh captured speech and never accepts a device or automation argument.

## Slices

1. The timer category, commands, bounds and push rule, with tests.
2. The voice tool and the in-session "timer done" line.
3. The browser list and cancel.

## Rejected

- **Injecting the announcement mid-window** (a provider conversation event at the moment of release): it adds paid provider
  events outside the reserved window flow for a convenience the immediate push already covers.

- **Device-linked timers (for example "turn the oven off in 20 minutes"):** §13 forbids unattended cooking or heating automation.
- **Respecting quiet hours for timers:** a timer the owner explicitly set must fire when asked.
