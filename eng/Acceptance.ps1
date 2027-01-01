function Get-LabCases([ValidateSet('candidate','published')][string]$Phase, [string]$Version) {
    $catalog = Get-Content "$PSScriptRoot/../compatibility/runtimes.json" -Raw | ConvertFrom-Json
    foreach ($os in '10','11') {
        $cases = if ($Phase -eq 'published') {
            if ($os -eq '10') { 'lifecycle' } else { 'lifecycle','update' }
        } else {
            'clean','interrupt','lifecycle','managed','takeover','coexist'
            if ($os -eq '10') { 'managed-primary' } else {
                'device','account','pickers','update','reentry','device-vfs-cli','device-vfs-external'
            }
        }
        $cases = @($cases) + @('managed-upgrade','takeover-upgrade')
        foreach ($case in $cases) {
            $key = "$os-$case"
            # The 0.6.8 follow-up to RC 0.6.7 only reruns the affected MSI
            # launch path and checks the public assets via the update client.
            if ($Version -ceq '0.6.8') {
                if ($Phase -eq 'candidate' -and $key -ne '11-takeover-upgrade') { continue }
                if ($Phase -eq 'published' -and $key -ne '11-update') { continue }
            }
            $scenario = if ($case -eq 'managed-primary') { 'managed' } else { $case }
            $device = $scenario -in 'device','device-vfs-cli','device-vfs-external'
            $tier = if ($key -eq '10-managed') { 'compatible' }
                elseif ($device -or $scenario -in 'managed','account','takeover','coexist','managed-upgrade','takeover-upgrade','reentry') { 'primary' }
            [pscustomobject]@{
                key = $key
                baseKey = if ($device) { "$os-device" }
                    elseif ($scenario -in 'takeover','takeover-upgrade','coexist') { "$os-oem" } else { $os }
                phase = $Phase
                os = $os
                build = if ($os -eq '10') { '19044' } else { '26100' }
                scenario = $scenario
                tier = $tier
                runtime = if ($tier) { ($catalog | Where-Object tier -eq $tier).version }
                upgrade = $scenario -in 'lifecycle','update','managed-upgrade','takeover-upgrade'
                startupRecovery = $Phase -eq 'candidate' -and $key -in '11-managed','11-takeover'
            }
        }
    }
}

function Get-LabInputArguments($Test, $Settings, $Previous, $Fixture, $Baseline) {
    if ($Test.upgrade) { '--previous', $Previous }
    if ($Test.scenario -eq 'update') { '--fixture', $Fixture }
    # The v0.6.3 MSI loads VCRUNTIME140.dll in PrepareInstall on both systems.
    if ($Test.key -in '10-managed','10-lifecycle' -or ($Test.upgrade -and $Baseline.tag_name -ceq 'v0.6.3')) {
        '--redist', $Settings.redist
    }
    if ($Test.runtime) { '--installer', $Settings.installers.($Test.runtime), '--tier', $Test.tier, '--accept-xiaomi-terms' }
    if ($Test.scenario -eq 'coexist') { '--webview', $Settings.webview }
    if ($Test.startupRecovery) { '--startup-recovery' }
}

function Assert-EvidenceTime($CreatedAt, $CompletedAt = $CreatedAt) {
    # Match the 30-day artifact retention in both workflows. The live artifact can expire sooner.
    $now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    if ($CreatedAt -isnot [long] -or $CompletedAt -isnot [long] -or
        $CreatedAt -le ($now - 30 * 86400) -or $CompletedAt -lt $CreatedAt -or $CompletedAt -gt $now) {
        throw 'Missing, expired or out-of-order acceptance timestamp'
    }
}

function Assert-AssetIdentity($Expected, $Actual) {
    if ($Expected.Count -ne 2 -or $Actual.Count -ne 2) { throw 'Expected exactly MSI and ZIP' }
    foreach ($item in $Expected) {
        $match = @($Actual | Where-Object name -ceq $item.name)
        if ($match.Count -ne 1 -or $item.size -ne $match[0].size -or $item.sha256 -cne $match[0].sha256) {
            throw "Asset changed: $($item.name)"
        }
    }
}

