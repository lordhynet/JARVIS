# Engineering Lab: owner device acceptance checklist

Everything below is merged and passes CI (Android unit tests, lint and a debug build), but **none of it has been tried on a
real device**. These checks are the owner's: they need the phone, a pen and, later, the tablet. Record each result (pass,
fail, or what happened) with the app version and device in the review handoff. A failure goes back to development as a
finding; nothing here is changed by these checks.

## Before starting

1. **Core must have the code.** The phone checks call Core's Lab routes, so Core must run a build that includes the merged
   work (at least #263). The live server was last deployed on 3 December 2026 and does **not** include it. Either deploy
   first (an owner decision, using the existing procedure) or point the phone at a local Core.
2. **Install the debug APK** from the same development build, the usual way (Taildrop). It's the one app, same ID and
   signing: the audio-only companion must keep working after the install.
3. **Grant Lab access** to the phone in the browser's JARVIS device permissions. Without it the Lab shows "Lab access isn't
   on for this phone yet".
4. Phone first (S24 Ultra or S22), then the tablet. Keep a Bluetooth earbud handy for the audio checks.

## 1. Mode switch and the companion (V12-01)

- [ ] The Audio-only / Lab switch changes mode; TalkBack announces the selected tab; both targets are easy to hit.
- [ ] In Audio-only, a voice session, wake listening and earbud routing behave exactly as before the install.
- [ ] Switching to Lab while voice runs keeps voice running and shows "Voice keeps running. Switch back to Audio-only to
      control it."
- [ ] Lock the phone in Lab mode: the Lab closes; unlocking shows "Checking Lab access with Core…" before anything opens.

## 2. Canvas, pen and offline drawing (4a–4e)

- [ ] Draw with a finger and with the pen; undo and clear work; strokes survive closing and reopening the app.
- [ ] Rest a palm while drawing with the pen: the palm adds no strokes and never blocks the next pen stroke.
- [ ] The pen's eraser end removes only the strokes it touches; Undo brings them back.
- [ ] Turn on airplane mode after access was confirmed: the canvas stays usable with "Offline: Core can't be reached…",
      and the strokes sync when the connection returns.
- [ ] Revoke the Lab grant in the browser: the phone's local Lab data is wiped the next time it checks.
- [ ] Tablet: the canvas fills the screen in portrait and landscape.

## 3. Sources and the Lab-sources PIN (ADR 0045–0047, 0054)

- [ ] The sources list matches the browser's "Lab sources" tab.
- [ ] An owner action asks for the Lab-sources PIN; a wrong PIN is refused, and repeated wrong PINs lock as designed.
- [ ] A source's stored pages and its notes are shown; a new video note saves a time and always says "Transcript
      unavailable".

## 4. AI notes and select-and-ask (ADR 0050, 0051)

These stay **off** until the owner sets `Lab:Ask:Enabled` and a per-image maximum on a route (paid; owner decision).
While off:

- [ ] Asking about a selection is either not offered or refused with a message, nothing is charged, and drawing, saving
      and practice still work.

Once the owner turns it on (not part of this checklist's default run):

- [ ] Select part of the drawing and ask; the note appears beside it; accept, reject and one undo work; a note goes stale
      after the drawing changes.

## 5. Worked explanations (ADR 0058, #263)

- [ ] The Explanations section appears below the canvas, notes and sources, with three lessons.
- [ ] Play, pause, back, next, restart, speed, reduced motion, transcript and prediction stops all work.
- [ ] "Read aloud using an offline voice" speaks with the phone's own voice; it's disabled with the waiting message while
      a voice session, wake listening or recording is active.
- [ ] **Save video for offline playback:** pick a location in the save screen; the export runs to completion; the MP4 plays
      in another app with captions, and narration lines up with the scenes. Try once with narration and once without.
- [ ] Cancel an export part-way: no partial file is left in the chosen folder.
- [ ] Open the save screen, then lock the phone before choosing: on return the export doesn't start and the empty file is
      removed (or the message asks you to remove it).
- [ ] Airplane mode: only the saved public lessons show, with the offline notice.
- [ ] No offline voice installed: read-aloud stops with the "Local narration is unavailable" message and captions keep
      working; a narrated export never uses a cloud voice (note what it does instead).

## What these checks don't cover

- Anything paid (AI notes while off, any provider call), deployment, or turning on switches.
- The first real source fetch (V12-06); see `DELIVERY_STATUS.md`.
