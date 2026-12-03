# ADR 0050: AI notes on a notebook, and select-and-ask

Status: **proposed** (Engineering Lab Phase 2, V12-02 and V12-03). Date: 3 December 2026. **Needs design review and the owner's answers below before any code.** Nothing in this record is built.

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
  - every selected stroke exists on the owner layer at that revision;
  - the switch `Lab:Ask:Enabled` (off by default);
  - the bounds (§5);
  - then the reservation through the shared path.

### 2. What the model receives (owner question 1)
A model can't usefully read raw pen coordinates. There are two choices:
- **(a) An image of the selection (recommended).** The phone renders the selected strokes to a small PNG (at most 1024 × 1024 pixels, 1 MB) and sends it with the request. Core checks the image's size and type, never stores it, and sends it with the question and a fixed instruction to a route that supports images. This needs a new **image input** capability in the shared reasoning path, reviewed like any route: rate card, data class, allowed providers. That is a separate, reviewed change before this one.
- **(b) Text only.** The owner's typed question plus a plain description of the selection (counts, size, how many strokes). The model can't see the drawing, so its answers are general. No new capability is needed, but it's of little use for diagrams.

Either way, the model gets nothing from other notebooks, conversations or memory, and no tools.

### 3. The answer becomes an AI note: an overlay, never ink
- **The reply is a short note** (at most 1,000 characters, plain text, with the same plain-text rule as ADR 0048 §4), optionally anchored to the selection's bounding box.
- **It is stored as one row** in a new table, `LabNotebookOverlays`:
  - owner, notebook id, incarnation, overlay id, request id;
  - `proposedAgainstRevision`, the anchor box, the note text;
  - status `Proposed`, `Accepted`, `Rejected` or `Stale`, and its own revision.

  It is **not** written into the canvas string, so owner ink and AI notes never share a stroke list.
- **A note proposed against revision R becomes `Stale` when R is no longer current.** That happens when the owner keeps drawing, when the phone loads the notebook, and when the owner tries to accept it. A stale note is shown greyed with "your drawing changed since this was written". It can't be accepted, and is never merged or moved.
- **Accept and reject are owner mutations with receipts,** under the same fences as a notebook save, each advancing the note's revision:
  - an accepted note stays visible as an AI layer, labelled "AI note, not verified";
  - a rejected note's text is deleted and only a content-free row stays;
  - **undo** returns an accepted or rejected note to `Proposed` once, if it isn't stale.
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
- **(a) The Lab-sources PIN for each ask (recommended).** The same PIN as ADR 0046, one challenge per request.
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
  - stale on a newer revision and refused on accept;
  - accept, reject and undo with receipts and revisions;
  - a rejected note's text gone.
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
1. **What the model sees:** (a) an image of the selected strokes (recommended; needs an image-capable route reviewed first), or (b) text only (no new route, but the model can't see your drawing)?
2. **Spending from the phone:** (a) the Lab-sources PIN for each ask (recommended), (b) the Lab grant alone, or (c) the browser only for now?
3. **Rejected notes:** delete their text and keep only a content-free record (proposed), or delete the row entirely?
4. **Limits:** 20 open notes and 200 in all per notebook. Are those right?
