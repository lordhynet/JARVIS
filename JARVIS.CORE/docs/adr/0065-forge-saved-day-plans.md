# ADR 0065: saved Forge day plans (F6), the PF-08 caller

Status: **proposed, revision 4** (7 December 2026). R4 answers ADR65-M5 (interview start time) and ADR65-L2 (write-only
pruning, per-division completion). Forge stage F6 (`docs/forge/F0_INVENTORY.md`: "a deterministic capacity
planner and replanning rules"; "evening and weekly reviews, and scores that show coverage"). R3 answers design reviews ADR65-M1 to
M4 and L1. **Not buildable yet:** see Prerequisites. Each implementation slice needs its own exact-source review.

## Context

`ForgeDayAllocator.Plan` (PF-08) is a pure, tested function that fits candidates into the owner's real free windows, and
`ForgePlanCandidates.Build` turns due cards and tagged goals into candidates. Nothing calls the allocator: Forge Today
(`ForgeBriefing.ProjectToday`) builds candidates and shows a top three, without capacity or a saved plan. Plan types refuse JSON
because their windows, minutes and reasons derive from private capacity (`ForgeDayAllocator.cs`).

## Prerequisites (verified in development; this ADR does not ship until they hold)

1. **A way to enter capacity.** `ForgeProtectedKind.Capacity` and `CheckIn` have storage, typed payloads and tests, but **no owner
   entry route exists**. A separate ADR must add capacity entry (and check-ins, which goal completion uses), with owner step-up.
2. **The protected-storage entry gates** stated in ADR 0032 (E1), ADR 0034 and ADR 0036: authorised decrypted export of every
   retained protected revision, **D1 operational database-plus-retained-key recovery** (an owner-run rehearsal; synthetic tests
   don't satisfy it), owner step-up and retention. Day plans are protected records, so the same gates apply to them.
3. **Lookup by date without plaintext dates.** Protected records are read by opaque id (`ReadForgeProtectedRecordAsync`). Ids for a
   programme's capacity and day plan on a local date are **derived deterministically**: a keyed hash (HMAC with a per-programme
   lookup key held with the protection keys) of `(programmeId, kind, localDate)` turned into a GUID. No plaintext date column.

Until 1 and 2 hold, F6 stays designed but unbuilt; Forge Today keeps its top-three view.

## Decision (proposed, revision 3)

1. **Plans are prepared automatically each day** (owner decision, 7 December 2026: "Plan already") and on request.
   - **Automatic:** by the existing Forge background worker (named in slice 2), once per programme and local day, only when
     `Forge.Enabled` is on, the programme isn't paused, and paid-AI or agent pauses are irrelevant (no model is involved). The turn
     uses `notBefore = max(local day start, now)`. If keys or capacity are unavailable it records nothing and retries with bounded
     backoff (15 minutes, then hourly) until the day ends; it never guesses capacity.
   - **On request:** "plan my day" in the browser's Forge panel, or by voice.
   - Both: read the protected capacity for today (prerequisite 3), compose current quiet hours with `WithPolicyQuietHours`, build
     candidates with `ForgePlanCandidates.Build` (general cards only) and call `ForgeDayAllocator.Plan`, using the **next interview**
     from the existing durable triggers: the earliest non-cancelled `interview-preparation` agent trigger whose **interview start
     time (`ExpiresAt`)** is at or after `notBefore` (the source `CalendarTriggerWorker` already maintains; its `DueAt` is the
     earlier preparation time, so using it would drop interviews within 24 hours).
   - **Fences inside the save transaction:** programme revision, capacity revision and privacy epoch must be unchanged, otherwise
     refuse ("capacity changed; plan again") and, for the automatic turn, retry once.
2. **Amendment to ADR 0032 §G1 and ADR 0034 §4 (narrow):** only the Forge daily-plan worker turn may decrypt `ForgeCapacity`
   without the owner present, through `ForgeProtectedJson`'s cleared borrowed reader, and must immediately encrypt the resulting
   plan. Plaintext capacity or plan objects are never logged, cached, emitted, or passed to agents, events or model context.
3. **Storage: the whole day-plan revision is one protected record** (ADR 0032 revision storage, new kind `ForgeDayPlan`), with
   **no plaintext item table**. The payload holds the local date, capacity and programme revisions, replan count and trigger, every
   planned item (key, kind, start, end, minutes, shortened, planned card count for review blocks, goal id for goal blocks, status)
   and every deferred item (key, kind, reason). Exported only through the protected export (ADR 0036); erased with the programme.
4. **Replans:** one plan per local day; a replan only on a significant change (new capacity revision, new programme revision, an
   interview newly within 24 hours) or the owner's explicit request, **at most three per day** (owner decision). Each replan is a
   new revision of the same record. **Pruning is lazy and on writes only:** when the next day's plan is saved (automatically or on
   request), revisions older than the latest for earlier days are removed. Reads never write, and nothing runs in the background
   to prune.
