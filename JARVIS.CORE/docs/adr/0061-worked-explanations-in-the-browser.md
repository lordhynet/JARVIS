# ADR 0061: worked explanations in the browser

Status: **built** (7 December 2026). Design approved and merged in #277; the slice merged after review in #279. Not deployed.
Extends ADR 0058 (worked explanations) and ADR 0060 (teach, then practise) to the browser.

## Context

The worked explanations (nine authored public lessons after #276) play only on the phone's Lab. The owner also studies at the
browser, which already has a Lab calculators tab (ADR 0055) and Technical practice, and since #272 opens a linked practice
question from `?question=<id>`. Core's `GET /api/lab/v1/explanations` already answers the owner's own key: the existing route
test reads it with the owner client. So the browser needs no new route, privilege, contract or state.

## Decision (proposed)

1. **Where:** a "Worked explanations" section in the existing Lab calculators tab (`labs.js`), not a new tab or module.
2. **Data:** the same route and payload the phone uses, read when the tab opens, through the existing `api()` helper, so
   responses from an earlier connection are already discarded. Nothing is cached in the browser: no local or session storage.
3. **Playback:** choose a lesson, then step through scenes with Back, Next and Restart; show the heading, caption, the three
   node labels with the highlighted step from one to another, the prediction stop as a question with its answer revealed on
   the next step, a transcript toggle, and the analogy limit. All text is set through `textContent`; no HTML, SVG or URL from
   the payload is interpreted. Reduced motion is the default: a step changes the highlighted route without animation.
4. **No narration, no video export.** Browser speech can use a network voice, which ADR 0058 forbids, so the browser shows
   captions and the transcript only. The MP4 export stays on the phone.
5. **Practise next:** after the last scene, the lesson's practice links (ADR 0060) are listed; each opens Technical practice
   with that question preselected, by the same path as `?question=<id>` (#272), so an open exam question is still refused.
6. **No new state or learning effect.** Viewing records nothing, changes no attempt, mastery, Forge configuration or
   interview coaching, and makes no model call.

## Checks the slice must carry

- Browser test: the section lists the lessons from the real route; Back, Next and Restart move through scenes; the
  prediction's answer is hidden until the next step; the transcript toggle shows every scene's narration; nothing from the
  payload is interpreted as markup (a fixture caption containing `<b>` shows literally).
- Practise next appears only on the last scene and opens Technical practice with the question selected; a question marked
  withheld is refused with the existing notice.
- A disconnect while the lessons load leaves the section empty, as for the other Lab panels.
- No request other than the explanations read is made while viewing (no POST).

## Slices

One browser slice: the section, playback and Practise next, with the tests above. `JARVIS.FRONTEND/labs.js` and its
`wwwroot` copy stay identical.

## Rejected

- **Browser narration through `speechSynthesis`:** cannot guarantee an offline voice in every browser.
- **A separate Explanations tab:** the Lab tab already groups the owner's learning tools.
- **Caching lessons in the browser:** unnecessary; the browser is online when connected to Core, and caching adds state.
