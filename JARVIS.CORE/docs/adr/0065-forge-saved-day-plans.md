# ADR 0065: saved Forge day plans (F6), the PF-08 caller

Status: **proposed** (7 December 2026). Forge stage F6 (`docs/forge/F0_INVENTORY.md`: "a deterministic capacity planner and
replanning rules"; "evening and weekly reviews, and scores that show coverage"). Not built. Each implementation slice needs its own
exact-source review.

## Context

`ForgeDayAllocator.Plan` (PF-08) is a pure, tested function that fits candidates into the owner's real free windows, and
`ForgePlanCandidates.Build` turns due cards and tagged goals into candidates. But **nothing calls the allocator**: Forge Today
(`ForgeBriefing.ProjectToday`) builds candidates and shows a top three, without capacity, windows or a saved plan. PF-08's own
notes list the missing caller: resolve fresh owner capacity and current quiet hours, fence programme revision and privacy epoch,
apply a daily replan limit, and persist or brief the plan. Plan types (`ForgeDayPlan`, `ForgePlannedItem`, `ForgeDeferredItem`)
refuse JSON because their windows derive from private capacity.

## Decision (proposed)

1. **Plans are prepared automatically each day** (owner decision, 7 December 2026: "Plan already"): once at the start of the
   programme's local day, by the existing background worker, and again whenever the owner asks ("plan my day" in the browser's
   Forge panel, or by voice). The automatic plan runs only when the protected capacity is readable by Core at that time without
   the owner present; if it isn't (locked, unknown or unreadable), no plan is saved and Today and the briefing say "open Forge to
   plan your day" instead of guessing. The caller:
   - reads the programme and the **current protected capacity revision** through the existing protected-payload path (ADR 0034);
     if capacity is unknown or locked, the allocator's own `CapacityUnknown` result is shown and nothing is saved;
   - composes current JARVIS quiet hours with `WithPolicyQuietHours`;
   - builds candidates with `ForgePlanCandidates.Build` (general cards only, as Forge Today does) and calls
     `ForgeDayAllocator.Plan` with the same `notBefore` and next confirmed interview;
   - re-checks the programme revision, capacity revision and privacy epoch **inside the save transaction** and refuses if any
     moved ("your capacity changed; plan again").
2. **Storage: one additive migration, protected like other capacity-derived Forge data** (ADR 0032 protected revision storage).
   A `ForgeDayPlans` row per programme and local date (revision, capacity revision, programme revision, epoch, created and
   replanned times, replan count) and `ForgeDayPlanItems` rows (item key, kind, minutes, window start and end as UTC instants,
   status, reason). Window times and minutes are stored inside the protected payload, not as plain columns. Both join privacy
   export and erasure, and are deleted with the programme.
3. **Replan limit** (owner decision, 7 December 2026: "3 replan enough"): one plan per local day. A replan is allowed only on a significant change (a new capacity revision, a new
   programme revision, a confirmed interview newly within 24 hours) or an explicit owner "replan", at most three times a day.
   Each replan is a new revision; earlier revisions are kept for the evening view until the day ends, then pruned.
4. **Status:** each planned item is *planned*, *done*, *skipped* or *moved*. Review blocks become *done* automatically when that
   domain's general reviews that day reach the planned card count; goal blocks become done when the goal gets a check-in or a
   practice attempt in its division that day; the owner can mark any item done or skipped. *Moved* only when a replan dropped it.
   No punitive backlog: unplaced and skipped work isn't carried over automatically.
5. **Surfaces:** Forge Today shows the saved plan (times converted through the programme time zone) instead of only the top three
   when a plan exists; the Evening view shows planned versus done; the Week view adds coverage (planned minutes done per division).
   The spoken briefing says how many blocks are planned and the first one, naming protected divisions by division only.
6. **Never:** a calendar write (that still needs exact owner approval, out of scope) or a provider call.

## Checks the slices must carry

- The caller refuses to save when capacity, programme revision or epoch moved between planning and saving; unknown, locked or
  unreadable capacity saves nothing, for both the automatic morning plan and an owner request.
- The automatic plan runs at most once per local day, survives a restart without planning twice (idempotent per programme and
  date), and is skipped while the programme is paused or Forge is off.
- Replan limits: a second plan the same day without a significant change is refused; at most three replans.
- Protected storage: windows and minutes never appear in plain columns, exports carry them only through the protected export,
  erasure removes every plan row.
- Status rules for review and goal blocks, owner marks, and no carry-over.
- Today, Evening and Week views with and without a saved plan; protected divisions named by division only in speech.

## Slices

1. Storage (migration, protected payload, export and erasure).
2. The plan command and replan rules (`POST /api/forge/plans/today`, behind `Forge.Enabled`), and the automatic daily plan in the existing background worker.
3. Status: automatic done for reviews and goals, owner marks.
4. Today, Evening and Week views, and the spoken briefing line.

## Rejected

- **Plain columns for windows:** they reveal the owner's free and busy time; capacity-derived data stays protected.
- **Carrying unfinished work forward automatically:** a growing backlog is the punitive pattern Forge avoids.

## Owner decisions (7 December 2026)

1. "Plan already": plans are prepared automatically each day (decision 1), as well as on request.
2. "3 replan enough": at most three replans a day (decision 3).
