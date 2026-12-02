# ADR 0046: owner step-up on the phone for Lab source controls

Status: proposed (Engineering Lab Phase 2). Date: 2 December 2026. **Needs an owner choice between the options below before any code.**

## Context
ADR 0045 records the owner's decision that the source registry controls (approve, pause, exclude and the rest) are offered on the phone in Lab mode as well as in the browser. It also sets the limits:
- no owner credential, API key or long-lived owner session is ever stored on the phone (ADR 0042);
- each phone action needs a **per-action owner step-up**, verified by Core, bound to the device, its current credential, the unlocked state, the privacy epoch and the target `(Key, Action, BaseRevision)`;
- decisions stay in Core.

What exists today:
- **Browser controls** (#107, #109) use the `CoreOwner` policy.
- **Owner step-up in the browser** (`OwnerAuthorization`, `BrowserOwnerAccess`): an enrolled owner browser presents the separate owner management key once and receives a short-lived, scoped elevation token. The token is bound to that browser's device credential and the privacy epoch. The key itself is never stored in the browser.
- **The phone** authenticates as a companion device (`jarvis_actor = companion`) with a device credential. Lab routes also need a current Lab grant and an unlocked phone (`CoreLabDevice`).

The registry's worst case is bounded: approving a source lets JARVIS fetch public pages from that one site under the ingestion controls. It can't spend money, reach private data or run code.

## Options

### Option A: type the owner management key on the phone for each action
- The phone sends the existing owner key in a header with the action, and Core checks it as `OwnerAuthorization.RequireCredential` does. The app keeps it only in memory for that one request.
- **For:** no new secret, and it reuses a reviewed check.
- **Against:**
  - the most powerful credential in JARVIS passes through the phone's keyboard and app memory every time;
  - a 32+ character key is impractical to type;
  - it's closest to what ADR 0042 forbids.
- **Not recommended.**

### Option B: ask on the phone, confirm in the browser
- The phone records a *request* ("approve google-sre-book at revision 3"). Nothing changes until the owner confirms it in the browser panel.
- **For:** no owner secret ever touches the phone, and it's the smallest change.
- **Against:** it isn't approval on the phone. The owner still needs the browser for every approval.

### Option C: a dedicated Lab-sources PIN (recommended)
- **A separate secret:** the owner sets a Lab-sources PIN on Core (6 to 12 digits, stored only as a salted slow hash). It's **not** the owner management key, and it authorises **only** the scope `lab.sources.manage`.
- **Two requests per action:**
  1. **Challenge.** The phone sends `(Key, Action, BaseRevision)` and Core returns a one-time challenge. The challenge is bound to the device, its current credential fingerprint, the privacy epoch and that exact target. It's valid for 2 minutes.
  2. **Proof.** The owner types the PIN. The phone sends the action, the challenge and the PIN over the existing pinned TLS connection. Core checks all of them inside the action's transaction and consumes the challenge, so it works once.
- **Still required:** the device credential, a current Lab grant, the unlocked report and the data epoch, exactly as for other Lab changes.
- **Guessing limits:**
  - 5 wrong PINs lock phone approvals for 15 minutes;
  - 10 wrong PINs disable phone approvals until the owner re-enables them in the browser;
  - every failure is recorded.
- **On the phone:**
  - the PIN is never stored, logged or put on the clipboard;
  - the entry field is excluded from screenshots;
  - it's held in memory only until the request returns.
- **If the PIN leaks:** the attacker also needs the paired, unlocked phone with a live Lab grant. The most they can do is change registry states, and each change is in the audit history and reversible in the browser.
- **Against:** one new secret to set and a small amount of new code (challenge store, PIN check, lockout).

## Decision (proposed)
Adopt **Option C**. Until it's built and reviewed, the phone shows the registry read-only and directs approvals to the browser.

Whatever is chosen, the service keeps refusing a non-owner actor. The phone route passes owner authority only after the step-up succeeds, and the change row records that the action came from the phone.

## Consequences
- ADR 0042 holds: the owner management key and owner sessions never reach the phone.
- New Core state (all additive):
  - one PIN hash in configuration;
  - a small challenge table, or in-memory challenges with expiry;
  - failure counters.
- The browser stays the place to set or reset the PIN and to re-enable phone approvals.

## Question for the owner
Which option: **A** (type the full owner key each time), **B** (ask on the phone, confirm in the browser), or **C** (a separate short PIN just for approving sources; recommended)?
