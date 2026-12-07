# ADR 0067: approving the monthly AI ceiling from the browser

Status: **proposed** (7 December 2026). Owner request: "Raise the budget so we can always finish it". Each implementation slice needs
its own exact-source review. **This ADR changes no budget, limit or setting;** it adds a screen for the owner's own approval.

## Context

- The budget policy (CLAUDE.md §7, `docs/CONFIGURATION.md` "Central GBP authority"): development £10 a month, production target
  £100 a month, increases above £100 need explicit owner approval, maximum £200.
- Core already implements the approval: `POST /api/budget/approvals` (`BudgetApprovalService.ApproveAsync`) accepts only this
  production month, a ceiling above £100 and at most £200 in whole pence, expiry within the month, the current `PolicyHash` and
  `BudgetRevision`, and the typed confirmation `APPROVE MONTHLY AI CEILING`; `…/revoke` takes `REVOKE AI CEILING APPROVAL`.
  Both require `budget.manage` owner authority: the owner key, or the browser's fresh scoped owner elevation (`BrowserOwnerAccess`,
  unlocked in Connections).
- `GET /api/budget/status` returns the environment, month, `PolicyHash`, `Revision`, ceiling, committed amount and approvals. The
  browser's AI workflows panel already reads it, but there is **no screen to approve or revoke**, so today the owner must craft the
  request by hand.
- "Always" can't be honoured literally: approvals are deliberately month-bound and expire at the month's end (no standing raise).

## Decision (proposed)

1. **A "Monthly AI ceiling" card in the AI workflows panel** (`modules.js`), shown only when `/budget/status` is ready:
   - current month, ceiling, committed, and the active approval (amount, expiry) if any;
   - in **production**: an amount field (£100.01–£200.00, whole pence, default £200.00), the expiry fixed to the month's end
     (shown, not editable), the exact confirmation phrase to type, and an **Approve** button; an active approval has **Revoke**.
   - in **development**: a plain line that development can't be raised (the server rule), and no controls.
2. **Requests** carry a fresh `RequestId`, the `PolicyHash`, `Month` and `Revision` from the status just shown, and the typed phrase
   exactly as entered (Core checks it; the browser never fills it in). A 409 (policy or revision changed) reloads the status and
   asks the owner to review again; a 403 says to unlock `budget.manage` owner access in Connections. No retry is automatic.
3. **Authority stays on Core:** the browser holds no owner key; it relies on the existing scoped elevation. Nothing is cached in
   browser storage. Text uses `textContent` only.
4. **A reminder, not automation:** the card says the approval ends with the month and must be approved again next month. JARVIS
   never approves on its own, and no provider is called.

## Checks the slice must carry

- Browser tests with a fixture API: production shows the form; development shows no controls; the request body carries the status's
  hash, month and revision, the typed phrase unchanged, a whole-pence amount and the month-end expiry; amounts outside £100.01–£200
  are refused before sending; 409 reloads and re-asks; 403 explains unlocking; revoke sends its own phrase; stale replies after
  `clear()` are discarded.
- No change to Core's rules, endpoints or settings.

## Slices

1. The card, approve and revoke, with the browser tests.

## Rejected

- **A standing (multi-month) raise:** the policy makes each increase month-bound on purpose.
- **Raising the limit in configuration:** the ceiling above £100 is an owner approval with an audit record, not a setting.
