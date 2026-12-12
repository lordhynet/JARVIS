# ADR 0078 slice 1: restore an already-DECRYPTED recovery set (decrypted on the admin device with decrypt-recovery-set.ps1) into
# ONE isolated Compose project. This script has no identity parameter and refuses an encrypted input or anything that looks like
# an age identity: the owner's private key never reaches this host.
# Before changing anything it proves the target (E351-2): the project's settings say Hosting:Role "isolated"; its single api
# container is stopped; its /app/recordings volume carries the same project label and is empty; the database name is new.
# Then: the data and its restored-set marker are committed in one transaction (E351-3); recordings are copied owned by the image's
# application user with owner-only modes and checked as that user (E351-4); the retained keys are published owner-only.
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ArchivePath,
    [Parameter(Mandatory = $true)][string]$ProjectName,
    [Parameter(Mandatory = $true)][string]$NewDatabaseName,
    [Parameter(Mandatory = $true)][string]$KeysOutput,
    [string]$ComposeFile = 'compose.yaml',
    [string]$ConfigurationPath = ''
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'backend-configuration.ps1')
. (Join-Path $PSScriptRoot 'recovery-set-lib.ps1')

foreach ($value in @($ArchivePath, $ProjectName, $NewDatabaseName, $KeysOutput, $ConfigurationPath)) {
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

# Prove the isolated target before any mutation.
$configuration = Get-JarvisConfiguration -Path $ConfigurationPath
if ([string]$configuration.Hosting.Role -cne 'isolated') { throw 'Refusing: the target settings must set Hosting:Role to "isolated".' }
$target = Resolve-JarvisTarget $ProjectName
if ($target.Running) { throw "Refusing: $($target.Api) is running. Stop it; a restore needs the isolated api stopped." }
& docker run --rm --log-driver none --entrypoint sh -v "$($target.RecordingsVolume):/r:ro" $target.Image -c '[ -z "$(ls -A /r)" ]'
if ($LASTEXITCODE -ne 0) { throw "Refusing: the recordings volume $($target.RecordingsVolume) is not empty. Restore into a fresh isolated volume." }
$appUid = [string](& docker run --rm --log-driver none --entrypoint id $target.Image -u)
$appGid = [string](& docker run --rm --log-driver none --entrypoint id $target.Image -g)
if ($appUid -notmatch '^[1-9][0-9]*$' -or $appGid -notmatch '^[1-9][0-9]*$') { throw 'Refusing: the image does not run as a non-root application user.' }

$work = New-PrivateDirectory
$databaseCreated = $false
try {
    & $script:Tar -xf $ArchivePath -C $work
    if ($LASTEXITCODE -ne 0) { throw 'The archive could not be read.' }
    $failures = @(Test-RecoverySet $work)
    if ($failures.Count -gt 0) { throw ('Refusing to restore an incomplete set: ' + ($failures -join '; ')) }
    $manifest = Get-Content -LiteralPath (Join-Path $work 'manifest.json') -Raw | ConvertFrom-Json
    if ([string]$manifest.setId -notmatch '^[A-Za-z0-9._-]{1,80}$') { throw 'Refusing: the manifest set id is not a plain identifier.' }

    $previousEnvironment = Set-JarvisComposeEnvironment $configuration
    Push-Location (Split-Path $PSScriptRoot -Parent)
    $composeArgs = @('compose', '-f', $ComposeFile, '-p', $ProjectName)
    $tmpDump = '/tmp/restore-' + [guid]::NewGuid().ToString('N') + '.dump'
    $tmpScript = '/tmp/restore-sql-atomic-' + [guid]::NewGuid().ToString('N') + '.sh'
    try {
        & docker @composeArgs exec -T postgres createdb -U $configuration.Database.Username $NewDatabaseName
        if ($LASTEXITCODE -ne 0) { throw 'Could not create the new restore database (choose an unused name).' }
        $databaseCreated = $true
        & docker @composeArgs cp (Join-Path $work 'db.dump') "postgres:$tmpDump"
        if ($LASTEXITCODE -ne 0) { throw 'Could not copy the dump into the database container.' }
        & docker @composeArgs cp (Join-Path $PSScriptRoot 'restore-sql-atomic.sh') "postgres:$tmpScript"
        if ($LASTEXITCODE -ne 0) { throw 'Could not copy the restore script into the database container.' }
        & docker @composeArgs exec -T -e "PGUSER=$($configuration.Database.Username)" -e "PGDATABASE=$NewDatabaseName" postgres sh $tmpScript $tmpDump $manifest.setId
        if ($LASTEXITCODE -ne 0) { throw 'The database restore did not commit with its restored marker.' }
    } catch {
        if ($databaseCreated) { & docker @composeArgs exec -T postgres dropdb -U $configuration.Database.Username --if-exists $NewDatabaseName 2>$null | Out-Null }
        throw
    } finally {
        & docker @composeArgs exec -T postgres rm -f -- $tmpDump $tmpScript 2>$null | Out-Null
        Restore-JarvisComposeEnvironment $previousEnvironment; Pop-Location
    }

    if ([int]$manifest.recordings.fileCount -gt 0) {
        $recordings = Join-Path $work 'recordings'
        New-Item -ItemType Directory -Path $recordings | Out-Null
        & $script:Tar -xf (Join-Path $work 'recordings.tar') -C $recordings
        if ($LASTEXITCODE -ne 0) { throw 'Could not unpack the recordings.' }
        Copy-RecordingsToVolume -Volume $target.RecordingsVolume -Image $target.Image -Source $recordings -Uid $appUid -Gid $appGid
    }
    # Check as the application user: every entry is its own, readable, and every directory writable (so deletion works), and the
    # file count matches the manifest (0 for verified absence).
    $count = Get-UsableRecordingCount -Volume $target.RecordingsVolume -Image $target.Image -Uid $appUid -Gid $appGid
    if ($count -ne [int]$manifest.recordings.fileCount) {
        throw "The restored recordings are not usable by the application user (got $count, expected $($manifest.recordings.fileCount))."
    }

    Publish-PrivateFile -Source (Join-Path $work 'keys.json') -Target $KeysOutput
    Write-Host "Restored $($manifest.setId) into $NewDatabaseName in project $ProjectName (marked restored). Recordings: $($manifest.recordings.fileCount). Retained keys: $KeysOutput"
    Write-Host 'Next: docs/PROTECTED_RECOVERY.md (marker check with the retained keys, then the privacy reconciliation) before any normal use.'
} finally { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
