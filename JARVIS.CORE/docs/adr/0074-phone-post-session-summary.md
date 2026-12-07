# ADR 0074: a post-session summary on the phone (requirement §16 item 15)

Status: **proposed, revision 2** (7 December 2026). R2 answers ADR74-M1 (device authorisation) and ADR74-M2 (the audio-only rule
and offline speech). Requirement §16 item 15 ("The app can display a post-session summary containing at least:
questions attempted; weak topics; answer-duration/pacing feedback where available; next recommended drill") and item 16 ("The
Android app remains a thin client"). The remaining-work audit marked it "check, then build"; the check found **the phone shows no
summary**. Each implementation slice needs its own exact-source review.

## Context

- Core already computes `SessionReview` (`GET /api/sessions/{id}/review`, owner policy): technical and coaching attempts, skipped
  questions, the questions asked, self-rated weak domains, text observations and next drills. Pacing lives separately in
  `SpeechDelivery.Sessions` (with ADR 0071's context labels).
- The phone authenticates as a **paired device**, not with the owner key, so it can't call the owner route today.
- Owner decision (Engineering Lab addendum): one APK with an **audio-only companion mode**, unchanged, and the Engineering Lab mode,
  chosen by a switch.

## Decision (proposed)

1. **One Core read model, `SessionSummary`,** for a session: questions attempted (count and titles, clipped), weak topics (the
   review's self-rated weak domains), pacing (the session's words per minute and ADR 0071 label when timing exists, else "pacing
   unavailable"), and the next recommended drill (the review's first next drill). Computed on read from `SessionReview` and
   `SpeechDelivery`; nothing new is stored. A **private session** (`RecordedPracticePrivacy.PrivateSession`) returns **counts only**:
   no question titles, weak-topic or drill strings that could reveal private interview content. A **retired** session is a 404.
2. **A companion-only device route, `GET /api/device/sessions/{id}/summary`,** with no new state:
   - **Who:** only a paired device credential (`DeviceId` set, not an owner browser); the owner key or a browser credential is a 403.
   - **When:** only while that device holds the **current, unexpired, unlocked `AudioLease` for that session**. The phone fetches the
     summary as the user stops, **before** it releases the lease. After release, or for any other device, session or a locked lease,
     it is a 404 (the browser still has the full review). If the server ends the window first, the phone simply has no summary.
   - **Response:** `Cache-Control: no-store`; the route is listed in the `CoreRoutes` parity coverage.
3. **On the phone: gated on the owner (slice 2).** `AGENTS.md`'s 30 November 2026 decision keeps the audio-only companion free of native
   feature screens. So **without an explicit owner exception, audio-only mode is spoken only**: after stopping, the phone reads the
   summary once through the existing on-device `VoiceFallbackSpeech` (`android.speech.tts.TextToSpeech`, offline, no paid provider;
   skipped silently if no offline voice is installed; never spoken when the device is locked). A card is shown only in Engineering
   Lab mode, or in audio-only mode if the owner grants that exception. Slice 1 (Core) doesn't depend on the answer.
4. **No model call or cost:** the summary is deterministic text from existing records, spoken on the device.

## Checks the slices must carry

- The summary's fields from a seeded session; "pacing unavailable" without timing; counts only for a private session.
- The device route answers only the paired device holding the current, unlocked lease for that session; another device, a locked or
  released lease, an unrelated or retired session give 404; the owner key or a browser credential gives 403; responses are no-store.
- A private session returns counts only.
- Android (slice 2, after the owner's answer): companion mode speaks the summary once through offline on-device speech and never when
  locked; any card renders exactly what Core returned (no scoring on the phone).

## Slices

1. `SessionSummary` and the device route, with tests.
2. Android, **after the owner answers**: the spoken summary in companion mode, and a card where permitted.

## Owner question

1. In audio-only companion mode, should the summary be **spoken** after the session (proposed), **shown only** as a card, or both?

## Rejected

- **Computing the summary on the phone:** violates the thin-client rule.
- **Giving the phone the owner key:** the device path exists so it never needs it.
