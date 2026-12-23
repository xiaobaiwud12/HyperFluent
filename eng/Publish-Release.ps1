#requires -Version 7.3
param(
    [Parameter(Mandatory)][ValidateSet('candidate','stable')][string]$Channel,
    [Parameter(Mandatory)][ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')][string]$Version,
    [Parameter(Mandatory)][ValidatePattern('^[1-9][0-9]*$')][string]$RcNumber,
    [switch]$VerifyOnly
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
. "$PSScriptRoot/Acceptance.ps1"
if ($env:GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or $env:GITHUB_REF -cne 'refs/heads/main') {
    throw 'Publishing requires an explicit main dispatch'
}
if (!$env:HF_ACCEPTANCE) { throw 'Missing Windows acceptance record' }
$repository = $env:GITHUB_REPOSITORY
$record = $env:HF_ACCEPTANCE | ConvertFrom-Json
$runId = $record.sourceRunId
$attempt = $record.sourceAttempt
if ([string]$runId -cnotmatch '^[1-9][0-9]*$' -or [string]$attempt -cnotmatch '^[1-9][0-9]*$') { throw 'Invalid source run' }
$commit = $env:GITHUB_SHA
$rc = "v$Version-rc.$RcNumber"
$stable = $Channel -eq 'stable'
if ($stable -and $VerifyOnly) { throw 'Read-only recovery requires a candidate' }
$tag = if ($stable) { "v$Version" } else { $rc }
$phase = if ($stable) { 'published' } else { 'candidate' }
Assert-BuildSource $repository $record
$baseline = Get-UpgradeBaseline $repository $Version
$assets = Join-Path $env:RUNNER_TEMP 'tested'
gh run download $runId --repo $repository --name "windows-x64-$commit-$attempt" --dir $assets
$manifest = Get-Content -LiteralPath "$assets/release-manifest.json" -Raw | ConvertFrom-Json
& "$PSScriptRoot/Verify-ReleaseAssets.ps1" $assets "$assets/release-manifest.json" $Version $runId $commit $attempt
$verification = if ($stable) {
    Get-ReleaseVerification $repository $rc $record.verificationRunId $commit $env:RUNNER_TEMP
}
Assert-Acceptance $record $manifest $phase $baseline $rc $verification
if ($stable) {
    $release = Get-PublishedRelease $repository $manifest $rc
    if ($verification.releaseId -ne $release.id -or $verification.manifest.sourceRunId -cne $runId -or
        $verification.manifest.sourceAttempt -cne $attempt -or $verification.manifest.version -cne $Version -or
        $verification.manifest.createdAt -ne $manifest.createdAt -or $verification.baseline.digest -cne $baseline.digest -or
        $verification.baseline.tag_name -cne $baseline.tag_name) {
        throw 'Candidate release or build identity changed'
    }
    Assert-AssetIdentity $manifest.assets $verification.manifest.assets
    $candidate = Join-Path $env:RUNNER_TEMP 'published'
    gh release download $rc --repo $repository --dir $candidate
    & "$PSScriptRoot/Verify-ReleaseAssets.ps1" $candidate "$assets/release-manifest.json" $Version $runId $commit $attempt
    $assets = $candidate
}
if (!$VerifyOnly) {
    $notes = Get-Content "$PSScriptRoot/../docs/releases/$Version.md" -Raw
    $title = "HyperFluent $Version"
    $flags = @()
    if (!$stable) {
        $title += " RC $RcNumber"
        $flags = '--prerelease','--latest=false'
        $notes = "这是供验证的预发布版。请保留稳定版安装包。" + [Environment]::NewLine * 2 + $notes
    }
    $notes += [Environment]::NewLine + "[构建与回归](https://github.com/$repository/actions/runs/$runId) · [变更对比](https://github.com/$repository/compare/$($baseline.tag_name)...$tag)"
    $notesFile = Join-Path $env:RUNNER_TEMP 'notes.md'
    $notes | Set-Content -LiteralPath $notesFile -Encoding utf8
    $files = $manifest.assets | ForEach-Object { Join-Path $assets $_.name }
    Assert-NewReleaseTarget $repository $commit $tag
    gh release create $tag @files --repo $repository --target $commit --title $title --notes-file $notesFile @flags
}
$published = Get-PublishedRelease $repository $manifest $tag
$expectedLatest = if ($stable) { $tag } else { $baseline.tag_name }
if ((gh api "repos/$repository/releases/latest" --jq .tag_name) -cne $expectedLatest) { throw 'Unexpected latest release' }
"tag=$tag" >> $env:GITHUB_OUTPUT
"manifest=$($manifest | ConvertTo-Json -Compress -Depth 6)" >> $env:GITHUB_OUTPUT
"baseline=$($baseline | ConvertTo-Json -Compress)" >> $env:GITHUB_OUTPUT
"release_id=$($published.id)" >> $env:GITHUB_OUTPUT
