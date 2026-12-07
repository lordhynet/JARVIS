# ADR 0068: Forge opportunity and evidence registers, and the financing gate (F8)

Status: **proposed** (7 December 2026). Forge stage F8 (`docs/forge/F0_INVENTORY.md`: "Opportunity and evidence registers, and the
financing gate"; requirements in the Forge master addendum §16–17 and the architecture guide §12.5, §13, §14). **Design only; not
buildable until its prerequisites hold.** Each implementation slice needs its own exact-source review.

## Context

- The addendum defines an **opportunity** (geography, customer segment, buyer evidence, problem, price hypothesis, competitors,
  regulations, capital required, cycle length, unit economics, FX, downside, evidence URLs and dates, next validation action,
  decision) moving through `Research → BuyerDiscovery → Validated → PilotApproved → Pilot → Repeatable → ScaleReview`, with rejected
  and paused paths kept. "Never mark validated based only on agent opinion. Stage gates require user approval."
- The **financing gate** is a checklist: buyer verified; written specifications and order; independently checked supplier and costs;
  positive stressed contribution margin; adequate liquidity and personal repayment capacity even if the business fails; lawful
  immigration status; lender's written approval of the actual use; separate books and dual payment control.
- The architecture guide (§12.5, §13): only the owner moves stages; the gate stays blocked until every check is met; **JARVIS never
  applies, borrows, pays or contacts anyone**. Wealth data is a **protected class from its first persistence** (ADR 0032 envelopes);
  "metadata only until the vault" minimises what is stored but never allows sensitive metadata in clear text.
- No Forge register code exists. ADR 0032/0034/0036 provide protected revision storage and export; their entry gates (E1 export,
  D1 database-plus-key recovery rehearsal, owner step-up, retention) still apply to any real entry.

## Prerequisites (this ADR does not ship until they hold)

1. **ADR 0032 E1, ADR 0034 and ADR 0036 entry gates:** authorised decrypted export of every retained protected revision, D1
   operational recovery (owner-run, synthetic tests don't count), owner step-up and retention. The same gates as ADR 0065.
2. **Owner decision:** which fields are protected (proposed: all of them; see Decision 2).

## Decision (proposed)

1. **Two protected record kinds** in ADR 0032 revision storage, owner-scoped, revisioned, idempotent by request id, in protected
   export and erasure, with **no plaintext columns** beyond the existing envelope metadata:
   - `ForgeOpportunity`: the addendum's fields as a typed payload (text bounded, amounts as decimal plus ISO currency, dates as
     `DateOnly`), plus `stage`, `stageHistory` (from, to, at, owner note) and `decision`.
   - `ForgeEvidence`: **metadata only** (no documents until the F10 vault): title, kind (`buyer`, `supplier`, `price`, `regulation`,
     `lender`, `other`), source reference (URL or a free-text citation), the date of the source, who recorded it (`owner` or
     `agent-research`), an `estimate` flag, and links to opportunities or goals.
2. **Everything is protected** (proposed): business plans, prices, capital and buyer identities reveal wealth and intent as much as a
   balance does. A record's existence is visible only as an opaque id in the protected store.
3. **Stage moves are owner commands only**, under owner step-up: the next stage, a pause or a rejection (with a note); no skipping
   forward. Moving to `Validated` requires at least one evidence record of kind `buyer` recorded by the owner (agent-recorded
   evidence alone never validates). No agent, workflow or model may change a stage.
4. **The financing gate** is a per-opportunity checklist of the eight checks above, each set only by the owner with a link to
   supporting evidence. The gate is **open only when all eight are true and the opportunity is at least `PilotApproved`**; otherwise
   it shows which checks are missing. Opening it does nothing: it is a statement for the owner. **JARVIS never applies for, borrows,
   pays, transfers or contacts anyone**, and no tool or workflow gains such an ability from this ADR.
5. **Agent research (later slice, paid):** an agent may add `ForgeEvidence` with `agent-research` and `estimate` flags, dated primary
   sources only, through the existing reasoning seam and budget. It never edits opportunities, stages or the gate.
6. **Surfaces:** owner-only browser views behind `Forge.Enabled`; nothing in the spoken briefing, model context, Android or any
   unattended display (architecture guide §18: no private debt or immigration details on unattended screens).
7. **No provider call, money movement or external contact** in slices 1–3.

## Checks the slices must carry

- No plaintext column or log line holds any opportunity or evidence field; export and erasure include both kinds.
- Stage rules: owner only, one step at a time, pause and reject from any stage, `Validated` needs owner-recorded buyer evidence,
  replay by request id, stale revision is a 409.
- Gate: closed with fewer than eight checks or before `PilotApproved`; lists missing checks; opening it changes nothing else.
- Nothing reaches `core_briefing`, agent context, Android or display snapshots.

## Slices (after the prerequisites)

1. The two protected kinds, payloads, export and erasure.
2. Owner commands (create, edit, stage moves, evidence, gate checks) with step-up, and read models.
3. The browser views.
4. Later: agent research evidence (paid, budgeted, owner-enabled).

## Owner questions

1. Protect every field (proposed), or allow non-sensitive labels (for example a country) in clear for filtering?
2. Is one owner-recorded buyer evidence record enough for `Validated`, or should it be more (for example two independent buyers)?

## Rejected

- **Plaintext metadata columns for search or filtering:** they leak wealth and intent; the owner's register is small enough to
  decrypt and filter in memory.
- **Agent-driven stage moves or gate checks:** the requirement forbids validation by agent opinion.
- **Any automated financial action:** out of scope permanently.
