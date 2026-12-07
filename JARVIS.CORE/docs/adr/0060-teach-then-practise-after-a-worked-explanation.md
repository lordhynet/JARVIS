# ADR 0060: teach, then practise, after a worked explanation

Status: **built** (7 December 2026 status update). Design approved and merged in #269; slices merged after review: Core links
#270, phone list #271, browser preselect #272; the web-request question that completes the links #273. Not deployed or tried
on a device. Design history: proposed on 6 December 2026, item 4 of `engineering-lab/VISUAL_EXPLANATIONS.md` ("Teach → practise continuity").

## Context

ADR 0058 delivered three authored worked explanations (message queues, web requests, caches) on the phone's Lab. When one
ends, nothing connects it to practice, although the training question bank already holds authored questions on the same
ideas. The explanations plan asks for an offer of an **existing** exercise linked to the concept, with assistance recorded
honestly, reusing the existing learning, recall and programme configuration, with no new engine, score or history.

Facts this design relies on:

- Each lesson has a stable id, a version and a concept key (`messaging.queue`, `web.request`, the cache lesson's key)
  in `LabExplanationCatalog` (`message-queue` / `messaging.queue`, `web-request` / `web.request`, `cache` /
  `storage.cache`).
- `QuestionBank.All` (64 authored questions) has stable ids and versions. Relevant ones exist: 3 "Acknowledgement is not
  exactly once" and 45 "A queue between services" (with 8 "Idempotent command contract" for the idempotency step) for the
  queue lesson, and 30 "A cache that doesn't lie" for the cache lesson. **No question covers the web-request lesson yet.**
- The training routes (`/api/training`) require the `Owner` policy, separate from the `LabDevice` policy that guards the
  explanation route. This design adds nothing to a Lab grant.

## Decision (proposed)

1. **Authored links, not inference.** Each lesson version lists 0 to 3 practice links: `(questionId, questionVersion)`,
   chosen by hand. No model, no similarity search and no tag matching. A lesson with nothing suitable lists none
   (web requests, until an authored question exists). Changing a link is a new lesson version, as for any lesson change.
2. **Contract, additive.** `LabExplanation` gains an optional `practice` list of `{ questionId, questionVersion, title,
   domain }`, with title and domain filled by Core from `QuestionBank` at read time. Older phones ignore the field. The
   generated Kotlin contract is regenerated; the route, grant and cache rules of ADR 0058 are unchanged. The phone's saved
   public copy may hold the links (they are public authored titles, no owner data).
3. **Phone, after the last scene:** a "Practise next" list showing each linked question's title and domain, and how to
   start it with the existing surfaces: "Open Training in the browser" (the question is preselected if the browser has a
   question link, see 5) or, where voice practice supports that domain, "In Audio-only, ask JARVIS to practise <domain>". The phone starts **no** attempt and gains
   **no** new route or privilege.
4. **Assistance, honestly.** Watching an explanation is teaching, not help with a specific answer, so an attempt made
   afterwards is **not** flagged assisted by default. The explanation never shows a linked question's reference answer.
   Open question for review: whether attempts within a short window after viewing should carry a "studied just before"
   note (not the assisted flag) for the owner's own reading.
5. **Browser deep link (optional slice).** The training page accepts `?question=<id>` to preselect that question for a
   normal drill. Exam rules (ADR 0052) still apply: an open exam question is never revealed by this link.
6. **No new state.** No table, no migration, no new history, score or recall item. Practice uses the existing drills and
   attempts exactly as if the owner had picked the question.

## Checks the slices must carry

- A catalogue test: every link resolves to an existing question id **and version**, at most 3 per lesson, no duplicates,
  and its domain is one of the allowed technical domains; a removed or re-versioned question fails the build.
- Route tests: the explanation payload carries `practice` with titles from the bank and never a reference answer or
  follow-up text; the lock, grant and revocation behaviour of the route is unchanged.
- Android: the field parses when present and absent; the list shows only after the last scene; no network call is made
  when it is tapped.
- Browser (if slice 5 is built): the preselect works for a normal drill and is refused for an open exam question.

## Slices

1. Core: links in the catalogue, the additive contract field and the tests above. ContractGen parity.
2. Phone: the "Practise next" list and its tests.
3. (Optional) Browser `?question=` preselect.

## Rejected

- **Starting an attempt from the phone:** needs training routes on a Lab grant, a privilege the Lab doesn't have.
- **Matching by tags or a model:** not deterministic, can link the wrong idea, and a model call would cost money on every
  view.
- **A new "lesson progress" record:** duplicates the existing attempt history.

## Questions for the owner

1. Is showing how to start the practice (browser or voice) enough, or should the phone eventually start practice itself
   (a separate privilege decision)?
2. Should a web-request practice question be authored, so every lesson has a link?
