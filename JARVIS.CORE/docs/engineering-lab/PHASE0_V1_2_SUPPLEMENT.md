# Engineering Lab: Phase 0 supplement for addendum v1.2

Status: **proposed, for review**. This is a design document only. No v1.2 code, routes, tables, source adapters, outbound fetchers or credentials exist or are enabled.

- **Source:** `claude-review/JARVIS_ENGINEERING_LAB_TABLET_ADDENDUM_V1_2_PERSONAL_INTERACTIVE_MASTERY.md` (sha256 `5a81aff5…`, 287 lines), §16–§24, which are binding.
- **Builds on:** the approved Phase 0 [integration map](REPOSITORY_INTEGRATION_MAP.md) and ADRs 0041–0044. Those remain in force, and this document only adds to them.
- **Baseline:** `development` at `b7d58fc`. Lab slices 1a (#82 access), 1b (#84 notebook storage) and 1c (#86 mode switch) are merged.
- **Scope:** v1.2 stays **personal Phases 0–3B only**. Family, student, pilot, research, consent, public and commercial surfaces stay deferred, and **no tables or routes are scaffolded for them** (V12-14).

## 1. Repository facts this plan relies on (checked at `b7d58fc`)
| Need | What exists | Consequence |
|---|---|---|
| Outbound fetching of arbitrary sources | **No vetted ingestion fetcher exists.** The existing named clients are `providers`, TfL (`TflTravelSource`), FX rates and push (`AllowAutoRedirect = false`). The shared `providers` client also reaches the owner-configured Home Assistant `BaseUrl` (`ProviderGateway`), so the providers client isn't purely fixed-host. The `Research` profile uses the provider's own `web_search` tool (`TextReasoningAdapters`), which is paid and provider-hosted. | §18 needs a **new, dedicated** bounded fetch transport (§4). It's the largest new trust boundary in v1.2. **None of the existing clients, or their credentials and permissions, are reused for ingestion.** |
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
| ReplayEvent | **Attempts and simulations:** `TrainingAttempt` steps and assessments, and simulation event logs. **Notebook ink: not retained today** (L12-1, below). | Attempts reused; **ink replay deferred** | Attempt and simulation replay is a **read model** over existing ordered records. Notebook storage (#84) keeps **only the current canvas** plus content-free receipts, so past ink can't be reconstructed. **Full ink replay is deferred to Phase 3** under the retained-revision design in §2a. Receipts never carry canvas content. Any audio needs explicit permission and existing retention. |
| Attempt | `TrainingAttempt` | Reused | Add a nullable `assisted` marker (once set it never clears, §17) and a rubric version. Additive and omitted when null, per the PR61 direction. |
| ReviewSchedule | `LearningItem` and `ReviewEvent` | Reused | Fake-clock tests already exist in this area, so they get extended. |
| QuestionVersion | `QuestionBank` versions plus generated question records | Extended | Add a validation **status**: draft, checked, verified, published, quarantined, retired. Existing authored items map to `published` (authored), and existing generated items to `draft` (AI, unverified). **Nothing is relabelled as verified.** |
| ValidationRecord | New, one row per check per question version | New, Phase 2 | Records the check type, result, evidence and validator. Model critique is labelled supplementary (§19). |
| Concept / ConceptEdge | `LearningDomain`, `DomainCatalog` topics, `QuestionBank` domains | New table, Phase 2 | A prerequisite graph keyed by stable concept keys, not an enum (CLAUDE.md §5). |
| CurriculumPlan | **Existing goals and planning first:** the programme goals and routines that Forge already uses inside JARVIS (`CODEX_FORGE_CURRICULUM_CONSOLIDATION_REVIEW_2026-11-30`). A plan is a goal with ordered sessions that reference existing drills and learning items. | Extension only if the existing goal model can't express it | Replanning appends a revision and never discards history. **No second Lab or Forge teaching or scheduling engine.** Any new table needs its own reviewed design. |
| Misconception | Existing assessment rationale and evidence on `TrainingAttempt` | Extension, Phase 2 | A concept-scoped list is **derived from** attempt evidence. It's not a separate authority. |
| SourceRegistry / SourceVersion | New, owner-scoped (§3) | New, Phase 2 | Gated by §4. |
| IngestionJob | An `AgentRuntime` workflow with a `lab.ingest` kind and idempotency key = (source, version, step) | Reused runtime | No separate crawler, scheduler or vector store. |

### 2a. Retained notebook revisions for ink replay (design for Phase 3; nothing is built now)
- **Today:** one current canvas per notebook. Receipts hold fingerprints, not content. **No replay is promised from existing data.**
- **Smallest design:** an append-only `LabNotebookRevision` (notebook, incarnation, revision, layer, **delta** of stroke operations: add a stroke with its immutable stroke ID, or tombstone a stroke ID). Its rules:
  - **ordering** is by the notebook's server revision, which is already monotonic;
  - **identity:** each stroke has a client-generated immutable ID, unique within the incarnation;
  - **caps:** the delta count and bytes per notebook are bounded, with periodic **snapshots** every N revisions;
  - **overlay decisions** (accept or reject) are their own revision entries.
- **Offline conflicts:** a delta applies only on its base revision. A stale base is rebased by stroke ID, or rejected, under the existing revision fence. Deltas are never merged silently.
- **Privacy:**
  - revisions are owner content, covered by export, erasure and retention, keyed by incarnation and privacy epoch;
  - **deleting a notebook or erasing data removes all its revisions**, and a tombstoned incarnation can't be reconstructed from receipts or later events;
  - the content-free retry ledger (receipts) is unchanged.
- **Effect on slice 4 now:** strokes get immutable IDs, and edits are expressed as stroke add or tombstone operations, so the local and sync format is already delta-shaped. Slice 4 **doesn't** store server revision history.
- **Future fixture:**
  1. save ink A, then B;
  2. accept and reject an overlay;
  3. reconstruct each step from retained revisions;
  4. delete or erase the notebook, and verify no step can be reconstructed.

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
  - **Legal code checked by the reviewer:** CC BY-NC-ND 4.0 §2(a)(1)(B) permits producing adaptations for non-commercial purposes **without sharing them**. Private exercises are therefore allowed, and distribution is the separate restriction. Every derived item keeps its provenance, attribution, licence notice, non-commercial purpose and owner-private access and export rules.
  - **Evidence status:**
    - the 2017 book's footer was independently confirmed;
    - **the Workbook's licence footer and `robots.txt` are author-reported observations** and must be rechecked, with exact source evidence recorded, before any adapter is enabled.

    Robots permission is not a content licence. This narrow assessment doesn't cover other books, third-party assets or any AI provider's data-use terms.
- **Proposed first real fetch (V12-06):** one SRE-book chapter, fetched under the §4 controls, then a cited lesson and one original question kept private.

- **Owner controls:** pause, exclude or approve a source. Approval allows routine ingestion within policy.
- **Dashboard (Phase 2):** sources, last run, pending or quarantined items, cost and failures.

## 4. Threat model for fetching (§18). Needs separate review before any fetch code.
- **New trust boundary:** Core makes outbound requests to registry URLs. Everything fetched is **untrusted data, never instructions**.
- **Controls, all required before enabling:**
  1. **Destinations: approved public destinations only (an allowlist, not a blocklist).**
     - **URL canonicalisation:**
       - parse with one canonical parser;
       - require `https` and the registry's **exact origin** (scheme, host and port 443, or an explicitly registered port);
       - reject userinfo (`user@host`), fragments, IP-literal hosts not in the registry, and IDN or percent-encoding tricks that change the host after normalisation;
       - require the registry entry to be **currently approved**; stale permission is refused.
     - **Address check on every DNS answer:** the request is refused unless **every** candidate address is globally reachable public unicast. All of these are denied:
       - IPv4: loopback, `0.0.0.0/8`, RFC 1918, link-local, **`100.64.0.0/10` (shared and CGNAT, which includes Tailscale's tailnet range)**, `192.0.0.0/24`, documentation and benchmark ranges, multicast, reserved and broadcast, and cloud metadata such as `169.254.169.254`;
       - IPv6: `::1`, `::`, ULA `fc00::/7` (**which includes Tailscale's `fd7a:115c:a1e0::/48`**), link-local, multicast, documentation, NAT64 and translation prefixes, and **IPv4-mapped or IPv4-compatible forms** of any denied IPv4 address.
       - **Mixed answers** (some public, some private) are **refused**, not filtered.
     - **Connection:** connect **to the validated address**, keep the original hostname for TLS SNI and certificate validation, and turn off the HTTP stack's own DNS resolution, so a rebinding between check and connect can't redirect it.
     - **Redirects:** at most 3, each **re-validated** from step one (origin, then DNS, then address). Fallback or retry paths go through the same check.
     - **No ambient authority:**
       - no proxy unless explicitly configured for ingestion;
       - **no cookies, `Authorization` headers or client certificates**;
       - a dedicated handler that isn't shared with the provider or Home Assistant clients;
       - there's no other client path to fetch a registry URL.
     - **Required fixture tests**, each refused **before any connection**:
       - `100.65.0.1`, `::ffff:127.0.0.1`, `::ffff:10.0.0.1` and `fd7a:115c:a1e0::1`;
       - mixed public and private DNS answers;
       - rebinding between check and connect;
       - a redirect to a private address;
       - an invalid origin or port, and userinfo in the URL;
       - stale registry permission.

       No live tailnet target is probed.
  2. **Limits:** MIME allowlist (HTML, plain text, PDF later), at most 5 MB, at most 15 s, and a per-host rate limit; respect `robots.txt` and `Retry-After`.
  3. **Parsing:** sanitise HTML to text and isolate the parser (no scripts or external entities). Hash and deduplicate by content hash, and use ETag and hash for incremental refresh.
  4. **Prompt injection:**
     - fetched text reaches models only as **quoted data** in a fixed frame;
     - **no tool access** in synthesis calls;
     - output is validated against a schema;
     - no agent tool execution from documents.
  5. **Privacy:** **no private notebook content is sent to discovery or fetch**. Queries are built from public topic keys only.
  6. **Quarantine:** content that's stale, licence-unclear, oversized, malformed or suspicious gets quarantined with a reason, and a failed source never blocks cached practice (V12-07).
  7. **Spend:** the deterministic steps (fetch, parse, hash, deduplicate) make **no AI-provider call**, although they still use infrastructure, parsing and storage. AI is used only for synthesis and validation, under an atomic worst-case reservation (ADR 0044) with per-job, day and month limits inside the owner cap.
- **Development constraint:** CI and local tests use a **fixture HTTP handler** only. V12-06's "real permitted fetch" is a **Phase 2 owner-approved run** against one verified source, not CI.

## 5. Sandbox decision (§19, §20)
- **No approved runner exists.**
- **Decision proposed:** **defer executable grading** for code, SQL and runtime simulations, and **report it as blocked** in `DELIVERY_STATUS.md`. Questions of those types can still be published with authored reference answers and rubric grading, labelled "not executed".
- **Pure deterministic simulations** stay allowed: the reviewed pure simulator (#43 after review) and the algorithm step visualisers. They're Core-side pure functions with no I/O and nothing user-supplied is executed.
- **Reviewer recommendation** (`CODEX_REVIEW_LAB_PHASE0_V12_SUPPLEMENT_2026-11-30`; requested by the owner): a **controlled worker outside Core**.
  - **Isolation:** a disposable dedicated VM or microVM execution environment, optionally running one hardened container per attempt inside it.
  - **Control and results:** these reuse `AgentRuntime` jobs, Policy, receipts and canonical `TrainingAttempt`s. It's an isolated executor, not a new engine, scheduler or history.
  - **Until then:** executable grading **stays deferred** until a separate ADR, the owner's infrastructure decision and the acceptance tests below pass.
- **Not recommended:**
  - candidate code inside ASP.NET or ordinary Core processes (an in-process interpreter);
  - the owner's laptop as the default unattended runner. A Windows-agent adapter may remain a separately assessed manual option.
- **Required in the ADR, with acceptance tests:**
  - **Separation from Core:** no candidate code in Core processes; no Core secrets, data volumes, Docker socket, host devices or laptop action grants; a separate runner identity and an allowlisted bounded job and result protocol.
  - **No network:** network denied at both the VM and sandbox boundary, with no metadata, tailnet or DNS exfiltration; pinned prebuilt toolchains with no dependency downloads.
  - **Resource limits:** CPU, memory, pid, disk, output and wall-clock limits; cancellation kills the process tree; exhaustion gives an honest non-result; cleanup is verified; execution is unprivileged, with restricted syscalls and disposable scratch space.
  - **SQL:** disposable synthetic databases only, with restricted privileges.
  - **Untrusted output:** program output is data, never commands. Hidden tests and solutions are withheld from the model and client context.
  - **Binding:** each run is bound to one canonical attempt (question, rubric and test-image version, assistance, epoch, cancellation identity). Duplicate delivery can't double-save, late results fail current-authority and deletion checks, and nothing silently rewrites a score.
  - **Platform tests:** escape, networking, fork, disk and output exhaustion, malicious output, cancellation, crash, retry, cleanup and cross-run residue, all on the actual chosen platform.
- **Not authorised here:** infrastructure cost and capacity are unknown, and no provisioning, activation or spend is authorised by this document.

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
- **Delta-shaped strokes (§2a):**
  - every stroke has a client-generated immutable ID;
  - an edit is "add stroke" or "tombstone stroke ID", never an in-place change;
  - server revision history isn't stored in this slice.
- Slice 4 still has no AI calls, no overlays and no graph. It covers owner ink, offline survival and sync only.

## 8. V12 test matrix
| ID | Phase | Where it's proven | Status |
|---|---|---|---|
| V12-01 | 1 | Android CI (same application ID and signing, audio-only regression); owner phone, then tablet | Partly in place: #86 mode switch with regression suite. The device check is the owner's. |
| V12-02 | 2 | Core overlay fences and stale-revision tests; Android layer UI | Built and merged (ADR 0050): Core #173, #175; phone model #180, screen #181. Not tried on a device; off until the owner sets `Lab:Ask:Enabled` and a route's `ImageInputTokensMax` |
| V12-03 | 2 | Select-and-ask bound to revision; a test that **no AI call happens per stroke** | Built and merged (ADR 0050, ADR 0051): #176, #177, #178; asks only on an explicit Ask, bound to the notebook revision |
| V12-04 | 2 | Exam payload tests (answer absent server-side); assisted flag never clears | Built and merged (ADR 0052): #188, #201, #202, #206, #211, #223 |
| V12-05 | 3 | Pure simulator event-log and invariant tests | Built and merged: #254 (bounded deterministic payment-queue simulator) |
| V12-06 | 2 | Fixture pipeline in CI, plus one owner-approved real fetch | Fixture pipeline merged (#92–#95, #101, #112–#115, #191). The one owner-approved real fetch is not done: it needs a deploy and owner steps |
| V12-07 | 2 | SSRF, rebinding, redirect, MIME, size, licence-denial and quarantine tests | Covered: tests merged in #191, beside the earlier fetch and ingestion tests; fixtures only |
| V12-08 | 2 | Validation lifecycle, version pinning, retirement, deduplication | Lesson questions into practice built and merged (ADR 0049): #168, #169, #170, #172 |
| V12-09 | 2 | Fake-clock recall (extending `LearningItem`), diagnostic replanning | Built and merged (ADR 0053): #189, #198, #203, #204, #205, #212, #218 |
| V12-10 | 3 | Timestamp notes; "transcript unavailable" fallback | Built and merged (ADR 0054): #190, #207, #208, #216, #253 |
| V12-11 | 3 | Capacity, algorithm and ERD labs. **SQL and code execution blocked by §5.** | Capacity, algorithm and data-model labs built and merged (ADR 0055): #192, #195–#197, #209, #210, #217, #221, #222, #224–#230. **SQL and code execution still blocked by §5.** |
| V12-12 | 2 | Concurrent reservation tests; exhausted budget leaves cached practice usable | Lab budget tests merged: #182 (interactive lane, spent budget leaves Lab use free); budget concurrency stays covered by `PaidAiTests` and the PostgreSQL budget tests |
| V12-13 | 3 | Owner-scope, revision and handoff tests | AI notes across two phones: #183. Lab attempt replay across two phones, lock and revocation: #266. No knowledge graph or mistake library exists yet, so neither has tests |
| V12-14 | all | Architecture test: no family, student or pilot routes, tables or migrations | Required in every Lab PR |

## 9. Decisions
- **Owner, 30 November 2026:**
  1. **A bounded outbound fetcher in Phase 2: approved ("yes").** It's still built only after the §4 threat model is reviewed, and enabled per source after a recorded terms check.
  2. **First source: the books ("check books").** The Google SRE books were checked; see §3.
  3. **Sandbox: "check with the reviewer for best option."** The reviewer recommended a controlled VM or microVM worker outside Core (§5). **The owner still needs to confirm it**, and an ADR and infrastructure decision would follow. Executable grading stays deferred until then.
- **Reviewer requested:**
  - re-review of L12-1 (replay, §2 and §2a) and L12-2 (destinations, §4);
  - the entity mapping (§2);
  - the threat model (§4);
  - the layer decision for slice 4 (§7).
