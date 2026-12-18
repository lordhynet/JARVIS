# ADR 0091: work shifts, and training planned around them

Status: **proposed** (18 December 2026; revised the same day for review R1: privacy boundaries, planning inputs and order, and
intent versus completion). It adds stored personal state, so this design needs review before any code, and each slice needs its
own exact-source review.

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
  - the Core transaction, privacy export and erase, and the retention catalogue;
  - the locked-device rule for personal voice tools (`CoreVoiceTools.DefinitionsFor`, `VoiceAccessRules.ToolRestricted`).
- Forge day plans could later treat shifts and planned sessions as busy time. That is slice 5. It needs its own design addendum
  (see 3a and 6), and this ADR doesn't approve it.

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
  needing no travel or kit. It doesn't count towards the two main sessions. It fills idle gaps instead (see 3b).

### 3. The planner is deterministic and explains itself

- For each day it finds the free windows: the time not taken by a shift, its travel and buffer, and sleep. It also uses the timed
  slots the owner has given (for example "East Ham court is free Thursday 2pm"). It reads nothing else: no job applications and
  no Forge plans or capacity (see 3a).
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

### 3a. What the planner reads, and which plan comes first (R1 E405-2)

- **Inputs are owner facts only:**
  - the stored shifts;
  - the training preferences, including the owner's timed slots;
  - the training log (done, skipped and tired reports);
  - the clock.

  The plan is worked out from these each time and never stored. No earlier plan, cached suggestion or derived allocation is an
  input. Identical facts at the same moment always give the identical plan, whatever was asked for before.
- **One direction only:**
  - Training never reads Forge plans, Forge capacity or Forge's buffers.
  - If slice 5 is approved later, Forge would read the training plan as occupied time, never the other way round.
  - So refresh order can't change either plan, and there is no feedback loop where each plan blocks the other.
  - Slice 5 keeps Forge's own rules. Interview and Forge priorities stay as they are. Missing Forge capacity stays
    `CapacityUnknown`: adding shifts never turns unknown time into known free time.
  - Any shift or training input that Forge reads goes inside Forge's existing protected request boundary (see 7). Slice 5's
    addendum must show this before code.
- **Confirmed commitments versus suggestions:**
  - Shifts, timed slots the owner gave, and sessions reported done are confirmed. Replanning keeps them and builds around them.
  - Planned sessions are suggestions. They are worked out again, are never stored as commitments, and never block one another
    across refreshes.
- **Interviews:**
  - v1 doesn't read job applications.
  - A job application holds only a date (`InterviewOn`), not a time. So when interviews are added (a later addendum), a date-only
    interview never becomes an invented appointment. The plan for that day would say "interview that day, time unknown" and
    place no hard session, without blocking any made-up hours.
  - Only an owner-confirmed timed interval would block time, at its true instants across midnight and daylight-saving changes.
- **Ambiguous input stays as given:**
  - Wake time, minimum sleep, travel and buffer are owner settings, not measurements.
  - A missing travel time uses the owner's default from the page, never a guess from location.
  - Shifts at the true local instants follow the daylight-saving rule in "Checks" below.
  - Wake and sleep precedence:
    - The day starts at the later of the usual wake and the end of the previous night plus the minimum sleep.
    - On a shift day, the day never starts later than the time to get ready and leave for the shift.
    - Sessions end, travel home included, by the earlier of two times: the usual wake minus the minimum sleep, and tomorrow's
      leave time minus the minimum sleep.
    - Only a shift that itself runs past that bedtime stretches the night, and only as far as tomorrow's leave allows (owner
      answer 2).

### 3b. Calisthenics in idle time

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
  - **done** only from an explicit completion report ("I've done the gym", "I did push-ups at 3"), with the time it started when
    the owner says one;
  - **skipped** from an explicit skip ("I skipped tennis"); **tired** from "I'm tired today";
  - "move cardio to tomorrow";
  - propose shift changes, which take effect only after the owner confirms.
- **Intent is not completion (R1 E405-3).** "I'm going to the gym now" records nothing:
  - JARVIS acknowledges it and can read the plan;
  - it doesn't count towards sessions done, the weekly targets or progression;
  - when the owner later says "done", that one report records one completion, at the time they give.

  Rules for the training log:
  - A report is tied to its spoken request: a repeat of the same request adds nothing, and the same request can't be used for
    another action.
  - Corrections follow the log's own rules:
    - skip and tired are separate reports;
    - a wrong report is removed by the owner, which leaves a tombstone;
    - the plan counts only reports that haven't been removed.
  - Replanning keeps every confirmed done report. It never turns intent into achievement.
  - v1 doesn't reserve time for a session that has started but not been reported. Until "done" arrives, the plan treats that
    session as not yet done.
- **Locked devices:** the tool follows the existing rule for personal voice tools. It isn't offered while the device is locked
  (`DefinitionsFor(locked)`), and a call is refused (`ToolRestricted`). Opening it to locked devices would need a separate owner
  and Policy decision naming the exact minimised answer and the devices.
