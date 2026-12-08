# ADR 0077: the career, finance and health agents

Status: **proposed, revision 3** (8 December 2026). R2 answers ADR77-M1 to M3 and L1 to L2. R3 specifies how a slice 3 draft
becomes stale or is purged (§"Slice 3 staleness"), revised for ADR77R3-M1 and L1. Owner request: "Deploy first then handle career health and finance agent". Requirements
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
- **Career:** `AgentRole.CareerPlanner`, the `career-plan` workflow (CareerPlanner + Review; `AgentActions` grants it device
  actions), the `research-review` workflow (Research + Review, cloud, no personal context), goals, the job applications board
  (`JobApplication`: company, role, link, status history, applied-on, next follow-up), CV Attack, interview prep and debriefs.
  **Follow-up notices already exist** (ADR 0057 §2): `CareerFollowUpWorker` calls `JobApplicationService.RaiseDueNoticesAsync`,
  which raises one private notice per due follow-up on `NotificationCategories.Agent` with a generic lock-screen-safe title, a daily
  expiry, and retirement when the entry is edited, closed or deleted. The morning briefing (`DailyBriefingQueryHandler`,
  `VoiceBriefingService`) does not mention them.
- **CV claims:** `CvClaims` marks a claim `defended` (`CvClaims.Defended`) or `needs-work`, or leaves it unmarked; `SourceClaims`
  hold the imported quotes.
- **Finance and health:** nothing beyond the generic `PersonalPlanner`, goals and the `payments-fintech` study domain. Forge's
  protected `WEALTH` and `HEALTH` divisions use `PersonalPlanner` (`ForgeDivisions.cs`); they stay unchanged. No finance or health
  records exist. `AgentExecutor` returns a fixed placeholder artifact when a run has no cloud consent or is deterministic.
- **Protected storage:** ADR 0032 encrypted owner records; real entry is gated on D1 (the owner's restore drill, ADR 0073).

## Decision (proposed)

### Career agent (slices 1–3, no new data class)
1. **Follow-ups in the morning briefing** (the missing part): `DailyBriefingQueryHandler` and `VoiceBriefingService` add one line
   counting due and overdue follow-ups ("Two job follow-ups are due"), naming the company only in the authenticated browser view, never
   in a lock-screen notice. The voice line fits inside `VoiceBriefingService.MaximumBytes` (1,200) with the existing trimming. The push
   notices stay exactly as ADR 0057 §2 built them (`NotificationCategories.Agent`, generic title); no new category.
2. **Role research on request** through the existing **`research-review`** workflow (`[Research, Review]`, cloud, no personal context):
   "research roles like <role> in <place>" becomes its goal, with public grounded search inside consent and the global budget, giving a
   short brief kept as a workflow artifact (`ArtifactDays`). It never runs under `career-plan`, so it never holds device actions; it
   never logs in, scrapes behind authentication or applies.
3. **Application material drafts** through a dedicated read-only workflow, **`career-material`** (`[CareerPlanner, Review]`, cloud,
   personal context, **no device actions**: `AgentActions` does not list it). For one board entry it drafts a CV summary and cover note
   from the Story Bank and only claims marked **`CvClaims.Defended`** (`"defended"`), quoting their `SourceClaims`; `needs-work` and
   unmarked claims are excluded. It never fetches `JobApplication.Link`, and a draft is marked stale if the entry or a used claim
   changes afterwards. It returns a draft the owner copies; nothing is submitted.

### Slice 3 staleness (R3, revised after ADR77R3-M1 and L1)
**One rule: a draft whose sources changed is never shown.** It follows the existing `AgentRuntime.View` behaviour (a non-current source
ref hides the output with `source_changed`) and ADR 0057 §1a (deleted or edited claim text leaves Core and its exports).

- **Binding:** a `career-material` run's brief starts with a fixed, machine-readable first line, `application: <id> revision: <n>`, written
  by Core (never by the model). `GET /api/career/applications/{id}/material` returns the **latest non-deleted** `career-material` run
  whose first line names that id; 404 when there is none or the application is deleted.
- **Claims (runtime):** each defended claim supplied is an `AgentSourceRef` of a new kind, `cv-claim`: `Id` = the story id, `Version` =
  `<claim hash>:<mark revision>:<story version>`. `SourceCurrent` treats it as current only while the story holds the claim, its mark is
  still `defended` at that revision, and the story version is unchanged.
- **Deletion and retirement purge** (never just a label): `DeleteStory` and `CvClaims.Retire` (story edit removing or changing a claim)
  also call `AgentRuntime.InvalidateSource(s, "cv-claim", storyId)`, and `JobApplicationService.DeleteAsync` retires that application's
  `career-material` runs (outputs cleared like other retired runs), so deleted claim or application text is neither served nor exported.
- **Other changes hide the draft:** if the application's current revision differs from the bound one, it is closed (rejected or
  withdrawn), or any `cv-claim` ref is not current, the endpoint returns `stale: true`, `output: null` and reason `source_changed`, as
  `AgentRuntime.View` does. The owner asks for a new draft (a new request and a new run); nothing is refreshed silently.