function Assert-SourceRun($Run, [string]$Commit, [string]$RunId, [string]$Attempt) {
    if ($Run.event -cne 'push' -or $Run.head_branch -cne 'main' -or $Run.path -cne '.github/workflows/verify.yml' -or
        $Run.head_sha -cne $Commit -or [string]$Run.id -cne $RunId -or $RunId -cnotmatch '^[1-9]\d*$' -or
        $Attempt -cnotmatch '^[1-9]\d*$' -or [string]$Run.run_attempt -cne $Attempt -or
        $Run.status -cne 'completed' -or $Run.conclusion -cne 'success') {
        throw 'Expected a successful main Windows checks run for this commit'
    }
}

function Assert-Artifact($Repository, $RunId, $Name) {
    $result = gh api "repos/$Repository/actions/runs/$RunId/artifacts?name=$Name" | ConvertFrom-Json
    $items = @($result.artifacts | Where-Object name -ceq $Name)
    if ($items.Count -ne 1 -or $items[0].expired -ne $false -or !$items[0].expires_at -or
        [DateTimeOffset]$items[0].expires_at -le [DateTimeOffset]::UtcNow) {
        throw "Missing or expired workflow artifact: $Name"
    }
}

function Assert-RemoteMain($Repository, $Commit) {
    if ((gh api "repos/$Repository/commits/main" --jq .sha) -cne $Commit) {
        throw 'Remote main has moved since the tested build'
    }
}

function Assert-NewReleaseTarget($Repository, $Commit, $Tag) {
    $refs = gh api "repos/$Repository/git/matching-refs/tags/$Tag" | ConvertFrom-Json
    if ($refs.ref -ccontains "refs/tags/$Tag") { throw "Existing tag: $Tag. Check publication before resuming verification." }
    $releases = gh api "repos/$Repository/releases?per_page=100" --paginate --jq '.[].tag_name'
    if ($releases -ccontains $Tag) { throw "Existing release without matching tag: $Tag" }
    Assert-RemoteMain $Repository $Commit
}

function Assert-BuildSource($Repository, $Manifest) {
    $run = gh api "repos/$Repository/actions/runs/$($Manifest.sourceRunId)" | ConvertFrom-Json
    Assert-SourceRun $run $Manifest.sourceCommit $Manifest.sourceRunId $Manifest.sourceAttempt
    Assert-Artifact $Repository $Manifest.sourceRunId "windows-x64-$($Manifest.sourceCommit)-$($Manifest.sourceAttempt)"
    Assert-EvidenceTime $Manifest.createdAt
}

function Assert-PublicRelease($Release, $Manifest, [string]$Tag) {
    $stable = "v$($Manifest.version)"
    $preview = $Tag -cne $stable
    if (($preview -and $Tag -cnotmatch ('^' + [regex]::Escape($stable) + '-rc\.[1-9][0-9]*$')) -or
        $Release.tag_name -cne $Tag -or $Release.draft -ne $false -or $Release.prerelease -ne $preview) {
        throw 'Release tag, channel or publication state mismatch'
    }
    $assets = foreach ($file in $Release.assets) {
        if ($file.state -cne 'uploaded' -or $file.digest -cnotmatch '^sha256:([a-f0-9]{64})$') {
            throw 'Release asset not ready or missing digest'
        }
        [pscustomobject]@{ name=$file.name; size=$file.size; sha256=$Matches[1] }
    }
    Assert-AssetIdentity $Manifest.assets $assets
}

function Get-LabPrefix($Manifest, $Phase, $Tag, $Verification) {
    $versionTag = [regex]::Escape("v$($Manifest.version)")
    if ($Tag -cnotmatch "^$versionTag-rc\.[1-9][0-9]*$" -and !($Phase -eq 'published' -and $Tag -ceq "v$($Manifest.version)")) {
        throw 'Wrong tag for acceptance phase'
    }
    $prefix = "$Tag-$($Manifest.sourceRunId)-$($Manifest.sourceAttempt)-$Phase"
    if ($Phase -eq 'published') {
        foreach ($field in 'releaseId','verificationRunId','verificationAttempt') {
            if ([string]$Verification.$field -cnotmatch '^[1-9]\d*$') { throw "Missing publication identity: $field" }
            $prefix += "-$($Verification.$field)"
        }
    }
    $prefix
}

