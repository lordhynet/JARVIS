# ADR 0057: CV Attack Mode and job application tracking

Status: **built** (6 December 2026 status update). The design was approved and merged in #194; the implementation was merged in reviewed slices: #199, #215, #219, #231, #232, #235, #237–#241, #245. Not deployed. Design history: **proposed, revision 2** (master requirements §5.5 and the Career Agent row). R2 answers design review E57-1: a stable claim identity, and retirement of everything copied from a claim when it changes or goes.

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
- **The owner marks each claim** "defended" or "needs work". The mark and the date are stored on a small per-claim record, `CvClaimStatus`, keyed by the claim's identity (§1a).
- **"Needs work" can become a practice card** in the existing learning records, domain `InterviewStory`, holding the claim and its ladder as the prompt. CV claims are the owner's own general material, not private interview content.

### 1a. Claim identity, currentness and retirement (E57-1)
- **Identity:** a saved claim is a string in `Story.Content.CvClaims`, with no id of its own. Its identity is **`CvClaimKey(StoryId, ClaimHash)`**, where `ClaimHash` is the SHA-256 of the claim text with whitespace trimmed and collapsed. There is no index in the identity.
  - **A reorder changes nothing.**
  - **An edit is a new claim:** the old key is no longer present.
  - **Duplicates:** two identical claims in one story share a key, and are treated as one.
- **Everything copied from a claim carries its key:**
  - the `CvClaimStatus` record;
  - the needs-work card: additive, omitted-when-null `LearningItem.CvClaimStoryId` and `CvClaimHash`, with the same key on its creation receipt;
  - and each CV Attack coaching attempt: the existing `CoachingAttempt.StoryId` and `StoryVersion`, plus an additive `CvClaimHash`.
- **Currentness** extends `CoachingService.SourceCurrent`'s pattern. A key is current when:
  - the story exists;
  - the story's current claims contain that hash;
  - and, for a capture or a completion, the story version it started from is still the story's version.

  Every write is checked before it is staged: a capture, an answer, a mark, card creation, and a receipt replay.
  - A stale key, or one that's gone, is a 409, and nothing is written.
  - **A late completion or an old receipt can't recreate or rebind** stale claim content.
- **Retirement happens in the same transaction as the story change.** This covers the existing `UpdateStory` and `DeleteStory` commands, through the existing `GeneratedPracticeTriggers.UpdateAsync` path. For every key that is no longer present:
  - **Status:** its `CvClaimStatus` is removed.
  - **Cards:** each of its cards is removed with its baseline, baseline reviews, reviews, voice recalls and attempts, and its creation receipts are retired. Agent sources are invalidated.
    - This uses the per-card removal that `RecordedPracticePrivacy.Purge` performs today, extracted into one shared helper with no behaviour change. It is not a second purge engine.
  - **Coaching attempts:** its CV Attack coaching attempts go through `CoachingService.Purge`. `DeleteStory` already does that for every attempt on the story.
  - **Unaffected:** other claims of the same story, their status and cards, and unrelated sessions. A story edit that keeps a claim's text keeps its status and card.
- **Imported CVs:** the saved claims are the owner's story claims, and stay until the owner edits or deletes them. Removing an imported CV document doesn't remove claims already saved to a story. Its `SourceClaims` follow the existing import deletion. This is stated so that the retention is intentional, not accidental.
- **No new question bank, history or scheduler.** The canonical sessions, learning records, source purge, request identity and epoch fences are reused.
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
- **`CvClaimStatus` and cards:**
  - the "needs work" card is created once, idempotently;
  - **a reorder** keeps the status and card;
  - **an edit to one claim's text** removes that claim's status and its card, with the baseline, reviews, recalls, attempts and receipts, and its CV Attack coaching attempts. The other claims keep theirs;
  - **deleting the story** removes all of them;
  - after either, the export no longer holds the old claim text;
  - **refused after an edit or deletion:** a capture or completion started before it, a late mark, and an old card-creation receipt replay (each 409, nothing written);
  - unrelated stories and sessions are intact;
  - removing an imported CV leaves the saved story claims as they were.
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
