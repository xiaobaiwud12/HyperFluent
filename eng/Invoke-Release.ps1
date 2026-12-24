#requires -Version 7.3
param(
    [Parameter(Mandatory)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')][string]$Version,
    [ValidateRange(1,2147483647)][int]$RcNumber = 1,
    [Parameter(Mandatory)][string]$Lab,
    [switch]$AcceptXiaomiTerms,
    [switch]$Promote,
    [ValidatePattern('^[1-9][0-9]*$')][string]$VerifyRunId
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (!$AcceptXiaomiTerms) { throw 'Xiaomi installer and client consent required for deployment verification' }
. "$PSScriptRoot/Acceptance.ps1"
$repository = 'xiaobaiwud12/HyperFluent'
$rc = "v$Version-rc.$RcNumber"
$channel = if ($Promote) { 'stable' } else { 'candidate' }
$tag = if ($Promote) { "v$Version" } else { $rc }
$labRoot = (Get-Item -LiteralPath $Lab).FullName
$work = [IO.Directory]::CreateDirectory((Join-Path $labRoot $tag)).FullName

function Assert-CurrentMain {
    if ((git status --porcelain) -or (git branch --show-current) -cne 'main' -or (git rev-parse HEAD) -cne $commit) {
        throw 'Use a clean checkout of the current main commit'
    }
    Assert-RemoteMain $repository $commit
}

function Save-Acceptance([string]$Name, $Record) {
    Assert-BuildSource $repository $Record
    Assert-CurrentMain
    $Record | ConvertTo-Json -Depth 8 -Compress | gh variable set $Name --env release --repo $repository
}

function Wait-Workflow($Run) {
    if ($Run -cnotmatch '^[1-9][0-9]*$') { throw 'Missing workflow ID' }
    gh run watch $Run --repo $repository --compact --interval 20 --exit-status
}

Push-Location "$PSScriptRoot/.."
try {
    $commit = git rev-parse HEAD
    Assert-CurrentMain
    & ./eng/Check-Version.ps1 -Version $Version | Out-Null
    if (!(Test-Path -LiteralPath "./docs/releases/$Version.md")) { throw 'Missing version notes' }
    if (!$VerifyRunId) {
        Assert-NewReleaseTarget $repository $commit $tag
        $baseline = Get-UpgradeBaseline $repository $Version
        if (!$Promote) {
            $result = gh api "repos/$repository/actions/workflows/verify.yml/runs" -X GET -f branch=main -f event=push -f "head_sha=$commit" -F per_page=1 | ConvertFrom-Json
            $source = $result.workflow_runs[0]
            $runId = [string]$source.id
            if ($source.status -ne 'completed') {
                Wait-Workflow $runId
                $source = gh api "repos/$repository/actions/runs/$runId" | ConvertFrom-Json
            }
            $attempt = [string]$source.run_attempt
            Assert-SourceRun $source $commit $runId $attempt
            $artifact = "windows-x64-$commit-$attempt"
            Assert-Artifact $repository $runId $artifact
            $packages = Join-Path $work "ci-$runId-$attempt"
            $manifestPath = Join-Path $packages 'release-manifest.json'
            if (!(Test-Path -LiteralPath $packages)) {
                gh run download $runId --repo $repository --name $artifact --dir $packages
            }
            $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
            if ($manifest.version -cne $Version -or $manifest.sourceRunId -cne $runId -or $manifest.sourceAttempt -cne $attempt) {
                throw 'Candidate manifest does not match the requested version and CI run'
            }
            $evidence = Join-Path $work 'candidate.json'
            & ./eng/Run-WindowsLab.ps1 -Phase candidate -Lab $labRoot -Packages $packages -Manifest $manifestPath -Baseline $baseline -Tag $rc -Output $evidence -AcceptXiaomiTerms
            Save-Acceptance HF_LAB_CANDIDATE (Get-Content -LiteralPath $evidence -Raw | ConvertFrom-Json)
        }
        Assert-CurrentMain
        $request = @{ ref='main'; inputs=@{ version=$Version; rc_number=[string]$RcNumber; channel=$channel } }
        $dispatch = $request | ConvertTo-Json -Compress | gh api "repos/$repository/actions/workflows/release.yml/dispatches" -H 'X-GitHub-Api-Version: 2026-03-10' --input - | ConvertFrom-Json
        $VerifyRunId = [string]$dispatch.workflow_run_id
        Write-Host "Release workflow: $($dispatch.html_url)"
        Wait-Workflow $VerifyRunId
    }
    $verification = Get-ReleaseVerification $repository $tag $VerifyRunId $commit $work
    $build = $verification.manifest
    if ($build.version -cne $Version) { throw 'Published version mismatch' }
    Assert-BuildSource $repository $build
    if (!$Promote) {
        $latest = Get-UpgradeBaseline $repository $Version
        if ($verification.baseline.digest -cne $latest.digest -or $verification.baseline.tag_name -cne $latest.tag_name) {
            throw 'Upgrade baseline changed after publication'
        }
    }
    $release = Get-PublishedRelease $repository $build $tag
    if ($verification.releaseId -ne $release.id) { throw 'Release identity changed' }
    $manifestPath = Join-Path $work 'public-manifest.json'
    $build | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding utf8
    $metadata = Join-Path $work 'public-release.json'
    $release | ConvertTo-Json -Depth 20 | Set-Content -LiteralPath $metadata -Encoding utf8
    $downloads = Join-Path $work "downloads-$VerifyRunId-$($verification.verificationAttempt)"
    if (!(Test-Path -LiteralPath $downloads)) {
        $partial = "$downloads.partial"
        if (Test-Path -LiteralPath $partial) { throw "Archive interrupted download before resuming: $partial" }
        dotnet run --project tests/Updates -c Release -p:RestoreLockedMode=true -- --release $metadata $partial $Version
        Move-Item -LiteralPath $partial -Destination $downloads
    }
    $evidence = Join-Path $work 'published.json'
    & ./eng/Run-WindowsLab.ps1 -Phase published -Lab $labRoot -Packages $downloads -Manifest $manifestPath -Baseline $verification.baseline -Tag $tag -Output $evidence -Verification $verification -AcceptXiaomiTerms
    $record = Get-Content -LiteralPath $evidence -Raw | ConvertFrom-Json
    if (!$Promote) { Save-Acceptance HF_LAB_STABLE $record }
    Write-Host "Verified $($release.html_url). Local receipt: $evidence"
}
finally { Pop-Location }
