# Cloud host runbook (ADR 0078)

This runbook moves Core and PostgreSQL to one private Linux VM. Every step is owner-run, or run with the owner watching. Nothing
here is automated against live data.

**Gates, in order:**
1. ADR 0078 is approved.
2. Slices 1 to 3 are merged.
3. The owner has approved a monthly hosting limit and checked funding.
4. D1 is accepted.
5. The owner gives the go-ahead for cutover.

The recovery-set scripts (slice 1) are `scripts/capture-recovery-set.ps1`, `decrypt-recovery-set.ps1` and `restore-recovery-set.ps1`, described in §5.

## 0. Before creating anything

- **Hosting limit:** the owner approves the total monthly limit for the VM, backup storage and transfer. The DigitalOcean Student
  Pack credit ended on 1 August 2026, so assume the hosting is paid.
- **Account security:** the DigitalOcean account has two-factor authentication on.
- **Admin device:** the Dell. It holds:
  - the SSH key for the VM (only the public half goes to DigitalOcean);
  - the **age identity** for backups (the private half stays offline, for example in a password manager and on a USB stick; it is
    never copied to the VM).

## 1. Tailnet access rules (the complete policy, not an addition)

Tailscale access rules only ever **add** access; there is no deny rule. The default policy, or any broad rule such as `"src":
["*"]` with `"dst": ["*:*"]`, would still let every device reach the isolated VM, whatever narrow rules are added beside it. So
isolation depends on the **whole** policy.

1. Open the tailnet policy file and review **every** `acls` and `grants` entry.
2. Start from `scripts/cloud-host/tailnet-policy.template.json`:
   - replace `owner@example.com` with the owner's login;
   - set `hosts.jarvis-admin` to the Dell's tailnet IP (`tailscale ip -4` on the Dell), as a `/32`.

   **Do not tag the Dell.** A tagged device loses its user identity, so it would lose the owner's HTTPS access to Core, and
   during the rehearsal the phones would lose their access to the Dell, which is still the live Core. The Dell stays an ordinary
   owner device and is picked out as the admin machine by its IP.
3. **Remove or narrow every broad rule.** Keep only the access you still need, scoped to named users, tags or hosts. The template
   keeps the owner's own devices able to reach each other (`owner@example.com:*`), so phones still reach the Dell's Core during
   the rehearsal, and nothing unrelated breaks.
4. Keep the template's `tests` section. When you save, Tailscale runs these tests and **refuses** the policy if any of these
   holds:
   - an ordinary owner device could reach `tag:jarvis-isolated`;
   - the admin host couldn't reach it on SSH;
   - an owner device couldn't reach Core's HTTPS (`tag:jarvis-core:443`) or the owner's own devices on 443 (the Dell during the
     rehearsal).

   A leftover wildcard rule makes the save fail.
5. After the VM joins:
   - from a phone, check the isolated VM can't be reached;
   - from the Dell, check `ssh root@<vm>` works;
   - from a phone, check the Dell's JARVIS still works.

   Record all three results; the policy tests alone are not device acceptance.
6. If the Dell's tailnet IP ever changes, update `hosts.jarvis-admin` before relying on admin SSH.

The repository tests check the template's own `tests` against a simple model of these rules, and check that a copy which keeps a
wildcard rule fails them.

## 2. Create the VM (owner, DigitalOcean console)

1. Create a Droplet:
   - region **London (LON1)** unless the owner chose another;
   - Ubuntu 24.04 LTS;
   - 2 vCPU, 4 GB RAM, 40 GB or more disk;
   - authentication: **SSH key only**.
2. In the Droplet firewall, allow **no inbound rules**. The first login uses the provider's web console.

## 3. Prepare the host

1. Copy `scripts/cloud-host/` to the VM. Run `sudo bash setup-host.sh --dry-run` first and read the output.
2. Run `sudo bash setup-host.sh`. It stops before the firewall step until Tailscale is up.
3. Run `sudo tailscale up --advertise-tags=tag:jarvis-isolated`, and approve the VM in the tailnet admin page.
4. Run `sudo bash setup-host.sh` again. It closes every inbound port except the tailnet.
5. Run `sudo bash configure-serve.sh --role isolated`. This removes any Serve or Funnel configuration.
6. From now on, connect only from the admin device: `ssh root@<vm-tailnet-name>`.

## 4. Settings and image (isolated)

