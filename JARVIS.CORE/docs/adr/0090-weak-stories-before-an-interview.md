# ADR 0090: stories to strengthen before an interview

Status: **proposed** (17 December 2026). This design needs review before any code, and each slice needs its own exact-source review.

## Context

Requirement §10 (Proactive Coaching) says JARVIS should "prepare the user for upcoming interviews" and "surface weak stories before
interviews", and must not "create constant intrusive notifications".

What exists:

- **Story readiness** (`StoryReadinessChecker`): a fixed checklist over a story's own text, with a score, a level (draft, usable or
  interview-ready) and follow-up questions. `GET /api/stories/readiness` lists the least ready first.
- **The prep pack** (`InterviewPrepPackBuilder`): matches stories to one imported job advert, when the owner opens it.
- **The practice plan** (`PracticePlanProcessor`): picks the story edited longest ago. It looks at neither readiness nor interviews.
- **Job applications** (ADR 0057 §2): company, role, status and a follow-up date, but no interview date.
- **The calendar workflow** (`CalendarTriggerSync`): turns calendar titles containing "interview" into an agent brief. It is off by
  default and needs a connected calendar.

So nothing tells the owner, before an interview, which stories need work. A calendar can't be the only source: it has to be
connected, and the live configuration had no calendar token when this was written.

## Decision

1. **An application can hold one interview date.** `JobApplication` gains an optional `InterviewOn` (a date, like `AppliedOn`).
   - It is the next interview. When a later round is arranged, the owner changes it. No history of interview dates is kept; what was
     asked belongs in the existing debrief.
   - It is set and cleared through its own route, `POST /api/career/applications/{id}/interview-date`, with the expected revision. The
     existing edit replaces every field in its request, so if the date were added there, a page opened before the upgrade would clear
     it on save. The edit route therefore leaves `InterviewOn` as it is.
   - The date must be between today and 365 days ahead in the owner's time zone when it is set. Clearing is always allowed on a live
     application. A date that has passed stays stored until it is changed.
   - A closed application (rejected or withdrawn) can't be given a date, and its stored date is ignored.

2. **One read-only view: `GET /api/career/interview-preparation`.** It returns:
   - the nearest interview dated today or later and at most **7 days** away, from applications that are neither deleted nor closed, with
     company, role and days left. Ties go by company, then id, and `moreInterviews` counts the others in the window;
   - up to **3** stories to strengthen, with title, score, level and the checker's first follow-up question, and a count of the rest.

   With no interview in the window, the view says so and lists no stories.

3. **"To strengthen" is exactly the existing checklist.** A story qualifies when its level is not `interview-ready`. The order is the
   one `GET /api/stories/readiness` uses: lowest score first, then title, then id. There is no second scoring rule.
   - The view says what the score means: how complete the written story is. It isn't a judgement of how well the owner tells it, and
     not proof that it's true.
   - With no stories at all, the view says to add one. With none to strengthen, it says every story passes the checklist.

4. **Where it appears.**
   - **Browser:** a short block at the top of the job applications card, with a button on each story that opens it in the Story Bank.
     Each application row gets a date field with its own Save and Clear.
   - **Spoken briefing** (`core_briefing`): one optional field, `InterviewPreparation(int DaysLeft, int StoriesToStrengthen)`. It has no
     company, role or story title, as with the follow-up count (ADR 0077). It is left out when there is no interview in the window, so
     the JSON then stays byte-identical. It is small and bounded, and it stays when calendar entries and the Forge block are
     reduced. The 1,200-byte limit must still hold in the worst case, and a test must prove it.

5. **Nothing intrusive, and no paid call.** No push, notice, background job or model call. The view is computed when it is read. The
   agent workflow for calendar interviews stays as it is.

6. **Reads.** The view needs the applications, and the stories with their quote counts. Both come from one core transaction, so they
   can't disagree. The briefing already lists the applications for its follow-up count; the slice must get both answers from one list
   rather than read it twice.

## Storage, privacy and rollback

- One nullable `date` column on the `JobApplications` table, in one additive migration. Existing rows have no date.
- Export returns the whole application and full erasure deletes the rows, so both cover the new field without new code. Tests must show
  it. The retention catalogue already lists the table as owner data.
- `InterviewOn` is left out of JSON when empty, so existing responses don't change.
- **Rollback:** a build from before this migration refuses to start on the upgraded database, as the ADR 0086 rehearsal showed for the
  routines migration. Going back then means a newer build, and the deploy needs the same rollback rehearsal. If this migration is
  deployed together with the routines one, a single rehearsal can cover both.

## Checks the slices must carry

- **The date route:** wrong revision 409, unknown or deleted application 404, setting a date on a closed application 409, a date before
  today or beyond 365 days 400, and clearing. An edit through the old route keeps the date. A repeated create request still returns its
  application while nothing has changed.
- **The window:** today, day 7 and day 8; yesterday; daylight-saving changes; and an owner time zone in which the date differs from UTC.
- **The choice of interview:** closed and deleted applications never count, and ties are stable.
- **The stories:** same order as `GET /api/stories/readiness`, at most three, and none that is interview-ready.
- **The briefing:** byte-identical without an interview, within its limit in the worst case, and no company, role or title in it.
- **The browser:** company, role and story text appear as text only. A failed load says the block is unavailable, never "no interview".
- **Storage on PostgreSQL:** the field survives a reload, export and erasure cover it, and the migration applies to a table with rows.

## Slices

1. The date: contract, validation, route and migration.
2. The view and the browser block, including the date field.
3. The spoken briefing field.

## Owner questions

1. Is **7 days** the right window, or would you like to see it earlier?
2. Should JARVIS also send one notification, say two days before an interview, if stories still need work? The proposal is no.

## Rejected

- **Using the calendar as well, for now:** it needs a connected calendar and a guess from the title. It can be added later as a second
  source without changing the view.
- **Choosing stories by matching the application to an advert:** an application has no link to an imported advert, and matching company
  names would be a guess. The prep pack stays the place for that.
- **Changing the practice plan's story choice:** that is a separate behaviour with its own tests, and nothing here depends on it.
- **A model that chooses or rewrites stories:** it costs money, and the checklist already says what is missing.
