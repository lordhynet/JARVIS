# ADR 0093 — Settle held AI charges from OpenAI's own cost figures

Status: Proposed (design only), 18 Dec 2026
Owner request (18 Dec): "can't we get usage directly from openai to make it dynamic" → "Yes".

## 1. Problem

When Core cannot tell what a paid call used, it keeps the call's full reservation as a hold (`ProviderAttemptOutcome.Uncertain`,
`ActualUsd = null`). That is the right default, because a lost outcome must never make spending look smaller than it was. The only way
to release a hold today is the owner's manual reconcile (`POST /usage/charges/{id}/reconcile`, "CONFIRM VERIFIED CHARGE" and an
evidence text). That needs the owner to read OpenAI's usage page and type a figure for each charge.

On 18 Dec 2026 seven voice windows were held at £12.51 each (£87.57) while each one actually cost cents or nothing: three ran on an
expired key, and four ended within two seconds because the laptop microphone failed. Together the holds exhausted the £100 month and
voice was refused.

#416 removes the commonest case (a window that sent the provider nothing billable now settles at zero). This ADR covers the holds that
remain: a call that did send audio or ask for a reply, and then lost its outcome.

## 2. Decision

Core reads OpenAI's organisation cost figures once a day, with a separate **read-only admin key** the owner creates. It uses them to
settle held OpenAI charges for days that are closed. It never raises a charge above its hold, and it never touches charges that already
have an outcome.

### 2.1 Source

- OpenAI Costs API: `GET https://api.openai.com/v1/organization/costs`, daily buckets (`bucket_width=1d`), filtered to the project JARVIS
  uses (`project_ids`, from configuration) and grouped by `line_item`. Reading it is free.
- Authentication: `OpenAI:AdminKey`, kept in the same secret configuration as `OpenAI:ApiKey`. It is never logged or returned by any
  endpoint, and it is sent only to `api.openai.com`. The owner creates it with the narrowest read scope OpenAI offers for usage and
  costs. If no admin key is configured, the job does nothing and nothing changes.
- To verify in slice 1, against the live API with the owner's key: the exact scope name, how long the figures lag, whether realtime
  audio has its own line item, and whether an amount for a closed day can still change. The design below assumes daily totals that
  are stable 48 hours after the day ends, and slice 1 checks that assumption.

### 2.2 Settling one closed day D (UTC)

D is closed when it ended more than 48 hours ago (`Reconciliation:OpenAiCostsSettleAfterHours`, default 48).

1. **Provider total.** P = OpenAI's cost for D for the JARVIS project, in USD, over all line items.
2. **Known part.** K = the sum of `ActualUsd` over OpenAI reservations on D that already have an outcome (Core settled them from the
   provider's reported usage, or the owner reconciled them).
3. **Held charges.** H = OpenAI reservations on D with `ActualUsd = null` whose attempt is Uncertain (voice) or Dispatched for longer
   than the job's in-flight limit. The total held is ΣR, where R is each charge's `ReservedUsd`.
4. **Unexplained cost.** U = max(0, P − K).
5. **Settle.**
   - If U ≤ ΣR: settle each held charge at U × R / ΣR (its share by reservation size), rounded up to the cent. Each charge then counts
     at most its own hold, and the day's total matches OpenAI's figure.
   - If U > ΣR, so OpenAI charged more than Core held: settle nothing. Raise a budget alert ("OpenAI charged $X more than JARVIS
     held on D") and set `ReconciliationRequired`, so paid AI pauses until the owner looks. A gap like this means spending happened
     outside Core's accounting, and must never be hidden.
6. **Record.** Each settlement is a `UsageReconciliation` with actor `system:openai-costs`, evidence
   `"OpenAI Costs API, project <id>, <D>, P=$…, K=$…, share of U=$…"`, and the fetch time. It is idempotent per (day, charge), and a
   second run for the same day changes nothing.

Per-call attribution within a day is not available from OpenAI. Splitting by reservation size is a stated approximation: it is exact
for the day's total and the month's ceiling, and it never moves a cost from one day to another.

### 2.3 What it never does

- It never settles a charge above its reservation, and never lowers a charge that already has an outcome.
- It never touches the current day or an open day, or another provider's charges.
- It never changes rate cards, ceilings, approvals or the £100/£200 policy. Budget checks still use the hold until settlement.
- It never acts when the fetch fails, the project id is missing, the currency is not USD, or the figures look inconsistent (for
  example, a negative amount or a day missing from the response). In those cases holds stay where they are.

### 2.4 Owner view

The budget page lists charges settled by this job under "Settled from OpenAI's figures", with the evidence text. The owner can still
reconcile any charge by hand. A manual reconciliation before the job runs wins, because the job only reads charges that are still held.

## 3. Slices

1. **Reader (no writes).** `OpenAiCostsClient` covers paging, the 48-hour rule and validation. It records a day's figure on the budget
   page as "OpenAI says $X for D", with no settlement. Tests use a fixture HTTP handler. Slice 1 also checks the assumptions in
   §2.1 against the owner's real admin key: one read, free.
2. **Settler.** The algorithm in §2.2 runs inside one runtime transaction: idempotence, the U > ΣR alert and pause, and the
   rounding rule. Tests cover memory and PostgreSQL, the boundaries (U = 0, U = ΣR, U > ΣR) and concurrent manual reconciliation.
3. **Schedule.** The daily job runs once the day is closed, using the existing background-job pattern (no new infrastructure).
   It is off unless `OpenAI:AdminKey` and `OpenAI:ProjectId` are both set.

## 4. Interim (before slice 2)

The owner may settle the holds from 18 Dec once, with the slice-1 reader or the usage page: the existing manual reconcile, with the
figure as evidence.

## 5. Privacy and security

- The admin key gives read access to the organisation's spending. It is secret configuration, never in the database, logs or
  responses. The OpenAI rule that keys are only sent to `api.openai.com` is enforced in the client, not left to configuration.
- Cost figures are amounts per day and per line item only. No prompts or content are read.
- The job's settlements are visible and reversible by the owner. A failed or inconsistent fetch leaves holds unchanged.
