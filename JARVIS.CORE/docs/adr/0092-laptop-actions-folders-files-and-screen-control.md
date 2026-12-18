# ADR 0092: laptop actions — open folders and files, and press buttons on the screen

Status: **proposed** (18 December 2026; revised the same day for review R1: confirmation and focus states, screen names kept out of receipts, file tokens bound at open time; R2: no keyboard yes in this slice). It adds new actions on the owner's laptop, so this design needs review before any code, and
each slice needs its own exact-source review.

## Owner request (18 December 2026)

- "Build the part that I can ask JARVIS to … control my laptop and carry out actions."
- Asked which actions: "everything, e.g. open my Downloads, click on Submit etc." No Home Assistant.

## Context

The Windows companion already runs signed device commands from Core (`WindowsCommandProtocol`, `JARVIS.CORE/src/Jarvis.Contracts/WindowsCommands.cs`):

| Capability | What it does | Target |
|---|---|---|
| `windows.app.open` | Starts an app | An id from the owner's `actions.json` allow-list, never a path |
| `windows.url.open` | Opens a web page | An allow-list id, never a URL |
| `windows.media.control` | Play, pause or next | Fixed actions |
| `windows.volume.change` | Volume up, down or mute | Fixed actions, 1–10 steps |
| `windows.workstation.lock` | Locks the laptop | — |
| `windows.notification.show` | Shows a message | Text of at most 500 characters |
| `windows.files.find` | Finds files by name | A folder id from the allow-list, plus a name with no path characters |

Every command is:
- granted per device by the owner in Core's Tools tab;
- signed by Core and checked against the dispatch fence before it runs;
- off while the laptop is locked, except media and lock;
- turned on locally with the companion's laptop-actions checkbox.

Nothing can open a folder or a file, or press anything on the screen.

## Decision (proposed)

### 1. Open a folder

- New capability `windows.folder.open`, with `folderId` taken from the same allow-list that `files.find` uses, for example `downloads` and `documents`.
- It opens File Explorer at that folder. It never takes a path.
- It runs like `windows.app.open`: it needs the grant and the checkbox, and is refused while locked.

### 2. Open a file that JARVIS found

- New capability `windows.file.open`. It takes a result token from a `files.find` answer made on the same laptop in the last 2 minutes. It never takes a path.
- The companion keeps the token-to-file map in memory only. Core never sees a full path.
- Only listed document and media types open: pdf, docx, xlsx, pptx, txt, md, csv, jpg, png, mp3 and mp4.
  - Programs, scripts, shortcuts and installers are refused, for example exe, msi, bat, cmd, ps1, vbs, js, lnk and url.
  - A file whose type the companion can't confirm is refused.

**What a token is bound to (R1 E407-3).** This extends the existing `SafeWindowsPaths` validation; it is not a second file-access
service.

- The token is a random 128-bit value. It is never derived from the path. In the companion's memory it maps to the **verified
  object**, not just a path:
  - the device id and the `files.find` command id that produced it;
  - the allow-list root id and the allow-list generation (a hash of the folder entries in `actions.json` when the search ran);
  - the file's identity from the handle the search held: volume serial and file id (`GetFileInformationByHandleEx` with
    `FileIdInfo`), plus size, last-write time and extension.
- A token is used once. It expires 2 minutes after the search, and the map is lost if the companion restarts.
- **At open time**, nothing from the search is trusted. The companion runs the checks below in order and refuses at the first
  that fails, launching nothing:
  1. The token exists, is unused, is unexpired, and belongs to this device.
  2. The command passed the existing grant, lock, dispatch-fence and cancellation checks, run again at this moment.
  3. The root id is still in the **current** allow-list, and the generation still matches. A removed or changed root fails.
  4. The file is reopened through the extended `SafeWindowsPaths`. This uses the same root, parent and final-handle validation as
     the search: no reparse point or redirected parent is followed, and the final path from the handle
     (`GetFinalPathNameByHandle`) must still be inside the current root.
  5. The reopened handle's volume serial, file id, size, last-write time and extension equal the bound ones. A replaced, renamed,
     moved or rewritten target fails.
  6. The type is in the allowed list.
- The handle stays open, without delete or write sharing, while the shell launches the validated final path. The file can't be
  swapped between the check and the launch.
- The design doesn't claim to control what a document's own handler does after it opens a permitted file type.

### 3. See what can be pressed on the screen

- New capability `windows.screen.controls`. The companion reads the **foreground window** through Windows UI Automation. It never takes a screenshot.
- It returns at most 60 controls that can be pressed: buttons, links, menu items, tabs, check boxes and list items. For each it gives:
  - an opaque id;
  - the role;
  - the visible name, cut to 80 characters;
  - whether it is enabled.
