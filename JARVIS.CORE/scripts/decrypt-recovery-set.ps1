# ADR 0078 slice 1: ADMIN DEVICE ONLY. Decrypt a recovery set with the owner's age identity and verify it, producing a plain archive
# to send to the VM's restore over SSH (for example: scp set.tar root@<vm>:/root/ then run restore-recovery-set.ps1 there).
# The identity file stays on this device. Delete the plain archive once the restore is done.
param(
    [Parameter(Mandatory = $true)][string]$SetPath,
    [Parameter(Mandatory = $true)][string]$IdentityPath,
    [Parameter(Mandatory = $true)][string]$OutputPath,
    [string]$Age = 'age'
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'recovery-set-lib.ps1')
if (Test-Path -LiteralPath $OutputPath) { throw "Refusing to overwrite $OutputPath." }
& $Age -d -i $IdentityPath -o $OutputPath $SetPath
if ($LASTEXITCODE -ne 0) { throw 'age could not decrypt the set with that identity.' }
$check = Join-Path ([IO.Path]::GetTempPath()) ('jarvis-verify-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $check | Out-Null
try {
    & $script:Tar -xf $OutputPath -C $check
    if ($LASTEXITCODE -ne 0) { throw 'The decrypted archive could not be read.' }
    $failures = @(Test-RecoverySet $check)
    if ($failures.Count -gt 0) { Remove-Item -LiteralPath $OutputPath -Force; throw ('The set is incomplete: ' + ($failures -join '; ')) }
    $manifest = Get-Content -LiteralPath (Join-Path $check 'manifest.json') -Raw | ConvertFrom-Json
    Write-Host "Verified $($manifest.setId) from $($manifest.sourceHost), captured $($manifest.capturedAt). Plain archive: $OutputPath"
} finally { Remove-Item -LiteralPath $check -Recurse -Force -ErrorAction SilentlyContinue }
