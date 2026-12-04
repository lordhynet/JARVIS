# ADR 0057: CV Attack Mode and job application tracking

Status: **proposed** (master requirements §5.5 and the Career Agent row). Not built. Each implementation slice needs its own exact-source review.

## Context
- **The owner asked on 4 December 2026 to build every remaining area,** including career and CV.
- **Master requirements §5.5, CV Attack Mode:** "select claims from the user's CV and challenge them until they can be defended naturally". Its examples:
  - "What exactly did your service own?"
  - "What design decision did you personally make?"
  - "Why RabbitMQ?"
  - "How was 99.9% availability measured?"
  - "What would happen on a provider timeout?"
  - "What was your contribution versus the team's?"
- **The Career Agent row** (a planned extension): "Track approved job goals, research suitable roles, prepare application material, monitor application/recruiter follow-ups and coordinate interview preparation."
- **What exists:**
  - CV claims are saved on stories (`StoryContent.CvClaims`), from the text CV import with source-quote provenance.
  - The coaching exercises "cv-defence" (defend one saved claim) and "technical-cv" exist.
  - `PersonalGoal` has a workflow, a next review, a deadline and a status, with agent runs.
  - Interview records come in ADR 0056.

## Decision (proposed)

### 1. CV Attack Mode, deterministic and from saved claims only
- **A session picks up to 5 saved CV claims.**
  - Claims not yet defended come first, then those marked "needs work", then the least recently attacked.
  - Each is asked through the existing "cv-defence" scenario.
- **For each claim, Core asks a fixed ladder of challenges.** These are templates built from the claim's own words and the §5.5 patterns:
  - **scope:** "What exactly did your service own in '<claim>'?";
  - **personal decision:** "What decision did you personally make?";
  - **technology choice,** when the claim names a technology from a fixed list (RabbitMQ, Kafka, PostgreSQL, Redis and others): "Why <technology> and not an alternative?";
  - **measurement,** when the claim has a number or percentage: "How was <number> measured?";
  - **failure:** "What happens on a timeout or failure in that path?";
  - **contribution:** "What was your part versus the team's?"
- **Answers are canonical captured turns** (the existing scenario rule). The existing `CoachingAnalysis` text heuristics show beside each answer, labelled as heuristics.
- **The owner marks each claim** "defended" or "needs work". The mark and the date are stored on a small per-claim record, `CvClaimStatus`, keyed by story id and claim index plus a hash of the claim text. If the claim text changes, the mark resets.
- **"Needs work" can become a practice card** in the existing learning records, domain `InterviewStory`, holding the claim and its ladder as the prompt. CV claims are the owner's own general material, not private interview content.
- **No model generates questions here.** An AI follow-up ("challenge until defended naturally") would go through the shared paid path, and is a later decision.

### 2. Job applications, under a career goal
- **The goal:** a career goal is an existing `PersonalGoal` with workflow `career`. There is no new goal system.
- **`JobApplication`**, owner data, holds:
  - id, request id (idempotent), and the goal id;
  - company, role, an optional link (https only, length-bounded, never fetched);
  - **status:** interested → applied → screening → interviewing → offer, rejected or withdrawn (each move recorded with its date);
  - applied date, next follow-up date, and an optional contact name (no email or phone stored);
  - notes (at most 2,000 characters);
  - links to `InterviewRecord`s (ADR 0056);
  - revision and soft deletion.
- **Storage:** PostgreSQL tables (migration, export, erase) and memory under the boundary. At most 1,000 applications.
- **Follow-ups:**
  - `GET /api/career/follow-ups` lists applications whose follow-up date has passed;
  - the existing goal review shows them;
  - notifications use the existing notification path with generic text ("A job application follow-up is due"), never the company name on a lock screen.
- **Routes:** `GET` and `POST /api/career/applications`, `PUT /api/career/applications/{id}` with `expectedRevision`, delete, and `POST /api/career/applications/{id}/status`.

### 3. Not in this ADR (needs the owner)
- **Researching suitable roles** needs web fetches beyond the approved Lab sources, and paid calls. That needs a source policy and a budget decision.
- **Preparing application material** (CV tailoring, cover letters) is paid generation, and its own decision.

## Slices
1. **Core:** the CV Attack ladder, `CvClaimStatus` storage, and needs-work cards.
2. **Voice and browser:** the CV Attack session through the existing scenario, and the claim status view.
3. **Core:** `JobApplication` storage, migration, the routes, status history, follow-ups, export and erase.
4. **Browser:** the applications board and follow-ups; notifications through the existing path.

## Required tests (fixtures; no paid call)
- **The ladder:**
  - the technology and measurement rungs appear only when the claim has a listed technology or a number;
  - the claim text is quoted exactly;
  - at most 5 claims per session, ordered as stated.
- **`CvClaimStatus`:** the mark resets when the claim text changes; the "needs work" card is created once and idempotently.
- **Answers:** voice answers must be canonical captured turns.
- **Applications:**
  - status moves are recorded with their dates, and an invalid move is refused;
  - a stale revision is a 409;
  - the link must be https and is never fetched;
  - the caps; export and erase; PostgreSQL round trip.
- **Follow-ups:** due items are listed by date; the notification text is generic.

## Consequences
- **Two requirements that sat as "planned" become usable** without any paid call.
- **Role research and paid writing stay behind explicit owner decisions.**
