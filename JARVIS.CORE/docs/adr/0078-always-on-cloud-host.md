# ADR 0078: an always-on cloud host for Core

Status: **proposed** (12 December 2026).

**Owner decision:** "I want to host on cloud", so that JARVIS keeps running when the Dell is off, asleep or restarting.

**Requirements:**
- §"Operations": "For continuous operation independent of that laptop, deploy Core, worker and PostgreSQL to an always-on mini-PC
  or hosted environment ... Verify power-loss recovery, database restore and WAN interruption before rolling out 24/7 schedules".
- Rollout step 4: "Always-on rollout ... pass reboot, deduplication, restore, budget and soak gates".

**Scope:** this ADR is design only. It creates no cloud resource, changes no live setting and moves no data. Each slice below
needs its own exact-source review, and the cutover needs the owner's explicit go-ahead.

## Why now

On 11 December at 22:30 the Dell restarted. Docker Desktop didn't start again, so Core, the database and every scheduled job were
down for about three hours until Docker was started by hand. Phones and browsers couldn't reach JARVIS during that time.

## What stays the same

- **One Core, one database.** The same Linux image (built on GitHub, fetched by digest), the same `compose.yaml` and
  `compose.app.yaml`, the same 42 migrations. No new service, queue, cache or orchestrator. No Kubernetes, Redis or Kafka.
- **Business logic stays in Core.** Wake-word detection, Bluetooth audio and any future Windows device control stay on their
  devices.
- **The AI budget is unchanged.** Hosting cost is infrastructure, outside the AI budget, and set by the owner.

## Decision

### 1. One small Linux VM

- **One virtual machine** in a **UK or EU region**, running Docker Engine with the existing compose files.
- **Size:** at least 2 vCPU, 4 GB memory and 40 GB disk. Today's live use is about 0.2 GB for the API and 0.1 GB for PostgreSQL.
  The headroom covers migrations, backups and growth.
- **Provider:** the owner's choice. Any provider that offers a plain Linux VM in the UK or EU, encrypted disks and snapshots will
  do. Nothing in this design depends on a provider-specific service.
- **Restarts:** Docker starts at boot (systemd), and both containers keep `restart: unless-stopped`. This is the fix for the
  11 December outage.

### 2. Private access only

- **No public ports.** The provider firewall allows no inbound traffic. Ports stay bound to `127.0.0.1`, as today.
- **The VM joins the owner's tailnet.** Tailscale Serve terminates HTTPS with the tailnet certificate, the same way the Dell does
  now. Funnel stays off.
- **Admin access** is SSH over Tailscale only, key-based, with password login disabled.
- **Phone and browser:** the Android app already stores its server address (`SavedConnection`, validated by `CoreAddress`). The
  owner re-saves the connection with the new HTTPS name. Device credentials live in the database, so they move with the restore.
  No app change is needed.

### 3. Secrets

- **`appsettings.json`** (provider keys, `ProtectedRecords` keys, budgets, routing) is copied to the VM once over SSH. It gets
  owner-only permissions (`0600`) and is never committed, logged or baked into an image.
- **`ProtectedRecords` keys** also keep the separate offline copy the restore drill already requires. Losing them makes protected
  records unreadable.
- **Rotation after the move:** once the cloud host is live and the Dell copy is retired, the owner rotates the OpenAI and
  Anthropic keys, so that no key stays valid on two machines.

### 4. Backups that work on Linux

Today's backups are encrypted with Windows DPAPI (`backup-protection.ps1`), which only works for one Windows user. The VM can't
decrypt them.

- **New format:** `pg_dump` custom format, encrypted with age to the owner's public key. The private key never sits on the VM; the
  owner keeps it offline.
- **Schedule:** nightly, plus before every deploy and migration (as today).
- **Where:**
  - on the VM, where only the last few are kept;
  - **off the VM**, in object storage in a different region or account from the VM, with versioning on;
  - optionally, a copy pulled down to the Dell.
- **Old backups stay readable:** the restore script keeps accepting DPAPI files on Windows.

### 5. Moving the data (this is also the restore drill)

The move restores a Dell backup onto a clean machine, which is exactly what the restore drill (D1) proves. So D1 and the rehearsal
are one exercise.

1. **Rehearsal:**
   - take a backup on the Dell;
   - restore it on the VM;
   - start Core with paid AI, workers, push and integrations **off** (the same scratch settings as the deploy rehearsal);
   - run the drill script's checks (counts, protected-record decryption, RPO and RTO);
   - read the main routes.
   - **The Dell stays live throughout.**
2. **Seven-day soak** on the VM, with real settings but agents paused. **Pass conditions:**
   - no fail or crit log lines;
   - a reboot test and a VM stop/start test, each coming back healthy with no duplicate jobs;
   - a WAN interruption test;
   - nightly backups arriving off the VM, and one of them restored successfully.
3. **Cutover (owner go-ahead):**
   - stop the Dell API;
   - take a final backup and restore it on the VM;
   - migrate and start the VM;
   - re-save the phone and browser connection;
   - check a voice session and a practice answer.
4. **Rollback:**
   - keep the Dell's database and image **stopped but intact for 14 days**;
   - if the VM fails, stop it and start the Dell from its last state;
   - work recorded on the VM after cutover is lost in a rollback unless it's restored back, and the runbook says so.

### 6. Never two Cores at once

Two running Cores would double scheduled jobs and contend for the audio lease. Two controls prevent it:
- the rehearsal and soak run with workers, push and paid AI off;
- the cutover stops the Dell API **before** the VM starts with real settings.

Once the VM is live, the Dell's compose project is set not to start at boot.

### 7. Operations

- **Unattended OS security updates,** with reboots in a quiet window.
- **A health check every five minutes from outside the VM,** over Tailscale. Two failures in a row send the owner a push alert.
  This alert must not depend on JARVIS itself, because JARVIS is what's being checked.
- **Log and disk limits:** Docker log rotation, and a warning at 80% disk.
- **Deploys:** the existing image override file and rehearsal, run on the VM instead of the Dell.

## Slices

| # | Slice | Needs |
|---|---|---|
| 1 | Linux encrypted backup and restore (age), with tests; DPAPI restore kept | Review |
| 2 | VM setup runbook and scripts (Docker at boot, firewall, Tailscale Serve, log rotation, unattended updates), checked by a dry run | Review |
| 3 | Restore drill and rehearsal on the VM (§5.1) | Owner creates the VM; slices 1 and 2 merged |
| 4 | Seven-day soak (§5.2) | Slice 3 passed |
| 5 | Cutover and the 14-day rollback window (§5.3 and §5.4) | Owner go-ahead |

## Owner questions

1. **Provider and region:** which provider, and must it be a UK region, or is the EU fine?
2. **Monthly hosting limit:** what's the most you want to pay for the VM plus backup storage?
3. **Off-site backups:** object storage with the same provider in another region, or a different provider?
4. **Rollback window:** is 14 days with the Dell copy stopped right?

## Risks

- **Provider breach or misconfiguration.** Mitigations: no public ports, an encrypted disk, owner-only secrets, Core's existing
  protected-record encryption, and backup keys that never sit on the VM.
- **Tailscale is the only way in.** If it's down, JARVIS is unreachable but keeps running scheduled work. Admin access falls back
  to the provider's console.
- **Cost overrun.** Controlled by a fixed VM size, storage lifecycle limits and the owner's monthly cap.
