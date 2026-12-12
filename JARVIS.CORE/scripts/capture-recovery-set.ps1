# ADR 0078 slice 1: capture one consistent, encrypted recovery set. The API is stopped (writers stopped) for the database dump and
# the recordings copy, then started again even if a step fails. The output is <set id>.age (encrypted to the owner's PUBLIC age
# recipient) and <set id>.manifest.json (no secrets). This host never needs, and never accepts, an age identity.
param(
    [Parameter(Mandatory = $true)][string]$Recipient,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../backups'),
    [string]$ApiContainer = 'jarvis-api-1',
    [string]$ComposeFile = 'compose.yaml',
    [string]$ProjectName = '',
    [string]$ConfigurationPath = '',
    [string]$SourceHost = [Environment]::MachineName
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'backend-configuration.ps1')
. (Join-Path $PSScriptRoot 'recovery-set-lib.ps1')
if (-not (Test-AgeRecipient $Recipient)) { throw 'Give the owner''s age PUBLIC recipient (age1...).' }
$configuration = Get-JarvisConfiguration -Path $ConfigurationPath
$keys = Get-RecoveryKeyBundle $configuration                       # fails early if no protected keys are configured
$previousEnvironment = Set-JarvisComposeEnvironment $configuration
$capturedAt = [datetimeoffset]::UtcNow
$setId = ($SourceHost.ToLowerInvariant() -replace '[^a-z0-9-]', '-') + '-' + $capturedAt.ToString('yyyyMMddTHHmmssZ') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 6)
$staging = Join-Path ([IO.Path]::GetTempPath()) ('jarvis-set-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $staging | Out-Null
if (-not $IsWindows) { & chmod 700 $staging }
$wasRunning = $false
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    $composeArgs = @('compose', '-f', $ComposeFile)
    if ($ProjectName) { $composeArgs += @('-p', $ProjectName) }
    $wasRunning = ((& docker inspect -f '{{.State.Running}}' $ApiContainer 2>$null) -eq 'true')
    if ($wasRunning) {
        Write-Host "Stopping $ApiContainer for a consistent capture."
        & docker stop $ApiContainer | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Could not stop the API.' }
    }
    $containerFile = '/tmp/set-' + [guid]::NewGuid().ToString('N') + '.dump'
    & docker @composeArgs exec -T postgres pg_dump -U $configuration.Database.Username -d $configuration.Database.Name --format=custom --file=$containerFile
    if ($LASTEXITCODE -ne 0) { throw 'Database dump failed.' }
    & docker @composeArgs cp "postgres:$containerFile" (Join-Path $staging 'db.dump')
    if ($LASTEXITCODE -ne 0) { throw 'Could not copy the dump out of the container.' }
    & docker @composeArgs exec -T postgres rm -- $containerFile | Out-Null
    $schema = (& docker @composeArgs exec -T postgres psql -U $configuration.Database.Username -d $configuration.Database.Name -tAc 'SELECT "MigrationId" FROM "__EFMigrationsHistory" ORDER BY "MigrationId" DESC LIMIT 1').Trim()
    if ($LASTEXITCODE -ne 0 -or -not $schema) { throw 'Could not read the schema version.' }
    $recordingsDir = Join-Path $staging 'recordings'
    New-Item -ItemType Directory -Path $recordingsDir | Out-Null
    & docker cp "${ApiContainer}:/app/recordings/." $recordingsDir
    if ($LASTEXITCODE -ne 0) { throw 'Could not copy the recordings volume.' }
    & $script:Tar -cf (Join-Path $staging 'recordings.tar') -C $recordingsDir .
    if ($LASTEXITCODE -ne 0) { throw 'Could not archive the recordings.' }
    Remove-Item -LiteralPath $recordingsDir -Recurse -Force
    $keys.Bundle | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $staging 'keys.json') -Encoding utf8NoBOM
} finally {
    if ($wasRunning) {
        & docker start $ApiContainer | Out-Null
        if ($LASTEXITCODE -ne 0) { Write-Warning "The API did not start again. Run: docker start $ApiContainer" } else { Write-Host "Started $ApiContainer again." }
    }
    Restore-JarvisComposeEnvironment $previousEnvironment; Pop-Location
}
try {
    $manifest = New-RecoveryManifest -Staging $staging -SetId $setId -SourceHost $SourceHost -CapturedAt $capturedAt -SchemaMigration $schema -RecordingsEnabled ([bool]$configuration.Recordings.Enabled)
    $out = [IO.Path]::GetFullPath($OutputDirectory)
    New-Item -ItemType Directory -Path $out -Force | Out-Null
    $target = Join-Path $out ($setId + '.age')
    Protect-RecoverySet -Staging $staging -Recipient $Recipient -Target $target
    Copy-Item -LiteralPath (Join-Path $staging 'manifest.json') -Destination (Join-Path $out ($setId + '.manifest.json'))
    Write-Host "Recovery set $setId"
    Write-Host ("  recordings: {0} files{1}; protected keys: {2}; schema {3}" -f $manifest.recordings.fileCount, $(if ($manifest.recordings.verifiedAbsent) { ' (verified absent)' } else { '' }), ($manifest.keyInventory.protectedKeyIds -join ', '), $schema)
    Get-FileHash -LiteralPath $target -Algorithm SHA256 | Format-List
} finally { Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue }
