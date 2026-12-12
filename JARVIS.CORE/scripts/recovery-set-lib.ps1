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

# E351-1: every plaintext file (staging, the archive, a verification copy) lives in a directory that is owner-only from creation.
# Linux: mkdir -m 0700, then the mode is checked. Windows: an owner-only ACL with inheritance removed, set before any byte is
# written. A failure to secure the directory removes it and throws before any key or database byte is written.
function New-PrivateDirectory([string]$Parent = [IO.Path]::GetTempPath()) {
    if (-not (Test-Path -LiteralPath $Parent -PathType Container)) { throw "The parent directory $Parent does not exist." }
    $path = Join-Path $Parent ('jarvis-private-' + [guid]::NewGuid().ToString('N'))
    if ($IsWindows) {
        New-Item -ItemType Directory -Path $path | Out-Null
        try {
            $acl = [System.Security.AccessControl.DirectorySecurity]::new()
            $acl.SetAccessRuleProtection($true, $false)
            $me = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
            $acl.AddAccessRule([System.Security.AccessControl.FileSystemAccessRule]::new($me, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
            Set-Acl -LiteralPath $path -AclObject $acl
            $rules = @((Get-Acl -LiteralPath $path).Access)
            if ($rules.Count -ne 1 -or $rules[0].IdentityReference.Translate([System.Security.Principal.SecurityIdentifier]) -ne $me) { throw 'unexpected access rules' }
        } catch { Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction SilentlyContinue; throw "Could not make $path owner-only: $($_.Exception.Message)" }
    } else {
        & mkdir -m 0700 -- $path
        if ($LASTEXITCODE -ne 0) { throw "Could not create the private directory $path." }
        $mode = (& stat -c '%a' -- $path)
        if ($mode -ne '700') { Remove-Item -LiteralPath $path -Recurse -Force; throw "Could not make $path owner-only (mode $mode)." }
    }
    return $path
}

# Publish a file owner-only without a permissive intermediate: Linux creates it with mode 0600 (install); Windows creates it
# empty, makes it owner-only, then writes. Refuses to overwrite.
function Publish-PrivateFile([string]$Source, [string]$Target) {
    if (Test-Path -LiteralPath $Target) { throw "Refusing to overwrite $Target." }
    if ($IsWindows) {
        [IO.File]::WriteAllBytes($Target, [byte[]]::new(0))
        try {
            $acl = [System.Security.AccessControl.FileSecurity]::new()
            $acl.SetAccessRuleProtection($true, $false)
            $me = [System.Security.Principal.WindowsIdentity]::GetCurrent().User
            $acl.AddAccessRule([System.Security.AccessControl.FileSystemAccessRule]::new($me, 'FullControl', 'Allow'))
            Set-Acl -LiteralPath $Target -AclObject $acl
            [IO.File]::WriteAllBytes($Target, [IO.File]::ReadAllBytes($Source))
        } catch { Remove-Item -LiteralPath $Target -Force -ErrorAction SilentlyContinue; throw }
    } else {
        & install -m 0600 -T -- $Source $Target
        if ($LASTEXITCODE -ne 0) { throw "Could not publish $Target owner-only." }
    }
}

# E351-2: one explicit Compose project names the whole target: its single api container, that container's image and its named
# /app/recordings volume, which must carry the same project label. The database is reached through the same project.
function Resolve-JarvisTarget([string]$ProjectName) {
    if ($ProjectName -notmatch '^[a-z0-9][a-z0-9_-]{0,62}$') { throw 'Give an explicit Compose project name (-ProjectName).' }
    $names = @(& docker ps -a --filter "label=com.docker.compose.project=$ProjectName" --filter 'label=com.docker.compose.service=api' --format '{{.Names}}' | Where-Object { $_ })
    if ($LASTEXITCODE -ne 0 -or $names.Count -ne 1) { throw "Expected exactly one api container in project $ProjectName; found $($names.Count)." }
    $api = $names[0]
    # E351-2 (R2a): every inspection must succeed AND return the expected shape; anything else is unknown, and unknown refuses.
    $state = Invoke-DockerValue @('inspect', '-f', '{{.State.Running}}', $api) "the running state of $api"
    if ($state -cnotin @('true', 'false')) { throw "Refusing: the running state of $api is unknown ('$state')." }
    $image = Invoke-DockerValue @('inspect', '-f', '{{.Config.Image}}', $api) "the image of $api"
    $volume = Invoke-DockerValue @('inspect', '-f', '{{range .Mounts}}{{if eq .Destination "/app/recordings"}}{{.Name}}{{end}}{{end}}', $api) "the recordings volume of $api"
    if ($volume -notmatch '^[A-Za-z0-9][A-Za-z0-9_.-]*$') { throw "$api has no named /app/recordings volume." }
    $owner = Invoke-DockerValue @('volume', 'inspect', '-f', '{{index .Labels "com.docker.compose.project"}}', $volume) "the project label of $volume"
    if ($owner -cne $ProjectName) { throw "The recordings volume $volume belongs to project '$owner', not $ProjectName." }
    return [pscustomobject]@{ Project = $ProjectName; Api = $api; Image = $image; RecordingsVolume = $volume; Running = ($state -ceq 'true') }
}

# Run a docker query that must succeed and print exactly one non-empty line.
function Invoke-DockerValue([string[]]$Arguments, [string]$What) {
    $out = @(& docker @Arguments 2>$null)
    if ($LASTEXITCODE -ne 0) { throw "Refusing: could not read $What (docker exited $LASTEXITCODE)." }
    $lines = @($out | ForEach-Object { ([string]$_).Trim() } | Where-Object { $_ })
    if ($lines.Count -ne 1) { throw "Refusing: could not read $What (unexpected output)." }
    return $lines[0]
}

# E351-2 (R2a): prove a volume is empty by listing it as root (so a root-owned or unreadable volume is still enumerated) and
# requiring the literal answer EMPTY. A failed listing, a non-empty volume or any other output refuses before any write.
function Assert-VolumeEmpty([string]$Volume, [string]$Image) {
    $probe = 'if out=$(ls -A /r 2>&1); then if [ -z "$out" ]; then echo EMPTY; else echo NONEMPTY; fi; else echo UNREADABLE; fi'
    $answer = @(& docker run --rm --log-driver none --user 0 --entrypoint sh -v "${Volume}:/r:ro" $Image -c $probe 2>$null)
    $code = $LASTEXITCODE
    $text = (@($answer | ForEach-Object { ([string]$_).Trim() } | Where-Object { $_ }) -join ' ')
    if ($code -ne 0 -or $text -cne 'EMPTY') {
        $why = if ($code -ne 0) { "the check failed (exit $code)" } elseif ($text -ceq 'NONEMPTY') { 'it is not empty' } elseif ($text -ceq 'UNREADABLE') { 'it could not be listed' } else { 'its state is unknown' }
        throw "Refusing: the recordings volume $Volume cannot be used, because $why. Restore into a fresh, readable, empty isolated volume."
    }
}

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
    param([Parameter(Mandatory)][string]$Staging, [Parameter(Mandatory)][string]$Recipient, [Parameter(Mandatory)][string]$Target,
          [Parameter(Mandatory)][string]$WorkDirectory, [string]$Age = 'age')
    if (-not (Test-AgeRecipient $Recipient)) { throw 'The recipient must be an age public key (age1...). Never pass an identity here.' }
    # The plaintext archive stays in the caller's private work directory; only the encrypted output goes to $Target.
    $plain = Join-Path $WorkDirectory ('set-' + [guid]::NewGuid().ToString('N') + '.tar')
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

# E351-4: copy recordings into a project's volume owned by the image's application user, with owner-only modes. Runs the image as
# root only for the copy and chown; nothing broader than the application user gains access.
function Copy-RecordingsToVolume([string]$Volume, [string]$Image, [string]$Source, [string]$Uid, [string]$Gid) {
    if ($Uid -notmatch '^[1-9][0-9]*$' -or $Gid -notmatch '^[1-9][0-9]*$') { throw 'The application UID/GID must be non-root numbers.' }
    & docker run --rm --log-driver none --user 0 --entrypoint sh -v "${Volume}:/dst" -v "${Source}:/src:ro" $Image `
        -c "cp -a /src/. /dst/ && chown -R ${Uid}:${Gid} /dst && chmod -R u=rwX,go= /dst"
    if ($LASTEXITCODE -ne 0) { throw "Could not copy the recordings into $Volume." }
}

# Checked AS the application user: every entry is its own and readable, every directory writable (so supported deletion works).
# Returns the file count, or -1 when anything is not usable. The volume root is included, and any error (for example a directory
# the user cannot list) counts as unusable rather than as an empty volume.
function Get-UsableRecordingCount([string]$Volume, [string]$Image, [string]$Uid, [string]$Gid) {
    $check = 'bad=$(find /r \( ! -user "$APP_UID" -o ! -readable -o \( -type d ! -writable \) \) -print -quit 2>&1) || bad=error; ' +
             'if [ -n "$bad" ]; then echo -1; else n=$(find /r -type f 2>&1 | wc -l) && echo "$n"; fi'
    $out = [string](& docker run --rm --log-driver none --user "${Uid}:${Gid}" -e "APP_UID=$Uid" --entrypoint sh -v "${Volume}:/r" $Image -c $check)
    if ($LASTEXITCODE -ne 0) { return -1 }
    $count = 0
    if (-not [int]::TryParse($out.Trim(), [ref]$count)) { return -1 }
    return $count
}
