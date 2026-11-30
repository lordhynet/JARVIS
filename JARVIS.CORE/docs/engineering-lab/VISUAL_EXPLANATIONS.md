# Break it down and show me — delivery and next slices

Owner decision: 30 November 2026. Both interactive animations and narrated videos are required. This extends the tablet
v1.2 plan, preserving every existing JARVIS/Forge and interview-coaching requirement. ADR 0045 defines this source slice.

## Target experience

Select a topic or, once the canvas exists, a component. Ask for a basic explanation. JARVIS introduces the idea in ordinary
language, starts with a familiar analogy, animates one step at a time, maps it to the technical flow, states the analogy's
limits, then offers a prediction, deeper explanation or practice. Pause, step, rewind, restart, speed, reduced motion,
captions and transcript are required. Export the same explanation as a narrated MP4 for later offline use. Plain language
must not remove important technical qualifications or imply that an illustration is a measured/simulated result.

## Implemented in this source (not independently reviewed, merged or deployed)

- Core `GET /api/lab/v1/explanations` supplies three original version-1 public lessons: message queues, web requests, caches.
  Existing Lab grant, current credential and explicit unlock requirements protect the route. No new privilege is created.
- Android Lab shows selectable lessons, shared vector rendering, play/pause, previous/next/restart, adjustable speed,
  reduced motion, prediction stops, captions, transcript, local read-aloud and an analogy-limit explanation.
- Local video encoding uses the same scenes/drawing, visible captions, optional offline narration and owner-selected MP4
  destination. Export narration may extend each scene so spoken text is not cut off. No paid-provider/video service call.
- Bounded public catalogue caching supports network loss after connection. Exported MP4s work independently of app/Core
  connectivity. Cold offline app startup is not implemented by this slice. No owner notebook or private lesson is cached.
- Viewing never changes canonical attempts, mastery, Forge configuration, owner ink or interview-programme state.

## Prioritised remaining delivery (do not label the whole feature complete)

1. **Independent source review and actual Android acceptance.** Review the exact commit and current CI. On the interim
   authorised phone, then the actual tablet, test narrated/caption-only exports, decoding/seeking/duration/audio alignment,
   fonts, touch/accessibility, portrait/landscape, missing voice/codec, cancel/lock/background/storage/provider failure,
   voice/wake interruption, offline replay and privacy revocation. Installation and hardware acceptance are separate owner
   actions, not authorised by this development slice. Fix findings before merge/release.
2. **Canvas/contextual-tutor integration.** After the current Phase 0 revisions and canvas are accepted, add a “Break it down”
   action on a selected stable component/graph revision. Reuse the tutor and budget admission. Require owner action,
   bounded input/output, exact revision binding and stale-result refusal. Owner ink and confirmed graph remain untouched.
3. **Generate and save private lessons.** Extend reviewed notebook artifact/version persistence after its history/retention
   design is accepted. Store the storyboard once with provenance and pinned concept/graph versions; explicit revision for
   changes. Reuse canonical sessions and retention, not another lesson/session/event service. Add authenticated encrypted
   offline storage, epoch/grant revocation and erase tests before saving sensitive generated content. Never use this public
   cache, permanent retry receipts, or external export as the canonical private history.
4. **Teach → practise continuity.** Offer an existing canonical exercise/attempt linked to the concept after an explanation.
   Persist assistance honestly; predict/reveal teaching is not an examination. Reuse existing learning/recall and programme
   configuration, including interview coaching and Forge, with no new global engine or duplicate score/history.

Acceptance for the complete feature requires both formats, faithful analogy-to-technical progression, matching scene
order, source/version pinning, offline saved playback, no new AI charge on replay, budget exhaustion fallback and proper
privacy/stale-result behavior. Full arbitrary-topic generation is not delivered by the three authored starter lessons.

## Verification

Core tests cover catalogue determinism/bounds and actual API current grant/lock/revocation/other-route boundaries. JVM tests
cover validation, timeline endpoints, audio-activity policy and bounded PCM WAV decoding/refusal. Existing Lab regressions,
Android unit/lint/debug assembly and generated-contract parity are required. Record exact commands, source, results and
skips in the external review handoff. Hardware/export quality is pending even if CI is green. No release/deployment claim.
