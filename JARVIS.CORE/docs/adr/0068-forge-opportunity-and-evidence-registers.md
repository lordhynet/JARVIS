# ADR 0068: Forge opportunity and evidence registers, and the financing gate (F8)

Status: **proposed, revision 2** (7 December 2026). R2 answers ADR68-M1 (stage table, gate integrity) and ADR68-M2 (storage,
bounds, the agent-research boundary). Forge stage F8 (`docs/forge/F0_INVENTORY.md`: "Opportunity and evidence registers, and the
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

1. **Two protected record kinds**, each with its own dedicated ADR 0032 revision table keyed by
   `(ownerScope, programmeId, recordId, revision)`, **programme-scoped** (purged with the programme and by full Core erasure),
   idempotent by request id, in protected export, with **no plaintext columns** beyond the existing envelope metadata. Each revision's
   encrypted JSON stays inside `ForgeProtectedJson`'s 64 KiB ceiling, enforced by these bounds: at most **200 opportunities** and
   **2,000 evidence records** per programme; text fields at most 2,000 characters (titles 200); at most 20 evidence links per
   opportunity check and 50 links per evidence record; `stageHistory` at most 100 entries (older entries beyond that are refused, not
   silently dropped). Reads use a new bounded **latest-revision list** per kind (at most the caps above), decrypted in memory for the
   owner's view; there is no plaintext index to filter by.
   - `ForgeOpportunity`: the addendum's fields as a typed payload (text bounded, amounts as decimal plus ISO currency, dates as
     `DateOnly`), plus `stage`, `stageHistory` (from, to, at, owner note) and `decision`.
   - `ForgeEvidence`: **metadata only** (no documents until the F10 vault): title, kind (`buyer`, `supplier`, `price`, `regulation`,
     `lender`, `other`), source reference (URL or a free-text citation), the date of the source, who recorded it (`owner` or
     `agent-research`), an `estimate` flag, and links to opportunities or goals.
2. **Everything is protected** (proposed): business plans, prices, capital and buyer identities reveal wealth and intent as much as a
   balance does. A record's existence is visible only as an opaque id in the protected store.
3. **Stage moves are owner commands only**, under owner step-up, each with an expected revision and a note. The full table:
   - **Forward one step** along `Research → BuyerDiscovery → Validated → PilotApproved → Pilot → Repeatable → ScaleReview`; no skipping.
   - **Pause** from any active stage, recording `pausedFromStage`; **Resume** from `Paused` back to `pausedFromStage` only.
   - **Reject** from any active stage or from `Paused`; `Rejected` is terminal.
   - Moving to `Validated` requires at least one live evidence record of kind `buyer`, recorded by the owner and not an estimate.
   No agent, workflow or model may change a stage.
4. **The financing gate** is a per-opportunity checklist of the eight checks above. The owner sets or **unsets** each check by an
   explicit command, linking supporting evidence. The gate is **open only when** the opportunity is at an **active** stage at or after
   `PilotApproved` (never `Paused` or `Rejected`) **and** all eight checks are set **and** every linked evidence record still
   exists, was recorded by the owner and is not an estimate. Evaluation fails closed: a missing, agent-recorded or estimate link makes
   that check count as unmet. Otherwise it shows which checks are missing and why. Opening it does nothing: it is a statement for the owner. **JARVIS never applies for, borrows,
   pays, transfers or contacts anyone**, and no tool or workflow gains such an ability from this ADR.
5. **Agent research (later slice, paid, needs its own narrow ADR 0032 amendment and review first):** a run may only **write** new
   `ForgeEvidence` records flagged `agent-research` and `estimate`, from dated primary sources, through the existing reasoning seam and
   budget. It never reads or decrypts existing opportunity or evidence records into model context, and never edits opportunities,
   stages or the gate.
6. **Surfaces:** owner-only browser views behind `Forge.Enabled`; nothing in the spoken briefing, model context, Android or any
   unattended display (architecture guide §18: no private debt or immigration details on unattended screens).
7. **No provider call, money movement or external contact** in slices 1–3.

## Checks the slices must carry

- No plaintext column or log line holds any opportunity or evidence field; export and erasure include both kinds.
- Stage rules: owner only; one step forward; Pause then Resume returns to the prior stage; `Rejected` is terminal; `Validated` needs
  owner-recorded, non-estimate buyer evidence; replay by request id; stale revision is a 409.
- Gate: closed with fewer than eight checks, before `PilotApproved`, or while `Paused` or `Rejected` even with all eight set; a check
  linked only to agent-recorded or estimate evidence counts as unmet, as does one whose evidence was deleted; unsetting a check
  re-closes it; opening it changes nothing else.
- Bounds: record caps, field sizes and history length refuse beyond the limits; every revision fits the 64 KiB ceiling; deleting the
  programme purges both tables.
- Agent research (slice 4): runs never decrypt existing protected rows.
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
