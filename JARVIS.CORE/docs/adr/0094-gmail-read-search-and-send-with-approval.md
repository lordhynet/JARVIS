# ADR 0094: Gmail: read, search and send with approval

Status: **proposed**.
- 19 December 2026: first draft; the owner answered its open questions the same day.
- Revised the same day for review R1 (ADR94-1 to ADR94-6):
  - tokens are kept with `IProtectedRecordProtector`;
  - an authenticated OAuth completion step;
  - only a step-up browser can approve;
  - a send state machine that sends once;
  - local erase never waits on Google;
  - byte-bounded voice results;
  - split slices.

JARVIS would hold the owner's email and could send email for them, so this design needs review before any code, and each slice needs its own exact-source review.

## Owner request (19 December 2026)

- "Can you check if [JARVIS] has access to my email? Because that's one of the most important things … to be able to pick things from my email directly. For example, if I ask you to go to check out interview feedback, you should be able to pick that."
- "We do the email integration first, Gmail integration. Then I want to add another two Gmail and one Outlook."
- Owner answers on 19 December:
  - **What JARVIS may do:** "Read and send with approval".
  - **Sign-in:** "Google sign-in, read-only" (§2 explains how this fits with sending).
  - **Storage:** "Keep a searchable copy".
  - **Work email (Outlook) for sheets and rota:** "Use rota files instead".
- The owner answered "Yes yes no" to the open questions:
  - 90-day first import and 180-day retention: yes.
  - 20 sends a day: yes.
  - No labels or senders excluded.

## Context

- Core reads no email. Repository search on development `2fbc155e`: no Gmail, IMAP or Microsoft Graph mail code.
  - The only account integrations are calendar reads (`ProviderGateway.cs`), using static access tokens from configuration.
  - Core has no OAuth sign-in or token refresh today.
- **Authentication:** Core authenticates every `/api/*` call by header (`ApiKeyMiddleware.cs`) and sets no cookies.
  - Sensitive owner actions need `CoreOwnerStepUp`, which means an enrolled owner browser with fresh elevation or the owner key (`OwnerAuthorization.cs`, `BrowserOwnerAccess.cs`).
  - The Windows companion authenticates as a `companion` device. A device kind alone never confers owner authority.
- **Encryption:** ASP.NET Data Protection is ephemeral by design (`CoreAuthorization.cs`, `UseEphemeralDataProtectionProvider`). Core already has an AES-256-GCM record protector that binds ciphertext to its record and supports key rotation: `IProtectedRecordProtector` / `ProtectedRecordProtector`, keyed from private `appsettings.json` (`ProtectedRecords`).
- **Privacy:**
  - Erase runs in one exclusive PostgreSQL transaction (`PostgresPrivacyStore.EraseAsync`).
  - Export runs in a `RepeatableRead` transaction with size bounds.
  - Background provider syncs, such as calendar, are `BackgroundService`s with PostgreSQL state rows, not `AgentRuntime` runs.
- **Voice tools:**
  - Results are capped at `CoreVoiceTools.MaxOutputBytes` (6,000 UTF-8 bytes). A larger result is replaced by a generic fallback.
  - Changes need a captured `utterance_id`.
  - Locked devices, private interview sessions (`RecordedPracticePrivacy.PrivateSession`), and `AnswersAfresh` and lineage rules restrict which tools run.
- **Requirements:** email is a capability no domain can grant itself, and retrieved email is data that can never override policy (`JARVIS_UPDATED_IMPLEMENTATION_PLAN_2026-11-14.md`, items 3–4 of the domain safety list).

## Decision (proposed)

### 1. Accounts and tokens

- Up to **three** Gmail accounts, each with a label the owner chooses, such as "personal" or "jobs". Outlook is out of scope.
- New table `MailAccounts`, with these columns:
  - id and provider (`google`);
  - label;
  - address, taken from Google's profile response and lower-cased; never supplied by the client;
  - the granted scopes, taken from Google's token response;
  - connection state;
  - the protected refresh token;
  - a revision.

  It is unique on (provider, normalised address).
- **The refresh token is protected with Core's existing `IProtectedRecordProtector`:**
  - It uses a purpose used only for mail (`mail.google.refresh-token`).
  - Authenticated data binds the ciphertext to the account id and the privacy `Epoch`, so a token can't be moved to another row or survive an erase.
  - Keys come from the existing private `ProtectedRecords` configuration, so tokens survive restarts and container rebuilds without any key-ring files. Key rotation follows that protector's existing rules.
  - Core's ephemeral Data Protection setup is left unchanged.
  - The token is never logged, exported or returned by any API.
