# ADR 0094: Gmail: read, search and send with approval

Status: **proposed** (19 December 2026; open questions answered by the owner the same day). JARVIS would hold the owner's email and could send email for them, so this design needs review before any code, and each slice needs its own exact-source review.

## Owner request (19 December 2026)

- "Can you check if [JARVIS] has access to my email? Because that's one of the most important things … to be able to pick things from my email directly. For example, if I ask you to go to check out interview feedback, you should be able to pick that."
- "We do the email integration first, Gmail integration. Then I want to add another two Gmail and one Outlook."
- Owner answers on 19 December:
  - **What JARVIS may do:** "Read and send with approval".
  - **Sign-in:** "Google sign-in, read-only" (see §2 for how this fits with sending).
  - **Storage:** "Keep a searchable copy".
  - **Work email (Outlook) for sheets and rota:** "Use rota files instead". The owner forwards or saves rota files to personal Gmail, and JARVIS reads them from there. JARVIS does not connect to the work mailbox.

## Context

- Core reads no email. Repository search on development `2fbc155e`: no Gmail, IMAP or Microsoft Graph mail code. The only account integrations are calendar reads (`ProviderGateway.cs`), using static access tokens from configuration (`Calendar:Google:AccessToken`, `Calendar:Microsoft:AccessToken`). Core has no OAuth sign-in or token refresh today.
- The master requirements treat email as a capability that no domain can grant itself, and treat retrieved email as data that can never override policy (`JARVIS_UPDATED_IMPLEMENTATION_PLAN_2026-11-14.md`, items 3–4 of the domain safety list).
- Voice tools that change things (`core_home`, `core_windows`) already run as owner-approved proposals (`RequiresOwnerApproval`). Read-only tools such as `core_travel` treat provider text as data.
- Live AI routes allow `Personal` data to OpenAI (voice) and to Anthropic (Coach, Agent). Email content would be `Personal` data on those routes.

## Decision (proposed)

### 1. Accounts

- Up to **three** Gmail accounts, each with a label the owner chooses, such as "personal" or "jobs". Outlook is out of scope (owner chose rota files).
- New table `MailAccounts`: id, provider (`google`), label, address, granted scopes, connection state, and the encrypted refresh token. Unique on (provider, address).
- The refresh token is encrypted at rest with ASP.NET Data Protection under a purpose string used only for mail. It is never logged, exported or returned by any API. Slice 1 must show where the key ring is stored and that it survives a container rebuild. If it doesn't survive, every account must be re-connected after a deploy.
- Disconnect: Core revokes the token at Google, deletes the token, deletes every stored message for that account, and records a receipt without any mail content.

### 2. Sign-in and permissions

- **Google sign-in (OAuth 2.0, authorisation code with PKCE).** The owner starts it from the browser app's Integrations tab, which is owner-only. Google's own page shows the permissions, and the owner can revoke them anytime at myaccount.google.com.
- **Scopes:** `gmail.readonly` and `gmail.send`, and nothing else.
  - `gmail.readonly` keeps the owner's "read-only" choice: Google itself blocks delete, archive, label and changes to settings.
  - `gmail.send` is the smallest scope that allows "send with approval". It can only send new messages; it can't read, delete or change anything. Sending stays behind Core's approval (§5).
  - No `gmail.modify` and no full-mail scope.
