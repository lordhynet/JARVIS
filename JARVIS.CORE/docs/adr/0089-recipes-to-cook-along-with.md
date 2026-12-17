# ADR 0089: recipes to cook along with (requirement §13)

Status: **proposed** (17 December 2026). Design only. Requirement §13 asks for "Cooking/baking guidance" and says to "avoid unsafe
unattended cooking/heating automation". ADR 0086 left this to its own design. Each slice needs its own exact-source review.

## Context

- JARVIS can already talk about cooking, and timers (ADR 0072) cover the waiting. What is missing is a recipe that stays put: the steps
  are in the conversation, so the owner loses their place when it ends, and has to ask for the recipe again next time.
- Hands are busy or dirty while cooking, so moving to the next step has to work by voice.
- Household routines (ADR 0086) already settled how to store the owner's own steps, page them into the voice limit of 6,000 bytes, and
  ask for consent before voice reads them. A recipe isn't a routine, though: it has ingredients and waiting times, it has no weekday or
  reminder, and it needs a place in the steps rather than ticks.

## Decision (proposed)

1. **A recipe is the owner's own text.** A title, how much it makes, 1 to 40 ingredient lines, and 1 to 30 ordered steps. A step may
   have a waiting time in whole minutes. JARVIS never invents, completes or corrects a saved recipe.

2. **Limits:** 100 recipes; 80 characters for a title and for how much it makes, 120 for an ingredient, 400 for a step; a waiting time
   from 1 minute to 24 hours, which is the timer's limit. Plain text without control characters. An ingredient is one line of text, so
   amounts are read out as written and never scaled.

3. **Cooking keeps one place.** Starting a recipe stores the current step and the time. The owner can move to any step, finish or stop.
   - Only one recipe is being cooked at a time. The check counts every recipe of the owner's, whether or not voice may read it. Starting
     another one is refused. The browser names the open one; voice never does (§7).
   - Each start has its own cooking id. A start, a move, a finish and an edit each raise the recipe's revision and the owner's recipe
     change number (§7).
   - The place is kept for 12 hours after the last real move, then reads as not cooking. A repeat that changes nothing doesn't extend it.
   - A browser change carries the revision it was made from. An older one is refused with 409 and the page shows the current place, so a
     late or repeated browser request can't move a place that has moved since.
   - Editing the steps ends the cooking, because the place is a step number.
   - There is no history, rating or streak.

4. **It never acts.** A recipe has no link to Home Assistant, device commands or agent workflows, and no field that could hold one. "Heat
   the oven to 200°C" is only text for the owner.

5. **Timers stay separate.** A step shows its waiting time. The browser offers a button that sets an ordinary timer through the existing
   route, and voice uses the existing `core_timer` tool after the owner says yes. A timer never starts by itself and never moves to the
   next step. The recipe code doesn't call the timer service. The button always uses the fixed label "Cooking timer", because voice can
   read out and announce timers, and a label with the recipe's words would get round the consent in §7.

