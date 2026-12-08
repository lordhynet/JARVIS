# ADR 0077: the career, finance and health agents

Status: **proposed** (8 December 2026). Owner request: "Deploy first then handle career health and finance agent". Requirements
§"Specialist agents" (Career Agent, Finance Agent, Health/Fitness Coach: all "Planned extension") and the remaining-work audit
("Career agent: Partial … no role research or monitoring"; "Finance … health/fitness agents: Missing … Me (design) + You (data
consent)"). Each implementation slice needs its own exact-source review. Owner answers below gate the finance and health slices.

## Requirements as written

- **Career Agent:** "Track approved job goals, research suitable roles, prepare application material, monitor application/recruiter
  follow-ups and coordinate interview preparation."
- **Finance Agent:** "Support budgets, debt/tuition goals, spending analysis and financial planning using only explicitly
  connected/authorised data; sensitive actions require confirmation."
- **Health/Fitness Coach:** "Support wellness, activity and fitness goals only with explicitly authorised data and conservative action
  boundaries."

## What exists (to extend, not duplicate)

- **Agent runtime:** `AgentRuntime`, durable runs and tasks, the tool gateway, owner approval for actions, the global AI budget and
  reservations, retention (ADR 0075), and `AgentSpecialistCatalog` (one descriptor per `AgentRole`).
- **Career:** `AgentRole.CareerPlanner`, the `career-plan` workflow (CareerPlanner + Review, paid, consent-gated), goals, the job
  applications board (`JobApplication`: company, role, link, status history, applied-on, next follow-up), CV Attack, interview prep,
  debriefs and public research (`core_public_research`).
- **Finance and health:** nothing beyond the generic `PersonalPlanner`, goals and the `payments-fintech` study domain. No finance or
  health records exist.
- **Protected storage:** ADR 0032 encrypted owner records; real entry is gated on D1 (the owner's restore drill, ADR 0073).

## Decision (proposed)

### Career agent (slices 1–3, no new data class)
1. **Follow-ups from the board:** a daily, free (no model) check of `JobApplication.NextFollowUp`: due or overdue applications become
   one private notification each (category `Career`, quiet hours respected), and appear in the morning briefing. Nothing is sent to
   anyone; the owner acts.
2. **Role research on request:** "research roles like <role> in <place>" runs the existing `career-plan` workflow with the Research
   role's public grounded search, inside the global budget and consent, producing a short brief saved as a workflow artifact
   (retention `ArtifactDays`). It never logs in anywhere, scrapes behind auth, or applies.
3. **Application material:** for one board entry, a tailored CV summary and cover-note draft from the owner's Story Bank and CV claims
   (only claims marked verified), reviewed by the Review role, returned as a draft the owner copies. Never submitted by JARVIS.

### Finance agent (slices 4–5, owner-gated)
4. **New role `FinanceCoach`** with only the template and reasoning capabilities (no device or payment actions, ever). It works on
   figures the owner states in the conversation, and on goals (for example a tuition or debt goal) as plain goals; it gives budgeting
   arithmetic, plans and explanations, with a fixed disclaimer that it is not regulated financial advice. Nothing financial is stored
   except the conversation itself under existing retention.
5. **Stored finance records** (monthly budget lines, debt balances): **protected records** (ADR 0032 pattern), so this slice waits for
   D1 and the owner's answer on data sources. Bank or card connections are **out of scope** without a separate design and consent.

### Health agent (slices 6–7, owner-gated)
6. **New role `HealthCoach`** with the template and reasoning capabilities only: activity and wellness goals, habit plans and gentle
   check-ins built on goals and timers. It never diagnoses, never gives medication or dosage advice, and directs anything clinical to
   a professional; a fixed safety line is part of its instructions and tested.
7. **Stored health records** (for example weekly activity minutes, sleep hours the owner types in): protected records, waiting for D1
   and the owner's answer. Health app or wearable connections are out of scope without a separate design and consent.

### Common rules
- **Paid model use** for finance and health runs only with the owner's existing per-run cloud consent; the data class is `Personal`;
  prompts include only what the owner supplied in that run or the protected records the owner selected.
- **No external actions:** no payments, transfers, purchases, bookings, messages or health-service contact.
- **Budget:** every model call reserves against the global AI budget; nothing raises it.
- **Retention:** new stores get a `RetentionCatalog` class (ADR 0075) in the slice that adds them.

## Checks the slices must carry

- Career follow-ups: due and overdue entries notify once per day each, respect quiet hours, and include nothing sent externally.
- Role research and material drafts: run only with consent inside the budget; drafts use only verified claims; nothing is submitted.
- Finance and health roles: the capability list excludes every device and action capability; their instructions contain the fixed
  disclaimer or safety line; a test refuses a dosage or diagnosis request with the safety line.
- Protected finance and health records: refused until protected entry is enabled after D1.

## Owner questions

1. **Finance data:** should the finance agent work only from figures you type into a conversation for now (slice 4), or do you also
   want stored monthly budget and debt records (slice 5, after the restore drill)?
2. **Health data:** the same choice for health: conversation-only, or stored weekly activity and sleep entries after the drill?
3. **Paid AI for finance and health conversations:** allowed with your per-run consent, or keep these two agents on free, deterministic
   help only (budget arithmetic, habit plans) until you decide?
4. **Career follow-up reminders:** a private push notification for each due follow-up, or only in the morning briefing?

## Slices

1. Career follow-up reminders. 2. Career role research. 3. Career application material drafts.
4. `FinanceCoach` (conversation only). 5. Protected finance records (after D1 and owner answers).
6. `HealthCoach` (conversation only). 7. Protected health records (after D1 and owner answers).

## Rejected

- **Bank, card or health-app connections now:** each needs its own threat model, consent flow and provider review.
- **A separate agent engine per domain:** the existing runtime, specialist catalogue, tool gateway and budget already provide this.