1. **Image:** fetch it on the Dell with `scripts/fetch-deploy-image.ps1`, which checks the digest. Then run
   `docker save jarvis-api:<tag> | ssh root@<vm> docker load`. The VM holds no GitHub token.
2. **Settings:**
   1. Copy `appsettings.json` to a temporary file on the VM over SSH, for example `/root/settings.json` (mode 0600).
   2. In that file, set `"Hosting": { "Role": "isolated" }`, and turn off paid AI, push and workflows, as the deploy rehearsal
      does.
   3. Run `sudo bash install-settings.sh /root/settings.json --image jarvis-api:<tag>`.
   4. Then run `shred -u /root/settings.json`.

   The script installs `/opt/jarvis/appsettings.json` as root, with the image's application group, mode 0640. Core runs as the
   image's non-root `APP_UID`, so it can read the file and no other user can. The script then proves it: the container identity
   reads the file and an unrelated identity can't. It refuses a role other than `isolated` or `authoritative`.
3. **Compose files:** copy `compose.yaml` and `compose.app.yaml`, and the image override used by the live deploy.

## 5. Rehearsal and D1 (isolated)

1. On the Dell, run `pwsh scripts/capture-recovery-set.ps1 -Recipient <age1... public key>`. It stops the API for the dump and the recordings copy, starts it again even if a step fails, and writes `<set id>.age` plus a secret-free `<set id>.manifest.json` to `backups/`. The public key comes from `age-keygen -y <identity file>`.
2. On the admin device (the Dell), run `pwsh scripts/decrypt-recovery-set.ps1 -SetPath <set>.age -IdentityPath <identity file> -OutputPath set.tar`. It verifies every file, the recording count and the key inventory. Copy `set.tar` to the VM over SSH and run `pwsh scripts/restore-recovery-set.ps1 -ArchivePath set.tar -ProjectName <isolated project> -NewDatabaseName jarvis_restore_<name> -KeysOutput /opt/jarvis/retained-keys.json`, with the api container created but stopped. Before changing anything it proves the target: the settings say `isolated`, the project's api is stopped, and its recordings volume belongs to that project and is empty. It refuses an encrypted archive or anything that looks like an identity. It commits the data and its restored marker in one transaction, copies the recordings owned by the app user (checked as that user), and writes the retained keys owner-only. Delete `set.tar` on both machines afterwards.
3. Start Core on the VM. It must log the isolated warning. `GET /health` answers; everything else returns 503.
4. Run `--hosting-mark-restored <set id>` if the restore tooling didn't, then run the complete `docs/PROTECTED_RECOVERY.md`
   checklist. Record three things separately: the script passed, D1 accepted, and cutover approved.

## 6. Infrastructure soak (7 days, isolated)

Run these tests:
- `sudo reboot`, then check Core comes back isolated, with no duplicate work;
- a Droplet power off and on;
- a short tailnet cut;
- nightly recovery sets (`capture-recovery-set.ps1` on the VM) arriving off the VM, with one of them restored.

The Dell stays authoritative throughout.

## 7. Cutover (owner go-ahead)

**On the Dell (fence it first):**
1. Stop the API.
2. Capture the final recovery set (`capture-recovery-set.ps1`).
3. Run `--hosting-retire` against the Dell's database.
4. Run `docker update --restart=no jarvis-api-1 jarvis-postgres-1`.
5. Run `tailscale serve reset` on the Dell.
6. **Reboot the Dell.** Then verify that Core either doesn't start or refuses authority: a retired database never runs
   authoritative.

**On the VM:**
1. Decrypt the final set on the admin device, restore it on the VM (`restore-recovery-set.ps1`), and run `--hosting-clear-restored`.
2. Set `"Role": "authoritative"` and production settings.
3. Change the VM's tag to `tag:jarvis-core`.
4. Run `sudo bash configure-serve.sh --role authoritative`.
5. Start Core, and check it logs no isolated warning.

**Owner:**
- re-save the phone and browser connection with the VM's HTTPS name;
- check a voice session and a practice answer.

Then run the **seven-day production acceptance** (ADR 0078 §6 state E).

## 8. Rollback

Follow ADR 0078 §8. Restore the **newest** state, never the stale Dell copy first:
1. the VM's final set;
2. the newest off-VM nightly;
3. the Dell copy, as a last resort only.

Reconcile deletions and accounting before running `--hosting-unretire` or opening normal use. Keep the instance isolated until that
evidence is recorded.
