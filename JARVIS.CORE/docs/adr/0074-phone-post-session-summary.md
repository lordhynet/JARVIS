# ADR 0074: a post-session summary on the phone (requirement §16 item 15)

Status: **proposed** (7 December 2026). Requirement §16 item 15 ("The app can display a post-session summary containing at least:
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
   `SpeechDelivery`; nothing new is stored. Private interview sessions return only counts (no titles), as other general readers do.
2. **A device route, `GET /api/device/sessions/{id}/summary`,** for a paired, unlocked device that owns or last held that session's
   audio lease; any other device or session is a 404. No owner key on the phone.
3. **On the phone, display only** (thin client): after a session ends, the app shows the summary as a card. In **audio-only
   companion mode** it is **also spoken once** by the existing voice ("You attempted four questions; weak topic: databases; pace
   within the guide; next: a rapid drill on databases") so the mode stays usable without the screen; the card is there if the owner
   looks. In Engineering Lab mode it is a card only.
4. **No model call or cost:** the summary is deterministic text from existing records.

## Checks the slices must carry

- The summary's fields from a seeded session; "pacing unavailable" without timing; counts only for a private session.
- The device route refuses another device, a locked device and an unrelated session (404), and never accepts the owner key path.
- The Android card renders exactly what Core returned (no scoring on the phone), and companion mode speaks it once.

## Slices

1. `SessionSummary` and the device route, with tests.
2. The Android card and the spoken line in companion mode.

## Owner question

1. In audio-only companion mode, should the summary be **spoken** after the session (proposed), **shown only** as a card, or both?

## Rejected

- **Computing the summary on the phone:** violates the thin-client rule.
- **Giving the phone the owner key:** the device path exists so it never needs it.
