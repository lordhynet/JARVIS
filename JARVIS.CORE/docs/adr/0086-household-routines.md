# ADR 0086: household routines

Status: **proposed** (17 December 2026). It adds stored state, so this design needs review before any code, and each slice needs its own
exact-source review.

## Context

- Requirement §13 asks for "Household routines" and "Cooking/baking guidance", and says "Avoid unsafe unattended cooking/heating
  automation." The 7 December remaining-work audit lists both as missing.
- What exists nearby doesn't fit:

| Existing part | Why it isn't a routine |
|---|---|
| Timers (ADR 0072) | One-off, at most 24 hours, with no steps |
| Goals | One outcome with a review date, worked on by an agent workflow |
| Agent schedules | Start an agent workflow each day; no weekdays, steps or ticking off |
| Home Assistant actions | Control devices, which a routine must never do |

- What can be reused: the notice outbox (`AgentNotification`) with its quiet hours, agent pause, private push text and expiry, the
  schedule's daylight-saving rule, and the request-id and revision checks that owner edits already use.

## Decision (proposed)

1. **A routine is a short checklist the owner writes**, for example "Sunday reset: start the laundry, change the bedding, plan the
   week's meals". It has a title, 1 to 12 ordered steps, the weekdays it applies to, a local time, a time zone, a reminder switch and
   an enabled switch. JARVIS never invents or changes a routine.

2. **Limits:** 20 routines, 80 characters for a title, 120 for a step, plain text without control characters, at least one weekday.

3. **Today's ticks, and no history.** The routine stores the local date and the steps ticked on that date. On a later date the old
   ticks read as empty, and the next tick replaces them. There is no streak, score or record of missed days. Editing the steps clears
   the day's ticks, because a tick refers to a step by its position.

4. **A reminder is an ordinary notice.** When an enabled routine with the reminder on reaches its time on one of its weekdays, the tick
   worker adds one notice:
   - its id comes from the routine id and local date, so restarts and several hosts can't add a second one, and the routine stores the
     last date reminded so a cleared notice isn't created again;
   - the notice title is the fixed text "A household routine is due", and the push uses the existing private body;
   - it respects quiet hours and the agent pause, like other notices, unlike a timer;
   - it is created only within 30 minutes of the time, the schedule rule, so a host that was off doesn't send a late pile of them;
   - it expires two hours after the routine's time, so one held by quiet hours for longer than that is never shown;
   - no reminder is created once every step is ticked for that day.

   Disabling or deleting the routine, turning the reminder off, or changing its time or days expires an unread notice for it.

5. **It never acts.** A routine has no link to Home Assistant, device commands, timers or agent workflows, and no field that could hold
   one. A step such as "turn the oven on" is only text for the owner. This is how the §13 safety line is kept.

6. **Voice is read-only and needs consent.** A routine's words reach the voice provider only when the owner turns on "Allow voice to
   read this routine" for it, which is off by default, as with goals. The voice tool lists today's allowed routines and their steps.
   Ticking by voice is left out of this design.

7. **Storage:** a new `HouseholdRoutines` collection in the runtime state, keyed by id, with no migration. It is owner data in the
   retention catalogue (kept until deleted), and it is added to the owner export and to full erasure. There is no model call or cost.

## Rollback

An older build ignores the new collection when it reads the runtime state, and **drops it the next time it writes that state**. Routines
would then have to be restored from a backup or entered again. The deploy record must say so, and an export first keeps a copy.

## Cooking and baking guidance

Not part of this ADR. Talking through a recipe already works in conversation, and timers cover the waiting. A saved recipe with steps
needs its own design, including how it warns about heat and food safety.

## Checks the slices must carry

- Each limit at and just past its boundary; replay of a request id returns the same routine; a reused id with different input, and a
  stale revision, are refused with 409.
- Ticks: they read as empty on the next local date, an edit to the steps clears them, and a step outside the list is refused.
- Reminders: exactly one for each routine and date with two hosts and after a restart; none on other weekdays, when disabled, when
  all steps are ticked, or more than 30 minutes late; held by quiet hours and the pause; and the spring and autumn clock changes.
- An edit, disable or delete expires the unread notice, and a read or cleared notice is not created again the same day.
- The push payload and the notice never contain the title or a step.
- Voice lists only consented, enabled routines for today, and is refused without live unlocked audio.
- Export contains routines, full erasure removes them, and the retention catalogue test covers the collection.
- An architecture test: the routine code has no reference to the device-command, Home Assistant or workflow services.

## Slices

1. The stored routine, owner routes (list, save, tick, delete), export, erasure and retention, with tests.
2. The reminder notice.
3. The browser panel.
4. The read-only voice tool.

## Owner questions

1. **Reminders:** should a routine's reminder be off until you turn it on (proposed), or on by default?
2. **History:** is "today only" right, or do you want to see when a routine was last finished?

## Rejected

- **Storing a routine as a goal or an agent schedule:** both start agent work, and neither has steps or weekdays.
- **Linking a step to a device or timer:** it invites the unattended heating automation that §13 rules out.
- **Streaks:** a missed household job should not become a score.
