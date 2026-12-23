#requires -Version 7.3
param([Parameter(Mandatory)][string]$Output, [Parameter(Mandatory)][version]$Previous)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
if (Test-Path -LiteralPath $target) { throw "Choose an empty output path: $target" }
Push-Location "$PSScriptRoot/../.."
try {
    $options = @(
        "-p:Version=$Previous", "-p:CustomAfterMicrosoftCommonTargets=$PSScriptRoot/UpdateLab.targets",
        '-p:WindowsAppSDKSelfContained=true', '-p:DebugType=None',
        '-p:IntermediateOutputPath=obj/UpdateLab/', '-p:OutputPath=bin/UpdateLab/'
    )
    dotnet build desktop/HyperFluent.Desktop.csproj -c Release -p:RestoreLockedMode=true --no-incremental @options
    $fixture = Get-Item desktop/bin/UpdateLab/HyperFluent.Desktop.dll
    if ($fixture.VersionInfo.FileVersion -ne "$Previous.0") { throw 'Incorrect lab version' }
    Copy-Item -LiteralPath $fixture.FullName -Destination $target
}
finally { Pop-Location }
