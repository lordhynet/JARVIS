# ADR 0091: work shifts, and training planned around them

Status: **proposed** (18 December 2026). It adds stored personal state, so this design needs review before any code, and each slice
needs its own exact-source review.

## Owner request (18 December 2026)

- "One other capability I want on JARVIS. Being able to plan around my shift." The owner sent a screenshot of a shift app listing
  shifts such as "Mon, 21 Dec 03:30pm – 11:59pm, FRL – RSO North – Camden Road" and "Today 09:30am – 04:42pm, FRL – RSO Chargeable
  Training".
- "I will be big on sport, twice in a day. So either I go after shift to the 24-hour gym, or when I wake up in the morning going once,
  then once in the afternoon before shift etc. I want something dynamic, then if I'm doing cardio, tennis etc."
- "And also doing calisthenics at home when I'm idle, push-ups etc, should be fitted in."

## Context

- Nothing in Core knows about work shifts. Nearby parts and why they don't fit:

| Existing part | Why it isn't shift planning |
|---|---|
| Calendar trigger (`Automation:Calendar`) | Reads interview events only; off on live |
| Forge day plans (ADR 0065) | Plan practice for one day; don't know when the owner is at work |
| Household routines (ADR 0086) | Fixed weekday checklists; no times that change week to week |
| Health agent (ADR 0077 slices 6–7) | An AI agent for wellness goals, gated on the owner's answers; not a timetable |
| Timers (ADR 0072) | One-off, at most 24 hours |

- What can be reused:
  - the notice outbox, with its quiet hours and private push text (reminders);
  - travel status for the owner's routes (leaving for a shift);
  - the request-id and revision checks used by owner edits;
  - the daylight-saving rule used by schedules;
  - Forge day plans, which can treat shifts and training as busy time.

## Decision (proposed)

### 1. Shifts are stored facts the owner gives

- A shift has a local start, a local end (it may cross midnight, so the end is stored as a duration of at most 16 hours), a place
  label (plain text, at most 80 characters, for example "Camden Road"), the time zone, and where it came from (typed, spoken or
  read from a screenshot).
- Limits:
  - at most 60 future shifts, and no two that overlap;
  - past shifts are deleted 14 days after they end, with no long-term history (the owner can ask for history later);
  - the place label is personal data.
- JARVIS never invents or moves a shift. Changes come from the owner. "My Tuesday shift is now 2 till 10" is a proposed change that
  the owner confirms.

### 2. Training preferences are owner-set rules, not AI output

- Activities: the owner's own list, for example gym (strength), cardio and tennis. Each has a usual length, an intensity (easy,
  moderate or hard) and a "needs a partner or booking" flag. Tennis has the flag, so JARVIS reminds the owner to arrange it and never
  books anything.
- Day shape:
  - sessions wanted per day (the owner said two);
  - earliest start and latest finish;
  - minimum gap between two sessions;
  - minimum sleep before an early start;
  - time to travel to work and to the gym;
  - a buffer before a shift starts;
  - rest days a week.
- The gym is open 24 hours. Other places can have opening hours.
- **Home calisthenics** (push-ups, squats, plank and the like) is a separate kind of activity: short (5 to 20 minutes), done at home,
  needing no travel or kit. It doesn't count towards the two main sessions. It fills idle gaps instead (see 3a).

### 3. The planner is deterministic and explains itself

- For each day it finds the free windows: the time not taken by a shift, its travel and buffer, sleep, and the owner's other fixed
  commitments (interview dates from job applications, saved Forge plan blocks).
- It places up to the wanted number of sessions into the candidate slots the owner described:
  - after waking;
  - in the afternoon before a shift;
  - after a shift (24-hour gym only).
- It then applies simple rules:
  - two hard sessions on the same day must be at least the minimum gap apart, and a third hard session within 12 hours of the second
    is not placed;
  - the activity mix over the week matches the owner's targets (for example strength three times and cardio twice);
  - tennis only in daytime slots where a partner or booking is plausible;
  - a late finish followed by an early start drops to one easy session or rest.
- The result is a plan with one plain sentence of reasoning per session, for example "Gym after your 11:59pm finish, because you
  start at 1pm tomorrow."
- "Dynamic" means the plan is worked out again, never patched by hand:
  - when shifts change;
  - when the owner says a session was skipped or done;
  - when the owner says they're tired, which drops the day's hard sessions;
  - each morning.
- It costs nothing to run: no AI call plans or replans.
- AI is used only where the owner already allows it: voice conversation, and the optional screenshot reading below.

### 3a. Calisthenics in idle time

- After the main sessions are placed, the planner looks for **idle gaps at home**: at least 15 minutes free, not in the sleep
  window, not within the buffer before a shift, and not within 30 minutes after a hard session.
- It fills each with a short set from the owner's own list, for example "3 × 15 push-ups, 3 × 20 squats, 1 minute plank". It applies
  these rules:
  - at most the owner's daily number of sets (for example three);
  - a gap of at least 2 hours between sets;
  - none on a rest day, unless the owner asks for one;
  - fewer when the main sessions that day are hard.
- The owner's list holds exercises and set sizes only. JARVIS doesn't invent new exercises. Progression (for example adding 2
  push-ups a week) happens only if the owner turns it on, and stops at a cap the owner sets.
