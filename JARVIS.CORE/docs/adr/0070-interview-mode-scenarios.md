# ADR 0070: the missing interview modes as authored coaching scenarios (requirement §5.4)

Status: **proposed** (7 December 2026). Requirement §5.4 and the remaining-work audit ("Missing as distinct modes: hiring manager,
engineering manager, technical CV deep dive, senior, staff/principal, code-review interview, production-incident interview,
payments interview, mock phone screen"). Each implementation slice needs its own exact-source review.

## Context

- `CoachingScenarios.All` holds authored, persona-led scenarios (recruiter screen, panel, presentation rehearsal, hostile Q&A):
  each has personas, three turns (persona, question, pressure label) and the shared four-part rubric (Structure, Ownership,
  Trade-offs, Evidence). They run through the existing coaching flow (text and voice), are free and deterministic, and their
  debrief uses the existing text observations. Behavioural and System Design are covered by the existing scenarios and technical
  drill modes; Code Review and Production Incident exist only as technical drill modes, not as interview conversations.
- Adding scenarios is authored content on an existing mechanism: no new state, endpoint, model call or cost.

## Decision (proposed)

1. **Nine new scenarios** in `CoachingScenarios.All`, keys stable once shipped, each with the shared rubric. Every question asks for
   facts the owner can defend; none invents experience or names an employer.

   | Key | Title | Personas (id, role, style) | Turns (persona: question · pressure) |
   |---|---|---|---|
   | `scenario-hiring-manager` | Hiring manager | `manager`, Hiring manager, Direct and outcome-focused | manager: "What problem would you solve first in this role, and what from your own work shows you can?" · Opening; manager: "Tell me about a delivery that slipped. What did you do, and what changed afterwards?" · Delivery under pressure; manager: "Why should this team pick you over a strong internal candidate? Use evidence, not adjectives." · Fit challenge |
   | `scenario-engineering-manager` | Engineering manager | `em`, Engineering manager, Supportive but probing on people and process | em: "Describe how you work with product and QA on a feature, using one real example." · Ways of working; em: "Tell me about a disagreement with a colleague. What did you say, and how was it resolved?" · Conflict; em: "What feedback have you received that changed how you work?" · Growth |
   | `scenario-cv-deep-dive` | Technical CV deep dive | `interviewer`, Senior engineer, Methodical, follows every claim | interviewer: "Pick one line from your CV and explain exactly what you built and what you personally owned." · Claim opening; interviewer: "Which part was technically hardest, and how did you know your solution worked?" · Depth; interviewer: "If I asked a teammate about this, what would they say you did?" · Verification |
   | `scenario-senior-engineer` | Senior engineer | `senior`, Senior engineer, Rigorous about design and failure | senior: "Walk me through a design you led: the constraint that shaped it and the alternative you rejected." · Design; senior: "How did it fail in production, or how could it? What would you change?" · Failure modes; senior: "How did you raise the bar for the rest of the team?" · Influence |
   | `scenario-staff-principal` | Staff or principal challenge | `staff`, Principal engineer, Challenges scope, ambiguity and long-term cost | staff: "Describe a problem that spanned several teams. How did you decide what to do first?" · Scope; staff: "What did you say no to, and what did that cost?" · Trade-offs at scale; staff: "Two years on, what about that decision might be wrong? What signal would tell you?" · Long-term judgement |
   | `scenario-code-review` | Code review interview | `reviewer`, Staff engineer, Exact about correctness and readability | reviewer: "Describe a change you reviewed or wrote where the first version had a real problem. What was it?" · Finding the issue; reviewer: "How did you explain it so the author agreed, without just rewriting it yourself?" · Feedback; reviewer: "What would you check first in an unfamiliar pull request touching money or data, and why?" · Review priorities |
   | `scenario-production-incident` | Production incident interview | `oncall`, Incident commander, Calm, time-pressured | oncall: "Tell me about an incident you handled. What did you see first, and what did you do in the first fifteen minutes?" · Detection; oncall: "How did you find the cause, and what did you rule out on the way?" · Diagnosis; oncall: "What changed afterwards so it couldn't happen the same way again?" · Prevention |
   | `scenario-payments` | Payments and fintech interview | `fintech`, Payments engineer, Precise about money correctness | fintech: "Describe a payment or ledger flow you worked on, and how it stayed correct if a request was retried." · Correctness; fintech: "A provider timed out mid-payment. How did your system decide what really happened?" · Uncertainty; fintech: "How were mismatches between your records and the provider's found and fixed?" · Reconciliation |
   | `scenario-phone-screen` | Mock phone screen | `screener`, Technical screener, Brisk, fifteen-minute call | screener: "In two minutes: your current role, your strongest skill, and one example that proves it." · Opening; screener: "Explain one technical concept from your work to someone outside your team." · Clarity; screener: "Any questions for me? Ask the one that would most change your decision." · Your question |

2. **Behavioural** and **System Design** stay as they are (existing scenarios, story retelling, the technical drill modes); no
   duplicate scenario is added.
3. **No other change:** the coaching flow, voice coaching, debrief, catalogue listing and rubric are reused as they are.

## Checks the slice must carry

- The catalogue lists the nine new keys with three turns each, every turn's persona exists in its scenario, and keys are unique.
- Each new scenario runs through the existing coaching flow (start, answer each turn, debrief) without a model call.
- No question contains an employer name, a number presented as fact, or a claim about the owner.

## Slices

1. The nine scenarios and their tests.

## Rejected

- **Model-generated interview questions for these modes:** paid, unverifiable and not needed for practice.
- **Separate code paths per mode:** the existing scenario mechanism already covers persona-led interview practice.
