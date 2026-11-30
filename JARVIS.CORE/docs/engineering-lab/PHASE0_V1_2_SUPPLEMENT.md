# Engineering Lab: Phase 0 supplement for addendum v1.2

Status: **proposed, for review**. This is a design document only. No v1.2 code, routes, tables, source adapters, outbound fetchers or credentials exist or are enabled.

- **Source:** `claude-review/JARVIS_ENGINEERING_LAB_TABLET_ADDENDUM_V1_2_PERSONAL_INTERACTIVE_MASTERY.md` (sha256 `5a81aff5…`, 287 lines), §16–§24, which are binding.
- **Builds on:** the approved Phase 0 [integration map](REPOSITORY_INTEGRATION_MAP.md) and ADRs 0041–0044. Those remain in force, and this document only adds to them.
- **Baseline:** `development` at `b7d58fc`. Lab slices 1a (#82 access), 1b (#84 notebook storage) and 1c (#86 mode switch) are merged.
- **Scope:** v1.2 stays **personal Phases 0–3B only**. Family, student, pilot, research, consent, public and commercial surfaces stay deferred, and **no tables or routes are scaffolded for them** (V12-14).

## 1. Repository facts this plan relies on (checked at `b7d58fc`)
| Need | What exists | Consequence |
|---|---|---|
| Outbound fetching of arbitrary sources | **None.** Outbound HTTP uses only fixed-host named clients: providers, TfL (`TflTravelSource`), FX rates, and push (`AllowAutoRedirect = false`). The `Research` profile uses the provider's own `web_search` tool (`TextReasoningAdapters`), which is paid and provider-hosted. | §18 needs a **new** bounded fetch capability. It's the largest new trust boundary in v1.2 (§4). |
| Sandbox for code, SQL or simulations | **None** in the maintained source. | Executable grading for §19 and §20 is **blocked** until a runner is approved (§5). |
| Question storage | `QuestionBank` (authored, static, versioned by `QuestionVersion`) and generated questions (`GeneratedPracticeAuthority`, `GeneratedQuestionRecord`, labelled AI-generated and unverified). | Extend these into a validated lifecycle. Don't create a second bank. |
| Spaced recall | `LearningItem` and `ReviewEvent`, `LearningService`, indexed history (ADR 0037), receipts (ADR 0038). | §17's scheduler is this, with no second `ReviewSchedule`. |
| Attempts | `TrainingAttempt` (pins `QuestionId` and `QuestionVersion`, assessments, revisions, drill steps). | §19 version pinning already holds. Adding the rubric version is additive. |
| Durable jobs | `AgentRuntime` (planning, retry, leases), `AgentToolGateway`, API-hosted workers, `ICoreTransaction`. | §18 ingestion jobs run on these, with no new scheduler. |
| Spend | `UsageBudget`, `GbpBudgetRules`, provider attempts, commitments (ADR 0044). | All v1.2 AI spend goes through these, with no new budget service. |
| Notebook data | `LabNotebook` incarnation, tombstones and receipts (#84, ADR 0043). | Ink and annotation layers extend the notebook envelope (§2). |

## 2. Entity mapping for §21, mapped before any migration
| v1.2 entity | Maps to | New? | Notes |
|---|---|---|---|
| CanvasAnnotation (AI overlay) | A **separate layer** within the `LabNotebook` envelope, keyed by the notebook incarnation | New layer type, same notebook | **Owner ink and AI overlays are never stored in one stroke list.** An overlay records `proposedAgainstRevision`. Accept, reject and undo are owner mutations with receipts. A stale overlay is marked and never merged (V12-02). |
| Typed graph (confirmed) | The `EngineeringGraph` version proposed in the v1.1 map (Phase 2) | New, Phase 2 | Only an explicit owner confirmation creates a graph version, and AI never edits it. |
| ReplayEvent | Ordered notebook revisions, overlay decisions, `TrainingAttempt` steps and simulation events | Mostly reused | Replay is a **read model** over existing ordered records, not a new event store. Any audio needs explicit permission and existing retention. |
| Attempt | `TrainingAttempt` | Reused | Add a nullable `assisted` marker (once set it never clears, §17) and a rubric version. Additive and omitted when null, per the PR61 direction. |
| ReviewSchedule | `LearningItem` and `ReviewEvent` | Reused | Fake-clock tests already exist in this area, so they get extended. |
| QuestionVersion | `QuestionBank` versions plus generated question records | Extended | Add a validation **status**: draft, checked, verified, published, quarantined, retired. Existing authored items map to `published` (authored), and existing generated items to `draft` (AI, unverified). **Nothing is relabelled as verified.** |
| ValidationRecord | New, one row per check per question version | New, Phase 2 | Records the check type, result, evidence and validator. Model critique is labelled supplementary (§19). |
| Concept / ConceptEdge | `LearningDomain`, `DomainCatalog` topics, `QuestionBank` domains | New table, Phase 2 | A prerequisite graph keyed by stable concept keys, not an enum (CLAUDE.md §5). |
| CurriculumPlan | New, owner-scoped. Its sessions reference existing drills and learning items. | New, Phase 2 | Replanning appends a plan revision and never discards history. |
| Misconception | Assessment rationale plus a new concept-scoped misconception list | New, Phase 2 | Evidence-linked to attempts. |
| SourceRegistry / SourceVersion | New, owner-scoped (§3) | New, Phase 2 | Gated by §4. |
| IngestionJob | An `AgentRuntime` workflow with a `lab.ingest` kind and idempotency key = (source, version, step) | Reused runtime | No separate crawler, scheduler or vector store. |

**Deletion and privacy:** every new owner-scoped row joins the existing export, erasure and retention (`DataPrivacy`), keyed by the privacy epoch as in ADR 0043. Public fetched source versions aren't personal data, but the owner's **notes on them** are, so they're erased with the notebook.

## 3. Source registry (§18). Proposed shape; no adapter is enabled.
- **Fields:** exactly §18's list. One addition: `permittedOperations` is an explicit set (`link`, `excerpt`, `store-full`, `derive-exercise`), and **it defaults to `link` only**.
- **Enabling a source** requires a recorded **terms check** (URL of the terms, date, reviewer, operations allowed). Public access is not a licence. Until that check exists, the source can only be linked.

**Seed candidates**, from §18. **All terms are unverified; nothing is enabled.**

| Candidate | Initial operations, pending verification |
|---|---|
| Microsoft Learn, .NET docs, Spring docs, PostgreSQL docs, RabbitMQ docs, Apache Kafka docs | `link`. Excerpt or derive only after checking each licence. |
| AWS Builders' Library, Google SRE books | `link`. |
| MIT OpenCourseWare | `link`. CC terms to verify per course. |
| System Design Primer, Architecture Katas, roadmap.sh | `link`. Repository licences to verify. |
| VisuAlgo, Python Tutor | `link` (interactive tools). No content copying. |
| LeetCode, HackerRank | `link` only (§18). **Never fetched or copied.** |
| Engineering postmortems | `link` per publisher. |

### First source checked: the Google SRE books (owner, 30 November 2026: "check books")
The terms were read on 30 November 2026 and are recorded here as the first registry terms check. These are notes, not legal advice.

| Book | Where | Notice found | Proposed operations |
|---|---|---|---|
| *Site Reliability Engineering* (2017) | `https://sre.google/sre-book/` | Footer: "Copyright © 2017 Google, Inc. Published by O'Reilly Media, Inc. Licensed under CC BY-NC-ND 4.0" | `link`, `excerpt`, `store-full`, **personal, non-commercial, attributed with a licence link**. `derive-exercise` for **private personal use only**: original questions written in JARVIS's own words, never distributed. |
| *The Site Reliability Workbook* (2018) | `https://sre.google/workbook/` | Footer: "Copyright © 2018 Google, Inc. … Licensed under CC BY-NC-ND 4.0" | Same as above. |
| *Building Secure & Reliable Systems* | `google.github.io/building-secure-and-reliable-systems/` | **No licence notice found** on the table-of-contents page | `link` only until its licence is found. |
| *Site Reliability Engineering*, 2nd ed. | Google Books (purchase) | Not readable online | Excluded. |

- **`robots.txt`:** `sre.google/robots.txt` disallows only `/*authuser*` and `/*cache*`, so the chapter pages are allowed. The site footer links Google's general Terms; no book-specific terms were found.
- **Licence constraints:**
  - CC BY-NC-ND 4.0 forbids commercial use and **distributing modified material**. Anything derived from these books therefore stays owner-private.
  - **Any future family, pilot or commercial use needs a fresh licence review.** That's another reason those stages stay deferred.
  - The deed summarises the licence; its legal code governs and hasn't been reviewed here.
- **Proposed first real fetch (V12-06):** one SRE-book chapter, fetched under the §4 controls, then a cited lesson and one original question kept private.

- **Owner controls:** pause, exclude or approve a source. Approval allows routine ingestion within policy.
- **Dashboard (Phase 2):** sources, last run, pending or quarantined items, cost and failures.

## 4. Threat model for fetching (§18). Needs separate review before any fetch code.
- **New trust boundary:** Core makes outbound requests to registry URLs. Everything fetched is **untrusted data, never instructions**.
- **Controls, all required before enabling:**
  1. **SSRF:**
     - resolve DNS, then block loopback, link-local, private (RFC 1918 and ULA) and metadata ranges;
     - re-check after every redirect and **connect to the resolved address**, to avoid DNS rebinding;
     - HTTPS only;
     - redirects only to the same registered host, at most 3.
  2. **Limits:** MIME allowlist (HTML, plain text, PDF later), at most 5 MB, at most 15 s, and a per-host rate limit; respect `robots.txt` and `Retry-After`.
  3. **Parsing:** sanitise HTML to text and isolate the parser (no scripts or external entities). Hash and deduplicate by content hash, and use ETag and hash for incremental refresh.
  4. **Prompt injection:**
     - fetched text reaches models only as **quoted data** in a fixed frame;
     - **no tool access** in synthesis calls;
     - output is validated against a schema;
     - no agent tool execution from documents.
  5. **Privacy:** **no private notebook content is sent to discovery or fetch**. Queries are built from public topic keys only.
  6. **Quarantine:** content that's stale, licence-unclear, oversized, malformed or suspicious gets quarantined with a reason, and a failed source never blocks cached practice (V12-07).
  7. **Spend:** the deterministic steps (fetch, parse, hash, deduplicate) cost nothing. AI is used only for synthesis and validation, under an atomic worst-case reservation (ADR 0044) with per-job, day and month limits inside the owner cap.
- **Development constraint:** CI and local tests use a **fixture HTTP handler** only. V12-06's "real permitted fetch" is a **Phase 2 owner-approved run** against one verified source, not CI.

## 5. Sandbox decision (§19, §20)
- **No approved runner exists.**
- **Decision proposed:** **defer executable grading** for code, SQL and runtime simulations, and **report it as blocked** in `DELIVERY_STATUS.md`. Questions of those types can still be published with authored reference answers and rubric grading, labelled "not executed".
- **Pure deterministic simulations** stay allowed: the reviewed pure simulator (#43 after review) and the algorithm step visualisers. They're Core-side pure functions with no I/O and nothing user-supplied is executed.
- **Unblocking it** needs a separate ADR with these options:
  - **(a)** a resource-limited container with no network or secrets, on the owner's machine via the Windows agent and its existing grants;
  - **(b)** a WASM interpreter for a documented language subset.

  Neither is chosen here.

## 6. Conflict log (v1.2 against existing decisions)
| # | Conflict | Resolution proposed |
|---|---|---|
| C1 | §16 "do not migrate to Compose" vs. the actual app | The app **is already Compose** (map §2). No migration is involved. The native stylus is reached through Compose pointer input with S Pen, and Jetpack Ink is still being evaluated. An ADR is needed only if a bridge becomes necessary. |
| C2 | §18 "no manual ingestion dependency" vs. no fetcher plus the no-paid-calls dev rule | Build the fetch pipeline on fixtures. The real fetch (V12-06) is an owner-approved Phase 2 step. |
| C3 | §19 seed of 300–500 vs. validation honesty | Report actual **validated** counts. If short, get an owner decision (§22). Generated items stay `draft` until checks pass. |
| C4 | §17 assisted marker vs. PR61 (language persistence, changes requested) | The `assisted` marker is a technical-attempt field independent of the PR61 language work. It still needs its own migration review, with Down semantics stated. |
| C5 | §16 AI annotations vs. ADR 0043 fences | Overlay writes reuse notebook incarnation, epoch and device fences. An overlay produced after a delete or erase is dropped, never resurrected. |
| C6 | §21 per-job, day and month limits vs. the global budget | These are **sub-limits inside** the existing owner cap and never extend it. No Lab sub-budget is added unless the owner sets one. |
| C7 | §16 phone "compact review" vs. the undecided phone layout | Unchanged. The phone is the first test device and the final phone layout stays open. |

## 7. Effect on the next Lab slice (slice 4: canvas, local ink store, sync)
- **Store owner ink as its own layer from the start.** Each local record carries `layer = owner`, and the sync envelope carries the layer, so Phase 2 AI overlays are added as **another layer** without migrating stored owner ink.
- Slice 4 still has no AI calls, no overlays and no graph. It covers owner ink, offline survival and sync only.

## 8. V12 test matrix
| ID | Phase | Where it's proven | Status |
|---|---|---|---|
| V12-01 | 1 | Android CI (same application ID and signing, audio-only regression); owner phone, then tablet | Partly in place: #86 mode switch with regression suite. The device check is the owner's. |
| V12-02 | 2 | Core overlay fences and stale-revision tests; Android layer UI | Not started |
| V12-03 | 2 | Select-and-ask bound to revision; a test that **no AI call happens per stroke** | Not started |
| V12-04 | 2 | Exam payload tests (answer absent server-side); assisted flag never clears | Not started |
| V12-05 | 3 | Pure simulator event-log and invariant tests | Blocked on #43 review |
| V12-06 | 2 | Fixture pipeline in CI, plus one owner-approved real fetch | Not started; gated by §4 review |
| V12-07 | 2 | SSRF, rebinding, redirect, MIME, size, licence-denial and quarantine tests | Not started |
| V12-08 | 2 | Validation lifecycle, version pinning, retirement, deduplication | Not started |
| V12-09 | 2 | Fake-clock recall (extending `LearningItem`), diagnostic replanning | Not started |
| V12-10 | 3 | Timestamp notes; "transcript unavailable" fallback | Not started |
| V12-11 | 3 | Capacity, algorithm and ERD labs. **SQL and code execution blocked by §5.** | Not started |
| V12-12 | 2 | Concurrent reservation tests; exhausted budget leaves cached practice usable | Not started |
| V12-13 | 3 | Owner-scope, revision and handoff tests | Not started |
| V12-14 | all | Architecture test: no family, student or pilot routes, tables or migrations | Required in every Lab PR |

## 9. Decisions
- **Owner, 30 November 2026:**
  1. **A bounded outbound fetcher in Phase 2: approved ("yes").** It's still built only after the §4 threat model is reviewed, and enabled per source after a recorded terms check.
  2. **First source: the books ("check books").** The Google SRE books were checked; see §3.
  3. **Sandbox: "check with the reviewer for best option."** The §5 options are put to the reviewer for a recommendation, and executable grading stays deferred until that is decided.
- **Reviewer requested:**
  - the sandbox recommendation (§5);
  - the entity mapping (§2);
  - the threat model (§4);
  - the layer decision for slice 4 (§7).
