# ADR 0054: Source-linked and timestamp notes

Status: **built** (6 December 2026 status update). The design was approved and merged in #190; the implementation was merged in reviewed slices: #207, #208, #216, #253. Not deployed. Design history: **proposed, revision 3** (Engineering Lab Phase 3, V12-10). R2 answers design review E54-1 (current display permission) and E54-2 (bounds); R3 makes links plain page URLs with no quoted text.

## Context
- **The owner asked on 4 December 2026 to build every remaining area.**
- **The addendum (§16)** says the video and source viewer "supports timestamp-linked notes, permitted transcripts, pause-to-question and sketch-to-recall; **no claim to understand unavailable video content**." V12-10 asks for "source-linked video/document lesson, timestamp notes and unavailable transcript fallback tested."
- **What exists:**
  - **Sources and stored versions** (ADR 0045, ADR 0047): `LabSourceVersionRecord` holds a fetched page's extracted text (`Text`, `ContentHash`, `RetrievedAt`, licence and terms). That text is purged when the source is excluded.
  - **Lessons** (ADR 0048) are made from one stored version.
  - **Not fetched:** nothing fetches video, audio or transcripts, and no transcript store exists.
  - **Notebooks** (ADR 0043) are the owner's drawing space.

## Decision (proposed)

### 1. A note is the owner's text, anchored to a place in a source
A `LabSourceNote` has:
- an owner scope, an id, a request id (idempotent create);
- **`Text`**, the owner's own words, at most 2,000 characters;
- **an anchor, one of:**
  - **`Document`:** a source key, a version sequence, and a character range (`Start`, `Length`) within that version's stored text. It also records the version's `ContentHash`, so the anchor can be checked.
  - **`Video`:** a source key and a video URL, which must be under that source's approved root, the same rule as a fetch (ADR 0047), plus a timestamp in seconds (0 to 86,400).
- **optional links:** a notebook id (to sketch from this note), and a "question for later" flag (pause-to-question). A flagged note shows in the recall view (ADR 0053) as a question the owner wrote, never as a generated card.
- `CreatedAt`, `UpdatedAt`, a revision (edits use `expectedRevision`; a stale one is a 409), and soft deletion.

