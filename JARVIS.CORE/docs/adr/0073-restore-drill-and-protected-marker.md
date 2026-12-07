# ADR 0073: a restore drill script and the D1 protected-marker check

Status: **proposed** (7 December 2026). The remaining-work audit ("Seven-day soak, backup restore drill (RPO ≤ 24 h, RTO ≤ 2 h):
Missing … Me (restore drill script)") and the D1 gate in ADRs 0032, 0034 and 0036 ("D1 operational database-plus-active/retained-key
recovery … verified by decrypting a synthetic marker; green synthetic tests do not satisfy D1"). D1 blocks every protected entry
feature (ADR 0065 day plans, ADR 0068 registers). Each implementation slice needs its own exact-source review.

## Context

- `scripts/backup-database.ps1` makes a DPAPI-protected `pg_dump`; `scripts/restore-database.ps1` restores one into a **new**
  `jarvis_restore_*` database (never overwriting); `restore-counts.sql` and friends check a restored copy. Deploys have rehearsed this
  by hand, but there is no repeatable drill that records RPO and RTO, and nothing checks the protection keys.
- Protected Forge records (ADR 0032) are AES-GCM envelopes; their keys live in the private settings (`ProtectedRecords` section),
  separately from the database. No protected row exists in live yet, so a restored database alone proves nothing about the keys.

## Decision (proposed)

1. **A synthetic marker in live, written once by the owner.** A Core CLI mode, `--write-protected-marker`, run by the owner against the
   live database with the live settings, writes one protected record of a new kind `Marker` (owner scope, a fixed synthetic programme
   id, payload: a random 32-byte nonce and the write time; no personal data), using the active key. It prints only the record id and
   the key id, never the nonce. Re-running writes a new revision (so a key rotation can be re-proved). The marker is excluded from every
   owner view, export summary and model context, and erased like other protected records.
2. **A drill script, `scripts/restore-drill.ps1`,** run by the owner:
   1. Takes the newest backup (or a named one) and records its age as the **RPO** observation (pass when at most 24 hours).
   2. Restores it with `restore-database.ps1` into `jarvis_restore_drill_<yyyyMMddHHmm>`.
   3. Runs `restore-counts.sql` against the copy and prints the counts beside live's (no content).
   4. Runs a Core CLI mode, `--verify-protected-records`, against **the restored copy** with a settings file the owner names (the
      **retained keys** backup, not live's settings): it decrypts **every** protected revision (including the marker) and prints
      only counts by kind, the key ids used and pass or fail. Any undecryptable revision fails the drill.
   5. Records the elapsed time from start to a verified copy as the **RTO** observation (pass when at most 2 hours).
   6. Drops the drill database (unless `-Keep`), and writes a content-free report (`backups/drill-<time>.json`: backup name and age,
      counts, protected counts by kind and key id, RPO/RTO, pass or fail).
3. **D1 is satisfied by the owner running this drill successfully** on their real backup and key backup, not by CI. The report is the
   evidence the entry gates cite. The script never touches the live database except reading counts; nothing is deployed or changed.
4. **No model call, cost or network access** beyond the local Docker containers.

## Checks the slices must carry

- The marker CLI writes one `Marker` revision with no personal data and prints no nonce; it never appears in owner views or model
  context; erasure removes it.
- The verify CLI decrypts all revisions with the named settings, fails on a missing or wrong key, prints counts and key ids only, and
  refuses to run against a database whose name doesn't start with `jarvis_restore_`.
- The drill script refuses to overwrite an existing database, drops only the database it created, and its report contains no content.
- Tests use synthetic databases and keys only.

## Slices

1. The `Marker` kind and the two CLI modes, with tests.
2. `restore-drill.ps1` and its report, tested against a synthetic backup in the test container.

## Owner questions

1. Where do you keep the retained-keys backup (the `ProtectedRecords` section of the private settings)? The drill needs its path.
2. Is a 24-hour RPO and 2-hour RTO still right for you?

## Rejected

- **Verifying keys against live data only:** a restore can't be trusted until a restored copy decrypts with the backed-up keys.
- **Automating the drill in CI:** D1 is about the owner's real backup and real key backup; CI can only show the script works.
