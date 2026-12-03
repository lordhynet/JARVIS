# ADR 0044: Lab paid analysis uses the existing usage accounting

Status: **accepted** by the owner on 3 December 2026 (with the answers to ADR 0048). Proposed 30 November 2026 (Engineering Lab Phase 0; closes review finding EL3).

## Context
The addendum says "expire abandoned reservations". `UsageBudget` keeps the **maximum** for any work whose outcome is unknown: `Dispatched` and `Uncertain` attempts keep their hold until authoritative reconciliation. Only the voice-specific, conditional discard (`DiscardUndispatchedAsync`) releases a still-`Preparing`, unsettled attempt, and only with proof it never left Core. A time-based expiry would refund charges that may have been incurred.

## Decision
- Diagram analysis, like any Lab paid call, reserves through the **existing** composite path: `ICoreTransaction.ReserveUsage`, the shared `UsageBudget.Reserve` decision, a provider attempt and a GBP commitment. It uses the owner's existing global policy. There's no Lab ledger and no Lab sub-cap beyond the global ceiling.
- **Release only on proven non-dispatch:**
  - the analysis adapter gets its own small state machine (`Preparing`, then `Dispatched`, then settled), with a known-undispatched cancellation equivalent that the reviewer must approve for that adapter;
  - the voice discard isn't reused or relabelled for non-voice work.
- **No time-based refund:** "abandoned" `Preparing` work may be released only by that reviewed known-undispatched path. Crash or timeout after dispatch, or unknown usage, leaves the full reservation, attempt and commitment in place until reconciliation settles it.
- **Fail closed:** provider errors and the global paid pause refuse new analysis. Analysis is never queued offline or replayed on reconnect (ADR 0043).
- **Routing and quality:** model choice follows the existing provider-neutral routing. Cost optimisation must not silently lower analysis quality, and the route used is recorded with each interpretation.

## Required tests (with the Phase 2 analysis adapter)
- **Cancellation and crashes:** known-undispatched cancellation (released); a crash before dispatch (released only through the reviewed path); a crash after dispatch (held).
- **Settlement:** a timeout with unknown usage (held); a genuine provider-zero settlement; a late settlement.
- **Retries and concurrency:** a duplicate retry (one reservation); concurrent reservations at the ceiling.
- **Pause:** the global paid pause refuses.
- **Holds:** uncertain cleanup leaves the reservation, attempt and GBP commitment unchanged, and new work still sees the held maximum.
- No real provider call or paid smoke test is used.
