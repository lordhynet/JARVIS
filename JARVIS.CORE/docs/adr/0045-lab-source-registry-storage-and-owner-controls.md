# ADR 0045: Lab source registry storage and owner controls

Status: accepted (Engineering Lab Phase 2). Date: 2 December 2026. The owner's two decisions of 2 December 2026 are recorded below. Implemented in #103 to #109 and #135. Not deployed.

## Context
The source registry's rules (`SourceRegistryPolicy`, #98) and the ingestion pipeline (#101) are merged, but the registry exists only in code: the seed list is a static array and nothing records the owner's approvals. Supplement §3 needs owner-scoped storage with these properties:
- Approving, pausing and excluding a source are **owner** actions.
- A terms check is a recorded fact: what was read, when, by whom, and the evidence found.
- §4.1: stale permission is refused. The pipeline must decide on the registry's current state, never on a copy held by a caller.

Further constraints:
- **CLAUDE.md §5:** a database definition must never be treated as permission to execute code or grant new privileges.
- **ADR 0042:** no owner credential on the phone.
- **ADR 0043 and the privacy model:** owner-scoped writes are fenced by the privacy epoch, and an erased Core accepts no writes until it is reopened.

Today the registry types live in `Jarvis.Api/Ingestion`. `Jarvis.Persistence` depends on `Jarvis.Orchestrator`, not on `Jarvis.Api`, so storage can't refer to those types where they are.

## Decision
**Where the domain types live.** `SourceOperation`, `SourceState`, `TermsCheck`, `SourceEntry`, `SourceRegistryPolicy` and `SourceRegistrySeed` move to `Jarvis.Orchestrator/Lab`. The move changes namespaces only, not behaviour. The fetch transport and the pipeline stay in `Jarvis.Api/Ingestion`.

**Records (new; additive migration):**
- **`LabSource`**, keyed by `(OwnerScope, Key)`, where `Key` is the stable lowercase key. Its fields:
  - `Name` and `Root` (absolute https, stored as written);
  - **`NormalizedRoot`**: `Root.AbsoluteUri` lower-cased, the same comparison as `Problems(registry)`. There's a **unique index on `(OwnerScope, NormalizedRoot)`**, so roots differing only in case can't coexist.
  - `State`, `Requested` (the operation flags) and `NeverFetch`;
  - `Revision` (a concurrency token) and `NextSequence`;
  - `CreatedAt` and `UpdatedAt`.
- **`LabSourceTermsCheck`**, keyed by `(OwnerScope, Key, Sequence)`, append-only. Its fields: `CheckedOn`, `TermsUrl`, `Reviewer`, `Licence`, `Evidence`, `Allowed`, `PrivateUseOnly` and `RecordedAt`.
  - **The current terms check is the row with the highest `Sequence`.** It never depends on timestamps.
  - `Sequence` is taken from `LabSource.NextSequence` under the same revision fence, so it's strictly increasing per source.
- **`LabSourceChange`**, keyed by `(OwnerScope, Key, Sequence)`, append-only and content-free. Its fields: the action, the from-state, the to-state, the resulting revision, and the time. It uses the same `NextSequence`, so changes and terms checks interleave in one order.

**Who may change what.** Every action below is owner-only.
- `OwnerScope` is derived solely from the authenticated `CoreOwner` principal, never from a request body.
- Each action names the source's base `Revision`. A stale base is refused with a conflict, and nothing is written.
- Each runs in one `ICoreTransaction` fenced by the current privacy epoch, so it's refused while Core is erased or across an erasure boundary.

| Action | Preconditions | Effect |
|---|---|---|
| Add a source | `Problems(candidate)` is empty; `Key` and `NormalizedRoot` are both unused; admission caps not reached | New row, `Proposed`. A terms check may be recorded with it, under the same rules as below. |
| Record a terms check | The source isn't `Excluded`; `Problems(source with this terms check)` is empty, otherwise refused (400) with nothing written | Appends a terms row. An `Approved` source returns to `Proposed` **only on a material change**: see below. |
| Approve | `Problems(entry)` is empty; **a terms check is recorded**; **`!NeverFetch`**; and `MayFetch(entry with State = Approved)` is true | `Approved` |
| Narrow `Requested` | none | Same state |
| Widen `Requested` | none | `Proposed`: new operations always need the owner's approval |
| Set `NeverFetch` | none | Same state; the source becomes link-only at once. **It can never be cleared.** |
| Pause, exclude, restore to proposed | none | That state |
| Change `Key` or `Root` | Not allowed | A different root is a different source: exclude the old one and add a new one. |

