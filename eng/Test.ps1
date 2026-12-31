#requires -Version 7.3
param([string]$Version, [string]$PackageDirectory, [string]$RcNumber)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
Push-Location "$PSScriptRoot/.."
try {
    $current = & ./eng/Check-Version.ps1 -Version $Version
    if ($PackageDirectory -or $RcNumber) {
        . ./eng/PackageVersion.ps1
        $current = Get-PackageVersion $current $RcNumber
    }
    Write-Host "HyperFluent $current - Windows x64"
    cargo test --release --locked --bin hyperfluent-core
    foreach ($project in 'Modes','Panel','Diagnostics','Updates','Interaction') {
        dotnet run --project "tests/$project" -c Release -p:RestoreLockedMode=true
    }
    pwsh -NoLogo -NoProfile -File ./tests/Clients.ps1
    pwsh -NoLogo -NoProfile -File ./tests/Drivers.ps1
    python -B ./tests/windows/test_lab.py
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File ./tests/windows/Test-Lifecycle.ps1
    pwsh -NoLogo -NoProfile -File ./tests/Release.ps1
    if ($PackageDirectory) {
        & ./publish.ps1 -Destination $PackageDirectory -RcNumber $RcNumber
        $zip = Join-Path $PackageDirectory "HyperFluent-$current-win-x64.zip"
        & ./installer/VerifyLayout.ps1 -Zip $zip -Destination (Join-Path $PackageDirectory 'layout')
    }
    else {
        $options = @(if ($RcNumber) { "-p:DesktopRcNumber=$RcNumber" })
        dotnet build desktop/HyperFluent.Desktop.csproj -c Release -p:RestoreLockedMode=true @options
    }
}
finally { Pop-Location }