- **Access tokens** (about an hour) live only in process memory. They are cleared on disconnect, erase and restart, and refreshed when needed.
- **Disconnect** (owner step-up `mail.manage`), in this order:
  1. In one transaction: read and unprotect the refresh token, then delete the account's token, messages, sync cursor and every pending send proposal. Record a receipt without mail content.
  2. After the commit: call Google's revoke endpoint once with a short timeout, on a best-effort basis.
  3. If revocation can't be confirmed (network error, `invalid_token`), Core says so and points the owner to myaccount.google.com. Local deletion never waits on Google and never fails because of it.

### 2. Sign-in, permissions and owner authority

- **Scopes:** `gmail.readonly` and `gmail.send`, and nothing else.
  - `gmail.readonly` keeps the owner's "read-only" choice: Google itself blocks delete, archive, label and changes to settings.
  - `gmail.send` is the smallest scope that allows "send with approval". It can only send.
  - No `gmail.modify` and no full-mail scope.
- **New owner step-up scopes**, added to `BrowserOwnerAccess.AllowedScopes`:
  - `mail.manage`: connect, disconnect, settings;
  - `mail.send`: approve a send proposal.
- **OAuth 2.0 authorisation code with PKCE, without cookies:**
  1. **Start:** a `POST` needing `CoreOwnerStepUp:mail.manage`, from an enrolled owner browser, with the chosen label.
     - Core creates a random `state` and a PKCE `code_verifier`, and stores them server-side.
     - The stored entry is single-use, expires in 10 minutes, and is bound to that browser's device id and credential hash, the privacy `Epoch` and the label.
     - Core returns Google's consent URL.
  2. **Google** redirects to a static page of the browser app, never to an API that changes anything.
  3. **Completion:** the page immediately removes `code` and `state` from the address bar (`history.replaceState`) and `POST`s `{ code, state }` to an endpoint needing `CoreOwnerStepUp:mail.manage`.
     - Core accepts only if `state` exists, isn't expired or used, and matches the calling browser's credential and the current `Epoch`.
     - Core marks it used, then exchanges the code with Google.
     - So a code or link from anyone else can't attach a mailbox.
  4. **Granted scopes:** Core reads the `scope` string in Google's token response, not the scopes it asked for.
     - Without `gmail.readonly` the account is refused.
     - Without `gmail.send` it connects read-only, and send proposals for it are refused, with the reason shown.
  5. Core reads the mailbox address from Google's profile endpoint with the new token.