- **Material change, the owner's decision of 2 December 2026:**
  - A new terms check is material when it differs from the current one in its `Licence` (compared trimmed and case-insensitively), its `Allowed` operations (any difference, including a widening), or `PrivateUseOnly`.
  - A different `TermsUrl`, `Reviewer`, `Evidence` or `CheckedOn` is **not material**. The row is still recorded as evidence.
  - A recheck confirming the same terms keeps the approval.
- **Admission caps**, in the style of `LabNotebookService`:
  - at most **500 sources** per owner;
  - at most **200 terms checks** per source;
  - at most **2,000 change rows** per source.

  When a cap is reached, the action is refused (409), nothing is written, and no history is dropped.
- **No path is offered to AI tools, agents or natural-language commands.** A Lab device grant (ADR 0042) is not owner authority.

**Owner controls on the phone. Owner decision, 2 December 2026: offered on the phone (Lab mode) as well as in the browser.**
- **No owner credential, API key or long-lived owner session is ever stored on the phone** (ADR 0042).
- A phone owner action needs a **per-action owner step-up**, in addition to the device credential and Lab grant. It's a short-lived proof, verified by Core, for exactly one action. It's bound to:
  - the device;
  - its current credential;
  - the phone being unlocked;
  - the privacy epoch;
  - the target `(Key, Action, BaseRevision)`.
- **The step-up mechanism needs its own reviewed design record before any phone approval route or screen is built.**
- Storage, the Core service layer and the browser controls (existing `CoreOwner` authentication) don't depend on it and can proceed.
- A Lab grant alone, a locked phone or another device can never approve. Decisions stay in Core.

**Reads at decision time: no transaction is ever held across network I/O.**
1. **Before the fetch:** a short `ICoreTransaction` reads the registry snapshot and the privacy epoch, then commits **before** any DNS lookup or connection. The pipeline evaluates `SourceRegistryPolicy` on that snapshot.
2. **The fetch** runs entirely outside any database transaction or lock.
3. **After the fetch** (the `SourceVersion` and ingestion-jobs slice): a second `ICoreTransaction` re-reads the source's current state, its current terms-check sequence and the privacy epoch before anything is stored or any downstream work is created. If, while the fetch was in flight, the source was paused, excluded, narrowed, or given a material terms change, or an erasure boundary passed, **the result is discarded with no write.**

**Seed import:**
- **Skipped while Core is erased.** It runs idempotently at start-up when Core isn't erased, and again at the end of `ReopenAsync`.
- It inserts a seed entry, and its initial terms check if it has one, **only when that key is absent**, and always as `Proposed`.
- It never modifies an existing row and never appends a terms check to an existing key, so an approved source keeps its approval across restarts.
- It never approves.

**Privacy:**
- Sources, terms checks and changes are added to the data export as additive fields.
- Whole-Core erasure deletes all three tables.
- The privacy summary gains an additive source count, written only when non-zero, as for `LabNotebooks`.
- After `ReopenAsync`, the seed reappears, all `Proposed`.

**Not decided here, left to later slices:**
- the phone step-up design record;
- the browser and phone control screens;
- `SourceVersion`, which stores fetched content with its hash;
- ingestion jobs and quarantine.

## Consequences
- The first real fetch (V12-06) needs only the owner to approve `google-sre-book` through the browser controls, and no code change.
- An AI path, or a Lab grant without the owner step-up, can never approve a source, because the only writer of `Approved` is an owner-authenticated action.
- Network I/O never holds Core's locks, and a fetch that overlaps a pause, exclusion or erasure stores nothing.
- The migration is additive, so rollback means dropping three new tables. No existing table changes.

## Owner decisions (2 December 2026)
The owner answered "1 yes 2 no" to the two questions this record first asked.
1. **Approval surface: yes, on the phone.** Owner controls are offered in Lab mode as well as in the browser, using a per-action owner step-up whose mechanism is designed separately. The browser comes first only because that design is pending.
2. **Always re-approve after a new terms check: no.** Re-approval is needed only on a material change: the licence, the allowed operations or the private-use flag.
