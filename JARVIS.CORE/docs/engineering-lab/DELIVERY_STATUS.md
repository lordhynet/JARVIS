# Engineering Lab: delivery status

Required by addendum v1.2 §24. Each stage is tracked separately: implemented, tested, reviewed, merged and deployed. **Nothing has been deployed.** A feature that only works against test fixtures doesn't count as shipped.

| Slice / requirement | Files | Implemented | Tested | Reviewed | Merged | Deployed | Notes |
|---|---|---|---|---|---|---|---|
| Phase 0 plan and ADRs 0041–0044 | `docs/engineering-lab/REPOSITORY_INTEGRATION_MAP.md`, `docs/adr/0041`–`0044` | yes (docs) | n/a | approved | #81 | n/a | |
| 1a access capability (EL1) | `Orchestrator/Lab`, `Contracts/LabProtocol.cs` | yes | Core CI | approved | #82 | no | No live grant has been issued. |
| 1b notebook storage (EL2) | `Orchestrator/Lab/LabNotebookService.cs`, migration `20261130134633_LabNotebooks` | yes | Core and Postgres CI | approved | #84 | no | |
| 1c Android mode switch (V12-01 part) | `JARVIS.MOBILE/.../LabMode.kt`, `LabRoutes.kt` | yes | Android CI (unit, lint, debug build) | approved | #86 | no | Owner S24 Ultra check pending |
| Phase 0 v1.2 supplement | `docs/engineering-lab/PHASE0_V1_2_SUPPLEMENT.md`, this file | yes (docs) | n/a | approved | #88 | n/a | Owner: fetcher approved for Phase 2; SRE books checked first (CC BY-NC-ND 4.0) |
| 4a pen canvas and encrypted local ink log | `JARVIS.MOBILE/.../InkModel.kt`, `InkLog.kt`, `InkStore.kt`, `InkCanvas.kt` | yes | Android unit tests (JVM); no device test yet | pending | no (#90) | no | Owner ink layer, immutable stroke IDs; local only. Owner S24 Ultra check pending. |
| 4b sync with Core | `JARVIS.MOBILE/.../InkSync.kt`, `LabRoutes.kt`, `CoreApi.kt`, `JarvisViewModel.kt`; `Contracts/LabProtocol.cs` | yes | Android unit tests (JVM) and Core route tests; no device test yet | pending | no | no | Snapshot upload with revision guard, merge by stroke ID, no resurrection after Core delete. Offline drawing before a grant check is still to do. |

**Blocked gates**, from supplement §5 and §9:
- executable grading: no approved sandbox. The reviewer recommends a controlled VM or microVM worker outside Core (supplement section 5); this awaits owner confirmation, then an ADR and infrastructure decision;
- real source fetch (V12-06): owner approved the fetcher (30 November 2026); still needs the threat-model review, then one SRE-book chapter is fetched first.

**Costs to date:** none reported. This is **author-reported**: Lab work made no paid provider call and nothing was deployed. CI asserts no provider call only in the tests that use fixture providers.
