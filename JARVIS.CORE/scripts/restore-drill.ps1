# ADR 0073 slice 2: the owner's restore drill. It restores a backup into a NEW jarvis_restore_drill_* database, compares counts with
# live (no content), decrypts every protected revision in the copy with the RETAINED keys file, records RPO and RTO, drops the copy
# (unless -Keep) and writes a content-free JSON report. Live is only read for counts. D1 is met when this passes on the real backup
# and the real key backup; CI can't prove that. No model call or network access beyond the local containers.
param(
    [Parameter(Mandatory = $true)][string]$RetainedKeysPath,
    [string]$BackupPath = '',
    [string]$BackupDirectory = (Join-Path $PSScriptRoot '../backups'),
    [string[]]$ComposeFiles = @('compose.yaml', 'compose.app.yaml'),
    [string]$ProjectName = '',
    [string]$ConfigurationPath = '',
    [string]$ReportDirectory = (Join-Path $PSScriptRoot '../backups'),
    [double]$RpoHours = 24,
    [double]$RtoHours = 2,
    [switch]$Keep
)
$ErrorActionPreference = 'Stop'
$started = Get-Date
. (Join-Path $PSScriptRoot 'backend-configuration.ps1')
$liveSettings = if ($ConfigurationPath) { $ConfigurationPath } else { Join-Path (Split-Path $PSScriptRoot -Parent) 'appsettings.json' }
$liveSettings = [IO.Path]::GetFullPath($liveSettings)
$keys = (Resolve-Path -LiteralPath $RetainedKeysPath).Path
if ([string]::Equals($keys, $liveSettings, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Name the retained keys backup, not the live settings file. The drill proves the backup copy of the keys.'
}
$configuration = Get-JarvisConfiguration -Path $ConfigurationPath

# RPO: the age of the backup being restored.
$backup = if ($BackupPath) { Get-Item -LiteralPath $BackupPath } else {
    Get-ChildItem -LiteralPath $BackupDirectory -File | Where-Object { $_.Name -like 'jarvis-*.dump*' } | Sort-Object LastWriteTimeUtc -Descending | Select-Object -First 1
}
if (!$backup) { throw 'No backup found. Run backup-database.ps1 first or name one with -BackupPath.' }
$backupAgeHours = [math]::Round(((Get-Date).ToUniversalTime() - $backup.LastWriteTimeUtc).TotalHours, 2)

$database = 'jarvis_restore_drill_' + (Get-Date -Format 'yyyyMMddHHmmss')
if ($database -notmatch '^jarvis_restore_[a-z0-9_]{1,40}$') { throw 'Drill database name is invalid.' }
$restoreArgs = @{ BackupPath = $backup.FullName; NewDatabaseName = $database; ComposeFile = $ComposeFiles[0] }
if ($ProjectName) { $restoreArgs.ProjectName = $ProjectName }
if ($ConfigurationPath) { $restoreArgs.ConfigurationPath = $ConfigurationPath }

$previousEnvironment = Set-JarvisComposeEnvironment $configuration
Push-Location (Split-Path $PSScriptRoot -Parent)
# PowerShell names are case-insensitive: measured values never reuse a parameter's name (RD-M1).
$attempted = $false; $verification = $null; $verifyExit = $null; $liveCounts = $null; $copyCounts = $null; $failure = $null
try {
    $compose = @('compose'); foreach ($file in $ComposeFiles) { $compose += @('-f', $file) }
    if ($configuration.Server.Tls.Enabled -and ($ComposeFiles -notcontains 'compose.mobile.yaml')) { $compose += @('-f', 'compose.mobile.yaml') }
    if ($ProjectName) { $compose += @('-p', $ProjectName) }
    $user = $configuration.Database.Username
    function Get-DrillCounts([string]$Name) {
        $json = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'drill-counts.sql') -Raw |
            & docker @compose exec -T postgres psql -U $user -d $Name -tA -v ON_ERROR_STOP=1
        if ($LASTEXITCODE -ne 0) { throw "Could not count rows in $Name." }
        return (($json -join '') | ConvertFrom-Json)
    }

    # Refuse a name that already exists, so the cleanup below can only ever drop a database this run created (RD-L1).
    $exists = & docker @compose exec -T postgres psql -U $user -d postgres -tA -v ON_ERROR_STOP=1 -c "SELECT 1 FROM pg_database WHERE datname = '$database'"
    if ($LASTEXITCODE -ne 0) { throw 'Could not check for an existing drill database.' }
    if (($exists -join '').Trim() -eq '1') { throw "$database already exists; run the drill again in a second." }
    $attempted = $true
    & (Join-Path $PSScriptRoot 'restore-database.ps1') @restoreArgs
    $copyCounts = Get-DrillCounts $database
    $liveCounts = Get-DrillCounts $configuration.Database.Name

    # Read-only decryption of every protected revision in the copy, with only the retained keys file mounted.
    $output = & docker @compose run --rm --no-deps -v "${keys}:/run/drill/retained-keys.json:ro" api `
        --verify-protected-records /run/drill/retained-keys.json $database
    $verifyExit = $LASTEXITCODE
    $line = @($output | Where-Object { $_ -match '^\{.*"Passed"' }) | Select-Object -Last 1
    if (!$line) { throw "Verification produced no result (exit $verifyExit)." }
    $verification = $line | ConvertFrom-Json
} catch { $failure = $_.Exception.Message }
finally {
    # Also after a partial restore: the name was checked unused before the attempt and matches the drill pattern.
    if ($attempted -and !$Keep -and $database -match '^jarvis_restore_[a-z0-9_]{1,40}$') {
        & docker @compose exec -T postgres dropdb --if-exists -U $configuration.Database.Username $database
        if ($LASTEXITCODE -ne 0) { Write-Warning "Could not drop $database; drop it by hand." }
    }
    Restore-JarvisComposeEnvironment $previousEnvironment; Pop-Location
}

$elapsedRtoHours = [math]::Round(((Get-Date) - $started).TotalHours, 3)
$rpoPassed = $backupAgeHours -le $RpoHours
$rtoPassed = $elapsedRtoHours -le $RtoHours
$passed = !$failure -and $verifyExit -eq 0 -and $verification -and $verification.Passed -and $rpoPassed -and $rtoPassed
$report = [ordered]@{
    drill = $database; at = (Get-Date).ToUniversalTime().ToString('o'); backup = $backup.Name; backupAgeHours = $backupAgeHours
    rpoTargetHours = $RpoHours; rpoPassed = $rpoPassed; rtoElapsedHours = $elapsedRtoHours; rtoTargetHours = $RtoHours; rtoPassed = $rtoPassed
    copyCounts = $copyCounts; liveCounts = $liveCounts; protected = $verification; kept = [bool]$Keep; failure = $failure; passed = [bool]$passed
}
New-Item -ItemType Directory -Path $ReportDirectory -Force | Out-Null
$reportPath = Join-Path $ReportDirectory ('drill-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.json')
$report | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $reportPath -Encoding utf8
Write-Host "Restore drill $(if ($passed) { 'PASSED' } else { 'FAILED' }). Report: $reportPath"
if (!$passed) { exit 1 }
