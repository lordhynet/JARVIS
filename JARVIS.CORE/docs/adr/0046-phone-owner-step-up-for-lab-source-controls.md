# ADR 0046: owner step-up on the phone for Lab source controls

Status: accepted, option C (Engineering Lab Phase 2). Date: 2 December 2026. **The owner chose option C on 2 December 2026 ("Phone approval choice c").** Implemented in #117 to #124 and #129, in Core, the browser and the Android app. Not deployed, and not yet used on a device.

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
- **A separate secret:** the owner sets a Lab-sources PIN (6 to 12 digits). It's **not** the owner management key. It authorises **only** the scope `lab.sources.manage`, and it's never accepted on any other route.
- **How the PIN is stored:**
  - in Core storage, not in configuration, so the browser can set and reset it;
  - as PBKDF2-SHA256 with at least 600,000 iterations and a random salt of at least 16 bytes;
  - compared in constant time.
- **Who can manage it:** setting, resetting, disabling the PIN, and re-enabling phone approvals after a lockout, all need the existing **browser owner step-up** (a new `CoreOwnerStepUp` scope, `lab.sources.pin`, added to the browser's allowed scopes). Plain `CoreOwner` isn't enough.
- **Two requests per action:**
  1. **Challenge.** The phone sends the action it wants. Core returns a one-time challenge, valid for 2 minutes, bound to all of:
     - the device and its current credential fingerprint;
     - the privacy epoch;
     - the target `(Key, Action, BaseRevision)`;
     - **a hash of the action's payload** (SHA-256 of its canonical form: the terms check for a terms action, the operations for a request change, the new source for an add; empty for actions without a payload).
  2. **Proof.** The owner types the PIN. The phone sends the action, the challenge and the PIN over the existing pinned TLS connection.
- **Challenges** are held in memory:
  - at most one active per device;
  - issuance is rate-limited;
  - they're cleared on restart, erasure, credential rotation and grant revocation.
- **Verification is its own committed step, before the action:**
  1. Core checks the lockout state, the challenge and the PIN.
  2. It **consumes the challenge whether the PIN is right or wrong**, so there's exactly one guess per challenge.
  3. It **commits** the failure counter or the success **before** any refusal is returned. A wrong PIN can therefore never roll back its own count.
  4. Only after a committed success does the action's transaction run. That transaction re-checks the Lab grant, the unlocked report, the epoch, the revision and the payload hash atomically, as for every other Lab change.
- **Guessing limits**, stored in Core so a restart doesn't reset them:
  - 5 wrong PINs lock phone approvals for 15 minutes;
  - 10 wrong PINs disable phone approvals until the owner re-enables them in the browser with step-up;
  - every failure is recorded.
- **Erasure:** whole-Core erasure deletes the PIN, the counters and any challenges. After a reopen, phone approvals stay off until the owner sets a PIN again.
- **On the phone:**
  - the PIN is never stored, logged or put on the clipboard;
  - the entry field is excluded from screenshots;
  - it's held in memory only until the request returns.
- **Authority and audit:**
  - a companion device never becomes `Owner`. The service gets a distinct **verified phone step-up** actor (device id plus the proven scope), and the registry service accepts either the owner or that actor.
  - `LabSourceChanges` gains a nullable `Origin` column through an additive migration: null for the browser owner, the device id for a phone step-up. Each change therefore records where it came from.
- **If the PIN leaks:** the attacker also needs the paired, unlocked phone with a live Lab grant. The most they can do is change registry states, and each change is in the audit history and reversible in the browser.
- **Against:** one new secret to set, and new code (challenge store, PIN store and check, lockout, one migration).

## Decision
**Option C, chosen by the owner on 2 December 2026.** Until it's built and reviewed, the phone has no source-registry view or controls, and the registry is managed in the browser only. A read-only phone view may come with the phone slices; it isn't built. If the owner prefers no PIN, **Option B** is the fallback, since it needs no secret on the phone at all.

## Consequences
- ADR 0042 holds: the owner management key and owner sessions never reach the phone, and the PIN is useless outside this one scope.
- New Core state, all additive:
  - a stored PIN record (hash, salt, iterations, failure count, lock time, enabled flag), included in whole-Core erasure;
  - in-memory challenges;
  - an `Origin` column on `LabSourceChanges`.
- A new browser step-up scope, `lab.sources.pin`, and a small browser control to set or reset the PIN and re-enable phone approvals.

## Owner decision (2 December 2026)
The owner answered **C**. The question as asked: which option: **A** (type the full owner key each time), **B** (ask on the phone, confirm in the browser), or **C** (a separate short PIN just for approving sources; recommended)?
