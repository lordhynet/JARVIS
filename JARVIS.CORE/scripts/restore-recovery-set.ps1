# ADR 0078 slice 1: restore an already-DECRYPTED recovery set (decrypted on the admin device with decrypt-recovery-set.ps1) into
# an isolated instance. This script has no identity parameter and refuses an encrypted input or anything that looks like an age
# identity: the owner's private key never reaches this host.
# It verifies every file, the recording count and the key inventory first; restores the database into a new jarvis_restore_*
# database; marks it restored (HostingState) so it can only start with an explicit role; copies the recordings into the API
# container's volume; and writes the retained keys file (owner-only) for the D1 checklist and the settings.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ArchivePath,
    [Parameter(Mandatory = $true)][string]$NewDatabaseName,
    [Parameter(Mandatory = $true)][string]$KeysOutput,
    [string]$RecordingsContainer = 'jarvis-api-1',
    [string]$ComposeFile = 'compose.yaml',
    [string]$ProjectName = '',
    [string]$ConfigurationPath = ''
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'backend-configuration.ps1')
. (Join-Path $PSScriptRoot 'recovery-set-lib.ps1')

foreach ($value in @($ArchivePath, $NewDatabaseName, $KeysOutput, $RecordingsContainer)) {
    if ($value -match 'AGE-SECRET-KEY-') { throw 'Refusing: an age identity must never be given to this host. Decrypt on the admin device.' }
}
if ($NewDatabaseName -notmatch '^jarvis_restore_[a-z0-9_]{1,40}$') { throw 'Use a new database name beginning jarvis_restore_.' }
if (Test-Path -LiteralPath $KeysOutput) { throw "Refusing to overwrite $KeysOutput." }
$head = [byte[]]::new(21)
$stream = [IO.File]::OpenRead((Resolve-Path -LiteralPath $ArchivePath).Path)
try { [void]$stream.Read($head, 0, $head.Length) } finally { $stream.Dispose() }
$prefix = [Text.Encoding]::ASCII.GetString($head)
if ($prefix.StartsWith('age-encryption.org/') -or $prefix.StartsWith('-----BEGIN AGE')) {
    throw 'Refusing: this archive is still encrypted. Decrypt it on the admin device with decrypt-recovery-set.ps1; the identity never comes here.'
}

$work = Join-Path ([IO.Path]::GetTempPath()) ('jarvis-restore-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
if (-not $IsWindows) { & chmod 700 $work }
try {
    & $script:Tar -xf $ArchivePath -C $work
    if ($LASTEXITCODE -ne 0) { throw 'The archive could not be read.' }
    $failures = @(Test-RecoverySet $work)
    if ($failures.Count -gt 0) { throw ('Refusing to restore an incomplete set: ' + ($failures -join '; ')) }
    $manifest = Get-Content -LiteralPath (Join-Path $work 'manifest.json') -Raw | ConvertFrom-Json
    if ([string]$manifest.setId -notmatch '^[A-Za-z0-9._-]{1,80}$') { throw 'Refusing: the manifest set id is not a plain identifier.' }

    & (Join-Path $PSScriptRoot 'restore-database.ps1') -BackupPath (Join-Path $work 'db.dump') -NewDatabaseName $NewDatabaseName -ComposeFile $ComposeFile -ProjectName $ProjectName -ConfigurationPath $ConfigurationPath

    $configuration = Get-JarvisConfiguration -Path $ConfigurationPath
    $previousEnvironment = Set-JarvisComposeEnvironment $configuration
    Push-Location (Split-Path $PSScriptRoot -Parent)
    try {
        $composeArgs = @('compose', '-f', $ComposeFile)
        if ($ProjectName) { $composeArgs += @('-p', $ProjectName) }
        $mark = "INSERT INTO ""HostingState"" (""Id"", ""RestoredSetId"", ""RestoredAt"") VALUES (1, '$($manifest.setId)', now()) " +
                "ON CONFLICT (""Id"") DO UPDATE SET ""RestoredSetId"" = EXCLUDED.""RestoredSetId"", ""RestoredAt"" = EXCLUDED.""RestoredAt"";"
        & docker @composeArgs exec -T postgres psql -v ON_ERROR_STOP=1 -U $configuration.Database.Username -d $NewDatabaseName -c $mark | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Could not mark the restored database (HostingState). Is it on the current schema?' }
    } finally { Restore-JarvisComposeEnvironment $previousEnvironment; Pop-Location }

    if ([int]$manifest.recordings.fileCount -gt 0) {
        $recordings = Join-Path $work 'recordings'
        New-Item -ItemType Directory -Path $recordings | Out-Null
        & $script:Tar -xf (Join-Path $work 'recordings.tar') -C $recordings
        if ($LASTEXITCODE -ne 0) { throw 'Could not unpack the recordings.' }
        & docker cp "$recordings/." "${RecordingsContainer}:/app/recordings"
        if ($LASTEXITCODE -ne 0) { throw "Could not copy the recordings into $RecordingsContainer (create the container first; it may be stopped)." }
    }

    Copy-Item -LiteralPath (Join-Path $work 'keys.json') -Destination $KeysOutput
    if (-not $IsWindows) { & chmod 600 $KeysOutput }
    Write-Host "Restored $($manifest.setId) into $NewDatabaseName (marked restored). Recordings: $($manifest.recordings.fileCount). Retained keys: $KeysOutput"
    Write-Host 'Next: docs/PROTECTED_RECOVERY.md (marker check with the retained keys, then the privacy reconciliation) before any normal use.'
} finally { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
