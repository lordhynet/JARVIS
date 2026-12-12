# ADR 0078 slice 1: ADMIN DEVICE ONLY. Decrypt a recovery set with the owner's age identity and verify it. All decrypted bytes
# stay in an owner-only work directory until verification succeeds; only then is the plain archive published, owner-only, at
# -OutputPath. Any failure (authentication, extraction, parsing, verification) leaves no plaintext behind (E351-1, E351-5).
# Send the archive to the VM's restore over SSH, then delete it. The identity file stays on this device.
param(
    [Parameter(Mandatory = $true)][string]$SetPath,
    [Parameter(Mandatory = $true)][string]$IdentityPath,
    [Parameter(Mandatory = $true)][string]$OutputPath,
    [string]$Age = 'age'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'recovery-set-lib.ps1')
if (Test-Path -LiteralPath $OutputPath) { throw "Refusing to overwrite $OutputPath." }
$work = New-PrivateDirectory
try {
    $plain = Join-Path $work 'set.tar'
    & $Age -d -i $IdentityPath -o $plain $SetPath
    if ($LASTEXITCODE -ne 0) { throw 'age could not decrypt the set with that identity.' }
    $check = Join-Path $work 'check'
    New-Item -ItemType Directory -Path $check | Out-Null
    & $script:Tar -xf $plain -C $check
    if ($LASTEXITCODE -ne 0) { throw 'The decrypted archive could not be read.' }
    $failures = @(Test-RecoverySet $check)
    if ($failures.Count -gt 0) { throw ('The set is incomplete: ' + ($failures -join '; ')) }
    $manifest = Get-Content -LiteralPath (Join-Path $check 'manifest.json') -Raw | ConvertFrom-Json
    Publish-PrivateFile -Source $plain -Target $OutputPath
    Write-Host "Verified $($manifest.setId) from $($manifest.sourceHost), captured $($manifest.capturedAt). Plain archive (owner-only): $OutputPath"
} finally { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
