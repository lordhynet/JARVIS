# ADR 0078 slice 1: the recovery set. One consistent capture with one identity:
#   db.dump        pg_dump custom format, taken with Core's API stopped
#   recordings.tar every file under /app/recordings (already encrypted by Core), or an empty archive (verified absence)
#   keys.json      the ProtectedRecords section and Recordings:EncryptionKey (a "retained keys" file for the restore drill)
#   manifest.json  set id, source host, time, schema migration, sizes, SHA-256 of each file, recording count, key inventory by ID
# The set is encrypted with age to the owner's PUBLIC recipient only. Decryption happens on the admin device; nothing here ever
# accepts an age identity. Key values never appear in the manifest, output or logs: only key IDs and short fingerprints.

$script:RecoveryFiles = @('db.dump', 'recordings.tar', 'keys.json')
# Windows ships bsdtar in System32, which understands drive paths; a Git-for-Windows tar earlier on PATH does not.
$script:Tar = if ($IsWindows) { Join-Path $env:SystemRoot 'System32' 'tar.exe' } else { 'tar' }

function Test-AgeRecipient([string]$Recipient) {
    # Classic X25519 (age1 + 58 bech32 characters) or age 1.4's default post-quantum hybrid (age1pq1...).
    return $Recipient -cmatch '^age1(pq1)?[qpzry9x8gf2tvdw0s3jn54khce6mua7l]{58,2500}$'
}

function Get-TarFileCount([string]$TarPath) {
    $entries = & $script:Tar -tf $TarPath
    if ($LASTEXITCODE -ne 0) { throw "Could not list $TarPath." }
    return @($entries | Where-Object { $_ -and -not $_.EndsWith('/') }).Count
}

function Get-KeyFingerprint([string]$Value) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($Value)
    return ([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))).Substring(0, 16).ToLowerInvariant()
}

# The keys bundle and its inventory. The inventory holds IDs and fingerprints only.
function Get-RecoveryKeyBundle($Configuration) {
    $protected = $Configuration.ProtectedRecords
    if (-not $protected -or -not $protected.Keys) { throw 'The settings have no ProtectedRecords keys to retain.' }
    $ids = @($protected.Keys.PSObject.Properties.Name | Sort-Object)
    if ($protected.ActiveKeyId -notin $ids) { throw 'ProtectedRecords:ActiveKeyId is not among its Keys.' }
    $recordingKey = [string]$Configuration.Recordings.EncryptionKey
    $bundle = [ordered]@{ ProtectedRecords = $protected }
    if ($recordingKey) { $bundle['Recordings'] = [ordered]@{ EncryptionKey = $recordingKey } }
    $inventory = [ordered]@{
        protectedActiveKeyId = [string]$protected.ActiveKeyId
        protectedKeyIds      = $ids
        recordingsKey        = [ordered]@{ present = [bool]$recordingKey; fingerprint = $(if ($recordingKey) { Get-KeyFingerprint $recordingKey } else { $null }) }
    }
    return [pscustomobject]@{ Bundle = $bundle; Inventory = $inventory }
}

function Get-KeyInventoryFromFile([string]$KeysPath) {
    $keys = Get-Content -LiteralPath $KeysPath -Raw | ConvertFrom-Json
    return (Get-RecoveryKeyBundle $keys).Inventory
}

function New-RecoveryManifest {
    param(
        [Parameter(Mandatory)][string]$Staging,
        [Parameter(Mandatory)][string]$SetId,
        [Parameter(Mandatory)][string]$SourceHost,
        [Parameter(Mandatory)][datetimeoffset]$CapturedAt,
        [Parameter(Mandatory)][string]$SchemaMigration,
        [bool]$RecordingsEnabled
    )
    if ($SetId -notmatch '^[A-Za-z0-9._-]{1,80}$') { throw 'The set id must be 1 to 80 letters, digits, dot, dash or underscore.' }
    $files = [ordered]@{}
    foreach ($name in $script:RecoveryFiles) {
        $path = Join-Path $Staging $name
        if (-not (Test-Path -LiteralPath $path)) { throw "The recovery set is missing $name." }
        $files[$name] = [ordered]@{ bytes = (Get-Item -LiteralPath $path).Length; sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() }
    }
    $count = Get-TarFileCount (Join-Path $Staging 'recordings.tar')
    $manifest = [ordered]@{
        format          = 'jarvis-recovery-set/1'
        setId           = $SetId
        sourceHost      = $SourceHost
        capturedAt      = $CapturedAt.ToUniversalTime().ToString('o')
        schemaMigration = $SchemaMigration
        rpoTargetHours  = 24
        files           = $files
        recordings      = [ordered]@{ enabled = $RecordingsEnabled; fileCount = $count; verifiedAbsent = ($count -eq 0) }
        keyInventory    = Get-KeyInventoryFromFile (Join-Path $Staging 'keys.json')
    }
    $manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $Staging 'manifest.json') -Encoding utf8NoBOM
    return [pscustomobject]$manifest
}