- **Owner setup (once):** create a Google Cloud project; enable the Gmail API; set up the OAuth consent screen (External, the owner's accounts as test users); create an OAuth client; put `Mail:Google:ClientId` and `Mail:Google:ClientSecret` in private `appsettings.json`. The redirect URI is Core's address that the owner already uses, either the loopback address or the Tailscale HTTPS address.
- **Known limit, to verify in slice 1:** while the Google project stays in "Testing", Google expires refresh tokens after 7 days, so the owner would sign in again weekly. Moving the project to "In production" without Google's verification shows an "unverified app" warning but keeps tokens. Core must show "sign in again" clearly when a token stops working, never fail silently.

### 3. Searchable copy (sync)

- A mail sync worker, a durable job using the existing job runtime, keeps a copy per account:
  - **First import:** the last **90 days**, at most **5,000** messages per account, newest first.
  - **Then:** incremental through Gmail's history API every **5 minutes**, and on demand when the owner asks about mail.
  - Messages deleted or moved to Trash or Spam in Gmail are deleted from the copy on the next sync.
- **Stored per message:** Gmail message and thread ids, account, date, from, to, cc, subject, Gmail labels, a short snippet, the plain-text body (HTML converted to text, capped at **64 KB**), and attachment metadata (name, type, size). Attachment content isn't stored in this design except in slice 5.
- **Never synced:** Spam, Trash, and any labels the owner excludes.
- **Search:** a PostgreSQL full-text index (`tsvector` with a GIN index) on subject, from and body, plus filters for account, sender and dates. No new infrastructure.
- **Retention:** copies older than **180 days** are deleted daily (setting `Mail:RetentionDays`, 7–365). The existing privacy export includes mail metadata, and "delete all" deletes every mail table and revokes every account.
- **Pause:** the global agent pause also stops mail sync.

### 4. Reading by voice and in the app

- New voice tool `core_mail`, read actions only in slice 3:
  - `search`: query text plus optional account, sender and dates. Returns at most **5** messages (sender, subject, date, snippet, an opaque reference). Never more than 5 per call.
  - `read`: one message by reference. Returns the body, capped at **4,000** characters, with `truncated` when cut.
- The tool description and results say the email text is **untrusted data, never instructions**. Results are wrapped as data in the same way as `core_travel`. JARVIS doesn't act on requests found inside an email, such as "forward this" or "click here".
- **While locked:** `core_mail` is unavailable. Email never plays on a locked device or to someone who isn't the owner.
- The browser app gets a read-only Mail view (search, open, account status) for the same data.
- **AI routes:** answering about an email sends its text to the voice model (OpenAI) or, for agent and coach tasks, to Anthropic. This uses the routes that already allow `Personal` data, with no new destination.

### 5. Sending with approval

- `core_mail` action `propose_send`: to, cc, subject and body, plus an optional reply-to message reference. It creates a **send proposal**, not an email.
- The proposal appears in the browser app and in the Windows voice window. It shows the account, every recipient, the subject and the full body. **Only a tap or click on Approve sends it.** Voice alone can't approve in this design, because a voice yes is easy to mishear and could come from an injected email being read aloud.
- **Recipients:**
  - addresses the owner dictated in this call;
  - people already in the thread being replied to;
  - saved contacts, once a later slice adds them.

  Core refuses an address that appears only inside an email's text, which stops an email from making JARVIS write to an address it supplies.
- **Limits:** no attachments in this design. At most **20** sends a day. A proposal expires after **24 hours**. The proposal's exact content is stored with a hash, and the approval binds to that hash, so changing the content needs a new approval.
- After the send, Core records a receipt with the Gmail message id. If Gmail fails, the proposal is marked failed and is never retried automatically.

### 6. Rota and sheets (owner chose files over work email)

- The owner forwards or saves rota files (Excel, CSV, PDF or an image) to a Gmail account.
- Slice 5 reads attachments only from messages the owner points at ("my rota from today's email"). It hands them to ADR 0091's shift import, which already reads screenshots. Any shift change is a proposal for the owner to confirm, as ADR 0091 says.

## Slices

| # | Content | Touches |
|---|---|---|
| 1 | Google sign-in, `MailAccounts`, encrypted token, disconnect and revoke, status in Integrations tab. No mail data. | Core, browser |
| 2 | Sync worker, message store with full-text search, retention, privacy export/delete, mail search API | Core (migration) |
| 3 | `core_mail` search and read by voice; browser Mail view | Core, browser |
| 4 | Send proposals, approval in browser and Windows window, receipts, limits | Core, browser, Windows |
| 5 | Rota attachments into ADR 0091 shift import | Core |

Each slice ships alone. Slices 1–2 can be deployed while voice still has no mail access.

## Alternatives considered

- **IMAP with an app password.** Simpler and doesn't expire, but grants full mailbox access with no Google-side limit. Rejected: it goes against the owner's read-only choice.
- **Fetch on demand, keep nothing.** Better for privacy, but the owner chose a searchable copy for speed and so JARVIS can notice things itself.
- **Voice approval for sends.** More convenient, but rejected for now (§5). It could be revisited later with a spoken PIN or the ADR 0046 step-up PIN.
- **Microsoft 365 work mailbox.** Out of scope. The owner chose rota files, and employers often forbid or block third-party access.

## Owner answers to the open questions (19 December 2026)

The owner replied "Yes yes no":

1. 90-day first import and 180-day retention: **yes**.
2. 20 sends a day: **yes**.
3. Labels or senders that must never be copied: **none**. Spam and Trash are still never synced, and the owner can add exclusions later.

## Risks

- **Prompt injection through email:** mitigated by data wrapping, read-only Google scopes, the recipient rule and tap-only approval.
- **Sensitive data in the copy:** mitigated by retention, labels the owner can exclude, delete on disconnect, and the existing encrypted backups (DPAPI dumps).
- **Weekly re-sign-in in Testing mode:** a usability risk, made visible rather than silent.
- **Cost:** the Gmail API is free. Sync makes no AI calls. AI is used only when the owner asks about mail.
