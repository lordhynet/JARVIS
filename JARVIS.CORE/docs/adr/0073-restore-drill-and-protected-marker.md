# ADR 0073: a restore drill script and the D1 protected-marker check

Status: **proposed, revision 2** (7 December 2026). R2 answers ADR73-M1 (marker storage, export and erasure) and ADR73-M2 (no
vacuous pass, guards, counts). The remaining-work audit ("Seven-day soak, backup restore drill (RPO ≤ 24 h, RTO ≤ 2 h):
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

1. **A synthetic marker in live, written once by the owner.**
   - **Storage:** its own table, `ProtectedMarkers`, with the same envelope and retry-proof columns and check constraints as the ADR 0032
     revision tables, a fixed synthetic non-empty `ProgrammeId` and a fixed record `Id`, **no foreign key** to `ForgeProgrammes`, and a
     dedicated AAD purpose, `protected.marker`. One additive migration; its `Down()` refuses while the table holds rows.
   - **Writing:** a Core CLI mode, `--write-protected-marker`, run by the owner against live with the live settings, writes one
     revision (payload: a random 32-byte nonce and the write time; no personal data) under the existing privacy SHARE lock and runtime
     writer lock, bound to the current `PrivacyControls.Epoch`, and refuses if Core is erased. It prints only the revision number and
     key id, never the nonce. Re-running writes a new revision (to re-prove a key rotation).
   - **Privacy:** the owner's Core export **excludes** `ProtectedMarkers` (a marker never appears in an export and never triggers the
     protected-export block on its own). Full erasure clears `ProtectedMarkers` with `ForgeCheckIns` and `ForgeCapacity`, without keys.
     The in-memory `CoreTransaction` keeps marker rows like other protected rows. Never in owner views or model context.
2. **A drill script, `scripts/restore-drill.ps1`,** run by the owner, with a **required** `-RetainedKeysPath` that must differ from the
   live settings file:
   1. Takes the newest backup (or a named one) and records its age as the **RPO** observation (pass when at most 24 hours).
   2. Restores it with `restore-database.ps1` into `jarvis_restore_drill_<yyyyMMddHHmmss>`.
   3. Counts rows in the copy beside live's (no content), including `PrivacyControls`, `ForgeProgrammes`, `ForgeCheckIns`,
      `ForgeCapacity` and `ProtectedMarkers` as well as the existing `restore-counts.sql` tables.
   4. Runs a Core CLI mode, `--verify-protected-records`, against **the restored copy** with the retained-keys file. It is **strictly
      read-only** (no migrations, no writes), refuses a database whose name doesn't match `^jarvis_restore_[a-z0-9_]{1,40}$`, and
      **fails unless at least one `Marker` revision is present and decrypts**. Every revision in `ProtectedMarkers`, `ForgeCheckIns` and
      `ForgeCapacity` must decrypt with its AAD context and match the restored database's `PrivacyControls.Epoch`; the retry proof must
      validate when the retry key is present. It prints only counts by kind, key ids and pass or fail.
   5. Records the elapsed time from start to a verified copy as the **RTO** observation (pass when at most 2 hours).
   6. Drops the drill database (unless `-Keep`), and writes a content-free report (`backups/drill-<time>.json`: backup name and age,
      counts, protected counts by kind and key id, RPO/RTO, pass or fail).
3. **D1 is satisfied by the owner running this drill successfully** on their real backup and key backup, not by CI. The report is the
   evidence the entry gates cite. The script never touches the live database except reading counts; nothing is deployed or changed.
4. **No model call, cost or network access** beyond the local Docker containers.

## Checks the slices must carry

- The marker CLI writes one `Marker` revision with no personal data, under the locks and epoch, and prints no nonce; it refuses when
  Core is erased; the marker is absent from export, owner views and model context; erasure clears it without keys; the migration's
  `Down()` refuses with rows present.
- The verify CLI fails with **zero markers**, on a missing or wrong key, on an epoch or AAD mismatch, and against a database name not
  matching `^jarvis_restore_[a-z0-9_]{1,40}$`; it performs no writes or migrations; it prints counts and key ids only.
- The drill script refuses a retained-keys path equal to the live settings file.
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