### Finance agent (slices 4–5, owner-gated)
4. **New role `FinanceCoach`** with only the template and reasoning capabilities (no device or payment actions, ever), run by a
   dedicated built-in workflow, **`finance-coach`** (`[FinanceCoach, Review]`, personal context off). It works on figures the owner
   gives in that run and on goals (for example a tuition or debt goal) as plain goals: budgeting arithmetic, plans and explanations,
   with a fixed not-regulated-advice line in its system instructions. Runs and tasks are kept under `ArtifactDays` like other agent
   runs. Without cloud consent it gives a **role-specific deterministic** result (for example monthly totals and a simple plan from the
   figures given), not the generic placeholder.
5. **Stored finance records** (monthly budget lines, debt balances): **protected records** (ADR 0032 pattern), so this slice waits for
   D1 and the owner's answer on data sources. Bank or card connections are **out of scope** without a separate design and consent.

### Health agent (slices 6–7, owner-gated)
6. **New role `HealthCoach`** with the template and reasoning capabilities only, run by a dedicated built-in workflow,
   **`health-coach`** (`[HealthCoach, Review]`, personal context off): activity and wellness goals, habit plans and gentle check-ins
   built on goals and timers. It never diagnoses, never gives medication or dosage advice, and directs anything clinical to a
   professional; a fixed safety line is part of its instructions and tested. Runs are kept under `ArtifactDays`; without cloud consent
   it gives a role-specific deterministic habit plan.
7. **Stored health records** (for example weekly activity minutes, sleep hours the owner types in): protected records, waiting for D1
   and the owner's answer. Health app or wearable connections are out of scope without a separate design and consent.

### Common rules
- **Paid model use** for finance and health runs only with the owner's existing per-run cloud consent; the data class is `Personal`;
  prompts include only what the owner supplied in that run or the protected records the owner selected.
- **No external actions:** no payments, transfers, purchases, bookings, messages or health-service contact.
- **Budget:** every model call reserves against the global AI budget; nothing raises it.
- **Retention:** new stores get a `RetentionCatalog` class (ADR 0075) in the slice that adds them.
- **Protected records (slices 5 and 7)** must be wired into everything that enumerates protected tables today: the ADR 0073 verify
  step (`ProtectedMarkers.VerifyAsync` and the drill counts), `PostgresPrivacyStore` and `InMemoryPrivacyStore` export and erasure,
  the `ProtectedRecordArchitectureTests` allow-list, and `RetentionCatalog`. Decrypted payloads are never written into unencrypted
  task inputs, artifacts or logs.
- **Forge `WEALTH` and `HEALTH` divisions** keep `PersonalPlanner`; the new roles don't change Forge.

## Checks the slices must carry

- Career briefing: the briefing counts due and overdue follow-ups; lock-screen notices stay generic; the voice line fits the byte cap;
  ADR 0057 notices are unchanged.
- Role research runs only as `research-review` with no device capability; material drafts run only as `career-material`, absent from
  `AgentActions`; drafts use only `defended` claims and never fetch the board link; nothing is submitted.
- Staleness: re-marking a used claim, or editing or closing the application, returns `stale: true` with `output: null`; an untouched
  draft returns its output with `stale: false`. Deleting the story, editing a used claim's text, or deleting the application purges the
  draft (`InvalidateSource` or run retirement), and it is absent from the export; a deleted application gives 404.
- Binding: two drafts for one application return the latest; a run for another application is never returned.
- Finance and health roles: the capability list excludes every device and action capability; their instructions contain the fixed
  disclaimer or safety line; a test refuses a dosage or diagnosis request with the safety line.
- Protected finance and health records: refused until protected entry is enabled after D1.

## Owner answers (8 December 2026)

The owner answered "1 storee / 2 yes / 3 yes 4 yes":
1. **Finance:** stored records. Slice 5 (protected monthly budget and debt records) is wanted, after D1.
2. **Health:** yes, read as the same choice. Slice 7 (protected weekly activity and sleep entries) is wanted, after D1.
3. **Paid AI for the finance and health coaches:** allowed, with the owner's per-run cloud consent. Without consent they give their
   deterministic results.
4. **Career follow-ups:** keep the ADR 0057 push notices alongside the new briefing line.

So slices 4 and 6 are unblocked, and slices 5 and 7 wait only for D1 (the owner's restore drill).

## Owner questions (as asked)

1. **Finance data:** should the finance agent work only from figures you type into a conversation for now (slice 4), or do you also
   want stored monthly budget and debt records (slice 5, after the restore drill)?
2. **Health data:** the same choice for health: conversation-only, or stored weekly activity and sleep entries after the drill?
3. **Paid AI for finance and health conversations:** allowed with your per-run consent, or keep these two agents on free, deterministic
   help only (budget arithmetic, habit plans) until you decide?
4. **Career follow-ups:** private push notices for due follow-ups are already live (ADR 0057). Keep them alongside the new briefing
   line, or switch to the briefing only?

## Slices

1. Career follow-ups in the briefing. 2. Career role research (`research-review`). 3. Application material drafts (`career-material`).
4. `FinanceCoach` (conversation only). 5. Protected finance records (after D1 and owner answers).
6. `HealthCoach` (conversation only). 7. Protected health records (after D1 and owner answers).

## Rejected

- **Bank, card or health-app connections now:** each needs its own threat model, consent flow and provider review.
- **A separate agent engine per domain:** the existing runtime, specialist catalogue, tool gateway and budget already provide this.
