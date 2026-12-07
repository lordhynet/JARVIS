# Break it down and show me — delivery and next slices

Owner decision: 30 November 2026. Both interactive animations and narrated videos are required. This extends the tablet
v1.2 plan, preserving every existing JARVIS/Forge and interview-coaching requirement. ADR 0058 defines this source slice.

## Target experience

Select a topic or, once the canvas exists, a component. Ask for a basic explanation. JARVIS introduces the idea in ordinary
language, starts with a familiar analogy, animates one step at a time, maps it to the technical flow, states the analogy's
limits, then offers a prediction, deeper explanation or practice. Pause, step, rewind, restart, speed, reduced motion,
captions and transcript are required. Export the same explanation as a narrated MP4 for later offline use. Plain language
must not remove important technical qualifications or imply that an illustration is a measured/simulated result.

## Merged (reviewed, not deployed, not tried on a device)

Core #261 and the phone #263, both reviewed and merged on 6 December 2026, replacing old draft #89. Nothing is deployed.

- **Core:** `GET /api/lab/v1/explanations` supplies original public lessons: message queues, web requests
  and caches (#261), then database indexes, rate limiters and circuit breakers (#274), then idempotency keys, deadlocks and the outbox
  (#276); nine in all, within the phone's saved-copy bounds (at most 12 lessons and 32 KiB, tested). The existing Lab grant, current credential and explicit unlock protect the route. No new privilege is created.
- **Phone, Lab mode only:** an Explanations section **below** the canvas, AI notes and sources. The route is added to the
  Lab's allowed routes, never in place of them; the audio-only mode is unchanged. It offers selectable lessons, shared vector
  drawing, play and pause, previous, next and restart, speed, reduced motion, prediction stops, captions, a transcript,
  read-aloud and the analogy's limit.
- **Loading:** its own generation-fenced action after Lab access is confirmed. Only revocation, grant loss or Core's explicit
  "locked" refusal closes the Lab; any other failure shows the saved public examples marked "not refreshed".
- **Saved copy:** public authored lessons only, at most 12 and 64 KB, excluded from backup, and deleted on grant loss,
  revocation, disconnect or a changed connection. Offline, only these show. Cold offline start is not supported.
- **Read-aloud:** the phone's installed offline voice only, never a cloud or paid voice; it waits while voice, wake
  listening or recording owns audio.
- **Video export:** local MediaCodec and MediaMuxer, with captions and optional offline narration, to a location the owner
  picks. The export is held by the view model so the system save screen can't lose it; it starts only once the access check
  after returning confirms Lab mode, an unlocked phone and usable access. A refused, cancelled or failed export deletes the
  empty or partial file (or tells the owner to remove it) and always removes its working folder.
- **Browser (ADR 0061, #279):** the same lessons in the Lab tab, stepped through with captions, prediction stops, a transcript
  and Practise next. Captions only: no narration (browser speech may use a network voice) and no video export.
- **No effect on learning state:** viewing never changes attempts, mastery, Forge configuration, owner ink or interview
  coaching.

## Prioritised remaining delivery (do not label the whole feature complete)

1. **Owner device acceptance** (review and merge are done). On the phone, then the tablet: narrated and caption-only
   exports, decoding, seeking, duration and audio alignment, fonts, touch and accessibility, portrait and landscape, a
   missing voice or codec, cancel, lock, background, storage and provider failure, the save-screen round trip, voice or wake
   interruption, offline replay and revocation. The steps are in `DEVICE_ACCEPTANCE_CHECKLIST.md`. Installation and
   hardware acceptance are owner actions.
2. **Canvas/contextual-tutor integration.** After the current Phase 0 revisions and canvas are accepted, add a “Break it down”
   action on a selected stable component/graph revision. Reuse the tutor and budget admission. Require owner action,
   bounded input/output, exact revision binding and stale-result refusal. Owner ink and confirmed graph remain untouched.
3. **Generate and save private lessons.** Extend reviewed notebook artifact/version persistence after its history/retention
   design is accepted. Store the storyboard once with provenance and pinned concept/graph versions; explicit revision for
   changes. Reuse canonical sessions and retention, not another lesson/session/event service. Add authenticated encrypted
   offline storage, epoch/grant revocation and erase tests before saving sensitive generated content. Never use this public
   cache, permanent retry receipts, or external export as the canonical private history.
4. **Teach → practise continuity: built (ADR 0060; #270–#273).** After the last scene the phone lists hand-chosen
   existing practice questions and how to start them; the browser opens a linked question in Technical practice. The original
   item: offer an existing canonical exercise/attempt linked to the concept after an explanation.
   Persist assistance honestly; predict/reveal teaching is not an examination. Reuse existing learning/recall and programme
   configuration, including interview coaching and Forge, with no new global engine or duplicate score/history.

Acceptance for the complete feature requires both formats, faithful analogy-to-technical progression, matching scene
order, source/version pinning, offline saved playback, no new AI charge on replay, budget exhaustion fallback and proper
privacy/stale-result behavior. Full arbitrary-topic generation is not delivered by the three authored starter lessons.

## Verification

Merged evidence (CI on the merged heads): Core tests cover catalogue determinism/bounds and actual API current grant/lock/revocation/other-route boundaries. JVM tests
cover validation, timeline endpoints, audio-activity policy, bounded PCM WAV decoding/refusal, the added-only Lab routes, the
export gate, settle-or-discard on cancellation and authority routing. Existing Lab regressions,
Android unit/lint/debug assembly and generated-contract parity are required. Record exact commands, source, results and
skips in the external review handoff. Hardware/export quality is pending even if CI is green. No release/deployment claim.
