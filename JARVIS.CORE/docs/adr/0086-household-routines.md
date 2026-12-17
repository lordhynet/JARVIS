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

   **A reminder ends when its reason does.** Ticking the last step, disabling or deleting the routine, turning the reminder off, or
   changing its time, time zone, days or steps expires that day's unread notice in the same transaction as the change. A notice held by
   quiet hours or the pause is therefore never released afterwards, because the existing release and push checks already skip an expired
   notice. Unticking a step later doesn't bring the reminder back: one routine gets at most one reminder a day. A push that has already
   been sent can't be recalled.

5. **It never acts.** A routine has no link to Home Assistant, device commands, timers or agent workflows, and no field that could hold
   one. A step such as "turn the oven on" is only text for the owner. This is how the §13 safety line is kept.

6. **Voice is read-only and needs consent.** A routine's words reach the voice provider only when the owner turns on "Allow voice to
   read this routine" for it, which is off by default, as with goals. Ticking by voice is left out of this design. The existing
   6,000-byte voice result limit stays as it is, so the tool has two bounded reads:
   - **Today's list:** for each allowed routine, its id, title, time, and how many steps are done out of how many. No step text. It adds
     whole routines in time order while the serialized result still fits, and says how many there are in total, how many it left out, and
     the id to continue after.
   - **One routine:** its steps in order, with which are ticked, from a given step number. It adds whole steps while the result fits, and
     gives the total and the next step number when there are more.

   The size is measured on the real serialized UTF-8 result, including the wrapper, because non-ASCII text is escaped and can take six
   bytes or more for each character. One title or step always fits, so every page makes progress. A routine without consent is neither
   listed nor counted, and asking for it by id gives the same answer as an unknown id.

7. **Storage: its own small table, `HouseholdRoutines`, added by a migration.** One row per routine, holding the owner scope, the
   revision, the request id for replay, and the routine with its ticks and last reminded date. It is read and written through the existing
   `ICoreTransaction`, as job applications are, so a tick and the notice it expires commit together. Deleting a routine removes its
   words, days and settings, and keeps its ids and times until full erasure: without them, an old repeat of the request that created it
   would bring it back with its reminder and voice consent. Those rows aren't listed, exported or counted towards the 20. It is owner data in the retention
   catalogue (kept until deleted), and it is added to the owner export and to full erasure. There is no model call or cost.

   | Option | What an older build does | Verdict |
   |---|---|---|
   | A new collection in the runtime document | Drops it at its next cold write, without an error | Rejected: it loses owner data |
   | The same, plus a field that keeps unknown JSON | Only builds that already have the field keep it; today's builds still drop it | Rejected: it doesn't protect the first rollback |
   | A new kind in the learning or training rows | Those readers accept a closed set of kinds | Rejected: older readers would refuse it |
   | **Its own table and migration** | Refuses to start, and has no code that touches the table | **Chosen** |

## Rollback and recovery

- **The fence already exists.** Normal startup and the migrator both refuse a database holding a migration the build doesn't know
  (`schema_unknown_migration`), before HTTP or workers start. So once this migration is applied, an earlier build with that guard can't
  run against the database and can't change anything in it, including unrelated data.
- **Builds from before that guard** (added on 21 November 2026) don't refuse. They also have no code that touches this table, so the
  routines survive, but a full erasure run by one would miss them. They stop being a rollback target once this migration is applied, and
  the deploy record must say so.
- **Going back means going forward:** a fault in this feature is fixed, or switched off, in a newer build that knows the migration. An
  earlier behaviour can be shipped the same way. Nothing needs deleting, re-entering or restoring.
- **The migration's `Down`** refuses while the table has any row, so it can't remove owner data.
- **The pre-deploy backup** is for a migration that fails, before the new build accepts work. It isn't the rollback plan, because
  restoring it later would discard newer, unrelated work.
- **The deploy rehearsal** must apply the migration to a restored copy, add a synthetic routine, show that the previous image refuses to
  start against that copy, and then show that the new build still has the routine, its ticks and its last reminded date.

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
- A reminder queued during quiet hours, and one queued during the agent pause: tick the last step, then end the quiet hours or the pause.
  The notice isn't released and no push is claimed. Unticking a step afterwards creates no second reminder.
- If ticking the last step fails or is rolled back, the notice is unchanged.
- The push payload and the notice never contain the title or a step.
- Voice lists only consented, enabled routines for today, and is refused without live unlocked audio.
- Voice size, through the real tool: 20 routines with the longest titles and 12 of the longest steps, once in ASCII and once in
  characters that escape to the most bytes. Every result is at most 6,000 bytes and is never the generic "context exceeds" reply;
  following the pages returns every allowed routine and step exactly once, and the totals and left-out counts are right.
- Old build, on PostgreSQL: with routines stored, a build that doesn't know the migration refuses at startup and changes nothing. After
  unrelated writes by the new build and a restart, the routines, ticks and last reminded date are unchanged. `Down` refuses while a row
  exists and works on an empty table.
- Export contains routines, full erasure removes them, and the retention catalogue test covers the collection.
- An architecture test: the routine code has no reference to the device-command, Home Assistant or workflow services.

## Slices

1. The table and migration, owner routes (list, save, tick, delete), export, erasure and retention, with the rollback tests.
2. The reminder notice.
3. The browser panel.
4. The read-only voice tool.

## Owner questions

1. **Reminders:** should a routine's reminder be off until you turn it on (proposed), or on by default?
2. **History:** is "today only" right, or do you want to see when a routine was last finished?

## Rejected

- **Accepting the loss on rollback, with an export first:** an export is a copy, not a way back.
- **Storing a routine as a goal or an agent schedule:** both start agent work, and neither has steps or weekdays.
- **Linking a step to a device or timer:** it invites the unattended heating automation that §13 rules out.
- **Streaks:** a missed household job should not become a score.
