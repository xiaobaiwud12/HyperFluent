#requires -Version 7.3
param(
    [Parameter(Mandatory)][ValidateSet('candidate','published')][string]$Phase,
    [Parameter(Mandatory)][string]$Lab,
    [Parameter(Mandatory)][string]$Packages,
    [Parameter(Mandatory)][string]$Manifest,
    [Parameter(Mandatory)]$Baseline,
    [Parameter(Mandatory)][ValidatePattern('^v[0-9]+\.[0-9]+\.[0-9]+(-rc\.[1-9][0-9]*)?$')][string]$Tag,
    [Parameter(Mandatory)][string]$Output,
    $Verification,
    [switch]$AcceptXiaomiTerms
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/Acceptance.ps1"
$root = (Get-Item -LiteralPath $Lab).FullName
$packagesPath = (Get-Item -LiteralPath $Packages).FullName
$destination = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
$build = Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json
$commit = git -C "$PSScriptRoot/.." rev-parse HEAD
& "$PSScriptRoot/Verify-ReleaseAssets.ps1" $packagesPath $Manifest $build.version $build.sourceRunId $commit $build.sourceAttempt
if ($Phase -eq 'candidate' -and !$AcceptXiaomiTerms) { throw 'Review the Xiaomi terms before running the official installer in the guest' }
$settings = Get-Content -LiteralPath "$root/inputs.json" -Raw | ConvertFrom-Json
$previous = Get-Item -LiteralPath (Join-Path $settings.baselines $Baseline.name)
if ((Get-FileHash -LiteralPath $previous.FullName).Hash.ToLowerInvariant() -cne $Baseline.digest) { throw 'Wrong stable MSI' }
$windows = Join-Path $PSScriptRoot '../tests/windows'
$python = Join-Path $root 'py/Scripts/python.exe'
$prefix = Get-LabPrefix $build $Phase $Tag $Verification
$fixture = Join-Path $root "update-$($build.sourceRunId)-$($build.sourceAttempt)-$($Baseline.version).dll"
$original = $env:HF_SOURCE_COMMIT, $env:HF_SOURCE_RUN_ID, $env:HF_SOURCE_ATTEMPT, $env:HF_LAB_PHASE, $env:HF_RELEASE_TAG
Push-Location $root
try {
    $cases = @(Get-LabCases $Phase)
    foreach ($case in $cases | Sort-Object -Property baseKey -Unique) {
        $base = $settings.bases.($case.baseKey)
        if (!$base) { throw "Missing inputs.json bases.$($case.baseKey)" }
        & $python "$windows/lab.py" check $case.os --base $base --scenario $case.scenario
    }
    $env:HF_SOURCE_COMMIT = $commit
    $env:HF_SOURCE_RUN_ID = $build.sourceRunId
    $env:HF_SOURCE_ATTEMPT = $build.sourceAttempt
    $env:HF_LAB_PHASE = $Phase
    $env:HF_RELEASE_TAG = $Tag
    $inputsByVersion = $settings.installers
    $upstream = @()
    if ($Phase -eq 'candidate') {
        foreach ($profile in Get-Content "$PSScriptRoot/../compatibility/runtimes.json" -Raw | ConvertFrom-Json) {
            & "$PSScriptRoot/Check-Upstream.ps1" -Installer $inputsByVersion.($profile.version) -Version $profile.version
            $upstream += $profile.version
        }
    }
    if (!(Test-Path -LiteralPath $fixture)) {
        & "$windows/Build-UpdateFixture.ps1" -Previous $Baseline.version -Output $fixture
    }
    $guests = @()
    foreach ($test in $cases) {
        $name = "$prefix-$($test.key)"
        $receipt = "$name/acceptance-receipt.json"
        if (!(Test-Path -LiteralPath $receipt)) {
            $arguments = @("$windows/lab.py",'run',$test.os,'--name',$name,'--base',$settings.bases.($test.baseKey),
                '--packages',$packagesPath,'--version',$build.version,'--scenario',$test.scenario,'--discard')
            if ($test.upgrade) { $arguments += '--previous',$previous.FullName }
            if ($test.scenario -eq 'update') { $arguments += '--fixture',$fixture }
            if ($test.os -eq '10' -and $test.scenario -in 'managed','lifecycle') { $arguments += '--redist',$settings.redist }
            if ($test.runtime) { $arguments += '--installer',$inputsByVersion.($test.runtime),'--tier',$test.tier,'--accept-xiaomi-terms' }
            if ($test.scenario -eq 'coexist') { $arguments += '--webview',$settings.webview }
            & $python @arguments
        }
        $result = Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json
        Assert-GuestReceipt $test $result $build $Baseline.digest $Tag $Verification
        $guests += [ordered]@{
            key=$test.key; baseKey=$result.guest.baseKey; name=$result.guest.name; runtime=$result.runtime; receipt=$result.guest.receipt
            previous=$result.previous; completedAt=$result.completedAt
        }
        Write-Host "Verified $name"
    }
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
    $env:HF_SOURCE_COMMIT, $env:HF_SOURCE_RUN_ID, $env:HF_SOURCE_ATTEMPT, $env:HF_LAB_PHASE, $env:HF_RELEASE_TAG = $original
}