5. **Status rules:**
   - **Review blocks** store their planned card count at planning time. A block is *done* when that domain's general reviews on
     that local day reach the stored count, even if the domain then has no due cards left.
   - **Goal blocks** store their goal id. Practice attempts and check-ins are recorded per division, not per goal, so either
     completes a goal block automatically **only when it is the division's only goal block that day**; with several goal blocks
     in one division, the owner marks which is done.
   - The owner can mark any item *done* or *skipped*; *moved* only when a replan dropped it. No carry-over to tomorrow.
6. **Showing the plan:**
   - `ForgeBriefingProjection.CurrentPlan` today drops a planned item once its candidate disappears (a finished review block would
     invalidate the plan). It changes to read the **saved** plan's own items and statuses, never re-deriving them from live
     candidates.
   - **Owner-only views** (browser Today and Evening) show windows converted through the programme time zone, planned versus done.
   - **Model context and speech** (`core_briefing`) get only a minimal line: the number of planned blocks and the first block's
     label and length, no wall-clock windows; protected divisions are named by division only.
   - **Week coverage** shows planned minutes done per division in the owner view; when keys are locked or unavailable it shows
     `PlannedMinutes = null` ("plan details locked"), never an error.
7. **Never:** a calendar write, a provider call, or plaintext capacity or plan data outside the protected payload.

## Checks the slices must carry

- No plaintext column holds a date, window, minutes, item key, kind, status or reason; the record id is the keyed-hash lookup.
- Fences: a capacity, programme or epoch change between planning and saving refuses; unavailable keys or capacity save nothing.
- Automatic turn: once per programme and local day, idempotent across restarts, skipped when paused or Forge is off, bounded
  backoff, `notBefore = max(day start, now)`.
- Replans limited to three a day; pruning happens only on plan saves, never on reads, and keeps the latest revision of past days.
- The next interview uses `ExpiresAt`: an interview 10 hours away is within 24 hours even though its `DueAt` has passed.
- With two goal blocks in one division, a division practice attempt marks neither automatically.
- Status: a completed review block stays done after its domain empties; goal blocks complete per goal; owner marks; no carry-over.
- `core_briefing` context contains no window times; Week shows `null` minutes when keys are locked.

## Slices (after the prerequisites)

1. The `ForgeDayPlan` protected kind, payload, keyed-hash lookup, export and erasure.
2. The plan command, the automatic worker turn, fences, backoff and replans.
3. Status rules and owner marks.
4. `CurrentPlan` from the saved plan; Today, Evening, Week and the briefing line.

## Rejected

- **A plaintext `ForgeDayPlanItems` table:** keys, kinds, statuses and reasons reveal capacity and interview proximity.
- **Plaintext local-date columns for lookup:** they reveal which days the owner planned; the keyed hash avoids that.
- **Carrying unfinished work forward automatically:** a growing backlog is the punitive pattern Forge avoids.

## Owner decisions (7 December 2026)

1. "Plan already": plans are prepared automatically each day, as well as on request.
2. "3 reolan enough": at most three replans a day.
