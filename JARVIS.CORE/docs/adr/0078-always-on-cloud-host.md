# ADR 0078: an always-on cloud host for Core

Status: **proposed, revision 3** (12 December 2026).

R3 answers E348-2 (remaining) and E348-4:
- an invalid `Hosting:Role` refuses to start, and a missing role is legacy-only, below the restored and retired rules (§5);
- the age private identity never reaches the VM; decryption is on the admin device only (§4).

R2 answered E348-1 to E348-3:
- the recovery set now includes recordings and every key (§4);
- one fail-closed mode separates an isolated rehearsal from the single authoritative Core, with a fence on the old host (§5 and
  §6);
- the move satisfies the full D1 checklist, and rollback never resumes stale privacy or accounting state (§7 and §8).

**Owner decision:** "I want to host on cloud", so that JARVIS keeps running when the Dell is off, asleep or restarting.

**Requirements:**
- §"Operations": "For continuous operation independent of that laptop, deploy Core, worker and PostgreSQL to an always-on mini-PC
  or hosted environment ... Verify power-loss recovery, database restore and WAN interruption before rolling out 24/7 schedules".
- Rollout step 4: "pass reboot, deduplication, restore, budget and soak gates".

**Scope:** this ADR is design only. It creates no cloud resource, changes no live setting, moves no data and performs no erasure or
key operation. Each slice needs its own exact-source review, and the cutover needs the owner's explicit go-ahead.

## Why now

On 11 December at 22:30 the Dell restarted. Docker Desktop didn't start again, so Core, the database and every scheduled job were
down for about three hours until Docker was started by hand.

## What stays the same

- **One Core, one database.** The same Linux image (built on GitHub, fetched by digest), the same compose files and the same 42
  migrations. No new service, queue, cache, scheduler, budget service or orchestrator.
- **Existing recovery paths stay.** The backup and restore scripts, the restore drill (ADR 0073) and the protected recovery
  checklist (`docs/PROTECTED_RECOVERY.md`) are reused and extended, not replaced.
- **Business logic stays in Core.** Wake word, Bluetooth audio and any future Windows device control stay on their devices.
- **The AI budget is unchanged.** Hosting is infrastructure, outside the AI budget, and set by the owner.

## Decision

### 1. One small Linux VM

- **One virtual machine** in a UK or EU region, running Docker Engine with the existing compose files.
- **Starting size:** 2 vCPU, 4 GB memory and 40 GB disk. This is a starting size, not a measured capacity guarantee. Live today
  uses about 0.2 GB for the API and 0.1 GB for PostgreSQL. The soak measures actual use.
- **Provider:** the owner's choice. The design needs only a Linux VM, encrypted disks and snapshots; no provider-specific service.
- **Restarts:** Docker starts at boot (systemd). Both containers keep `restart: unless-stopped`.

### 2. Private access, least privilege

- **No public ports.** The provider firewall allows no inbound traffic. Ports stay bound to `127.0.0.1`.
- **Two tailnet tags:**
  - `tag:jarvis-isolated` for the rehearsal and soak instance;
  - `tag:jarvis-core` for the single authoritative instance.
- **Tailnet access rules:**
  - Only the owner's admin device may reach `tag:jarvis-isolated` (SSH and diagnostics). The phone, browsers and other devices
    get no access.
  - `tag:jarvis-core` admits the owner's devices on HTTPS. Admin SSH comes from the admin device only.
