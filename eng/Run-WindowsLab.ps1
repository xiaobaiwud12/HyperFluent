#requires -Version 7.3
[CmdletBinding(DefaultParameterSetName='Full')]
param(
    [Parameter(Mandatory)][ValidateSet('candidate','published')][string]$Phase,
    [Parameter(Mandatory)][string]$Lab,
    [Parameter(Mandatory)][string]$Packages,
    [Parameter(Mandatory)][string]$Manifest,
    [Parameter(Mandatory)]$Baseline,
    [Parameter(Mandatory)][ValidatePattern('^v[0-9]+\.[0-9]+\.[0-9]+(-rc\.[1-9][0-9]*)?$')][string]$Tag,
    [Parameter(Mandatory,ParameterSetName='Full')][string]$Output,
    $Verification,
    [switch]$AcceptXiaomiTerms,
    [Parameter(Mandatory,ParameterSetName='PreRun')][string]$BaseKey
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/Acceptance.ps1"
$preRun = $PSCmdlet.ParameterSetName -eq 'PreRun'
$build = Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json
$cases = @(Get-LabCases $Phase $build.version)
if ($preRun) {
    if ($Phase -cne 'candidate') { throw 'BaseKey is only available for candidate pre-runs' }
    $cases = @($cases | Where-Object baseKey -ceq $BaseKey)
    if (!$cases.Count) { throw "No candidate cases for baseKey: $BaseKey" }
} else {
    $destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
}
$root = (Get-Item -LiteralPath $Lab).FullName
$packagesPath = (Get-Item -LiteralPath $Packages).FullName
$commit = git -C "$PSScriptRoot/.." rev-parse HEAD
& "$PSScriptRoot/Verify-ReleaseAssets.ps1" $packagesPath $Manifest $build.version $build.sourceRunId $commit $build.sourceAttempt
if (!$AcceptXiaomiTerms) { throw 'Review the Xiaomi terms before running the official installer in the guest' }
if ($build.version -ceq '0.6.4' -and ($Baseline.tag_name -cne 'v0.6.3' -or $Baseline.version -cne '0.6.3')) {
    throw 'Expected the original v0.6.3 upgrade baseline'
}
$settings = Get-Content -LiteralPath "$root/inputs.json" -Raw | ConvertFrom-Json
$previous = Get-Item -LiteralPath (Join-Path $settings.baselines $Baseline.name)
if ((Get-FileHash -LiteralPath $previous.FullName).Hash.ToLowerInvariant() -cne $Baseline.digest) { throw 'Wrong stable MSI' }
$windows = Join-Path $PSScriptRoot '../tests/windows'
$python = Join-Path $root 'py/Scripts/python.exe'
$prefix = Get-LabPrefix $build $Phase $Tag $Verification
$fixture = Join-Path $root "update-$($build.sourceRunId)-$($build.sourceAttempt)-$($Baseline.version).dll"
Push-Location $root
try {
    foreach ($case in $cases | Sort-Object -Property baseKey -Unique) {
        $base = $settings.bases.($case.baseKey)
        if (!$base) { throw "Missing inputs.json bases.$($case.baseKey)" }
        & $python "$windows/lab.py" check $case.os --base $base --scenario $case.scenario
    }
    $inputsByVersion = $settings.installers
    $upstream = @()
    foreach ($profile in Get-Content "$PSScriptRoot/../compatibility/runtimes.json" -Raw | ConvertFrom-Json) {
        if ($preRun) {
            if ($profile.version -cnotin $cases.runtime) { continue }
        } elseif ($Phase -eq 'published' -and $profile.tier -ne 'primary') { continue }
        pwsh -NoProfile -File "$PSScriptRoot/Check-Upstream.ps1" -Installer $inputsByVersion.($profile.version) -Version $profile.version
        $upstream += $profile.version
    }
    if ($cases.scenario -contains 'update' -and !(Test-Path -LiteralPath $fixture)) {
        & "$windows/Build-UpdateFixture.ps1" -Previous $Baseline.version -Output $fixture
    }
    $guests = @()
    foreach ($test in $cases) {
        $name = "$prefix-$($test.key)"
        $receipt = "$name/acceptance-receipt.json"
        if (!(Test-Path -LiteralPath $receipt)) {
            $arguments = @("$windows/lab.py",'run',$test.os,'--name',$name,'--base',$settings.bases.($test.baseKey),
                '--packages',$packagesPath,'--version',$build.version,'--scenario',$test.scenario,'--discard')
            $arguments += @(Get-LabInputArguments $test $settings $previous.FullName $fixture $Baseline)
            # Pass receipt identity to this guest runner only.
            $start = [Diagnostics.ProcessStartInfo]::new($python)
            $start.WorkingDirectory = $root
            $start.Environment['HF_SOURCE_COMMIT'] = $commit
            $start.Environment['HF_SOURCE_RUN_ID'] = $build.sourceRunId
            $start.Environment['HF_SOURCE_ATTEMPT'] = $build.sourceAttempt
            $start.Environment['HF_LAB_PHASE'] = $Phase
            $start.Environment['HF_RELEASE_TAG'] = $Tag
            foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
            $runner = [Diagnostics.Process]::Start($start)
            try {
                $runner.WaitForExit()
                if ($runner.ExitCode) { throw "Guest failed: $name (exit $($runner.ExitCode))" }
            } finally { $runner.Dispose() }
        }
        $result = Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json
        Assert-GuestReceipt $test $result $build $Baseline.digest $Tag $Verification
        Write-Host "Verified $name"
        if ($preRun) { continue }
        $guest = [ordered]@{
            key=$test.key; baseKey=$result.guest.baseKey; name=$result.guest.name; runtime=$result.runtime; receipt=$result.guest.receipt
            previous=$result.previous; completedAt=$result.completedAt
        }
        if ($test.startupRecovery) { $guest.startupRecovery = $result.startupRecovery }
        $guests += $guest
    }
    if ($preRun) { return }
    $record = [ordered]@{
        schema=2; status='passed'; phase=$Phase; tag=$Tag; sourceCommit=$commit; sourceRunId=$build.sourceRunId
        sourceAttempt=$build.sourceAttempt; createdAt=$build.createdAt; completedAt=[DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
        version=$build.version; assets=$build.assets; baseline=$Baseline.tag_name; baselineDigest=$Baseline.digest
        upstream=$upstream; guests=$guests
    }
    if ($Phase -eq 'published') {
        $record.releaseId = $Verification.releaseId
        $record.verificationRunId = $Verification.verificationRunId
        $record.verificationAttempt = $Verification.verificationAttempt
    }
    Assert-Acceptance $record $build $Phase $Baseline $Tag $Verification
    $record | ConvertTo-Json -Depth 6 -Compress | Set-Content -LiteralPath $destination -Encoding utf8
}
finally {
    Pop-Location
}
