# ADR 0058 — Lab explanations share one storyboard for animation and video

Status: **built** (6 December 2026 status update). Core storyboards merged in #261 and the phone in #263, both after independent review; not deployed or tried on a device. Originally: proposed; implementation submitted for independent review. Owner requested both formats on 30 November 2026.

## Decision

JARVIS owns visual explanations. Forge and interview curricula may reference them; they do not get separate tutor engines,
histories, budgets or mobile apps. Extend the Engineering Lab in the existing Android APK. Keep the Audio-only mode's
allowlist, permissions and audio ownership intact.

Core supplies bounded, versioned plain-text storyboards, fixed node slots and a highlighted route. Android draws only
predefined vector shapes. The same drawing and scene order drive the interactive player and an on-device H.264 MP4
encoder. Optional AAC narration is synthesised with an installed offline English Android voice. A caption-only export
is an explicit alternative; missing speech never invokes a cloud fallback. No screen or microphone recording is used.

Begin with original authored public queue, HTTP-request and cache lessons. Each moves from a familiar analogy to the real
technical terms, includes a prediction prompt, and states the analogy's limits. These are assisted worked examples, not
measured simulations, executed business transactions, independent attempts or evidence of mastery. Do not import PR43's
unreviewed simulator, invent another simulator, or write assessment/replay history for viewing a lesson.

The read-only catalogue route uses the existing LabDevice policy and explicit device-lock header. One bounded,
backup-excluded device cache holds only `authored-public` lessons; it must not accept generated owner material. Clear it
on a known Lab denial, privacy/credential revocation, identity change or disconnect. After a connected session loses
network access, public cached examples may remain usable. This does not unlock private notebook access. A cold offline
app start still requires the established connection flow; explicitly exported MP4s can be played outside the app offline.

Exports use per-operation cache directories, a three-minute output cap, fixed 640×360/10fps frames, encoder timeouts and
cancellation. Publish to the owner-selected CreateDocument URI only after encoding/muxing completes. On failure/cancel,
remove temporary files and attempt to remove that newly created incomplete document; report provider cleanup refusal.
Warn before export that the chosen copy remains outside managed app retention until the owner deletes it. Pause playback,
cancel read-aloud and cancel export when the activity stops or this player is disposed. Read-aloud yields to conversation,
wake listening and recording; the feature neither acquires a Core audio lease nor grants device actions.

## Dependencies and limits

No paid calls, migrations, new background worker, provider settings, grants, installs or activation. This first slice does
not implement arbitrary-topic AI generation, graph selection, private saved generated lessons, assessment scheduling,
historical ink replay or arbitrary-system simulation. The canvas/contextual tutor and canonical bounded revision storage
must be independently reviewed before those paths are added. Generated lessons will need existing Policy admission,
revision/incarnation/epoch fencing, provenance and notebook retention; never put them in this public cache or receipts.

Core policy/serialization and JVM tests do not prove MediaCodec, TTS, document-provider, layout, audio-interruption or
tablet acceptance. Device acceptance of BOTH narrated video and the interactive player remains mandatory before release.
