# ADR 0041: one Android app with audio-only and Engineering Lab modes

Status: proposed (Engineering Lab Phase 0). Date: 30 November 2026.

## Context
The Android app (`uk.jarvis.mobile`) is the audio-only companion. The Engineering Lab addendum v1.1 needs a pen-first Lab on a tablet. On 30 November 2026 the owner first ruled the tablet a separate APK, then replaced that ruling: **"one Android app with an audio-only mode (the companion, unchanged) and an Engineering Lab mode, selected by a switch. Business logic stays in Core."** Workspace `AGENTS.md` and `CLAUDE.md` carry that wording.

## Decision
- One application ID and one APK on phones and tablets, with a user-visible switch: **Audio-only** or **Lab**.
- **Audio-only mode is the existing companion, unchanged.** Its routes (`CompanionRoutes` allowlist), voice, wake, recording privacy and foreground services keep their current behaviour and tests. The Lab adds nothing to its surface.
- **Lab mode** is a separate feature package with its own route allowlist. Its local state is limited to ink and notes awaiting sync (ADR 0043). Interpretation, scoring, tutoring, simulation authority and budgets stay in Core.
- **The switch is presentation only.** It isn't an authorization boundary (ADR 0042), it isn't an audio takeover, and it never starts, stops or transfers a voice session held by another device (LAB-12). Voice in Lab mode (design defence) uses the same `AudioOwnership` lease rules.
- **No keys in the app** (LAB-13). Credentials stay in `CredentialVault`.

## Consequences
- Audio-only regression tests must pass unchanged in every Lab slice.
- The app gains a Lab route allowlist and generated Lab contracts once the Core endpoints exist.
- The tablet layout is landscape-first and responsive. **Phone Lab layout: owner undecided (30 November 2026).** The owner will **test on the phone first**, so from Phase 1 the responsive Lab canvas runs on the phone as an interim test surface. The final phone layout (full canvas, read-only canvas, recall and defence only, or something else) stays open until the owner chooses, and tablet acceptance is still required for Phase 3B. Nothing in Core may assume either answer: Lab endpoints are device-type neutral under ADR 0042.
- Supersedes the unmerged earlier native-tablet ADR proposal (draft "ADR0040"), which the reviewer didn't accept.
