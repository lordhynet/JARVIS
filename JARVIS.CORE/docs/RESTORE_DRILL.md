# Restore drill (ADR 0073)

The drill proves that a backup **and** the separately kept protection keys can recover JARVIS: it restores the newest backup into a
throwaway copy, decrypts every protected record in that copy with the **backed-up** keys, and records how old the backup was (RPO,
target 24 hours) and how long recovery took (RTO, target 2 hours). Only the owner can run it for real; CI tests its parts with
synthetic databases and keys. A passing report is the evidence the D1 gate in ADRs 0032, 0034 and 0036 asks for.

Nothing here changes live data: live is only read for row counts, the copy is a new `jarvis_restore_drill_*` database, and the copy
is dropped at the end unless you pass `-Keep`.

## Before the first drill

1. **Back up the protection keys separately.** Copy the `ProtectedRecords` section of the private root `appsettings.json` (the active
   key id and every key still needed for older records) into its own file kept somewhere other than the server, for example:

   ```json
   { "ProtectedRecords": { "ActiveKeyId": "<id>", "Keys": { "<id>": "<base64 key>" } } }
   ```

   This file holds secrets: never commit it, and keep it as carefully as the database backup.
2. **Write the marker once.** With Core stopped or running, from the live checkout. Compose needs the `JARVIS_*` environment from the
   private settings, so set it first and restore it afterwards, as `migrate-schema.ps1` does:

   ```powershell
   . .\scripts\backend-configuration.ps1
   $previous = Set-JarvisComposeEnvironment (Get-JarvisConfiguration)
   try {
       docker compose -f compose.yaml -f compose.app.yaml run --rm --no-deps api --write-protected-marker
   } finally { Restore-JarvisComposeEnvironment $previous }
   ```

   Add the live image file (`-f <image>.yaml`) and `-f compose.mobile.yaml` if TLS is enabled, as for `migrate-schema.ps1`. It prints
   only `{"Revision":1,"KeyId":"<id>"}`. After a key rotation, run it again so the newest key is proved too.
3. **Take a backup** with `scripts/backup-database.ps1` after writing the marker.

## Running the drill

```powershell
.\scripts\restore-drill.ps1 -RetainedKeysPath 'D:\safe\jarvis-keys.json'
```

Useful options:
- `-BackupPath <file>` to drill a specific backup instead of the newest `backups\jarvis-*.dump*`.
- `-ComposeFiles compose.yaml,compose.app.yaml,<image>.yaml` to use the live image.
- `-Keep` to leave the restored copy for inspection (drop it yourself afterwards).
- `-RpoHours` and `-RtoHours` to change the targets.

The script refuses a keys path that is the live settings file: the point is to prove the copy you would actually restore from.

## Reading the result

The script prints `Restore drill PASSED` or `FAILED` and writes `backups\drill-<time>.json`, which holds no content:

| Field | Meaning |
|---|---|
| `backup`, `backupAgeHours`, `rpoPassed` | Which backup, how old, and whether it was within the RPO target |
| `rtoElapsedHours`, `rtoPassed` | Start to verified copy, against the RTO target |
| `copyCounts`, `liveCounts` | Row counts in the copy and in live (sessions, learning, Forge, protected tables, migrations, epoch) |
| `protected.Kinds` | Revisions and key ids found for the marker, check-ins and capacity |
| `protected.Failures` | Why verification failed, without content |
| `passed` | All of the above passed |

Common failures:
- **`no marker revision was present and decrypted`:** the backup predates the marker; write it, back up again, and rerun.
- **`marker revision N did not verify`:** a key needed for that revision isn't in the keys file; add the retained key.
- **RPO failed:** the newest backup is older than the target; take a backup.

## Afterwards

Keep the report with your records. Drop a kept copy with the Compose environment set the same way:

```powershell
. .\scripts\backend-configuration.ps1
$configuration = Get-JarvisConfiguration
$previous = Set-JarvisComposeEnvironment $configuration
try {
    docker compose -f compose.yaml exec -T postgres dropdb --if-exists -U $configuration.Database.Username jarvis_restore_drill_<time>
} finally { Restore-JarvisComposeEnvironment $previous }
```
