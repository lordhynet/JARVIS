# ADR 0047: Lab source versions and owner-requested fetch

Status: proposed (Engineering Lab Phase 2). Date: 2 December 2026.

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
- **`LabSourceVersion`**, keyed `(OwnerScope, SourceKey, Sequence)`, append-only. Its fields:
  - `Url` (the final address) and `UrlHash`;
  - `ContentHash` (of the extracted text) and `Title`;
  - `Text` (nullable) and `Truncated`;
  - `RetrievedAt`;
  - `TermsSequence` (the terms check in force when it was fetched), `Licence` and `PrivateUseOnly`;
  - `Status` (`Stored` or `Quarantined`) and `QuarantineReason`.
- **`LabIngestionRequest`**, keyed `(OwnerScope, RequestId)`, records one owner request: the source key, the address, the outcome and the time. A retry with the same request id returns the recorded outcome and never fetches again.

**What may be stored follows the registry's permitted operations at the fence:**

| Permitted for the source | Stored |
|---|---|
| `StoreFull` | the extracted text, up to the extractor's limit |
| `Excerpt` but not `StoreFull` | the first 2,000 characters only |
| neither | the source is not fetched at all (the pipeline already refuses) |

**Flow of one request** (owner only, with the data epoch; `CoreOwner` in the browser):
1. **Before.** One short transaction:
   - checks the request id for a replay;
   - reads the registry snapshot, the source's current terms sequence and the privacy epoch;
   - records the request as started.

   It commits before any network I/O.
2. **Fetch.** `IngestionPipeline.IngestAsync` runs outside any transaction: registry clearance, root containment, the host's request slot, robots.txt, the bounded fetch, text and frame.
3. **After (the fence).** A second transaction re-reads the source. The result is **discarded with nothing stored**, and the request is recorded as discarded with its reason, if any of these is true:
   - the source isn't `Approved` any more;
   - its terms sequence changed;
   - the operation needed is no longer permitted;
   - the privacy epoch changed.
4. **Deduplicate.** If the newest stored version for that address has the same `ContentHash`, no new version is written, and the request records "unchanged".
5. **Store or quarantine.**
   - A normal page is stored as `Stored`.
   - A page that's truncated, has empty text, or whose title or text fails the stored-size bounds is recorded as `Quarantined` with its reason and **no text**.
   - Fetch refusals and robots or root refusals are recorded on the request only. They write no version.

**The owner's address only.** The address comes from the owner's request, and it must sit under the source's root. Nothing from notebooks, sessions or any private record is ever put into a fetch request.

**Real network use is off by default:**
- A configuration switch, `Lab:Ingestion:Enabled`, defaults to **false**. While it's false, the request route answers 503 and nothing is fetched.
- CI and local tests always use the fixture resolver and transport.
- **Turning the switch on is the owner's configuration change**, made for the V12-06 run. No code path turns it on.

**Bounds** (refused with 409 and nothing written):
- at most 2,000 versions per source;
- at most 200 MB of stored text per owner;
- at most 10,000 request records. Request records are content-free.

**Privacy:**
- Versions and requests are in the data export.
- Whole-Core erasure deletes both.
- The privacy summary counts versions.
- **Excluding a source deletes its stored text** and keeps the hashes and metadata as tombstones. Under CC BY-NC-ND material the owner no longer wants, the text shouldn't linger.

**Not here, left to later slices:**
- scheduled refresh;
- `Retry-After` from page answers;
- PDF;
- turning stored text into lessons or questions (needs AI and the budget rules of ADR 0044);
- showing stored versions on the phone.

## Consequences
- After this step and one owner configuration change, the owner can fetch one approved page from the browser and see it stored with its provenance. That completes V12-06 without any AI call.
- A pause, exclusion, terms change or erasure during a fetch always wins, and nothing from that fetch is kept.
- A failed or quarantined fetch never affects existing practice content, because nothing reads these tables yet.
- Rollback means dropping two new tables.

## Questions for the owner
1. **Excluding a source deletes its stored text.** The default proposed is yes.
2. **Fetching only when you ask, one page at a time, with no automatic schedule for now.** The default proposed is yes.