- Document text, field contents and password fields are never read.
- The ids belong to that one snapshot. A snapshot is pinned to the **target window incarnation**, not to "whatever is in front":
  - the window handle;
  - the process id and process start time;
  - the verified executable;
  - for each control, its UI Automation runtime id.

  The ids expire after 60 seconds, when that window closes or navigates (its incarnation or the control's runtime id changes), or
  when a newer snapshot is taken.
- Only apps on the owner's control list can be read. A list entry is a **verified executable identity**, not a process-name string:
  - its full image path, checked with the existing executable allow-list facilities;
  - its signer where the file is signed;
  - for example Chrome, Edge, File Explorer and Word.

  A process that only has a matching name doesn't qualify. Anything else answers "that app isn't on your list".

### 4. Press a control, after confirming on the laptop

- New capability `windows.screen.press`. It takes an id from the latest snapshot and nothing else, so no coordinates, names or free text.
- Before pressing, the companion asks **on the laptop itself**: the voice window shows "Press ‘Submit’ in Chrome?" and JARVIS says it aloud.
  - The owner answers yes by voice, or with a click on the window's Yes button (no keyboard yes in this slice, see 4a).
  - Anything else, or 20 seconds of silence, cancels.
- The confirmation is local, so a command that arrives from anywhere else, or a page that tries to steer the model, still can't press anything without the owner at the laptop.
- The press uses UI Automation's invoke, toggle or select pattern on that one element. It never sends a mouse click at a position.
  These patterns don't need the target window to be in front, so the companion never moves focus back to the target to press.

#### 4a. Confirmation and focus (R1 E407-1)

- **What a pending press is pinned to:**
  - the command id, device id and dispatch fence;
  - the snapshot id;
  - the target window incarnation (handle, process id and start time, verified executable);
  - the element's runtime id, role and name as shown.

  A confirmation nonce is drawn when the prompt is shown and bound to all of these.
- **One pending press at a time.** A newer press command cancels the older one before its prompt appears. A yes answers only the
  nonce on screen when the input happened, so an old yes can never approve a newer command.
- **What counts as a yes.** It must be local input given while the prompt is shown:
  - **Voice:** the companion's own on-device recognizer, the one that already hears "Hi JARVIS", with a fixed yes/no grammar. It
    listens only after the spoken prompt has finished playing, so the prompt's own audio can't answer it. It listens only while
    this companion holds the single voice ownership. A transcript or tool result from the provider or model is **never** a yes.
    This is not a claim of speaker identification.
  - **A click:** on the Yes button of the companion's confirmation window only.
  - **No keyboard yes in this slice (R2 E407-1).**
    - The confirmation window never takes keyboard focus, so Enter keeps going to the target app.
    - An Enter pressed anywhere is never a yes, and JARVIS doesn't intercept keys to catch one. No global keyboard hook is used.
    - A keyboard way to confirm would need its own reviewed design, with an explicit owner step that focuses the confirmation
      window first.
- **Focus while asking.**
  - The confirmation window is shown without being activated (`WS_EX_NOACTIVATE`, topmost). It belongs to the companion's own
    process and carries the nonce.
  - A voice yes or a click on Yes leaves the foreground as it was. A non-activating window takes the click without becoming the
    foreground window.
  - **Any** foreground change while asking cancels, including to the confirmation window itself if something activates it.

| State | Event | Next |
|---|---|---|
| Idle | Press command passes grant, lock and fence checks; snapshot current; target incarnation and element present | Asking |
| Idle | Anything stale or missing | Refused (reason) |
| Asking | Local voice yes after the prompt finished, or a click on the confirmation window's Yes | Checking |
| Asking | "No", Escape, the window closed, or 20 seconds | Cancelled |
| Asking | Any foreground change (the target stays in front throughout) | Cancelled |
| Asking | Target window closes, navigates or is replaced (incarnation or runtime id changes) | Cancelled |
| Asking | Laptop locks, or the companion's laptop-actions switch is turned off | Cancelled |
| Asking | Core revokes the grant, the dispatch fence moves, or a newer command arrives | Cancelled |
| Checking | Recheck at this moment: grant, lock, fence and cancellation (the same checks as at dispatch); target incarnation; element runtime id, role, name, enabled and on screen | Pressing, or Refused (reason) |
| Pressing | Pattern call returns | Done, or Failed (reason) |

- Every end state writes one receipt (see 7). Cancelled and refused presses change nothing on the screen.

### 5. Type into a field (later slice)

- `windows.screen.type`: text of at most 500 characters into one editable field from the snapshot, with the same local confirmation, which shows the text.
- Password fields, as reported by UI Automation's IsPassword, are always refused.
- The snapshot in 3 lists pressable controls only. Typing needs its own reviewed design, which must define:
  - how editable fields are found and classified, without silently widening the snapshot;
  - a sensitive-field policy that goes beyond password fields.

### 6. Voice

- The Core voice tool `core_laptop` gets these actions: open folder, find file, open file, what's on screen, press, and later type.
- **The model treats screen names as untrusted data**, like any tool output. It can only pass back an id from the snapshot it was given.
- Core checks that the id came from the latest snapshot of that laptop.

### 7. Cost and privacy

- No new kind of AI call: control names go to the voice session that is already running. That session still counts against the
  global AI budget, still refuses when offline, and still follows the provider consent that applies to it.
- Screen reads happen only when the owner asks. The control list and the laptop-actions checkbox are off by default.
- **Screen names are content (R1 E407-2).** A tab or list item can carry a document title, a file name or a subject. There are
  three outputs, with different rules:

| Output | May hold screen names? | Kept? |
|---|---|---|
| The local confirmation prompt (window and spoken) | Yes: the one element's role and name | No: shown only while asking |
| The tool answer to the owner's running voice session ("what's on screen") | Yes, at most 60 names of 80 characters, marked as untrusted data | Not by Core. The provider conversation is governed by that session's existing consent and budget. Refused while locked |
| Durable device receipts, the command journal, diagnostic logs and memory | **No.** Only the command id, capability, status, fixed reason code, role, and the allow-list app id (never a window title) | Under the existing receipt retention, privacy export and erase |

- Typed text (the later typing slice) never goes into receipts or logs either.
- Nothing else about the screen is stored: no screenshots and no screen history.
- If the owner later wants names kept, that needs its own decision under the existing privacy protection, export, erase and
  retention rules, stated as such. It must not be described as "no history".

## Slices

1. `windows.folder.open`, and `windows.file.open` with types limited to the allowed list.
2. `windows.screen.controls`: the UI Automation snapshot, the app control list, and snapshot ids.
3. `windows.screen.press` with confirmation on the laptop.
4. The voice tool `core_laptop`.
5. `windows.screen.type`, then lights once the owner names the brand.

## Checks the slices must carry

- No path, URL or coordinate is ever accepted from Core or the model.
- A press without a yes on the laptop does nothing, including after a timeout, focus loss or window change.
- Password fields and apps outside the list are never read or touched.
- Locked laptop: every new capability is refused.
- Programs and scripts are never opened.
- **Confirmation (E407-1)**, with a controlled UI fixture window and no real owner desktop:
  - each of the two inputs (local voice yes, click on Yes) presses exactly once, and a click on Yes leaves the target in front;
  - a native fixture starts with the target in front: Enter, wherever it is pressed, never causes a press by JARVIS;
  - any foreground change while asking cancels;
  - timeout, "no", the target closing or navigating, lock, switch-off, revoked grant or moved fence while asking each cancel
    with no press;
  - an old yes can't approve a newer command;
  - the prompt's own audio doesn't answer it.

  Real UI Automation, focus and accessibility behaviour on the owner's laptop is a separate hardware acceptance, not shown by CI.
- **Receipts (E407-2):** a synthetic sensitive label appears in the local prompt but in no durable receipt, journal, diagnostic
  log or memory.
  - The whole result route counts, not just the final receipt. Today `WindowsCommandExecutor` journals each `WindowsActionResult`
    before reporting it, and the Windows voice tool reads results from stored receipts.
  - So the screen-controls answer travels on an explicitly transient projection, extending the existing authenticated, bounded
    request and voice path, and keeps the device, session, epoch, fence, expiry, consent and replay checks. Only the fixed
    metadata takes the durable path.
  - The answer stays inside the existing serialized tool-output byte limit, paging by whole controls when 60 names don't fit.
- **Local voice confirmation:** source-level proof of the microphone lifecycle.
  - Today `CompanionController` stops `LocalWakeListener` before a live session and captures through `ICompanionAudio`.
  - The yes/no recognizer keeps one audio owner, through a bounded, explicit capture hand-over or the same authorised stream.
  - It never turns background wake back on, and never sends the local confirmation through a second, unintended capture.
  - Tests cover lock, revoke, cancel, prompt-playback echo and clean-up.
- **File open hand-off:** source review checks the real handle and parent-handle lifetimes across the asynchronous shell launch.
  Target binding is never inferred from a path string or from `Process.Start` returning.
- **File tokens (E407-3)**, with temporary-file fixtures, each refused without launching anything:
  - an expired token, a token from another device, or a used token;
  - a changed or replaced target;
  - a redirected parent or root;
  - a root removed from the allow-list;
  - lock or revocation during the wait.

  A normal open still works.

## Owner questions

1. Which apps may JARVIS read and press buttons in? For example Chrome, Edge, File Explorer, Word or Outlook.
2. Confirm **every** press, or only ones whose name sounds consequential (submit, send, pay, buy, delete, post, transfer)? The design
   above confirms every press.
3. Which folders should "open my …" know? Downloads, Documents, Desktop, Pictures?
4. Lights: which brand are they (Philips Hue, TP-Link Tapo, Google Home or something else)? Without Home Assistant, each brand needs its own
   small design.