- **Shifts page:** a section of the responsive browser interface, on the laptop and in the phone's browser. Android Companion
  mode stays audio-only, and this ADR grants it no dashboard or device capability. All editing and authority stay in Core.
- Reminders go through the notice outbox, inside quiet hours, using these settings:
  - "leave for your shift" (with travel status when a route is configured);
  - "a session starts soon";
  - "tomorrow's session needs a partner or booking".

  A notice can show on a locked screen, so its text never names the place, the activity or the time. The owner opens JARVIS to
  see the detail.

### 5. Getting shifts in

1. **Typed** on the Shifts page.
2. **Spoken**: "my shifts next week are Monday 3:30 to midnight at Camden Road…". The voice model turns this into proposed shifts,
   and the owner confirms them before anything is stored.
3. **Screenshot** of the shift app, read by an AI vision model. This is a paid call, so it needs the owner's per-use consent. The
   result is shown as proposed shifts that the owner confirms. The screenshot is not stored. Slice 6 reuses the existing bounded
   upload, privacy and provider-admission patterns:
   - per-use consent is in addition to the global AI budget, rate limits, reservation and reconciliation, never instead of them;
   - the image and the proposed text stay in a transient boundary until confirmed, with epoch, revision and request-id checks
     and a stated retention;
   - no provider call or paid activation is part of the review or tests.
4. **Calendar import**, only if the shift app can publish to a calendar. Not designed here.

### 6. Privacy boundaries (R1 E405-1)

| Data | Class | Where it lives | Where it may go |
|---|---|---|---|
| Shifts (times, zone, source, place label) | Personal, owner-entered | Core transaction rows, in privacy export and erase; kept 14 days after the end | Owner API and browser page; the voice plan gives times but **no place**; never in notices, push, logs or error details |
| Training preferences (activities, timed slots, settings) | Personal, owner-entered | One Core row per owner, in export and erase | Owner API and browser page |
| Training log (done, skipped, tired) | Personal, owner-entered | Core rows with tombstones; aged out after 14 days; in export and erase | Owner API and browser page; voice answers about the plan |
| The plan | Derived, never stored | Worked out on request | The same minimised views as above. Unlocked voice gets activity, local time and one reason, with no place. Notices get a fixed title only |
| Forge capacity and Forge plans | Protected (existing) | Unchanged: protected from first persistence, with their purpose, owner, programme, epoch and revision bindings | **Not read by this ADR.** Slice 5 may only give Forge shift and training times inside Forge's existing protected request. Protected intervals and capacity never enter these DTOs, logs, push text or provider context, and protected plan objects still refuse generic JSON |

- Workout planning uses only the owner's declared constraints. It never creates, reads or invents a Forge protected-capacity record.
- Unattended paths (the reminder worker) store nothing new. They write only fixed-title notices through the outbox.
- No new permission, encryption or scheduling engine.

## Slices

1. Shift store, owner API and validation (overlap, limits, 14-day deletion, privacy erase). Shifts page.
2. Training preferences, the deterministic planner and its explanations, including idle-gap calisthenics. Week view.
3. Voice tool `core_shift_plan`: read, done or skipped, move, and propose shift changes.
4. Reminders, and the leave-for-shift notice with travel status.
5. Forge day plans treat shifts and planned sessions as busy time. **Needs its own design addendum and review before code** (3a,
   6): one direction only, inside Forge's protected request, with unknown capacity kept unknown.
6. Screenshot import. It is paid, so it needs per-use consent. Owner answer 1 makes it the main input, so it is built second, after
   slice 1.

## Checks the slices must carry

- **Shifts that cross midnight or a daylight-saving change:** the planner sees the true local times. Tests must cover 25 October
  and 28 March.
- **Overlaps and limits:** overlapping shifts and anything past 60 are refused, and the refusal is logged (PR #404).
- **Deterministic plans:** the same inputs always give the same plan, and replanning never deletes a session already recorded as
  done.
- **No invention:** a proposed change, from voice or a screenshot, stores nothing until the owner confirms it.
- **Privacy:**
  - the privacy erase removes shifts, preferences and the training log (plans are never stored);
  - place labels never appear in a voice answer, a notice, push text or logs;
  - the voice tool is refused on a locked device.
- **Boundaries (R1 E405-1):**
  - The planner reads no Forge or job-application data. Adding shifts never creates or changes a Forge capacity record.
  - Notices from the unattended worker carry fixed titles only.
  - Tests separate the owner's unlocked views from locked and unattended output.
- **Inputs and order (R1 E405-2):**
  - The same owner facts at the same moment give the same plan, whatever was planned or cached before.
  - A date-only interview never becomes an appointment (when interviews are added).
  - Confirmed shifts that cross midnight or a daylight-saving change block the true instants.
- **Intent is not completion (R1 E405-3):**
  - "Going now" records nothing and changes no counts or progression.
  - An explicit done report records one completion. Repeating the same spoken request adds nothing.
  - Later skip or tired reports follow the log's revision rules. Replanning keeps confirmed done reports.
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