# Tar the staging folder and encrypt it to the recipient. The plaintext tar is removed afterwards.
function Protect-RecoverySet {
    param([Parameter(Mandatory)][string]$Staging, [Parameter(Mandatory)][string]$Recipient, [Parameter(Mandatory)][string]$Target, [string]$Age = 'age')
    if (-not (Test-AgeRecipient $Recipient)) { throw 'The recipient must be an age public key (age1...). Never pass an identity here.' }
    $plain = Join-Path ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($Target))) ('.' + [guid]::NewGuid().ToString('N') + '.tar')
    try {
        & $script:Tar -cf $plain -C $Staging manifest.json db.dump recordings.tar keys.json
        if ($LASTEXITCODE -ne 0) { throw 'Could not build the recovery set archive.' }
        & $Age -r $Recipient -o $Target $plain
        if ($LASTEXITCODE -ne 0) { throw 'age encryption failed.' }
    } finally { if (Test-Path -LiteralPath $plain) { Remove-Item -LiteralPath $plain -Force } }
}

# Verify a decrypted, extracted set: every file's size and SHA-256, the recording count and the key inventory.
# Returns the list of failures (empty means the set is complete). Never prints key values.
function Test-RecoverySet([string]$Directory) {
    $failures = [Collections.Generic.List[string]]::new()
    $manifestPath = Join-Path $Directory 'manifest.json'
    if (-not (Test-Path -LiteralPath $manifestPath)) { $failures.Add('manifest.json is missing'); return $failures }
    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    if ($manifest.format -ne 'jarvis-recovery-set/1') { $failures.Add('unknown manifest format') }
    foreach ($name in $script:RecoveryFiles) {
        $path = Join-Path $Directory $name
        $expected = $manifest.files.$name
        if (-not (Test-Path -LiteralPath $path)) { $failures.Add("$name is missing"); continue }
        if (-not $expected) { $failures.Add("$name is not in the manifest"); continue }
        if ((Get-Item -LiteralPath $path).Length -ne [long]$expected.bytes) { $failures.Add("$name size differs") }
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expected.sha256) { $failures.Add("$name hash differs") }
    }
    $tar = Join-Path $Directory 'recordings.tar'
    if (Test-Path -LiteralPath $tar) {
        $count = Get-TarFileCount $tar
        if ($count -ne [int]$manifest.recordings.fileCount) { $failures.Add("recordings: $count files, manifest says $($manifest.recordings.fileCount)") }
    }
    $keys = Join-Path $Directory 'keys.json'
    if (Test-Path -LiteralPath $keys) {
        try {
            $actual = Get-KeyInventoryFromFile $keys
            $expected = $manifest.keyInventory
            if ($actual.protectedActiveKeyId -ne $expected.protectedActiveKeyId) { $failures.Add('the active protected key differs') }
            $missing = @($expected.protectedKeyIds | Where-Object { $_ -notin $actual.protectedKeyIds })
            if ($missing.Count -gt 0) { $failures.Add('protected keys missing: ' + ($missing -join ', ')) }
            if ([bool]$expected.recordingsKey.present -and -not $actual.recordingsKey.present) { $failures.Add('the recordings key is missing') }
            elseif ($expected.recordingsKey.present -and $actual.recordingsKey.fingerprint -ne $expected.recordingsKey.fingerprint) { $failures.Add('the recordings key differs') }
            if ([int]$manifest.recordings.fileCount -gt 0 -and -not $actual.recordingsKey.present) { $failures.Add('recordings are present but no recordings key is retained') }
        } catch { $failures.Add('keys.json is unreadable: ' + $_.Exception.Message) }
    }
    return $failures
}
