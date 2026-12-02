# Engineering Lab: delivery status

Required by addendum v1.2 §24. Each stage is tracked separately: implemented, tested, reviewed, merged and deployed. **Nothing has been deployed.** A feature that only works against test fixtures doesn't count as shipped.

| Slice / requirement | Files | Implemented | Tested | Reviewed | Merged | Deployed | Notes |
|---|---|---|---|---|---|---|---|
| Phase 0 plan and ADRs 0041–0044 | `docs/engineering-lab/REPOSITORY_INTEGRATION_MAP.md`, `docs/adr/0041`–`0044` | yes (docs) | n/a | approved | #81 | n/a | |
| 1a access capability (EL1) | `Orchestrator/Lab`, `Contracts/LabProtocol.cs` | yes | Core CI | approved | #82 | no | No live grant has been issued. |
| 1b notebook storage (EL2) | `Orchestrator/Lab/LabNotebookService.cs`, migration `20261130134633_LabNotebooks` | yes | Core and Postgres CI | approved | #84 | no | |
| 1c Android mode switch (V12-01 part) | `JARVIS.MOBILE/.../LabMode.kt`, `LabRoutes.kt` | yes | Android CI (unit, lint, debug build) | approved | #86 | no | Owner S24 Ultra check pending |
| Phase 0 v1.2 supplement | `docs/engineering-lab/PHASE0_V1_2_SUPPLEMENT.md`, this file | yes (docs) | n/a | approved | #88 | n/a | Owner: fetcher approved for Phase 2; SRE books checked first (CC BY-NC-ND 4.0) |
| 4a pen canvas and encrypted local ink log | `JARVIS.MOBILE/.../InkModel.kt`, `InkLog.kt`, `InkStore.kt`, `InkCanvas.kt` | yes | Android unit tests (JVM); no device test yet | approved | #90 | no | Owner ink layer, immutable stroke IDs; local only. Owner S24 Ultra check pending. |
| 4b sync with Core | `JARVIS.MOBILE/.../InkSync.kt`, `LabRoutes.kt`, `CoreApi.kt`, `JarvisViewModel.kt`; `Contracts/LabProtocol.cs` | yes | Android unit tests (JVM) and Core route tests; no device test yet | approved | #91 | no | Snapshot upload with revision guard, merge by stroke ID, no resurrection after Core delete. |
| 4c offline drawing | `JARVIS.MOBILE/.../LabRoutes.kt`, `LabMode.kt`, `JarvisViewModel.kt` | yes | Android unit tests (JVM); no device test yet | approved | #96 | no | Only a pure network failure, on the connection that confirmed access within 24 hours, keeps the notebook usable, unsynced. Never at a cold start, for a lock, an HTTP answer or a lost grant. |
| 4d tablet-ready canvas | `JARVIS.MOBILE/.../InkCanvas.kt` | yes | Android unit tests (JVM); no tablet or pen hardware yet | approved | #97 | no | The device's own pen or a finger, palm rejection that never blocks the next stroke, a screen-sized canvas on tablets. Nothing to buy. |
| Phase 2 fetch transport (§4) | `Ingestion/SafeFetch.cs` | yes | Core unit tests (fixture resolver and transport; no network) | approved | #92 | no | Approved origins only, public unicast addresses, pinned connection, rechecked redirects, 5 MB and 15 s bounds. Not wired to anything. |
| Phase 2 page text (§4) | `Ingestion/IngestionText.cs` | yes | Core unit tests | approved | #93 | no | Linear HTML-to-text with skipped hidden content, truncation reporting and a content hash. |
| Phase 2 robots and politeness (§4) | `Ingestion/FetchPoliteness.cs` | yes | Core unit tests | approved | #94 | no | RFC 9309 rules failing closed, one request per host per 10 s, Retry-After capped at a day. |
| Phase 2 untrusted-source frame (§4.4) | `Ingestion/SourceFrame.cs` | yes | Core unit tests | approved | #95 | no | Fetched text reaches a model only as fenced, attributed data. No model is called. |
| Phase 2 source registry rules (§3) | `Ingestion/SourceRegistry.cs` | yes | Core unit tests | in review | no (#98) | no | Link-only by default; more needs owner approval, a recorded terms check and the entry's request. Seed: all proposed, none enabled. No storage yet. |
| 4e pen eraser end | `JARVIS.MOBILE/.../InkCanvas.kt`, `InkModel.kt`, `InkEditor.kt` | yes | Android unit tests (JVM); no pen hardware yet | in review | no (#100) | no | The eraser end removes the owner's strokes it touches, saved as tombstones like Undo and Clear. |

**Blocked gates**, from supplement §5 and §9:
- executable grading: no approved sandbox. The reviewer recommends a controlled VM or microVM worker outside Core (supplement section 5); this awaits owner confirmation, then an ADR and infrastructure decision;
- real source fetch (V12-06): owner approved the fetcher (30 November 2026). The §4 transport, text, politeness and framing pieces are merged (#92–#95) but not wired to anything; the first real fetch (one SRE-book chapter) still needs the pipeline, a stored registry with the book approved by the owner, and an owner-approved run.

**Costs to date:** none reported. This is **author-reported**: Lab work made no paid provider call and nothing was deployed. CI asserts no provider call only in the tests that use fixture providers.
