# ADR 0045: Lab source registry storage and owner controls

Status: proposed (Engineering Lab Phase 2). Date: 2 December 2026.

## Context
The source registry's rules (`SourceRegistryPolicy`, #98) and the ingestion pipeline (#101) are merged, but the registry exists only in code: the seed list is a static array and nothing records the owner's approvals. Supplement §3 needs owner-scoped storage with these properties:
- Approving, pausing and excluding a source are **owner** actions.
- A terms check is a recorded fact: what was read, when, by whom, and the evidence found.
- §4.1: stale permission is refused. The pipeline must decide on the registry's current state, never on a copy held by a caller.

CLAUDE.md §5 adds a further constraint: a database definition must never be treated as permission to execute code or grant new privileges.

Today the registry types live in `Jarvis.Api/Ingestion`. `Jarvis.Persistence` depends on `Jarvis.Orchestrator`, not on `Jarvis.Api`, so storage can't refer to those types where they are.

## Decision
**Where the domain types live.** `SourceOperation`, `SourceState`, `TermsCheck`, `SourceEntry`, `SourceRegistryPolicy` and `SourceRegistrySeed` move to `Jarvis.Orchestrator/Lab`. The move changes namespaces only, not behaviour. The fetch transport and the pipeline stay in `Jarvis.Api/Ingestion`.

**Records (new; additive migration):**
- **`LabSource`**, keyed by `(OwnerScope, Key)`, where `Key` is the stable lowercase key from `SourceEntry`. Its fields:
  - `Name`, `Root` (absolute https);
  - `State`, `Requested` (the operation flags) and `NeverFetch`;
  - `Revision` (a concurrency token), `CreatedAt` and `UpdatedAt`;
  - a unique index on `(OwnerScope, Root)`.
- **`LabSourceTermsCheck`:** append-only rows of `(OwnerScope, Key, CheckedOn, TermsUrl, Reviewer, Licence, Evidence, Allowed, PrivateUseOnly, RecordedAt)`. The newest row is the entry's current `TermsCheck`, and older rows are history.
  - **A source moves to `Proposed` whenever a new terms check is recorded.** A changed licence therefore always needs a fresh owner approval.
- **`LabSourceChange`:** an append-only, content-free audit row for each state change: who, from-state, to-state, revision and time.

**Who may change what:**
| Action | Allowed by | Effect |
|---|---|---|
| Import the seed | Core start-up, idempotent by key | Adds missing seed entries as `Proposed`. It never changes an existing entry, and **never approves**. |
| Record a terms check | Owner only | Appends a terms row and moves the source to `Proposed`. |
| Approve | Owner only, and only when `SourceRegistryPolicy.Problems(entry)` is empty | `Approved` |
| Pause, exclude, restore to proposed | Owner only | That state |
| Change the root or the key | Nobody | A different root is a different source: exclude the old one and add a new one. |

- Every change takes the entry's `Revision` as its base. A stale base is refused with a conflict and nothing is written.
- **No path is offered to AI tools, agents, natural-language commands or Lab devices.** A Lab device grant (ADR 0042) is not owner authority. Owner actions use the owner's existing authenticated session.

**Reads at decision time:**
- The pipeline loads the registry inside the same `ICoreTransaction` as the ingestion request, and evaluates `SourceRegistryPolicy` on that snapshot.
- A pause or exclusion committed before the request's transaction is always seen.
- A request already past its fetch when the change commits can finish. That is the only window, and any later write of its result rechecks (the ingestion jobs slice).

**Privacy:**
- Sources, terms checks and changes are included in the data export.
- Whole-Core erasure deletes them.
- The privacy summary counts sources.
- Seed import runs again after an erasure, so the defaults reappear, all `Proposed`.

**Not decided here, left to later slices:**
- the owner's controls user interface;
- `SourceVersion`, which stores fetched content with its hash;
- ingestion jobs and quarantine.

## Consequences
- The first real fetch (V12-06) needs only an owner approval of `google-sre-book` through these controls, and no code change.
- A Lab or AI path can never approve a source, because the only writer of `Approved` is the owner action.
- The migration is additive, so rollback means dropping three new tables. No existing table changes.

## Questions for the owner
1. **Approval surface:** should approving a source be available on the phone (Lab mode, owner-authenticated) or only in the browser at first? The default proposed is browser first.
2. **Re-approval:** should a new terms check always send a source back to `Proposed`, even when the licence is unchanged? The default proposed is yes, which is the conservative choice.
