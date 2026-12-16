# ADR 0081: "no wasted days", offering one short drill on a day with no recorded practice

Status: **proposed** (16 December 2026). This design needs review before any code, and each implementation slice needs its own
exact-source review.

## Context

Requirement §10 (Proactive Coaching): "Avoid 'no wasted days' by offering a short mobile drill when a laptop session is missed."
The same section says: "Track whether practice actually occurred" and "Do not create constant intrusive notifications." The
7 December remaining-work audit lists this as **Partial**, with no clear missed-session offer.

What exists:

- **The J4/PF-09 evening view** (`ForgeTodayService.BuildEveningAsync`, `GET /api/forge/evening`) counts today's recorded practice
  in the programme's time zone. It counts general reviews, training answers and coaching answers, and excludes Lab work and private
  interview sessions. Everything comes from one runtime read.
- **The spoken briefing** (`core_briefing`, `VoiceBriefingService`) carries the PF-09 Forge block within its 1,200-byte cap. The
  phone in audio-only mode reaches Forge only through this path and the existing voice practice tools.
- **Planned sessions do not exist yet.** A capacity-backed day plan that says "a laptop session at 19:00" is ADR 0065, and it waits
  for D1. So JARVIS cannot yet know that a *laptop session* was missed. It can only know that *no practice has been recorded today*.

## Decision

1. **The signal is honest about what is known.** The offer appears only when all of these are true:
   - Forge is on, a programme exists, and its status is active (not before its start, not paused, not after graduation);
   - the programme-local time is at or after the **offer time** (default **18:00**; see the owner questions);
   - today's recorded practice is zero. That means the J4 counts for the current local day are all zero: reviews, training
     answers, coaching answers and the unclassified counts. They use the same privacy and Lab exclusions as the evening view.

   The wording never claims a session was missed. It says no practice has been recorded today. When ADR 0065 plans exist, a later
   revision can change the signal to "a planned session passed without practice". This ADR does not assume that.
2. **The offer is one short drill and is deterministic.** It adds a new contract record,
   `ForgeShortDrillOffer(string Kind, string Label, int Minutes)`, with exactly two kinds:
   - `recall`, when at least one general review card is **due now**: "recall of due cards", 5 minutes. "Due now" is exactly the
     rule `core_recall start` uses: the card is general (`LearningOverviewBuilder.General`: not Lab, not private) and its
     `DueAt` is at or before the instant captured for the read. A card due later today does not count, because the existing tool
     would not start it. The offer is then taken with `core_recall`, which already covers every general domain;
   - `rapid`, otherwise: "one rapid technical question", 5 minutes. It uses the existing rapid drill mode (20 to 40 second answer)
     and the existing voice practice.

   It adds no new drill type, ranking policy, scheduler change, model call or generated content. The due-now check uses the card
   data the read already loads; it does not relax recall scheduling or the privacy guards. The label is fixed text: no goal title, protected
   division name or private content.
3. **Where the offer appears (read-only):**
   - **The evening view:** `ForgeEvening` gains an optional `Offer` (null and omitted from JSON when the conditions fail). It is
     computed inside the existing single runtime read, so the cost is unchanged. The browser shows one line in the existing evening
     section, such as "No practice recorded today. A 5-minute drill: recall of due cards.". There is no button and no new action.
   - **The spoken briefing:** the Forge block (`ForgeBriefing`) gains an optional `Offer`. When the owner asks for a briefing on the
     phone or in the browser after the offer time, JARVIS can offer the drill, and the owner starts it with the existing voice tools.
     **The cap still wins.** The offer is dropped after the calendar entries and before the Forge top three are shortened. If the
     Forge block itself is dropped, the offer goes with it. When there is no offer the field is omitted, so the JSON is
     byte-identical to today's.
   - **Read cost:** the briefing does not count attempts today. It counts today's practice **only** when the programme is active
     and the local time is at or after the offer time. It uses the same projection as the evening view, so morning briefings keep
     their current read.
4. **Not intrusive:** there is no push notification, background job, timer or repeat in this ADR. The offer is visible only when the
   owner opens the evening view or asks for a briefing. A single daily push is an owner question, and if wanted it needs its own
   slice that uses the existing push, quiet hours and budget-free paths.
5. **No new state:** no write, history, entity, migration, provider call or cost. "Declined" is not stored. If the owner does not
   take the offer, nothing is recorded, and it disappears when the local day ends or once any practice is recorded.

## Checks the slices must carry

- **Projection fixtures:**
  - no offer before the offer time, at exactly the offer time with zero practice the offer appears, and after one review, one
    training answer, one coaching answer or one unclassified record there is none;
  - not-started, paused and graduated programmes have no offer;
  - `recall` when a general card is due before or exactly at the captured instant; a general card due even one tick later does
    not by itself make it `recall`. At 18:00 with only a general card due at 22:00, the offer is `rapid`, and a test cross-checks
    that a fresh `core_recall start` also finds no card. A due private interview card or Lab card never makes it `recall`; a due
    non-technical general card does;
  - the existing summary counts (due before the next local midnight) are unchanged; only the offer uses "due now";
  - practice recorded only in a private interview session, or only Lab work, still counts as no practice (the J4 exclusions);
  - local-day boundaries across daylight-saving changes, in the programme's time zone.
- **The briefing:** byte-identical JSON when there is no offer, and the drop order under the 1,200-byte cap (the offer goes before
  the Forge items are trimmed). Before the offer time no attempt read happens, tested with a counting reader.
- **The evening view and browser:** the optional field, and the browser line rendered as text. A 404 or an error keeps the existing
  calm states.

## Slices

1. Contract, projection and evening view (Core and browser), with the fixtures above.
2. The spoken-briefing offer, including the cap order and the read-cost test.

## Owner questions

1. **Offer time:** is 18:00 right? A later time, such as 20:00, fits a day when laptop practice usually happens in the evening.
2. **A single daily push:** should JARVIS also send one push at the offer time on a day with no practice (respecting quiet hours),
   or should the offer stay visible only when you look (proposed)?

## Rejected

- **Claiming a missed laptop session:** there is no planned session to have missed until ADR 0065. "No practice recorded today"
  is the honest signal.
- **A model-chosen drill:** a fixed, deterministic offer needs no provider call or budget, and it is easy to verify.
- **Storing offers or declines:** this adds history and erasure work for no benefit. The offer is recomputed when read.
