# ADR 0050: AI notes on a notebook, and select-and-ask

Status: **accepted** (Engineering Lab Phase 2, V12-02 and V12-03). Proposed and design-reviewed on 3 December 2026 (PR #164); the owner answered the four questions below on 3 December 2026. **Not built yet.** Each implementation slice still needs its own reviewed pull request, and the image capability (§2a) comes first.

## Context
- The owner chose this next on 3 December 2026.
- **Notebooks today (ADR 0043, slice 4):** one current canvas per notebook (`LabNotebook.Canvas`, at most 2,000,000 characters), saved whole against the notebook's revision and incarnation, under the device, epoch and deletion fences. The phone draws strokes with immutable IDs, each on a layer (`InkLayer`). Only the owner layer can be drawn, undone or erased. There are no AI calls on the canvas.
- **The Phase 0 supplement fixes the rules:**
  - an AI overlay is a **separate layer**, keyed by the notebook incarnation, and **owner ink and AI overlays are never stored in one stroke list** (§2);
  - an overlay records the revision it was proposed against; **a stale overlay is marked and never merged**; accept, reject and undo are owner mutations with receipts (V12-02);
  - select-and-ask is bound to a revision, and **no AI call happens per stroke** (V12-03);
  - an overlay produced after a delete or erasure is dropped, never resurrected (C5).
- **Spend** goes through ADR 0044: the shared paid path, one worst-case reservation per request, no Lab budget or sub-cap. ADR 0048 added `DoNotCacheResult`, so a raw reply isn't kept by the shared path.

## Decision (proposed)

### 1. Select-and-ask: one explicit request, never per stroke
- **The owner selects part of a notebook** (a lasso or a box over strokes), types or says a short question ("Is this the right shape for the write path?"), and taps **Ask**. That is one request.
- **Nothing is sent while drawing, selecting or saving.** The only path to a model is this explicit request. A test asserts no request is made by any number of strokes, saves or syncs.
- **The request carries:** the notebook id, its incarnation, the revision the owner is looking at, the selected stroke IDs (owner layer only, at most 500), the question (at most 500 characters), and a fresh request id.
- **Core decides and records it in one transaction,** as ADR 0048 does:
  - the device's Lab grant, its unlocked report, and the epoch;
  - the notebook exists, isn't deleted, and has this incarnation;
  - the revision is the current one, or the request is refused as stale;
  - every selected stroke exists on the owner layer at that revision, read through the canvas inspection contract (§1a);
  - the switch `Lab:Ask:Enabled` (off by default);
  - the bounds (§5);
  - then the reservation through the shared path.

### 1a. Canvas inspection contract (ADR50-2)
Core stores the canvas verbatim and never interprets it, and that stays true for saves. Asking needs one **read-only** check, so this record defines the canvas format both sides share.
- **The format is the phone's v1 snapshot**, `{"v":1,"strokes":[{"id","layer",…}],"removed":[…]}`, written down as a contract in `Jarvis.Contracts` and pinned by `check-mobile-contracts.ps1` against `InkSync.kt`.
- **Core's inspector only extracts visible owner stroke IDs:** strokes with `layer` 0 (owner) whose ID isn't in `removed`. It never rewrites, normalises or validates the canvas on save.
- **Refusals:**
  - an ask on a canvas that is empty (`{}`), has no strokes, or isn't JSON gets 409 ("nothing to ask about");
  - an unknown `v` gets 409 ("this notebook was saved by a newer app"), never a guess;
  - a selected ID that isn't a visible owner stroke gets 400.
- **Tests on both sides** use the same fixture snapshots: Kotlin writes them, and Core reads them.

### 2. What the model receives (owner question 1)
A model can't usefully read raw pen coordinates. There are two choices:
- **(a) An image of the selection (recommended).** The phone renders the selected strokes to a small PNG (at most 1024 × 1024 pixels, 1 MB) and sends it with the request. Core checks the image's size and type, never stores it, and sends it with the question and a fixed instruction to a route that supports images. This needs a new **image input** capability in the shared reasoning path, reviewed like any route: rate card, data class, allowed providers. That is a separate, reviewed change before this one.
- **(b) Text only.** The owner's typed question plus a plain description of the selection (counts, size, how many strokes). The model can't see the drawing, so its answers are general. No new capability is needed, but it's of little use for diagrams.

Either way, the model gets nothing from other notebooks, conversations or memory, and no tools.

**Personal data (ADR50-4).** A notebook and its question are the owner's private data, unlike ADR 0048's public pages, so:
- the request is `ReasoningDataClass.Personal`, allowed only on providers the route lists for personal data, under the existing cloud-processing consent;
- `DoNotCacheResult` is true;
- under 2(a), the PNG and the raw reply are never written to `ProviderResults`, logs, the request row or disk, on success, failure or discard. Only the parsed note is stored, and only in §3's case.

### 3. The answer becomes an AI note: an overlay, never ink
- **The reply is a short note** (at most 1,000 characters, plain text, with the same plain-text rule as ADR 0048 §4), optionally anchored to the selection's bounding box.
- **It is stored as one row** in a new table, `LabNotebookOverlays`:
  - owner, notebook id, incarnation, overlay id, request id;
  - `proposedAgainstRevision`, the anchor box, the note text;
  - status `Proposed`, `Accepted`, `Rejected` or `Stale`, and its own revision.

  It is **not** written into the canvas string, so owner ink and AI notes never share a stroke list.
- **The reply must arrive against the same revision (ADR50-3).** When the reply comes back, Core re-checks, in the storing transaction, that the notebook's revision is still the one asked about. If the owner saved a newer revision during the call, the reply is **discarded**: no text is stored, and the request is recorded as `Discarded` (as ADR 0048 §7). It is never stored as a note that could never be accepted.
- **Only a `Proposed` note goes stale.** A `Proposed` note becomes `Stale` once the notebook's revision is past its `proposedAgainstRevision`. Core marks it so when the notebook is next saved or loaded, and refuses an accept with 409. A stale note is shown greyed with "your drawing changed since this was written". It can't be accepted, and is never merged or moved. **An `Accepted` note stays accepted** when the owner keeps drawing.
- **Note decisions never change the notebook's revision.** Accept, reject and undo advance only the note's own revision, each with its own receipt, under the same device, epoch and deletion fences as a notebook save. Deciding one note never stales its siblings.
  - **Accept** (`Proposed` to `Accepted`, only while not stale): the note stays visible as an AI layer, labelled "AI note, not verified".
  - **Reject** (`Proposed` or `Accepted` to `Rejected`) **is final (ADR50-1):** the note's text is deleted at once and can't be undone.
  - **Undo** applies only to an accepted note. It returns it to `Proposed`, once, and only while the notebook's revision still equals its `proposedAgainstRevision`.
- **Deleting the notebook** deletes its notes. Erasure removes them. A reply that arrives after a delete, an erasure or an incarnation change is dropped, never resurrected (C5).

### 4. The request record
A content-free `LabAskRequests` row, as for ADR 0048 requests. It records the target (notebook, incarnation, revision), the state, `Paid`, the reservation id, the model route and a reason.
- **Replay** returns the recorded outcome.
- **Conflict (409):** the same id with another target, or still in progress, or an unknown outcome.
- **An uncertain provider outcome stays dispatched** until reconciliation, exactly as fixed in #159.

### 5. Bounds, refused before any spend
| Bound | Limit |
|---|---|
| Notes per notebook (any status) | 200 |
| Proposed notes per notebook | 20 |
| Ask request rows per owner | 10,000 |
| Selected strokes per request | 500 |
| Question length | 500 characters |

### 6. Spend from the phone (owner question 2)
Asking spends money, and today a Lab grant lets the phone read and write notebooks but spend nothing. The choices:
- **(a) The Lab PIN for each ask (recommended).** The same PIN the owner set for ADR 0046, with its own challenge (ADR50-4):
  - a distinct scope, `lab.ask`, never satisfied by a `lab.sources.manage` challenge, nor the reverse;
  - a target bound to the exact ask: the notebook id, incarnation and revision, the SHA-256 of the sorted stroke IDs, the question, and, under 2(a), the PNG's SHA-256. A challenge for one ask can't approve another;
  - one PIN, one lockout: disabling the PIN or a lockout stops both source approvals and asks. The browser's PIN text is renamed from "Phone approvals PIN" for sources to cover both.
- **(b) The Lab grant alone,** with the global budget and pause as the only limits.
- **(c) Browser only** for now: the phone can't ask.

### 7. Showing it (Android)
- A select tool and an Ask button.
- Notes drawn as an AI layer over the ink, labelled.
- Accept, reject and undo on a note.
- Stale notes greyed.

The owner layer stays the only one the pen can draw or erase.

## Required tests (all on fixtures; no paid call)
- **No call per stroke:** any number of strokes, saves, syncs and selections makes no reasoning request.
- **Each refusal before spend:** grant, lock, epoch, notebook deleted or changed incarnation, stale revision, a stroke not on the owner layer or not present, the switch, each bound.
- **Replay, conflict, and uncertain outcomes,** through the real paid path with a fixture provider.
- **Overlays:**
  - never written into the canvas;
  - a `Proposed` note goes stale on a newer revision and is refused on accept; an `Accepted` note stays accepted;
  - accept, reject and undo with receipts; they advance only the note's revision, never the notebook's, and deciding one note doesn't stale another;
  - reject is final: the text is gone, and undo of a rejected note is refused;
  - undo of an accepted note works once, and is refused after the notebook's revision moves on;
  - a reply arriving after a save moved the revision on is discarded: no text, request `Discarded`.
- **Canvas inspection contract:** shared fixture snapshots; visible owner strokes only (removed and non-owner strokes refused); `{}`, no strokes, non-JSON and unknown `v` refused; saves still stored verbatim.
- **Personal data:** `Personal` data class; nothing cached; under 2(a) neither the PNG nor the raw reply is in `ProviderResults`, logs, the request row or files, on success, failure or discard.
- **PIN (under 6(a)):** a `lab.sources.manage` challenge can't approve an ask, nor the reverse; a challenge for one ask can't approve another with a different selection, question or image; one lockout stops both.
- **Delete, erasure and an incarnation change during the call:** nothing is written, and nothing is resurrected afterwards.
- **Export and erasure;** PostgreSQL round trip and migration.
- **With option 2(a):** image size and type limits, the image never stored, and the route's image capability required.

## Not in this step
- AI that draws strokes, or edits or moves owner ink.
- Notes without a request. No suggestions appear unasked.
- Typed-graph extraction from a drawing (the supplement's `EngineeringGraph`).
- Ink replay history (supplement §2a).
- Asking from the browser, which has no canvas today.

## Consequences
- The first AI use on the canvas. It's explicit and per request, behind a switch, the budget and (proposed) the PIN, and it never touches owner ink.
- Two new tables (overlays and ask requests), all additive.
- With 2(a), a reviewed image capability in the shared reasoning path comes first.

## Questions for the owner
**Answered on 3 December 2026.**
1. **(a) An image of the selection.** Before any ask slice, a separate reviewed change adds image input to the shared reasoning path: the rate card, the data class, the allowed providers, size and type limits, and the PNG never stored or cached.
2. **(b) The Lab grant alone.** An ask from the phone needs the device's Lab grant and unlocked report, the epoch, the switch and the global budget and pause; no PIN. §6(a) and its PIN tests don't apply. The browser asks under the owner policy, as for other owner actions.
3. **Delete the row entirely.** Rejecting a note deletes its row in the same transaction. A content-free receipt (note id, the decision, the time) is kept only so a replayed reject returns the same outcome; it holds no text and doesn't count towards the bounds.
4. **Yes:** at most 20 proposed notes and 200 notes in all per notebook.

1. **What the model sees:** (a) an image of the selected strokes (recommended; needs an image-capable route reviewed first), or (b) text only (no new route, but the model can't see your drawing)?
2. **Spending from the phone:** (a) the Lab-sources PIN for each ask (recommended), (b) the Lab grant alone, or (c) the browser only for now?
3. **Rejected notes:** rejecting is final either way. Should a rejected note keep a content-free record (proposed, so the count and the receipt stay), or be deleted entirely?
4. **Limits:** 20 open notes and 200 in all per notebook. Are those right?