### 2. What is shown: the current source permission decides (E54-1)
- **The owner's own text is always shown.** It's theirs, and it never depends on the source.
- **Anything taken from or pointing at the source is shown only when the source's current policy allows it.** This is `SourceRegistryPolicy.Permitted(entry)`, read in the same canonical read as the notes, for the owner and the granted phone alike, through the existing actor, grant, unlocked and epoch checks. Holding the stored text, or matching its hash, proves identity, not permission.
  - **A document excerpt** needs `Excerpt` to be currently permitted (`StoreFull` is never taken as `Excerpt`), the stored version's text to be present, and its `ContentHash` to equal the note's anchor hash.
  - **A link** is the source **page URL only**, plain, with no text fragment, or for a video its URL with a numeric `t=` timestamp. It needs `Link` to be currently permitted. An **excluded** source has no operations, so it has no link either. A paused, proposed or never-fetch source is link-only. **No source text is ever placed in a URL** (a `#:~:text=` fragment would carry a quote, which `Link` alone doesn't allow). The document anchor's range and hash stay as non-text metadata for navigation inside the app, and quoted text-fragment links are deferred to a later decision under the `Excerpt` rule and its bounds (R3, review E54-1).
- **When something is withheld, the note says why,** with one fixed reason. It never claims more than is true:
  - `excerpt-not-permitted`: "This source doesn't currently allow excerpts." The text may still be stored.
  - `source-text-gone`: "The source text for this place is no longer stored." The text was purged.
  - `source-changed`: "The stored text no longer matches this note's place." The hash differs.
  - `link-not-permitted`: "This source is excluded, so no link is shown."
- **Video notes:** they always show "Transcript unavailable: JARVIS hasn't seen this video." Nothing is generated about the video, and no transcript is fetched. The timestamped link is shown only under the `Link` rule above.
- **Re-authorisation is explicit:** when the owner approves the source again (or widens its permissions), excerpts and links come back on the next read, because they are computed, not stored. A stale create, edit or replay of a note can't restore access: no note carries any permission.
- **Unchanged:** excluding a source never deletes the owner's notes. Privacy erasure deletes notes like all Lab data. Attribution and private-use labels show with any excerpt.

### 2a. Bounds on anchors, excerpts and responses (E54-2)
- **Anchors:** a document range may be at most **20,000 characters** long, otherwise a 400. It still lies inside the stored text.
- **Each rendered excerpt** shows at most **500 characters** from the start of the range. If the range is longer, it is visibly truncated ("…", with `Truncated = true` and the full range kept in the anchor for navigation). Nothing from the source is copied into the note.
- **Lists are paged:** `GET …/notes?after=<cursor>&limit=`, with a default and maximum of **50 notes** per page, stable order (document place, then timestamp, then id), and an opaque cursor on the last item.
- **Per-page budget:** at most **25,000 excerpt characters** in total. Once a page reaches the budget, its remaining notes still come with the owner's text and anchor, but without an excerpt, marked `excerpt-deferred`, and the next page starts fresh. Every eligible note is returned exactly once across pages. Permission and purge fallbacks don't count against the budget, and they can't bypass it.
- **No new cache, store or scheduler.** Excerpts are read from the existing stored version, as ADR 0047's excerpt rule already limits a stored excerpt to 2,000 characters.

### 3. Routes (owner key; phone with the Lab grant, read and create only)
- `GET /api/lab/v1/sources/{key}/notes`, ordered by document place, then by timestamp.
- `POST /api/lab/v1/sources/{key}/notes`, to create one. The anchor is validated: the range lies within the stored text; the video URL is under the root; the timestamp is in bounds.
- `PUT /api/lab/v1/notes/{id}`, to edit the text or flags with `expectedRevision`.
- `POST /api/lab/v1/notes/{id}/delete`.
- **No AI call** anywhere in this ADR.

### 4. Storage
- **`LabSourceNotes`:** a new owner-scoped table on PostgreSQL (migration; index on owner, source and anchor), and in memory under the existing boundary.
- **Caps:** at most 5,000 notes per owner and 500 per source, so the 5,001st (or a source's 501st) is refused with 409.
- **Privacy:** export includes notes; erase deletes them.

### 5. Browser and phone
- **Browser:**
  - the Lab source view lists stored versions with their notes in the margin;
  - selecting text offers "Add a note here";
  - the video form takes a URL and a time;
  - the fallback line is always visible on video notes.
- **Phone:** a read-only list per source, with "add a video note" (URL and time). Selecting text on a phone is a later slice.

## Slices
1. **Core:** `LabSourceNote` storage, its migration, the routes, the anchor checks, the purge fallback, privacy export and erase, and the caps.
2. **Browser:** the margin notes and the text selection, the video note form, and the fallback line.
3. **Phone:** the read list and the video note form.

## Required tests (fixtures; no fetch, no paid call)
- **No quote in a URL (R3):** with a note on a distinctive sentinel quote, then the source paused or its `Excerpt` removed (link and stored text kept), no owner or phone read, create or replay response contains the sentinel in any field, URL or fragment; the owner's text and the plain page link remain. Under full permission, the link is still the plain page URL. Under exclusion there is no link.
- **Permission (E54-1):** with notes created while the source is approved, then the source paused, its excerpt permission narrowed, its terms changed, marked never-fetch, or excluded:
  - owner and granted-phone reads keep the owner's text;
  - no excerpt is shown without the current `Excerpt` permission, and no link without `Link` (excluded);
  - each withheld item has its own fixed reason;
  - re-approval brings them back;
  - no fetch or provider call happens.
- **Bounds (E54-2):**
  - a 20,001-character range is a 400;
  - a long stored text anchored by 500 overlapping notes keeps each excerpt at 500 characters (truncated and marked) and each page within 50 notes and 25,000 excerpt characters;
  - paging returns every note exactly once in stable order;
  - excerpt-deferred notes still carry the owner's text.
- **Anchors:** a range outside the text is a 400; a video URL outside the source root is a 400; a timestamp out of range is a 400.
- **Video:** a note always carries the "Transcript unavailable" line, and no transcript field exists.
- **Purge and exclusion:** excluding the source keeps the note's own text and shows `excerpt-not-permitted` and `link-not-permitted` (permission is checked first); a source whose text was purged but which is permitted again shows `source-text-gone`; the note's stored row holds no source text at any time.
- **Edits:** a stale `expectedRevision` is a 409; create is idempotent per request id; delete is idempotent.
- **Caps:** the per-owner and per-source caps.
- **Privacy:** notes are in export and gone after erase; PostgreSQL round trip.
- **Scope:** a phone without the Lab grant, or locked, is refused (the existing `LabDevice` policy).

## Consequences
- **Notes stay the owner's own words, tied to exact places.** The app never pretends to have watched a video or kept a source it no longer holds.
- **Transcripts can be added later** under the source rules, without changing the note model.
