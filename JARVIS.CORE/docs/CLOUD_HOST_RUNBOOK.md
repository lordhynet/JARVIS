# Cloud host runbook (ADR 0078)

This runbook moves Core and PostgreSQL to one private Linux VM. Every step is owner-run, or run with the owner watching. Nothing
here is automated against live data.

**Gates, in order:**
1. ADR 0078 is approved.
2. Slices 1 to 3 are merged.
3. The owner has approved a monthly hosting limit and checked funding.
4. D1 is accepted.
5. The owner gives the go-ahead for cutover.

Slice 1 (the encrypted recovery set) is **not built yet**. The steps that need it are marked *(slice 1)*.

## 0. Before creating anything

- **Hosting limit:** the owner approves the total monthly limit for the VM, backup storage and transfer. The DigitalOcean Student
  Pack credit ended on 1 August 2026, so assume the hosting is paid.
- **Account security:** the DigitalOcean account has two-factor authentication on.
- **Admin device:** the Dell. It holds:
  - the SSH key for the VM (only the public half goes to DigitalOcean);
  - the **age identity** for backups (the private half stays offline, for example in a password manager and on a USB stick; it is
    never copied to the VM).

## 1. Tailnet access rules

Add these to the tailnet policy before the VM joins. The two tags come from ADR 0078 §2. Replace `owner@example.com` with the
owner's login, and `tag:admin` with the admin device's tag if one is used.

```json
{
  "tagOwners": { "tag:jarvis-isolated": ["owner@example.com"], "tag:jarvis-core": ["owner@example.com"] },
  "acls": [
    { "action": "accept", "src": ["owner@example.com"], "dst": ["tag:jarvis-core:443"] },
    { "action": "accept", "src": ["tag:admin"], "dst": ["tag:jarvis-core:22", "tag:jarvis-isolated:22"] }
  ]
}
```

There is **no rule** that lets phones or browsers reach `tag:jarvis-isolated`.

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

1. **Settings:** copy `appsettings.json` to `/opt/jarvis/appsettings.json` over SSH and run `chmod 600` on it. Set
   `"Hosting": { "Role": "isolated" }`. Also turn off paid AI, push and workflows, as the deploy rehearsal does.
2. **Image:** fetch it on the Dell with `scripts/fetch-deploy-image.ps1`, which checks the digest. Then run
   `docker save jarvis-api:<tag> | ssh root@<vm> docker load`. The VM holds no GitHub token.
3. **Compose files:** copy `compose.yaml` and `compose.app.yaml`, and the image override used by the live deploy.

## 5. Rehearsal and D1 (isolated)

1. *(slice 1)* On the Dell, briefly stop the API, capture the recovery set, then start the API again.
2. *(slice 1)* On the admin device, decrypt the set and stream it to the VM's restore over SSH.
3. Start Core on the VM. It must log the isolated warning. `GET /health` answers; everything else returns 503.
4. Run `--hosting-mark-restored <set id>` if the restore tooling didn't, then run the complete `docs/PROTECTED_RECOVERY.md`
   checklist. Record three things separately: the script passed, D1 accepted, and cutover approved.

## 6. Infrastructure soak (7 days, isolated)

Run these tests:
- `sudo reboot`, then check Core comes back isolated, with no duplicate work;
- a Droplet power off and on;
- a short tailnet cut;
- nightly recovery sets arriving off the VM *(slice 1)*, with one of them restored.

The Dell stays authoritative throughout.

## 7. Cutover (owner go-ahead)

**On the Dell (fence it first):**
1. Stop the API.
2. Capture the final recovery set *(slice 1)*.
3. Run `--hosting-retire` against the Dell's database.
4. Run `docker update --restart=no jarvis-api-1 jarvis-postgres-1`.
5. Run `tailscale serve reset` on the Dell.
6. **Reboot the Dell.** Then verify that Core either doesn't start or refuses authority: a retired database never runs
   authoritative.

**On the VM:**
1. Restore the final set *(slice 1)* and run `--hosting-clear-restored`.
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
