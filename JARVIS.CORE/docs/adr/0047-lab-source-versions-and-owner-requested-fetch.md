# ADR 0047: Lab source versions and owner-requested fetch

Status: implemented on its proposed defaults (Engineering Lab Phase 2). Date: 2 December 2026. Built in #112 to #115, with the stored pages views in #127 and #130 and the fetch summary in #134. **The owner hasn't answered the two questions at the end; the proposed defaults were built and stand unless the owner says otherwise.** Real fetching is off by default, and nothing is deployed.

## Context
These pieces are merged:
- the bounded fetcher and the ingestion pipeline (#92–#95, #101);
- the stored source registry with owner controls (#104–#107, #109).

Nothing joins them yet. The pipeline has no caller, and nothing stores what it fetches. Supplement §2 names `SourceVersion` as new Phase 2 storage gated by §4, and §4 lists the remaining controls:
- hash and deduplicate;
- quarantine, and a failed source never blocks cached practice (V12-07);
- no private content in fetch requests;
- no AI call in the deterministic steps.

ADR 0045 requires the fetch to run outside any transaction, with a fence that re-checks the registry before anything is stored.

The first real fetch (V12-06) is one SRE-book chapter, run with the owner's approval.

## Decision

**Scope of this step: owner-requested, one page at a time.** There's no crawler, no link following, no schedule and no AI call. A scheduled refresh is a later decision.

**Records (new; additive migration):**
- **`LabSourceVersion`**, keyed `(OwnerScope, SourceKey, Sequence)`. `Sequence` is its own per-source counter, `NextVersionSequence`, a new column on `LabSource`, taken under the source's revision fence. Its fields:
  - `Url`: the final address, at most 2,048 characters (a longer final address is refused and nothing is stored); and `UrlHash`;
  - `ContentHash`: always the hash of the **full** normalised extracted text (`ExtractedText.ContentHash`), whatever is stored;
  - `Title`;
  - `StoredMode` (`Full` or `Excerpt`), `Text` (nullable) and `TextBytes` (the UTF-8 byte length of the stored text);
  - `RetrievedAt`;
  - `TermsSequence` (the terms check in force), `Licence` and `PrivateUseOnly`;
  - `Status`: `Stored`, `Quarantined` or `Purged`; plus `QuarantineReason` and `TextPurgedAt`.

  Rows are append-only **except** for purging text: excluding a source sets `Text = null`, `TextBytes = 0`, `Status = Purged` and `TextPurgedAt` on its versions.
- **`LabIngestionRequest`**, keyed `(OwnerScope, RequestId)`, content-free. Its fields: `SourceKey`, `RequestedUrl`, `State` (`Started`, `Stored`, `Unchanged`, `Quarantined`, `Refused` or `Discarded`), the reason and the times.

**Replay rules for a request id:**

| What arrives | Result |
|---|---|
| The same id with the same `(SourceKey, RequestedUrl)`, finished | The recorded outcome is returned. It never fetches again. |
| The same id with the same target, still `Started` (in flight, or orphaned by a crash) | 409 "still in progress or interrupted". It never fetches again and is never retried automatically. The owner sends a new request id. |
| The same id with a different `(SourceKey, RequestedUrl)` | 409 |

**What may be stored follows the registry's permitted operations:**

| Permitted for the source | Storage mode |
|---|---|
| `StoreFull` | `Full`: the extracted text |
| `Excerpt` but not `StoreFull` | `Excerpt`: the first 2,000 characters. This is policy, not truncation, and is never quarantined for it. |
| neither (for example `Link` plus `DeriveExercise` only) | **Not fetched.** The request step refuses it itself. It doesn't rely on the pipeline's `MayFetch`, which would allow it. |

**Authority:** the request route needs **browser owner step-up** with a new scope, `lab.ingestion.fetch`, on top of `CoreOwner` and the data epoch. It causes outbound network use and storage.

**Flow of one request:**
1. **Before** is one short transaction. It fails fast, with **nothing written and no network I/O**, when:
   - `Lab:Ingestion:Enabled` is false (503);
   - the address is invalid or outside the source's root (400);
   - the source is missing (404);
   - the source isn't `Approved`, is `NeverFetch`, or permits neither `StoreFull` nor `Excerpt` (409);
   - a bound is already reached (409);
   - a replay rule above applies.

   Otherwise it records the request as `Started`, with the snapshotted **storage mode**, the terms sequence and the privacy epoch. It commits before any network I/O.
2. **Fetch.** `IngestionPipeline.IngestAsync` runs outside any transaction.
3. **After (the fence)** is a second transaction, with two distinct outcomes:
   - **Erasure or a privacy-epoch change:** the result is discarded and **nothing at all is written**, neither a version nor a request update. The owner gets the usual erasure-boundary refusal. Pre-erasure state never crosses the boundary.
   - **A same-epoch source change:** if the source isn't `Approved`, its terms sequence changed, `NeverFetch` was set, or the storage mode narrowed (for example `Full` to `Excerpt`), then no version is written and the request becomes `Discarded` with its reason.

   The bounds are checked again here.
4. **Deduplicate.** No new version is written, and the request becomes `Unchanged`, only when the newest version for `(OwnerScope, SourceKey, UrlHash)` meets all of these:
   - `Status == Stored`;
   - it has text;
   - it has the same `ContentHash`;
   - it has the same `StoredMode`.

   Quarantined and purged versions never count. So a re-fetch after an exclusion and restore, or after widening from `Excerpt` to `StoreFull`, stores fresh text.
5. **Store or quarantine.**
   - A normal page is `Stored`.
   - A page whose **extractor** truncated it (`ExtractedText.Truncated`), whose text is empty, or whose title fails its bound is `Quarantined` with its reason and **no text**.
   - Fetch, robots and root refusals set the request to `Refused` and write no version.

**The owner's address only.** The address comes from the owner's request, and it must sit under the source's root. Nothing from notebooks, sessions or any private record is ever put into a fetch request.

**Real network use is off by default:**
- `Lab:Ingestion:Enabled` is an operator **configuration** switch, false by default. It's deliberately not a browser-writable setting, so a browser session alone can never turn outbound fetching on.
- CI and local tests always use the fixture resolver and transport.
- **Turning it on is the owner's configuration change**, made for the V12-06 run.

**Bounds** (checked in step 1 and again in step 3; refused with 409 and nothing written):
- at most 2,000 versions per source;
- at most 200 MB of stored text per owner, measured as the SQL sum of `TextBytes` (UTF-8 bytes), without loading any text;
- at most 10,000 request records. Only requests that pass step 1's checks create a record.

**Privacy:**
- **Export:** the data export carries **content-free manifests** of versions (every field except `Text`) and the request records. The stored text is public third-party material, and inlining up to 200 MB would risk the single-document export.
- **Erasure:** whole-Core erasure deletes both tables in full.
- **Counts:** the privacy summary counts versions.
- **Exclusion:** excluding a source purges its stored text, as above, and keeps the hashes and metadata.

**Not here, left to later slices:**
- scheduled refresh;
- `Retry-After` from page answers;
- PDF;
- turning stored text into lessons or questions (needs AI and the budget rules of ADR 0044);
- showing stored versions on the phone.

## Consequences
- After this step and one owner configuration change, the owner can fetch one approved page from the browser (with step-up) and see it stored with its provenance. That completes V12-06 without any AI call.
- A pause, exclusion, terms change, narrowing or erasure during a fetch always wins, and nothing from that fetch is kept.
- A failed or quarantined fetch never affects existing practice content, because nothing reads these tables yet.
- Rollback means dropping two new tables and one column.

## Questions for the owner
1. **Excluding a source deletes its stored text.** The default proposed is yes, and the reviewer agrees.
2. **Fetching only when you ask, one page at a time, with no automatic schedule for now.** The default proposed is yes.
