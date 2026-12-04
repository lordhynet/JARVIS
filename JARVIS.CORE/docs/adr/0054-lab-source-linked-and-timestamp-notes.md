# ADR 0054: Source-linked and timestamp notes

Status: **proposed** (Engineering Lab Phase 3, V12-10). Not built. Each implementation slice needs its own exact-source review.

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

### 2. What is shown, and the honest fallback
- **Document note:**
  - It shows the anchored excerpt, read live from the stored version's text at the range, with a "go to this place" link.
  - If the version's text was purged (source excluded) or the hash no longer matches, the note keeps the owner's own text and shows **"The source text for this place is no longer stored."** No excerpt is copied into the note.
- **Video note:**
  - It shows the link with the timestamp (`t=` for a site that supports it), and always the line **"Transcript unavailable: JARVIS hasn't seen this video."**
  - Nothing is generated or summarised about the video, and no transcript is fetched.
  - A permitted transcript source is a later ADR, under the source rules (ADR 0045, ADR 0047).
- **Excluding a source never deletes the owner's notes.** Their excerpts just stop showing. Privacy erasure deletes notes like all Lab data.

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
- **Anchors:** a range outside the text is a 400; a video URL outside the source root is a 400; a timestamp out of range is a 400.
- **Video:** a note always carries the "Transcript unavailable" line, and no transcript field exists.
- **Purge:** excluding the source keeps the note's own text, drops the excerpt, and shows the "no longer stored" line; the note's stored row holds no source text at any time.
- **Edits:** a stale `expectedRevision` is a 409; create is idempotent per request id; delete is idempotent.
- **Caps:** the per-owner and per-source caps.
- **Privacy:** notes are in export and gone after erase; PostgreSQL round trip.
- **Scope:** a phone without the Lab grant, or locked, is refused (the existing `LabDevice` policy).

## Consequences
- **Notes stay the owner's own words, tied to exact places.** The app never pretends to have watched a video or kept a source it no longer holds.
- **Transcripts can be added later** under the source rules, without changing the note model.
