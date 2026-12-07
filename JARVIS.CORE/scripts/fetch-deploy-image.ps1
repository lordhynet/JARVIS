# Downloads the Core API image that the "Deploy image" workflow built for one development commit, checks its SHA-256 and loads it
# into Docker as jarvis-api:dev-<short sha>. It only fetches and loads: it does not stop, migrate or start anything.
# Usage: scripts/fetch-deploy-image.ps1 -Commit <full or short development commit>
param(
    [Parameter(Mandatory = $true)][string]$Commit,
    [string]$Repository = 'lordhynet/JARVIS'
)
$ErrorActionPreference = 'Stop'
if ($Commit -notmatch '^[0-9a-f]{7,40}$') { throw 'Give a commit hash (7 to 40 lowercase hex characters).' }
$short = $Commit.Substring(0, 7)
$tag = "dev-$short"
$runs = gh run list -R $Repository --workflow deploy-image.yml --branch development --status success --limit 50 --json databaseId,headSha | ConvertFrom-Json
$run = $runs | Where-Object { $_.headSha.StartsWith($Commit) } | Select-Object -First 1
if (-not $run) { throw "No successful Deploy image run found for $Commit. Check the workflow on GitHub." }
$directory = Join-Path ([IO.Path]::GetTempPath()) ("jarvis-image-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $directory | Out-Null
try {
    gh run download $run.databaseId -R $Repository -n "jarvis-api-$tag" -D $directory
    if ($LASTEXITCODE -ne 0) { throw 'Download failed.' }
    $archive = Join-Path $directory "jarvis-api-$tag.tar.gz"
    $expected = ((Get-Content -Raw (Join-Path $directory "jarvis-api-$tag.tar.gz.sha256")).Split(' ')[0]).Trim()
    $actual = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($expected -ne $actual) { throw "Hash mismatch: expected $expected, got $actual. Nothing was loaded." }
    docker load -i $archive
    if ($LASTEXITCODE -ne 0) { throw 'docker load failed.' }
    $revision = docker image inspect "jarvis-api:$tag" --format '{{index .Config.Labels "org.opencontainers.image.revision"}}'
    if (-not $revision.StartsWith($Commit)) { throw "Loaded image is labelled $revision, not $Commit." }
    Write-Host "Loaded jarvis-api:$tag (revision $revision, sha256 $actual) from run $($run.databaseId)."
} finally {
    Remove-Item -LiteralPath $directory -Recurse -Force -ErrorAction SilentlyContinue
}
