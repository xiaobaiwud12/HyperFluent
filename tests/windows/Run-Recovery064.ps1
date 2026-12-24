#requires -Version 7.3
param(
    [Parameter(Mandatory)][string]$Lab,
    [Parameter(Mandatory)][string]$Packages,
    [Parameter(Mandatory)][string]$ProductCommit,
    [Parameter(Mandatory)][string]$RunId,
    [Parameter(Mandatory)][string]$Attempt,
    [Parameter(Mandatory)][string]$ReviewPackages,
    [Parameter(Mandatory)][string]$MixedPackages,
    [Parameter(Mandatory)]$Baseline
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (git --no-optional-locks -C $PSScriptRoot status --porcelain) { throw 'Use a clean diagnostic script checkout' }
$eng = Join-Path $PSScriptRoot '../../eng'
$candidate = (Get-Item -LiteralPath $Packages).FullName
& "$eng/Verify-ReleaseAssets.ps1" $candidate "$candidate/release-manifest.json" 0.6.4 $RunId $ProductCommit $Attempt
& "$eng/../installer/VerifyUpgrade.ps1" -Msi "$candidate/HyperFluent-0.6.4-win-x64.msi" -Version 0.6.4

# These two archived test builds reproduce the conflicting 0.6.4 registrations.
function Confirm-OldPair([string]$Directory, [string]$Msi, [string]$Zip) {
    $root = (Get-Item -LiteralPath $Directory).FullName
    $prefix = Join-Path $root 'HyperFluent-0.6.4-win-x64'
    if ((Get-FileHash -LiteralPath "$prefix.msi").Hash -ne $Msi -or (Get-FileHash -LiteralPath "$prefix.zip").Hash -ne $Zip) {
        throw "Unexpected historical MSI or ZIP in $root"
    }
    $root
}
$review = Confirm-OldPair $ReviewPackages `
    '02909E64E59A5AE15586C1983868AE1AB92E5CEF159AFCEFCCD7C81B71A934B5' `
    '3583A9AFBCD3BB619BBDA026AA974DF400FC0BDF334E5662402961ECFC772343'
$mixed = Confirm-OldPair $MixedPackages `
    '3543090b9c5e49aafd93f385e543e2cd28255c4e67f797aaecb40ad4cc56c3a4' `
    '6bbe4807f1f8e946e7b7718173e84706e1dd613d3b2870f643a10a12f9f86f52'

Push-Location -LiteralPath $Lab
try {
    $settings = Get-Content -LiteralPath inputs.json -Raw | ConvertFrom-Json
    $previous = Get-Item -LiteralPath (Join-Path $settings.baselines 'HyperFluent-0.6.3-win-x64.msi')
    if ($Baseline.tag_name -cne 'v0.6.3' -or $Baseline.name -cne $previous.Name -or
        (Get-FileHash -LiteralPath $previous.FullName).Hash.ToLowerInvariant() -cne $Baseline.digest) {
        throw 'Expected the original v0.6.3 stable MSI'
    }
    & ./py/Scripts/python.exe -B "$PSScriptRoot/lab.py" run 11 --scenario recovery-064 `
        --name "diag-recovery-064-$RunId-$Attempt" --base $settings.bases.'11' --version 0.6.4 `
        --packages $candidate --old-builds $review $mixed --previous $previous.FullName --redist $settings.redist --discard
}
finally { Pop-Location }
