#requires -Version 7.3
param(
    [Parameter(Mandatory)][string]$Lab,
    [Parameter(Mandatory)][string]$Packages,
    [Parameter(Mandatory)]$Baseline,
    [Parameter(Mandatory)][string]$ProductCommit,
    [Parameter(Mandatory)][string]$RunId,
    [Parameter(Mandatory)][string]$Attempt,
    [switch]$AcceptXiaomiTerms
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$AcceptXiaomiTerms) { throw 'Review the Xiaomi terms before running the managed upgrade diagnostic' }
if (git --no-optional-locks -C $PSScriptRoot status --porcelain) { throw 'Use a clean diagnostic script checkout' }
$eng = Join-Path $PSScriptRoot '../../eng'
. "$eng/Acceptance.ps1"
$packagesPath = (Get-Item -LiteralPath $Packages).FullName
& "$eng/Verify-ReleaseAssets.ps1" $packagesPath "$packagesPath/release-manifest.json" 0.6.4 $RunId $ProductCommit $Attempt

Push-Location -LiteralPath $Lab
try {
    $settings = Get-Content -LiteralPath inputs.json -Raw | ConvertFrom-Json
    $previous = Get-Item -LiteralPath (Join-Path $settings.baselines 'HyperFluent-0.6.3-win-x64.msi')
    if ($Baseline.tag_name -cne 'v0.6.3' -or $Baseline.name -cne $previous.Name -or
        (Get-FileHash -LiteralPath $previous.FullName).Hash.ToLowerInvariant() -cne $Baseline.digest) {
        throw 'Expected the original v0.6.3 stable MSI'
    }
    $test = @{ key='diag-managed-upgrade'; scenario='managed-upgrade'; upgrade=$true; runtime='6.0.2.47'; tier='primary' }
    $arguments = @(Get-LabInputArguments $test $settings $previous.FullName $null $Baseline)
    $name = "$($test.key)-$RunId-$Attempt"
    Write-Host "Diagnostic only: $name"
    & ./py/Scripts/python.exe -B "$PSScriptRoot/lab.py" run 11 --scenario $test.scenario --name $name `
        --base $settings.bases.'11' --packages $packagesPath --version 0.6.4 --discard @arguments
}
finally { Pop-Location }
