# ADR 0092: laptop actions — open folders and files, and press buttons on the screen

Status: **proposed** (18 December 2026). It adds new actions on the owner's laptop, so this design needs review before any code, and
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

### 3. See what can be pressed on the screen

- New capability `windows.screen.controls`. The companion reads the **foreground window** through Windows UI Automation. It never takes a screenshot.
- It returns at most 60 controls that can be pressed: buttons, links, menu items, tabs, check boxes and list items. For each it gives:
  - an opaque id;
  - the role;
  - the visible name, cut to 80 characters;
  - whether it is enabled.
- Document text, field contents and password fields are never read.
- The ids belong to that one snapshot. They expire after 60 seconds, or as soon as the foreground window changes.
- Only apps on the owner's control list can be read, by process name, for example `chrome.exe`, `msedge.exe`, `explorer.exe` and `winword.exe`. Anything else answers "that app isn't on your list".

### 4. Press a control, after confirming on the laptop

- New capability `windows.screen.press`. It takes an id from the latest snapshot and nothing else, so no coordinates, names or free text.
- Before pressing, the companion asks **on the laptop itself**: the voice window shows "Press ‘Submit’ in Chrome?" and JARVIS says it aloud.
  - The owner answers yes by voice, or with Enter or a click on the window.
  - Anything else, or 20 seconds of silence, cancels.
- The confirmation is local, so a command that arrives from anywhere else, or a page that tries to steer the model, still can't press anything without the owner at the laptop.
- The press uses UI Automation's invoke, toggle or select pattern on that one element. It never sends a mouse click at a position.
- Refused when:
  - the window or element changed since the snapshot;
  - the element is disabled or off screen;
  - the app is not on the control list;
  - the laptop is locked.
- The receipt says only which role and name was pressed, or why not, and lands in device receipts.

### 5. Type into a field (later slice)

- `windows.screen.type`: text of at most 500 characters into one editable field from the snapshot, with the same local confirmation, which shows the text.
- Password fields, as reported by UI Automation's IsPassword, are always refused.

### 6. Voice

- The Core voice tool `core_laptop` gets these actions: open folder, find file, open file, what's on screen, press, and later type.
- **The model treats screen names as untrusted data**, like any tool output. It can only pass back an id from the snapshot it was given.
- Core checks that the id came from the latest snapshot of that laptop.

### 7. Cost and privacy

- No new AI call: control names go to the voice session that is already running.
- Screen reads happen only when the owner asks. Nothing is kept: no screen history, and receipts hold the role and name only.
- The control list and the laptop-actions checkbox are off by default.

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

## Owner questions

1. Which apps may JARVIS read and press buttons in? For example Chrome, Edge, File Explorer, Word or Outlook.
2. Confirm **every** press, or only ones whose name sounds consequential (submit, send, pay, buy, delete, post, transfer)? The design
   above confirms every press.
3. Which folders should "open my …" know? Downloads, Documents, Desktop, Pictures?
4. Lights: which brand are they (Philips Hue, TP-Link Tapo, Google Home or something else)? Without Home Assistant, each brand needs its own
   small design.
