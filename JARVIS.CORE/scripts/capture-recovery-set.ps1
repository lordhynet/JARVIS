# ADR 0078 slice 1: capture one consistent, encrypted recovery set from ONE Compose project (E351-2): its api container (stopped
# for the capture if it was running, and started again afterwards even if a step fails), its database and its recordings volume.
# Every plaintext byte stays in an owner-only work directory that is removed on every exit (E351-1, E351-5). The output is
# <set id>.age (encrypted to the owner's PUBLIC age recipient) and <set id>.manifest.json (no secrets). No identity is accepted.
param(
    [Parameter(Mandatory = $true)][string]$Recipient,
    [string]$ProjectName = 'jarvis',
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../backups'),
    [string]$ComposeFile = 'compose.yaml',
    [string]$ConfigurationPath = '',
    [string]$SourceHost = [Environment]::MachineName
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'backend-configuration.ps1')
. (Join-Path $PSScriptRoot 'recovery-set-lib.ps1')
if (-not (Test-AgeRecipient $Recipient)) { throw 'Give the owner''s age PUBLIC recipient (age1...).' }
$configuration = Get-JarvisConfiguration -Path $ConfigurationPath
$keys = Get-RecoveryKeyBundle $configuration                    # fails early if no protected keys are configured
$target = Resolve-JarvisTarget $ProjectName                       # the api container and recordings volume of this project only
$capturedAt = [datetimeoffset]::UtcNow
$setId = ($SourceHost.ToLowerInvariant() -replace '[^a-z0-9-]', '-') + '-' + $capturedAt.ToString('yyyyMMddTHHmmssZ') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 6)

$work = New-PrivateDirectory                                      # owner-only before any byte is written
try {
    $staging = Join-Path $work 'staging'
    New-Item -ItemType Directory -Path $staging | Out-Null
    $previousEnvironment = Set-JarvisComposeEnvironment $configuration
    $composeArgs = @('compose', '-f', $ComposeFile, '-p', $ProjectName)
    $containerFile = '/tmp/set-' + [guid]::NewGuid().ToString('N') + '.dump'
    Push-Location (Split-Path $PSScriptRoot -Parent)
    try {
        if ($target.Running) {
            Write-Host "Stopping $($target.Api) for a consistent capture."
            & docker stop $target.Api | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'Could not stop the API.' }
        }
        & docker @composeArgs exec -T postgres pg_dump -U $configuration.Database.Username -d $configuration.Database.Name --format=custom --file=$containerFile
        if ($LASTEXITCODE -ne 0) { throw 'Database dump failed.' }
        & docker @composeArgs cp "postgres:$containerFile" (Join-Path $staging 'db.dump')
        if ($LASTEXITCODE -ne 0) { throw 'Could not copy the dump out of the container.' }
        $schema = ([string](& docker @composeArgs exec -T postgres psql -X -U $configuration.Database.Username -d $configuration.Database.Name -tAc 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId" DESC LIMIT 1')).Trim()
        if ($LASTEXITCODE -ne 0 -or -not $schema) { throw 'Could not read the schema version.' }
        $recordingsDir = Join-Path $work 'recordings'
        New-Item -ItemType Directory -Path $recordingsDir | Out-Null
        & docker cp "$($target.Api):/app/recordings/." $recordingsDir
        if ($LASTEXITCODE -ne 0) { throw 'Could not copy the recordings volume.' }
        & $script:Tar -cf (Join-Path $staging 'recordings.tar') -C $recordingsDir .
        if ($LASTEXITCODE -ne 0) { throw 'Could not archive the recordings.' }
        $keys.Bundle | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $staging 'keys.json') -Encoding utf8NoBOM
    } finally {
        & docker @composeArgs exec -T postgres rm -f -- $containerFile 2>$null | Out-Null
        if ($target.Running) {
            & docker start $target.Api | Out-Null
            if ($LASTEXITCODE -ne 0) { Write-Warning "The API did not start again. Run: docker start $($target.Api)" } else { Write-Host "Started $($target.Api) again." }
        }
        Restore-JarvisComposeEnvironment $previousEnvironment; Pop-Location
    }
    $manifest = New-RecoveryManifest -Staging $staging -SetId $setId -SourceHost $SourceHost -CapturedAt $capturedAt -SchemaMigration $schema -RecordingsEnabled ([bool]$configuration.Recordings.Enabled)
    $out = [IO.Path]::GetFullPath($OutputDirectory)
    New-Item -ItemType Directory -Path $out -Force | Out-Null
    $setPath = Join-Path $out ($setId + '.age')
    Protect-RecoverySet -Staging $staging -Recipient $Recipient -Target $setPath -WorkDirectory $work
    Copy-Item -LiteralPath (Join-Path $staging 'manifest.json') -Destination (Join-Path $out ($setId + '.manifest.json'))
    Write-Host "Recovery set $setId"
    Write-Host ("  recordings: {0} files{1}; protected keys: {2}; schema {3}" -f $manifest.recordings.fileCount, $(if ($manifest.recordings.verifiedAbsent) { ' (verified absent)' } else { '' }), ($manifest.keyInventory.protectedKeyIds -join ', '), $schema)
    Get-FileHash -LiteralPath $setPath -Algorithm SHA256 | Format-List
} finally { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