- "Idle" means free in the plan; JARVIS doesn't watch the owner or the laptop. The prompt is a gentle reminder, sent through the
  notice outbox and inside quiet hours. On request it is also spoken by voice: "You've got 40 minutes free. Fancy a set of
  push-ups?"
- "Done" or "not now" is recorded the same way as main sessions. "Not now" moves the set to the next idle gap that day, or drops it.

### 4. Voice and screens

- New Core voice tool `core_shift_plan` with these actions:
  - read today's or tomorrow's plan;
  - "I'm going to the gym now" or "I skipped tennis", which records the session as done or skipped and replans;
  - "move cardio to tomorrow";
  - propose shift changes, which take effect only after the owner confirms.
- Read-only actions work while the device is locked, but say nothing about the place.
- A Shifts page on the browser and phone: a week view of shifts and planned sessions, with editors for shifts and preferences.
- Reminders go through the notice outbox, inside quiet hours, using these settings:
  - "leave for your shift" (with travel status when a route is configured);
  - "gym in 30 minutes";
  - "arrange tennis for Thursday".

### 5. Getting shifts in

1. **Typed** on the Shifts page.
2. **Spoken**: "my shifts next week are Monday 3:30 to midnight at Camden Road…". The voice model turns this into proposed shifts,
   and the owner confirms them before anything is stored.
3. **Screenshot** of the shift app, read by an AI vision model. This is a paid call, so it needs the owner's per-use consent. The
   result is shown as proposed shifts that the owner confirms. The screenshot is not stored.
4. **Calendar import**, only if the shift app can publish to a calendar. Not designed here.

## Slices

1. Shift store, owner API and validation (overlap, limits, 14-day deletion, privacy erase). Shifts page.
2. Training preferences, the deterministic planner and its explanations, including idle-gap calisthenics. Week view.
3. Voice tool `core_shift_plan`: read, done or skipped, move, and propose shift changes.
4. Reminders, and the leave-for-shift notice with travel status.
5. Forge day plans treat shifts and planned sessions as busy time.
6. Screenshot import. It is paid, so it needs per-use consent. Owner answer 1 makes it the main input, so it is built second, after
   slice 1.

## Checks the slices must carry

- **Shifts that cross midnight or a daylight-saving change:** the planner sees the true local times. Tests must cover 25 October
  and 28 March.
- **Overlaps and limits:** overlapping shifts and anything past 60 are refused, and the refusal is logged (PR #404).
- **Deterministic plans:** the same inputs always give the same plan, and replanning never deletes a session already recorded as
  done.
- **No invention:** a proposed change, from voice or a screenshot, stores nothing until the owner confirms it.
- **Privacy:** the privacy erase removes shifts, preferences and plans; place labels never appear in a locked-device answer or in
  logs.
- **No external actions:** nothing is booked, messaged or bought.

## Owner answers (18 December 2026)

1. **Input:** all four ways, with the **screenshot as the main one**. The screenshot slice (6) moves up to straight after slice 1.
   Each screenshot is a paid call, so the per-use consent stays. The shifts it reads are still only proposals until the owner
   confirms them.
2. **Sleep:** wake at **6am**, and at least **6 hours** of sleep. Before a 6am wake that means asleep by midnight. After a shift that
   ends at 11:59pm, no gym session is placed that night unless the next shift starts late enough to leave 6 hours of sleep after it,
   plus travel.
3. **Activities:**
   - **gym, 70 minutes, hard**, for the main sessions;
   - **tennis once a week, when the East Ham court is free**. JARVIS doesn't book.
     - Until a court-availability source is approved, the owner tells JARVIS the free slot ("East Ham court is free Thursday 2pm")
       and the planner fits tennis there.
     - Reading the court's public availability page is a later, separate design, because it needs source approval.
4. **"The rest yes"** accepts the remaining proposals. Where a question needed numbers, these **defaults** apply, and the owner can
   change them on the Shifts page:
   - one rest day a week;
   - at least 4 hours between the two sessions on a day;
   - live travel times for Camden Road and the gym (the owner names the gym and home station on the page);
   - Forge practice fitted around shifts and training (slice 5);
   - home calisthenics:
     - push-ups 3 × 15, squats 3 × 20 and a 1-minute plank;
     - at most 3 short sets a day;
     - progression on: 2 more repetitions a week, capped at 40 push-ups and 50 squats per set, and plank capped at 3 minutes.

## Owner questions (all answered; kept for the record)

1. How should shifts get in: typed, spoken, screenshot (a small paid AI cost each time) or several of these?
2. Your usual wake time, or the least sleep you want before an early shift?
3. Your activities, each with a usual length and how hard it is (for example gym 60 minutes hard, cardio 30 minutes moderate,
   tennis 90 minutes moderate), and how many of each a week?
4. Rest days a week, and the minimum gap between two sessions on the same day?
5. Travel time from home to Camden Road and to the gym, or should JARVIS use live travel?
6. Should Forge practice also be fitted around shifts and training (slice 5)?
7. Your home calisthenics list (exercises and set sizes), how many short sets a day at most, and should the numbers go up over time?