6. **Food safety is fixed text, not advice from a model.**
   - The recipe panel shows a short authored list: cooking meat through, keeping raw and cooked food apart, cooling and reheating
     leftovers, and not leaving heat unattended. Each line names its own source, with the date it was checked: the UK Food Standards
     Agency for the food lines, and the London Fire Brigade for unattended cooking, which the Agency's pages read on 17 December 2026
     don't cover.
   - The wording and any temperature are checked against those sources in the slice that adds them, and reviewed there. The sources are
     the Agency's pages on [cooking](https://www.gov.uk/government/publications/cooking-your-food/cooking-your-food),
     [cross-contamination](https://www.gov.uk/government/publications/why-avoiding-cross-contamination-is-important/why-avoiding-cross-contamination-is-important)
     and [chilling](https://www.gov.uk/government/publications/how-to-chill-freeze-and-defrost-food-safely/how-to-chill-freeze-and-defrost-food-safely),
     and the Brigade's page on [cooking](https://www.london-fire.gov.uk/safety/the-home/cooking).
   - The voice tool returns the lines on request. Its description tells the model not to say that food is cooked or safe from a
     description, and to give those lines instead.
   - JARVIS doesn't detect allergens, and the panel says so. This guidance in a tool description lowers the risk of a wrong answer, but
     can't guarantee what a model says.

7. **Voice needs consent for each recipe,** off by default, as with routines. One tool, `core_recipe`:

   | Action | What it does | Changes anything? |
   |---|---|---|
   | `list` | Allowed recipes, with titles and which one is being cooked | No |
   | `ingredients` | Ingredient lines from a given line | No |
   | `step` | One step with its number, the total and any waiting time | No |
   | `safety` | The fixed lines | No |
   | `start` | Starts cooking a named recipe at step 1 | Yes |
   | `go` | Moves to a given step, forwards or back, of the recipe being cooked | Yes |
   | `finish` | Ends the cooking of a named recipe | Yes |

   - Every action needs live, unlocked audio. `start`, `go` and `finish` also need the latest captured, unrestricted speech, like the
     other voice writes.
   - Every result is measured on the real serialized bytes, as ADR 0086 §6 does, with whole lines per page and the next line to ask for.
   - A recipe without consent is neither listed nor counted, and asking for it gives the same answer as an unknown id.
   - Consent is read in the same transaction as the answer, for results, refusals and repeats alike. Turning it off takes effect on the
     next call, even while that recipe is being cooked. It can't take back what voice has already said.
   - When another recipe is open, voice gets one fixed refusal: "Another recipe is open. Finish it in the browser first." The text is the
     same whether or not voice may read the open one, and holds no title, id, step, time or count. It does reveal that some recipe is
     open. Nothing is stopped and no consent is given to make the start succeed.

   **One spoken request makes one change, to the recipe as it was when the owner spoke.** A step number alone doesn't prevent a replay,
   so Core checks all of this in the one transaction that makes the change:

   1. **Already used?** Core keeps the last voice request used for a recipe change in each session: the utterance id, action, recipe id,
      step, cooking id and resulting revision. The same utterance with the same arguments is a repeat. It writes nothing, extends nothing
      and answers "already done" with the place as it is now. The same utterance with any other argument is refused with 409.
   2. **Still the latest?** Any other utterance must be at most 90 seconds old and the latest one captured in its session. Today only
      the voice connection checks "latest". Here the stored captured turns are checked as well, inside the transaction, so an older
      request is refused even though Core keeps only one used request.
   3. **Has anything changed since it was said?** Core keeps one recipe change number for the owner. Every saved recipe change adds one
      to it in the same transaction: a create, an edit, a consent change, a delete, a start, a move or a finish, from the browser or by
      voice. When Core captures an utterance, the same transaction stores the number as it is then on the captured turn. A voice change
      is refused with 409, and nothing is written, unless the turn's number equals the current one. A turn without a number is refused
      too. The owner hears that a recipe changed, and says it again if they still want it.
   4. **Does it fit?** `go` and `finish` need that recipe to be the one being cooked, so neither can bring back a finished or lapsed
      cooking. `start` on the recipe already being cooked changes nothing.

   Then the change and the used request are saved together. A new request may move backwards. A new request for the step already shown is
   recorded as used, but changes neither the revision nor the 12 hours.

   The used request is kept with the session's other voice state, not in a new table, and goes when the session does. It holds ids and
   numbers only.

   **No clock decides the order.** Captures and recipe changes are both saved through Core's one serialized transaction, so the change
   number puts them in order even if the clock jumps back or two hosts disagree. Time decides only the 90 seconds and the 12 hours. The
   number never goes down or starts again while a captured turn exists; full erasure removes it together with the turns. Core attaches it
   by itself: the model never sees or sends it, and the owner doesn't have to list anything first. Because there is one number for all
   recipes, an edit to another recipe between speaking and the change also causes a refusal. That is rare, safe, and tells voice nothing
   about which recipe changed. A lapse after 12 hours isn't a saved change; check 4 covers it.

8. **Storage: its own small table, `Recipes`, added by a migration,** for the reasons in ADR 0086 §7. One row per recipe, through the
   existing `ICoreTransaction`. The same rules apply: revisions, request ids for replay, ids kept after deletion until full erasure so an
   old request can't bring a recipe back, and reads that load only live rows and the row asked for. It is in the owner export, full
   erasure and the retention catalogue. There is no model call or cost.

   Recipes don't share the routines table. That would mix two rule sets in one row type, and a build that knows only routines would read
   recipes as broken routines.

## Rollback

As ADR 0086: an earlier build refuses to start against a database with a migration it doesn't know, so going back means a newer build.
`Down` refuses while the table has a row. The deploy rehearsal must show the previous image refusing a restored copy, and the recipe and
the cooking place unchanged afterwards.

## Checks the slices must carry

- Each limit at and just past its boundary, replay, a reused id with other input, a stale revision, and a deleted recipe that stays
  deleted after 100 newer deletions and a restart, on memory and PostgreSQL.
- Cooking: a second recipe is refused while one is open; two requests to start different recipes at once leave one open; the place
  survives a restart and lapses after 12 hours; an edit to the steps ends it, and a new title doesn't.
- Voice changes, through the real tool dispatch, on memory and PostgreSQL:
  - `go` to 2, the browser moves to 3, then the old `go` to 2 again: the place stays at 3.
  - A recipe edited after the owner spoke: the old `go` is refused.
  - A first, delayed `go`: the owner asks for step 2, the browser moves to 3, and only then does the `go` run. It is refused when time runs
    forward, when the clock was set back for the browser's move and then put right, when both times are equal, and when the move came from
    a second host whose clock is behind. Asking again for step 2 then works.
  - Every kind of saved recipe change raises the number, a refused or repeated one doesn't, and the number survives a restart.
  - `finish`, a new start of the same recipe, then the old `finish` again: the new cooking stays open.
  - One utterance with a changed step, recipe or action is refused. An identical repeat changes nothing and doesn't extend the 12 hours.
  - A new request moves backwards. `go` and `finish` after a finish or after 12 hours don't bring the cooking back.
  - The same after a restart and a reconnect. A change is also refused after an erasure, after the audio has moved or ended, and without
    fresh speech. Of two concurrent changes from one utterance, only one is made.
- A browser change from an older revision is refused and changes nothing.
- Voice size through the real tool: the longest recipes, in ASCII and in the characters that escape to the most bytes. Each page is at
  most 6,000 bytes, and following the pages gives every line exactly once.
- Consent: a recipe without it is absent from every action and every count, including when it is the one being cooked. With an open
  recipe A that voice may not read and an allowed recipe B, starting B by voice is refused, A stays open, and the serialized results,
  errors and repeats hold none of A's title, id, ingredients, step, times or counts. The same when consent is turned off while A is being
  cooked, and after a restart. The browser names A.
- The timer button sends the fixed label, never the recipe's words.
- Browser, at both sizes: an older list never brings back a deleted recipe, and text typed during a save is never lost (E386-1, E386-2).
- A timer is set only by the button or a spoken yes, and cooking state never creates one.
- The old-build, `Down`, export, erasure and retention tests of ADR 0086.
- An architecture test: the recipe code has no reference to device commands, Home Assistant, workflows or timers.

## Slices

1. The table and migration, owner routes, cooking state, export, erasure and retention.
2. The browser panel, with the safety lines and the timer button.
3. The voice tool.

## Owner questions

1. **Asking for a recipe:** should "save that recipe" turn the conversation into a saved draft? That would be a paid model call with its
   own consent, so it isn't in these slices.
2. **Amounts:** is reading amounts as written enough, or do you want "double it"? Scaling needs amounts and units as separate fields.

## Rejected

- **A routine with ingredients:** routines have weekdays and reminders, and ticks don't hold a place in the steps.
- **Moving to the next step when a timer ends:** the food may not be ready, and it makes the sequence run without the owner.
- **Importing recipes from web pages:** it needs the source rules of ADR 0047 and raises copyright questions. Pasting text works today.
- **Letting a model judge whether food is done:** it can't see, smell or measure it.