function Assert-GuestReceipt($Test, $Receipt, $Manifest, $BaselineDigest, $Tag, $Verification) {
    $expected = "HF PASS $($Test.scenario) $($Manifest.version) $($Test.build)"
    $previous = if ($Test.upgrade) { $BaselineDigest }
    $prefix = Get-LabPrefix $Manifest $Test.phase $Tag $Verification
    # Keep expected scalars on the left. PowerShell filters arrays on the left of -ne.
    if (2 -ne $Receipt.schema -or 'passed' -cne $Receipt.status -or
        $Manifest.sourceAttempt -cne $Receipt.sourceAttempt -or "$prefix-$($Test.key)" -cne $Receipt.guest.name -or
        $Manifest.sourceCommit -cne $Receipt.sourceCommit -or $Manifest.sourceRunId -cne $Receipt.sourceRunId -or
        $Manifest.version -cne $Receipt.version -or $Test.scenario -cne $Receipt.scenario -or
        $Test.os -cne $Receipt.os.requested -or $Test.build -cne $Receipt.os.build -or $Test.baseKey -cne $Receipt.guest.baseKey -or
        $Test.runtime -cne $Receipt.runtime -or $previous -cne $Receipt.previous -or $expected -cne $Receipt.guest.receipt -or
        $Test.phase -cne $Receipt.phase -or $Tag -cne $Receipt.tag -or
        ($Test.startupRecovery -and ($Receipt.startupRecovery -isnot [bool] -or !$Receipt.startupRecovery))) {
        throw "Missing or mismatched guest receipt: $($Test.key)"
    }
    Assert-EvidenceTime $Manifest.createdAt $Receipt.completedAt
    Assert-AssetIdentity $Manifest.assets $Receipt.assets
}

function Assert-Acceptance($Record, $Manifest, [ValidateSet('candidate','published','hotfix')][string]$Phase, $Baseline, $Tag, $Verification) {
    if (2 -ne $Record.schema -or 'passed' -cne $Record.status -or $Phase -cne $Record.phase -or
        $Manifest.sourceAttempt -cne $Record.sourceAttempt -or $Manifest.createdAt -ne $Record.createdAt -or
        $Tag -cne $Record.tag -or $Manifest.sourceCommit -cne $Record.sourceCommit -or
        $Manifest.sourceRunId -cne $Record.sourceRunId -or $Manifest.version -cne $Record.version -or
        $Baseline.digest -cnotmatch '^[0-9a-f]{64}$' -or ($Manifest.version -eq '0.6.4' -and $Baseline.tag_name -cne 'v0.6.3') -or
        $Baseline.tag_name -cne $Record.baseline -or $Baseline.digest -cne $Record.baselineDigest) {
        throw 'Acceptance does not match the version, CI build, phase or upgrade baseline'
    }
    Assert-EvidenceTime $Manifest.createdAt $Record.completedAt
    if ($Phase -eq 'published') {
        if ($Verification.releaseId -ne $Record.releaseId -or $Verification.verificationRunId -cne $Record.verificationRunId -or
            $Verification.verificationAttempt -cne $Record.verificationAttempt) {
            throw 'Publication identity changed'
        }
        Assert-EvidenceTime $Manifest.createdAt $Verification.verifiedAt
    }
    Assert-AssetIdentity $Manifest.assets $Record.assets
    $catalog = Get-Content "$PSScriptRoot/../compatibility/runtimes.json" -Raw | ConvertFrom-Json
    $required = @($catalog | Where-Object { $Phase -ne 'published' -or $_.tier -eq 'primary' } | ForEach-Object version)
    if ($Record.upstream.Count -ne $required.Count -or (Compare-Object $required $Record.upstream -CaseSensitive)) {
        throw 'Upstream installer checks incomplete'
    }
    if ($Phase -eq 'hotfix') {
        if ('0.6.6' -cne $Manifest.version -or 'v0.6.6' -cne $Tag -or 'v0.6.5' -cne $Baseline.tag_name -or
            '0.6.6-rc.3' -cne $Record.manualTest.version -or 'passed' -cne $Record.manualTest.status) {
            throw 'Expected 0.6.6 Hotfix manual acceptance against v0.6.5'
        }
        return
    }
    $prefix = Get-LabPrefix $Manifest $Phase $Tag $Verification
    $matrix = @(Get-LabCases $Phase $Manifest.version)
    if ($Record.guests.Count -ne $matrix.Count) { throw 'Windows acceptance matrix incomplete' }
    foreach ($test in $matrix) {
        $guest = @($Record.guests | Where-Object key -ceq $test.key)
        $previous = if ($test.upgrade) { $Baseline.digest }
        if ($guest.Count -ne 1 -or "$prefix-$($test.key)" -cne $guest[0].name -or $test.baseKey -cne $guest[0].baseKey -or
            "HF PASS $($test.scenario) $($Manifest.version) $($test.build)" -cne $guest[0].receipt -or
            $test.runtime -cne $guest[0].runtime -or $previous -cne $guest[0].previous -or
            ($test.startupRecovery -and ($guest[0].startupRecovery -isnot [bool] -or !$guest[0].startupRecovery))) {
            throw "Invalid guest result: $($test.key)"
        }
        Assert-EvidenceTime $Manifest.createdAt $guest[0].completedAt
        if ($guest[0].completedAt -gt $Record.completedAt -or
            ($Phase -eq 'published' -and $guest[0].completedAt -lt $Verification.verifiedAt)) {
            throw "Out-of-order guest result: $($test.key)"
        }
    }
}