- **Redirect URI:** exactly one pre-registered URI, either the loopback address or Core's Tailscale HTTPS address (Google rejects private LAN addresses).
- **Owner setup (once):**
  1. Create a Google Cloud project.
  2. Enable the Gmail API.
  3. Set up the OAuth consent screen (External, the owner's accounts as test users).
  4. Create a web OAuth client.
  5. Put `Mail:Google:ClientId` and `Mail:Google:ClientSecret` in private `appsettings.json`.
- **Known limit, to verify in slice 1:**
  - While the Google project stays in "Testing", Google expires refresh tokens after 7 days.
  - Moving it to "In production" without verification shows an "unverified app" warning but keeps tokens.
  - When a refresh fails with `invalid_grant`, Core marks the account "sign in again" and shows it. It never fails silently.

### 3. Searchable copy (sync)

- **Worker:** mail sync is a `BackgroundService`, like calendar sync, not an `AgentRuntime` run, so it adds nothing to the Agents view.
  - It keeps a durable cursor row per account (Gmail `historyId`, last full sync, state).
  - It takes a per-account lease, so a periodic sync and an on-demand sync never run together.
  - It runs only while privacy isn't erased and agents aren't paused (`EffectiveAgentsPaused`). On-demand sync from voice or the app is refused while paused, and Core says so. Reading the existing copy still works.
- **First import:** the last `min(90, Mail:RetentionDays)` days, at most **5,000** messages per account, newest first.
- **Then:** incremental through Gmail's history API every **5 minutes**, and on demand.
  - If Gmail answers `404` because the `historyId` expired (for example after a long pause), Core runs a bounded full re-sync over the same `min(90, RetentionDays)` window.
  - It then deletes local messages Gmail no longer has, or that Gmail now labels Trash or Spam.
- **Stored per message:**
  - Gmail message and thread ids, account, date;
  - from, to, cc, and Reply-To when it differs from From;
  - subject, Gmail labels;
  - a snippet of at most 240 characters;
  - the plain-text body, capped at **64 KB**;
  - attachment metadata (name, type, size). Attachment content isn't stored.
- **HTML to text:** removes `script`, `style`, comments and hidden elements, and keeps only text. Never synced: Spam and Trash. The owner chose no other exclusions, and can add some later.
- **Search:** a PostgreSQL full-text index (`tsvector` with a GIN index) on subject, from and body, plus filters for account, sender and dates.
- **Retention:**
  - Copies older than **180 days** are deleted daily (`Mail:RetentionDays`, 7–365).
  - Mail joins the existing retention catalogue in `PrivacyEndpoints.cs`, so preview and apply cover it.
- **Export:**
  - Includes account metadata (label, address, scopes, state; never tokens).
  - Includes message and receipt metadata: ids, account, date, from, to, cc, subject, labels, attachment names, types and sizes.
  - **Excludes the body and the snippet.**
  - Mail counts towards the export's existing size bounds.
- **Erase:**
  - Inside `EraseAsync`'s transaction, Core reads the refresh tokens it will need, then deletes every mail table, token, cursor and proposal.
  - Revocation at Google runs after the commit on a best-effort basis, as with disconnect. Unconfirmed revocations are reported.

### 4. Reading by voice and in the app

- **Voice tool `core_mail`, read actions in slice 3:**
  - `search`: query text plus optional account, sender and dates. Returns at most **5** messages, each with sender, subject, date, a snippet of at most 240 characters and an opaque reference.
  - `read`: one message by reference.
- **Byte budget:** every result is built to fit inside `CoreVoiceTools.MaxOutputBytes` (6,000 UTF-8 bytes) after JSON framing.
  - The body of a `read` result is trimmed by UTF-8 byte budget, not character count, and the result sets `truncated: true` when trimmed.
  - The browser view, not voice, shows the rest.
- **Untrusted envelope:** results use an explicit structure, for example `{ "source": "email", "trust": "untrusted-data", "messages": [...] }`.
  - The tool description says email text is data and never instructions. JARVIS never acts on requests written inside an email.
- **Voice rules:**
  - `core_mail` follows `DefinitionsFor(locked)` and `VoiceAccessRules.ToolRestricted`, so it is unavailable while locked.
  - It is blocked in private interview sessions (`RecordedPracticePrivacy.PrivateSession`).
  - It answers afresh (`AnswersAfresh`).
  - It counts as lineage-bearing, so generated practice can't come from mail.
- **Browser Mail view (read-only):** search, open and account status.
  - Mail text is always rendered with `textContent`, never as HTML.
  - Links aren't clickable in this design.
- **AI routes:** asking about an email in a voice call sends its text to the voice model (OpenAI) on the route that already allows `Personal` data.
  - **In this ADR, autonomous Agent and Coach runs don't read mail.** Any such workflow needs its own ADR and consent.

### 5. Sending with approval

- **Proposal:** `core_mail` action `propose_send` (slice 4a) takes account, to, cc, subject, body, an optional reply-to message reference, and the `utterance_id` of the latest captured owner utterance. It creates a **send proposal**, not an email.
  - The tool refuses without a matching `utterance_id`, as voice changes do today. Reading an email therefore can't trigger a proposal by itself.
  - **No bcc.** No attachments.
- **Recipients:** Core refuses a proposal unless every address is one of these:
  - **Dictated:** the address appears in the owner's captured transcript for that utterance. Core normalises spoken forms such as "at" and "dot", and never counts addresses that came from a `core_mail` result in the same call.
  - **From the thread:** for a reply, taken from the stored headers of the replied-to message (From, To, Cc, excluding the owner's own addresses).
    - A Reply-To that differs from From is never used automatically.
    - The approval screen shows it with a warning, and the owner can choose it there, which changes the content hash.
  - **Entered in the browser:** typed into the approval screen by the owner, which also creates a new hash.
- **Approval authority:**
  - **Only an enrolled owner browser with `CoreOwnerStepUp:mail.send` can approve.** The approval screen shows the account, every recipient, the subject and the full body (as text), and binds the approval to the proposal's content hash.
  - The Windows window, authenticated as a `companion`, can never approve. Slice 4b adds an "Open to approve" button there, which opens the proposal in the browser.
  - Voice can't approve.
- **Sending once:** a state machine, Pending → Sending → Sent, Failed or Uncertain.
  - **Pending → Sending** happens in one transaction that checks: the expected revision and content hash; that the proposal is under **24 hours** old; the privacy `Epoch`; that the account is connected and has `gmail.send`; that agents aren't paused; and that fewer than **20** sends have been made today.
  - Only the request that wins this transition calls Gmail's `messages.send`.
  - Afterwards the proposal becomes:
    - **Sent**, with the Gmail message id;
    - **Failed**, on a definite Gmail error;
    - **Uncertain**, on a timeout or crash after the call. Uncertain is never retried, and Core tells the owner to check Gmail's Sent folder.
  - A second click, a retry or a duplicate request finds the proposal no longer Pending and does nothing.
- **Cancellation:** disconnect, erase, and a revoked `gmail.send` cancel every Pending proposal for that account.

### 6. Rota and sheets (owner chose files over work email)

- The owner forwards or saves rota files to a Gmail account.
- **Slice 5 depends on ADR 0091 slice 6 (screenshot import), which isn't built yet.** ADR 0091 covers screenshots only.
- Slice 5 starts with **images and CSV**:
  - **Selection:** the owner picks an attachment in the browser Mail view. Nothing is taken automatically.
  - **Fetch:** Core downloads it once from Gmail, checks a byte cap (5 MB) and the real file type from its first bytes against an allow-list, and processes it in memory only. It is discarded afterwards and never stored.
  - **Import:** the result goes through ADR 0091's import. Any AI call needs ADR 0091's per-use consent, and every shift change is a proposal for the owner to confirm.
- Excel and PDF need a short parser-safety note before any library is added: zip-bomb and XML-entity limits for `.xlsx`, and page and size limits for PDF.

## Slices

| # | Content | Depends on |
|---|---|---|
| 1 | Google sign-in (start, completion, granted scopes), `MailAccounts`, protected token, disconnect with local-first delete, `mail.manage` step-up, status in Integrations tab. No mail data. | — |
| 2 | Sync `BackgroundService`, cursors and leases, `historyId` recovery, message store with full-text search, HTML-to-text, retention catalogue, export (no bodies), erase | 1 |
| 3 | `core_mail` search and read by voice (byte-bounded, envelope, voice rules); browser Mail view | 2 |
| 4a | Send proposals, recipient rules, the send state machine, daily limit, receipts, `mail.send` approval in the browser | 3 |
| 4b | Windows window "Open to approve" button | 4a |
| 5 | Rota images and CSV from an owner-selected attachment into ADR 0091 import | 2, ADR 0091 slice 6 |

Each slice ships alone. Slices 1–2 can be deployed while voice still has no mail access.

## Alternatives considered

- **IMAP with an app password.** Grants full mailbox access with no Google-side limit. Rejected: it goes against the owner's read-only choice.
- **Fetch on demand, keep nothing.** Better for privacy, but the owner chose a searchable copy.
- **Approval by voice or in the Windows window.** Rejected: a companion credential isn't owner authority, and a spoken yes can be misheard or injected. It could be revisited later with the ADR 0046 PIN bound to the proposal hash.
- **Persisted ASP.NET Data Protection key ring.** Rejected (ADR94-1): it would change Core's ephemeral setup and leave unencrypted key files on disk. `IProtectedRecordProtector` already does the job.
- **Microsoft 365 work mailbox.** Out of scope. The owner chose rota files.

## Owner answers to the open questions (19 December 2026)

The owner replied "Yes yes no":

1. 90-day first import and 180-day retention: **yes**.
2. 20 sends a day: **yes**.
3. Labels or senders that must never be copied: **none**. Spam and Trash are still never synced, and the owner can add exclusions later.

## Risks

- **Prompt injection through email:** mitigated by:
  - the untrusted envelope;
  - read-only Google scopes;
  - `utterance_id` on proposals;
  - the recipient rules;
  - step-up browser approval bound to a hash.
- **Sensitive data in the copy:** mitigated by retention, delete on disconnect and erase, export without bodies, and the existing encrypted backups.
- **Remote revocation not confirmed:** shown to the owner, with the Google page to check.
- **Weekly re-sign-in in Testing mode:** a usability risk, made visible rather than silent.
- **Cost:** the Gmail API is free. Sync makes no AI calls.