- **HTTPS:** Tailscale Serve (Funnel off) is enabled only on the authoritative instance. The isolated instance serves no HTTPS
  name. Serve follows tailnet access rules ([Tailscale Serve](https://tailscale.com/docs/features/tailscale-serve)).
- **Admin access:** SSH over Tailscale only, key-based, password login disabled.
- **Phone and browser:** the Android app stores its server address (`SavedConnection`, validated by `CoreAddress`). The owner
  re-saves it after cutover. Device credentials live in the database and move with it. No app change is needed.

### 3. Secrets and keys

- **`appsettings.json`** (provider keys, budgets, routing) is copied to the VM over SSH with owner-only permissions (`0600`). It is
  never committed, logged or baked into an image.
- **Key inventory.** The recovery set lists, by ID only and never by value:
  - every active and retained `ProtectedRecords` key needed by envelopes and retry proofs;
  - `Recordings:EncryptionKey` where recordings apply.
- **Offline copies:** keys keep the separate offline copy the restore drill already requires. Removing a retained key that old
  records or proofs still need is refused.
- **Rotation:** after the 14-day rollback window closes, the owner rotates the OpenAI and Anthropic keys, so that neither stays
  valid on two machines.

### 4. The recovery set (E348-1)

A **recovery set** is one consistent capture, taken with writers stopped. It has one identity: the source host, the time, the
schema version and a hash of the manifest. It contains:
1. the database (`pg_dump` custom format);
2. **the recording volume:** every file under `/app/recordings`, which is already encrypted by Core, or a **verified-absence
   record** (file count 0, with `Recordings:Enabled` and the volume checked). On 12 December live had recordings off and 0 files.
   The set records that rather than assuming it;
3. the key inventory from §3, as IDs, plus the encrypted key bundle;
4. a manifest with counts, hashes, and the backup's age against the RPO.

**Encryption:** the set is encrypted with age to the owner's public key. The VM holds only the public recipient. The age private
identity **never reaches the cloud VM**: not as a file, a temporary file, an environment variable, a command-line argument or a log
line.

**Restoring:**
- the owner decrypts on the admin device;
- the decrypted data goes to the VM over SSH on Tailscale (the reviewed encrypted channel), directly into the restore;
- decrypted copies on the admin device are removed afterwards.

Deleting a key after use is not offered as a substitute for this boundary. The application keys that Core needs while running are
separate (§3).

**Where it's stored:**
- on the VM, where only the last few are kept;
- off the VM, in object storage in another region or account, with versioning on;
- optionally, a copy on the Dell.

**Schedule:** nightly, plus before every deploy and migration. The nightly set briefly stops the API so that it captures a
consistent state.

**Old backups:** the restore script keeps accepting Windows DPAPI files on Windows.

### 5. One mode switch, fail-closed (E348-2)

Today's switches are separate: `Jarvis:WorkflowsEnabled`, `Push:Enabled`, `Recordings:Enabled`, `Forge:Enabled`, provider keys
and integrations. None of them is a global fence. `RuntimeWorker` still writes state, and owner HTTP routes stay open when
workflows are off.

There is no global isolation guard today, so slice 2 adds one setting, **`Hosting:Role`**.

| Value | What Core does |
|---|---|
| `isolated` | **Closed:** normal owner entry, device connections, voice, every background producer (workflow, agent, calendar, career follow-up, push, travel, FX refresh, Home Assistant) and every provider dispatch. **Open:** health, the restore-drill and diagnostic routes, reachable only from the admin device. |
| `authoritative` | Today's behaviour, unless the database is restored or retired (below). |
| **supplied but invalid** (any other string, including typos, empty, whitespace or a different case) | **Core refuses to start**, on every database, before any route, producer or provider starts. An invalid value never grants authority or dispatch. |
| **missing** (the key is absent) | **Legacy compatibility only:** the Dell's existing install, whose database carries neither a recovery-set identity nor a retirement marker, keeps today's behaviour, so the release that adds the setting doesn't break live. A database that **is** restored or retired refuses to start without an explicit valid role. The VM setup scripts always write the role explicitly. |

**Precedence:**
1. a retirement marker forces `isolated`, whatever the role says;
2. a restored identity that hasn't been cleared requires an explicit valid role and allows `authoritative` only after the owner
   clears it at cutover;
3. only then does the role apply.

Missing-role compatibility can't override 1 or 2.

**Retirement marker.** At cutover, after the final recovery set is captured, the old host's database gets a **retirement marker**.
A Core whose database carries the marker refuses `authoritative` and behaves as `isolated`. Only the rollback runbook clears it,
after the reconciliation in §8.

### 6. States and transitions

| State | Dell | VM | Preconditions (all fail-closed) |
|---|---|---|---|
| **A. Today** | authoritative | none | — |
| **B. Rehearsal** | authoritative | isolated, no HTTPS name, `tag:jarvis-isolated` | The recovery set was captured with Dell writers stopped (a short, owner-acknowledged pause) |
| **C. Infrastructure soak (7 days)** | authoritative | isolated | B passed. VM reboots, stop/start, WAN cut and nightly off-VM sets are tested. **Measures infrastructure only; it cannot accept real deduplication or budget behaviour** |
| **D. Cutover** | **retired**: marker written, containers set to `restart: no`, Serve off | authoritative, `tag:jarvis-core`, Serve on | C passed; the owner says go. Before the VM gets production settings, the Dell is fenced and **verified by rebooting the Dell**: Core either doesn't start or refuses `authoritative` |
| **E. Production acceptance (7 days)** | retired | authoritative | Real workload, owner-authorised. Deduplication, budgets and accounting are accepted here |
| **F. Rollback** | authoritative after §8 | retired (marker) | See §8 |

**Never two Cores in authority:**
- every move into `authoritative` requires the other host to be `isolated` or retired, and verified so;
- a reboot in any state can't restore authority, because of the marker, the restart policy and the absence of a Serve name.

### 7. The move satisfies D1 in full (E348-3)

Rehearsal B runs the complete `docs/PROTECTED_RECOVERY.md` checklist on the isolated VM, not a subset:
1. **Stopped-writer capture:** the recovery set from §4.
2. **Restore:** the database, keys and recordings. The schema check runs, and a synthetic marker is decrypted through the restored
   key path.
3. **Privacy deletions re-applied:** every erasure or source deletion accepted after the set was captured is re-applied
   through the supported paths, using current owner evidence. If that evidence is missing, the result is **unverified**.
4. **Reconciliation verified:** epochs and tombstones are checked. An old source request returns its retired response and can't
   recreate deleted text, even after another restart. Restored recording files are checked through the supported recording path.
5. **Content-free evidence:** the set identity, key IDs, the marker result and the reconciliation evidence.

The result separates three levels:
- the **script passed**;
- **D1 accepted** (the owner reviewed steps 3 and 4);
- **cutover approved** (the owner's go-ahead).

Passing one doesn't imply the next.

### 8. Rollback without resurrecting deletions (E348-3)

A stale copy must never resume normal use. Rollback restores the newest state, in this order:
1. **The VM's own final recovery set,** taken with writers stopped. This is the normal case.
2. **The newest off-VM nightly set,** if the VM is lost.
3. **The Dell's stopped copy,** as a last resort only.

For 2 and 3:
- every privacy deletion and erasure accepted after that set must be reconciled (§7 step 3);
- **accounting must be reconciled before any paid work:** uncertain provider dispatches and the usage ledger after the set's time.

Until both are recorded, the restored Core stays `isolated`. Normal entry, devices, schedules and providers stay closed. The design
doesn't assume a durable deletion journal exists. If evidence is missing, normal use stays blocked pending the owner.

## Tests (each implementation slice brings its own)

- **Recordings:** a synthetic recovery set with a non-empty recording and its database row restores and decrypts through the
  recording path. A missing file, a missing key or a hash mismatch fails the restore.
- **Old host can't regain authority:** a database with the retirement marker refuses `authoritative` after a restart.
- **The role matrix:** each supported role, a typo, empty, whitespace, a different case and other invalid values is tested against
  legacy, restored, promoted (restored identity cleared) and retired databases:
  - invalid values always refuse to start;
  - a missing role works only on a legacy database;
  - the retired and restored rules win over the role.
- **Backup key boundary:** the VM backup path needs only the public recipient. The restore interface runs the decryption on the
  admin device, and a test fails if the restore script on the VM asks for or accepts an age identity.
- **Restored database needs a role:** a restored database with no role set refuses to start.
- **Isolated is closed:** in `isolated`, a device or owner-entry request is refused, every producer stays idle, and a provider
  dispatch is refused before any HTTP call (no paid call in tests).
- **No resurrection:** a deletion made between capture and rollback stays deleted after restore and reconciliation, including after a
  restart. Resumption is refused when the deletion or key evidence is missing.

## Slices

| # | Slice | Needs |
|---|---|---|
| 1 | Recovery set: capture, encrypt (age), manifest, restore and verify, including recordings and the key inventory; DPAPI restore kept | Review |
| 2 | `Hosting:Role`, the retirement marker and the restored-database start rule, with the tests above | Review |
| 3 | VM setup runbook and scripts (Docker at boot, firewall, tailnet tags and rules, Serve on the authoritative host only, log rotation, unattended updates); dry-run checked | Review |
| 4 | Rehearsal B and full D1 (§7), then the infrastructure soak C | Owner creates the VM; slices 1 to 3 merged |
| 5 | Cutover D, production acceptance E, the 14-day rollback window | Owner go-ahead; D1 accepted |

## Operations

- **Unattended OS security updates,** with reboots in a quiet window. Each reboot is a recovery test.
- **A health check every five minutes from outside the VM** over Tailscale, with a push alert after two failures. The alert must
  not depend on JARVIS, since JARVIS is what's being checked.
- **Limits:** Docker log rotation, and a warning at 80% disk.
- **Deploys:** the existing image override file and rehearsal, run on the VM.

## Owner answers

1. **Provider:** "Go with digital ocean" (12 December). **Region:** London (`LON1`) is assumed, pending the owner's
   confirmation. Section 1 still applies: a plain Droplet with Docker Engine and no DigitalOcean-specific service in the runtime
   path, so another provider remains a re-run of the same migration. The owner creates the account; no account or resource is
   created on their behalf.

**Funding is separate from the provider choice (E348-5).** The choice was made expecting GitHub Student Developer Pack credit.
That DigitalOcean offer stopped accepting redemptions after 31 July 2026, and remaining Pack credits expired on 1 August 2026
([partner changelog](https://github.com/github-education-resources/Student-Developer-Pack-Current-Partners-FAQ/blob/main/SDP-changelog.md),
[announcement](https://github.com/orgs/community/discussions/201240)). Any other credit on the owner's account is **unverified**.
Hosting is therefore treated as paid from day one. **Before any resource is created**, the owner approves a total monthly limit for
the VM, backup storage and transfer, and funding is checked at that point. No resource is created while the limit or funding is
unresolved.

## Owner questions

1. **Region confirmation:** London is assumed. Say if another region is preferred.
2. **Monthly hosting limit (required before provisioning):** the total for the VM, backup storage and transfer.
3. **Off-site backups:** DigitalOcean Spaces in another region (for example Amsterdam, `AMS3`) with a separate access key, or a
   different provider? The proposal is Spaces in Amsterdam.
4. **Rollback window:** is 14 days right?
5. **Pauses:** may the nightly recovery set pause JARVIS for a minute or two at a quiet hour (for example 04:00)?

## Risks

- **Provider breach or misconfiguration.** Mitigations: no public ports, tailnet rules, an encrypted disk, owner-only secrets,
  Core's protected-record encryption, and backup keys that never sit on the VM.
- **Tailscale is the only way in.** If it's down, JARVIS is unreachable but keeps running scheduled work. Admin access falls back
  to the provider console.
- **Cost overrun.** Controlled by a fixed VM size, storage lifecycle limits and the owner's cap.
