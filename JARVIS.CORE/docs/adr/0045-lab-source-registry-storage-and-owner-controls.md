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
  - **Owner decision, 2 December 2026: re-approval only on a material change.** A new terms check sends an `Approved` source back to `Proposed` only when it changes something that matters: the `Licence` (compared trimmed and case-insensitively), the `Allowed` operations, or `PrivateUseOnly`. A recheck that confirms the same terms keeps the approval, and still records the new row as evidence.
  - A recheck that **widens** `Allowed` is a material change, so the new operations always need the owner's approval.
- **`LabSourceChange`:** an append-only, content-free audit row for each state change: who, from-state, to-state, revision and time.

**Who may change what:**
| Action | Allowed by | Effect |
|---|---|---|
| Import the seed | Core start-up, idempotent by key | Adds missing seed entries as `Proposed`. It never changes an existing entry, and **never approves**. |
| Record a terms check | Owner only | Appends a terms row. It moves the source to `Proposed` only on a material change (licence, allowed operations or private-use flag). |
| Approve | Owner only, and only when `SourceRegistryPolicy.Problems(entry)` is empty | `Approved` |
| Pause, exclude, restore to proposed | Owner only | That state |
| Change the root or the key | Nobody | A different root is a different source: exclude the old one and add a new one. |

- Every change takes the entry's `Revision` as its base. A stale base is refused with a conflict and nothing is written.
- **No path is offered to AI tools, agents or natural-language commands.** A Lab device grant (ADR 0042) is not owner authority on its own.
- **Owner decision, 2 December 2026: the owner controls are available on the phone (Lab mode) as well as in the browser.**
  - On the phone, every owner action needs the owner's own authentication on that action, in addition to the device's credential and Lab grant. The phone must be unlocked, and Core checks the owner session.
  - A Lab grant alone, a locked phone, or a request from another device can never approve.
  - The phone sends the action and the base revision; **the decision and every check stay in Core.**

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
- An AI path, or a Lab grant without owner authentication, can never approve a source, because the only writer of `Approved` is the owner-authenticated action.
- The migration is additive, so rollback means dropping three new tables. No existing table changes.

## Owner decisions (2 December 2026)
The owner answered "1 yes 2 no" to the two questions this record first asked.
1. **Approval surface: yes, on the phone.** Owner controls are offered in Lab mode on the phone as well as in the browser, with owner authentication on each action, as described above.
2. **Always re-approve after a new terms check: no.** Re-approval is needed only when the licence, the allowed operations or the private-use flag changes.