function Get-UpgradeBaseline([string]$Repository, [string]$Version) {
    $latest = gh api "repos/$Repository/releases/latest" | ConvertFrom-Json
    if ($latest.tag_name -cnotmatch '^v(\d+\.\d+\.\d+)$' -or [version]$Matches[1] -ge [version]$Version -or
        ($Version -eq '0.6.4' -and $latest.tag_name -cne 'v0.6.3')) {
        throw 'The candidate must be newer than the latest stable release'
    }
    $baseline = $Matches[1]
    $asset = @($latest.assets | Where-Object name -ceq "HyperFluent-$baseline-win-x64.msi")
    if ($asset.Count -ne 1 -or $asset[0].digest -cnotmatch '^sha256:([0-9a-f]{64})$') {
        throw 'Stable MSI is missing or unverifiable'
    }
    [pscustomobject]@{ tag_name=$latest.tag_name; version=$baseline; name=$asset[0].name; digest=$Matches[1] }
}

function Get-PublishedRelease($Repository, $Manifest, $Tag) {
    $release = gh api "repos/$Repository/releases/tags/$Tag" | ConvertFrom-Json
    Assert-PublicRelease $release $Manifest $Tag
    if ((gh api "repos/$Repository/commits/$Tag" --jq .sha) -cne $Manifest.sourceCommit) {
        throw 'Tag does not point to the tested commit'
    }
    $release
}

function Get-ReleaseVerification($Repository, $Tag, [ValidatePattern('^[1-9][0-9]*$')][string]$RunId, $Commit, $Directory) {
    $run = gh api "repos/$Repository/actions/runs/$RunId" | ConvertFrom-Json
    if ($run.event -cne 'workflow_dispatch' -or $run.path -cne '.github/workflows/release.yml' -or
        [string]$run.id -cne $RunId -or $run.status -cne 'completed' -or
        $run.head_branch -cne 'main' -or $run.head_sha -cne $Commit -or $run.conclusion -cne 'success') {
        throw 'Release verification workflow did not pass for this commit'
    }
    $name = "verified-$Tag-$($run.run_attempt)"
    Assert-Artifact $Repository $RunId $name
    $path = Join-Path $Directory "verification-$RunId-$($run.run_attempt)"
    gh run download $RunId --repo $Repository --name $name --dir $path
    $receipt = Get-Content "$path/verification.json" -Raw | ConvertFrom-Json
    if ($Tag -cne $receipt.tag -or 'passed' -cne $receipt.status -or $Commit -cne $receipt.manifest.sourceCommit -or
        $receipt.releaseId -isnot [long] -or $receipt.releaseId -le 0 -or
        $RunId -cne $receipt.verificationRunId -or [string]$run.run_attempt -cne $receipt.verificationAttempt) {
        throw 'Release verification receipt does not match the candidate'
    }
    Assert-EvidenceTime $receipt.manifest.createdAt $receipt.verifiedAt
    $receipt
}
