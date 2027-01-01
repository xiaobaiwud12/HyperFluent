#requires -Version 7.3
$ErrorActionPreference = 'Stop'
$eng = Join-Path $PSScriptRoot '../eng'
. "$eng/Acceptance.ps1"
. "$eng/PackageVersion.ps1"

function Reject([string]$Reason, [scriptblock]$Operation) {
    try { & $Operation }
    catch {
        if ($_.Exception.Message -notlike "*$Reason*") { throw }
        Write-Host "PASS blocked: $Reason"
        return
    }
    throw "Gate accepted an invalid result: $Reason"
}

$local = Get-PackageVersion '0.6.5' '2'
if ($local -cne '0.6.5-rc.2') { throw 'Missing local RC label' }
foreach ($number in '0','01','-1','1.2','100','rc.1',' 1') {
    Reject 'RcNumber' { Get-PackageVersion '0.6.5' $number }
}
$versions = '0.6.4','0.6.5-rc.1',$local,'0.6.5-rc.10','0.6.5-rc.99','0.6.5','0.6.6-rc.1','0.7.0-rc.1'
$numbers = $versions | ForEach-Object { [version](Get-MsiVersion $_) }
if (($numbers -join ' ') -cne '0.6.4 0.6.501 0.6.502 0.6.510 0.6.599 0.6.600 0.6.601 0.7.1') { throw 'MSI ordering changed' }
foreach ($invalid in '0.6.5.1','0.6.5-rc.0','0.6.5-rc.01','0.6.5-rc.100','0.6.655','256.0.0','0.256.0') {
    Reject 'version' { Get-MsiVersion $invalid }
}
Write-Host "PASS MSI order: $($numbers -join ' < ')"

# Exercise the pure time calculation without invoking the guarded guest installer.
$guestScript = Get-Command "$PSScriptRoot/windows/Guest.ps1"
$deadlineFunction = $guestScript.ScriptBlock.Ast.Find({
    param($node)
    $node -is [Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Get-EvaluationDeadline'
}, $false)
. ([scriptblock]::Create($deadlineFunction.Extent.Text))
$now = [DateTimeOffset]::FromUnixTimeSeconds(1800000000)
$eval = @{ LicenseStatus=5; GracePeriodRemaining=0; EvaluationEndDate=[datetime]::FromFileTimeUtc(0) }
$window = @{ start=1799999000; ready=1799999800; installDate=1799999500; until=1800000600 }
Reject 'Missing evidence' { Get-EvaluationDeadline $eval $null 1799999500 $now }
Reject 'install time' { Get-EvaluationDeadline $eval $window 1799998700 $now }
if ((Get-EvaluationDeadline $eval $window 1799999500 $now) -ne 1800000600) { throw 'Approved time rejected' }
$eval.EvaluationEndDate = $now.AddMinutes(2).UtcDateTime
if ((Get-EvaluationDeadline $eval $window 1799999500 $now) -ne 1800000120) { throw 'Windows expiry ignored' }
$eval.EvaluationEndDate = $now.AddMinutes(-1).UtcDateTime
$eval.LicenseStatus = 1
$eval.GracePeriodRemaining = 10
Reject 'period ended' { Get-EvaluationDeadline $eval $window 1799999500 $now }

$folder = [IO.Directory]::CreateTempSubdirectory('hf-release-')
try {
    $runtimePath = New-Item -ItemType Directory -Path "$($folder.FullName)/runtime"
    $checkRuntime = { & "$eng/../installer/Check-Runtime.ps1" $runtimePath.FullName }
    $pin = ([xml](Get-Content "$eng/../desktop/HyperFluent.Desktop.csproj" -Raw)).Project.PropertyGroup.BundledRuntimeVersion
    $config = @{ runtimeOptions=@{ includedFrameworks=@(@{name='Microsoft.NETCore.App'; version='10.0.3'}) } }
    $deps = @{ runtimeTarget=@{ name='test' }; targets=@{ test=@{
        "runtimepack.Microsoft.NETCore.App.Runtime.win-x64/$pin"=@{ runtime=@{'System.Private.CoreLib.dll'=@{}} }
    } } }
    $deps | ConvertTo-Json -Depth 6 | Set-Content "$runtimePath/HyperFluent.Desktop.deps.json"
    $config | ConvertTo-Json -Depth 4 | Set-Content "$runtimePath/HyperFluent.Desktop.runtimeconfig.json"
    Reject "Microsoft.NETCore.App $pin" $checkRuntime
    $config.runtimeOptions.includedFrameworks[0].version = $pin
    $config | ConvertTo-Json -Depth 4 | Set-Content "$runtimePath/HyperFluent.Desktop.runtimeconfig.json"
    Reject 'hostpolicy.dll' $checkRuntime
    $runtimePath.Delete($true)

    $version = '0.6.4'
    $source = 'a' * 40
    $run = '123'
    $attempt = '2'
    $tag = "v$version-rc.1"
    $baseline = [pscustomobject]@{ tag_name='v0.6.3'; digest='c' * 64 }
    $path = Join-Path $folder.FullName 'release-manifest.json'
    $rcFile = New-Item -ItemType File -Path "$($folder.FullName)/HyperFluent-$local-win-x64.msi"
    Reject '资产名称' { & "$eng/Write-BuildManifest.ps1" $folder.FullName $path $run $source $attempt }
    $rcFile.Delete()
    $msi = Join-Path $folder.FullName "HyperFluent-$version-win-x64.msi"
    $zip = Join-Path $folder.FullName "HyperFluent-$version-win-x64.zip"
    [IO.File]::WriteAllText($msi, 'first')
    [IO.File]::WriteAllText($zip, 'second')
    & "$eng/Write-BuildManifest.ps1" $folder.FullName $path $run $source $attempt | Out-Null
    $manifest = Get-Content $path -Raw | ConvertFrom-Json
    $verify = { & "$eng/Verify-ReleaseAssets.ps1" $folder.FullName $path $version $run $source $attempt }
    & $verify
    $runRecord = [pscustomobject]@{
        id=[long]$run; head_branch='main'; head_sha=$source; path='.github/workflows/verify.yml'
        status='completed'; conclusion='success'; event='push'; run_attempt=[long]$attempt
    }
    Assert-SourceRun $runRecord $source $run $attempt
    foreach ($field in 'event','path','status','conclusion','head_branch','head_sha','id','run_attempt') {
        $original = $runRecord.$field
        $runRecord.$field = 'other'
        Reject 'successful main' { Assert-SourceRun $runRecord $source $run $attempt }
        $runRecord.$field = $original
    }
    $artifact = [pscustomobject]@{
        name="windows-x64-$source-$attempt"; expired=$false; expires_at=[DateTimeOffset]::UtcNow.AddDays(1).ToString('o')
    }
    $remoteHead = $source
    $existingRef = "refs/tags/$tag"
    $releaseTags = @('v0.6.3', $tag)
    $verifyRun = [pscustomobject]@{
        id=456; head_branch='main'; head_sha=$source; path='.github/workflows/release.yml'
        event='workflow_dispatch'; run_attempt=1; status='completed'; conclusion='success'
    }
    $verifyArtifact = [pscustomobject]@{ name="verified-$tag-1"; expired=$false; expires_at=$artifact.expires_at }
    $verifyReceipt = [pscustomobject]@{
        status='passed'; tag=$tag; releaseId=77; manifest=$manifest; baseline=$baseline
        verificationRunId='456'; verificationAttempt='1'; verifiedAt=$manifest.createdAt
    }
    function gh {
        if ($args[0] -eq 'run' -and $args[1] -eq 'download') {
            $destination = $args[-1]
            if ($args[2] -eq '456' -and $destination -eq (Join-Path $folder.FullName 'verification-456-1')) {
                [IO.Directory]::CreateDirectory($destination) | Out-Null
                $verifyReceipt | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath "$destination/verification.json"
                return
            }
            if ($destination -ne (Join-Path $folder.FullName 'tested')) { throw 'Unexpected download path' }
            New-Item -ItemType Directory -Path $destination | Out-Null
            Copy-Item -LiteralPath $msi,$zip,$path -Destination $destination
            return
        }
        if ($args[0] -ne 'api') { throw "Unexpected gh operation: $args" }
        switch ($args[1]) {
            'repos/example/project/commits/main' { $remoteHead }
            "repos/example/project/git/matching-refs/tags/$tag" { @{ref=$existingRef} | ConvertTo-Json }
            'repos/example/project/releases?per_page=100' { $releaseTags }
            'repos/example/project/actions/runs/456' { $verifyRun | ConvertTo-Json }
            "repos/example/project/actions/runs/456/artifacts?name=verified-$tag-1" {
                @{artifacts=@($verifyArtifact)} | ConvertTo-Json
            }
            "repos/example/project/actions/runs/$($runRecord.id)" { $runRecord | ConvertTo-Json }
            "repos/example/project/actions/runs/$($runRecord.id)/artifacts?name=windows-x64-$source-$attempt" {
                @{artifacts=@($artifact)} | ConvertTo-Json
            }
            'repos/example/project/releases/latest' {
                if ($args[2] -eq '--jq') { 'v0.6.3' }
                else {
                    @{tag_name='v0.6.3';assets=@(@{name='HyperFluent-0.6.3-win-x64.msi';digest=('sha256:' + 'c' * 64)})} |
                        ConvertTo-Json -Depth 4
                }
            }
            "repos/example/project/releases/tags/$tag" { $mockRelease | ConvertTo-Json -Depth 4 }
            "repos/example/project/commits/$tag" { $remoteHead }
            default { throw "Unexpected gh command: $args" }
        }
    }
    $checkSource = { Assert-BuildSource 'example/project' $manifest }
    & $checkSource
    $artifact.expired = $true
    Reject 'expired workflow artifact' $checkSource
    $artifact.expired = $false
    $artifact.expires_at = [DateTimeOffset]::UtcNow.AddDays(-1).ToString('o')
    Reject 'expired workflow artifact' $checkSource
    $artifact.expires_at = [DateTimeOffset]::UtcNow.AddDays(1).ToString('o')
    $artifact.name='other'
    Reject 'expired workflow artifact' $checkSource
    $artifact.name="windows-x64-$source-$attempt"
    & $checkSource
    $checkTarget = { Assert-NewReleaseTarget 'example/project' $source $tag }
    Reject 'Existing tag' $checkTarget
    $existingRef = "refs/tags/$($tag)0"
    Reject 'Existing release without matching tag' $checkTarget
    $releaseTags = @('v0.6.3', "$($tag)0")
    $remoteHead = 'b' * 40
    Reject 'Remote main has moved' $checkTarget
    $remoteHead = $source
    & $checkTarget
    $created = $manifest.createdAt
    $manifest.createdAt = [DateTimeOffset]::UtcNow.AddDays(-31).ToUnixTimeSeconds()
    Reject 'expired or out-of-order' $checkSource
    $manifest.createdAt = $created
    & $checkSource
    $public = [pscustomobject]@{
        tag_name=$tag; draft=$false; prerelease=$true
        assets=@($manifest.assets | ForEach-Object {
            [pscustomobject]@{ name=$_.name; size=$_.size; digest="sha256:$($_.sha256)"; state='uploaded' }
        })
    }
    Assert-PublicRelease $public $manifest $tag
    $mockRelease = $public | ConvertTo-Json -Depth 4 | ConvertFrom-Json
    $mockRelease | Add-Member NoteProperty id 77
    $public.draft = $true
    Reject 'channel' { Assert-PublicRelease $public $manifest $tag }
    $public.draft = $false
    $public.prerelease = $false
    Reject 'channel' { Assert-PublicRelease $public $manifest $tag }
    $public.tag_name = "v$version"
    Assert-PublicRelease $public $manifest $public.tag_name
    $public.assets[1].digest = 'sha256:' + ('b' * 64)
    Reject 'Asset changed' { Assert-PublicRelease $public $manifest $public.tag_name }
    $public.assets[1].digest = $null
    Reject 'missing digest' { Assert-PublicRelease $public $manifest $public.tag_name }
    Reject '构建清单' { & "$eng/Verify-ReleaseAssets.ps1" $folder.FullName $path '0.6.5' $run $source $attempt }
    Reject '构建清单' { & "$eng/Verify-ReleaseAssets.ps1" $folder.FullName $path $version '124' $source $attempt }
    Reject '构建清单' { & "$eng/Verify-ReleaseAssets.ps1" $folder.FullName $path $version $run $source '3' }
    $manifest.schema = @()
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $path
    Reject '构建清单' $verify
    $manifest.schema = 2
    $manifest | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $path
    [IO.File]::WriteAllText($msi, 'wrong')
    Reject '发行资产与构建清单不一致' $verify
    [IO.File]::WriteAllText($msi, 'first')
    [IO.File]::WriteAllText($zip, 'broken')
    Reject '发行资产与构建清单不一致' $verify
    [IO.File]::WriteAllText($zip, 'second')
    $extra = Join-Path $folder.FullName 'private.log'
    [IO.File]::WriteAllText($extra, 'private')
    Reject '发行资产集合不匹配' $verify
    Remove-Item -LiteralPath $extra
    & $verify
    $checkVerification = { Get-ReleaseVerification 'example/project' $tag '456' $source $folder.FullName | Out-Null }
    & $checkVerification
    $verifyRun.conclusion = 'failure'
    Reject 'workflow did not pass' $checkVerification
    $verifyRun.conclusion = 'success'
    $verifyArtifact.expired = $true
    Reject 'expired workflow artifact' $checkVerification
    $verifyArtifact.expired = $false
    $verifyReceipt.verificationAttempt = '2'
    Reject 'verification receipt' $checkVerification
    $verifyReceipt.verificationAttempt = '1'
    $verifyReceipt.status = @()
    Reject 'verification receipt' $checkVerification
    $verifyReceipt.status = 'passed'
    $verifyReceipt.releaseId = @()
    Reject 'verification receipt' $checkVerification
    $verifyReceipt.releaseId = 77
    & $checkVerification
    $catalog = Get-Content "$PSScriptRoot/../compatibility/runtimes.json" -Raw | ConvertFrom-Json
    & {
        $build = $manifest | ConvertTo-Json -Depth 6 | ConvertFrom-Json
        $build.version = '0.6.6'
        foreach ($asset in $build.assets) { $asset.name = $asset.name.Replace($version, $build.version) }
        $prior = @{tag_name='v0.6.5'; digest=$baseline.digest}
        $hotfix = $build | ConvertTo-Json -Depth 6 | ConvertFrom-Json -AsHashtable
        $hotfix += @{
            phase='hotfix'; status='passed'; tag='v0.6.6'; completedAt=$created
            baseline=$prior.tag_name; baselineDigest=$prior.digest; upstream=$catalog.version
            manualTest=@{version='0.6.6-rc.3'; status='passed'}
        }
        $checkHotfix = { Assert-Acceptance $hotfix $build hotfix $prior 'v0.6.6' }
        & $checkHotfix
        Reject 'upgrade baseline' { Assert-Acceptance $hotfix $build published $prior 'v0.6.6-rc.1' }
        $hotfix.assets[0].size++
        Reject 'Asset changed' $checkHotfix
        $hotfix.assets[0].size--
        $hotfix.upstream = @('6.0.2.47')
        Reject 'Upstream installer checks incomplete' $checkHotfix
        $hotfix.upstream = $catalog.version
        $hotfix.manualTest.status = 'failed'
        Reject 'Hotfix manual acceptance' $checkHotfix
        $hotfix.manualTest = $null
        Reject 'Hotfix manual acceptance' $checkHotfix
    }
    $settings = @{
        installers = @{ '6.0.2.47' = 'primary.exe'; '6.0.0.39' = 'compatible.exe' }
        redist = 'VcRedist.exe'
    }
    # A private mock with only the ordinary Win11 role and its saved receipts.
    $lab = $folder.CreateSubdirectory('mock lab').FullName
    $packages = $folder.CreateSubdirectory('packages').FullName
    Copy-Item -LiteralPath $msi,$zip,$path -Destination $packages
    $settings.bases = @{ '11' = 'ordinary' }
    $settings.baselines = $lab
    $settings | ConvertTo-Json | Set-Content "$lab/inputs.json"
    Set-Content "$lab/previous.msi" 'previous'
    Set-Content "$lab/update-$run-$attempt-0.6.3.dll" 'fixture'
    $previous = @{name='previous.msi'; version='0.6.3'; tag_name='v0.6.3'; digest=(Get-FileHash "$lab/previous.msi").Hash.ToLowerInvariant()}
    Reject 'Wrong tag' { Get-LabPrefix $manifest candidate "v$version" $null }
    Reject 'Wrong tag' { Get-LabPrefix $manifest candidate 'v0.6.5-rc.1' $null }
    foreach ($phase in 'candidate','published') {
        $publication = if ($phase -eq 'published') {
            @{releaseId=77; verificationRunId='456'; verificationAttempt='1'; verifiedAt=$created}
        }
        $prefix = Get-LabPrefix $manifest $phase $tag $publication
        $cases = @(Get-LabCases $phase)
        $focused = @(Get-LabCases $phase '0.6.8')
        $expectedKeys = if ($phase -eq 'candidate') { '11-managed,11-takeover-upgrade' } else { '11-update' }
        if (($focused.key -join ',') -cne $expectedKeys -or !$focused[-1].upgrade -or
            ($phase -eq 'candidate' -and !$focused[0].startupRecovery) -or
            @(Get-LabCases $phase '0.6.9').Count -ne $cases.Count) {
            throw "Wrong 0.6.8 upgrade scope: $phase"
        }
        $maintenance = '11-reentry','11-device-vfs-cli','11-device-vfs-external'
        foreach ($key in $maintenance) {
            if (($key -cin $cases.key) -ne ($phase -eq 'candidate')) { throw "Wrong maintenance scope: $phase $key" }
        }
        $upgrades = @($cases | Where-Object upgrade | ForEach-Object key)
        $expectedUpgrades = @(
            '10-lifecycle','10-managed-upgrade','10-takeover-upgrade',
            '11-lifecycle','11-update','11-managed-upgrade','11-takeover-upgrade'
        )
        if (Compare-Object $expectedUpgrades $upgrades -CaseSensitive) {
            throw "Wrong upgrade matrix: $phase"
        }
        $guests = foreach ($test in $cases) {
            $line = "HF PASS $($test.scenario) $version $($test.build)"
            $receipt = [pscustomobject]@{
                schema=2; status='passed'; sourceCommit=$source; sourceRunId=$run; assets=$manifest.assets
                sourceAttempt=$attempt; completedAt=$created
                version=$version; scenario=$test.scenario; runtime=$test.runtime; tag=$tag; phase=$phase
                previous=if ($test.upgrade) { $baseline.digest }
                os=@{requested=$test.os; build=$test.build}
                guest=@{receipt=$line; name="$prefix-$($test.key)"; baseKey=$test.baseKey}
            }
            $recovery = $phase -eq 'candidate' -and $test.key -in '11-managed','11-takeover'
            if ($recovery) {
                Reject 'mismatched guest receipt' { Assert-GuestReceipt $test $receipt $manifest $baseline.digest $tag $publication }
                $receipt | Add-Member -NotePropertyName startupRecovery -NotePropertyValue 'false'
                Reject 'mismatched guest receipt' { Assert-GuestReceipt $test $receipt $manifest $baseline.digest $tag $publication }
                $receipt.startupRecovery = $true
            }
            Assert-GuestReceipt $test $receipt $manifest $baseline.digest $tag $publication
            if ($phase -eq 'candidate' -and $test.baseKey -eq '11') {
                $saved = $receipt.PSObject.Copy()
                if ($test.upgrade) { $saved.previous = $previous.digest }
                $directory = [IO.Directory]::CreateDirectory("$lab/$($receipt.guest.name)")
                $saved | ConvertTo-Json -Depth 6 | Set-Content "$directory/acceptance-receipt.json"
            }
            $inputs = @(Get-LabInputArguments $test $settings 'previous.msi' 'offline.dll' $baseline)
            if ($test.key -in $maintenance -and ($test.runtime -cne '6.0.2.47' -or
                ($inputs -join ' ') -cne '--installer primary.exe --tier primary --accept-xiaomi-terms')) {
                throw "Wrong maintenance inputs: $($test.key)"
            }
            if (($inputs -contains '--startup-recovery') -ne $recovery) { throw "Wrong recovery inputs: $phase $($test.key)" }
            if ($test.upgrade) {
                $expected = switch ($test.key) {
                    '11-update' { '--previous previous.msi --fixture offline.dll --redist VcRedist.exe' }
                    { $_ -in '10-managed-upgrade','10-takeover-upgrade','11-managed-upgrade','11-takeover-upgrade' } {
                        '--previous previous.msi --redist VcRedist.exe --installer primary.exe --tier primary --accept-xiaomi-terms'
                    }
                    default { '--previous previous.msi --redist VcRedist.exe' }
                }
                if (($inputs -join ' ') -cne $expected) { throw "Wrong upgrade inputs: $phase $($test.key)" }
            } elseif ($test.key -ne '10-managed' -and $inputs -contains '--redist') {
                throw "Unexpected VC runtime: $phase $($test.key)"
            }
            if ($test.key -in '10-managed','10-managed-primary') {
                $expected = if ($test.key -eq '10-managed') {
                    '--redist VcRedist.exe --installer compatible.exe --tier compatible --accept-xiaomi-terms'
                } else {
                    '--installer primary.exe --tier primary --accept-xiaomi-terms'
                }
                if ($test.scenario -cne 'managed' -or $test.os -cne '10' -or ($inputs -join ' ') -cne $expected) {
                    throw "Wrong independent deployment inputs: $($test.key)"
                }
                $receipt.runtime = if ($test.key -eq '10-managed') { '6.0.2.47' } else { '6.0.0.39' }
                Reject "mismatched guest receipt: $($test.key)" { Assert-GuestReceipt $test $receipt $manifest $baseline.digest $tag $publication }
                $receipt.runtime = $test.runtime
            }
            $expectedBase = switch ($test.key) {
                { $_ -in '10-takeover','10-coexist','10-takeover-upgrade' } { '10-oem' }
                { $_ -in '11-takeover','11-coexist','11-takeover-upgrade' } { '11-oem' }
                { $_ -in '11-device','11-device-vfs-cli','11-device-vfs-external' } { '11-device' }
                default { $test.os }
            }
            if ($test.baseKey -cne $expectedBase) { throw "Incorrect base for $($test.key)" }
            if ($test.baseKey -cne $test.os) {
                $receipt.guest.baseKey = $test.os
                Reject 'mismatched guest receipt' { Assert-GuestReceipt $test $receipt $manifest $baseline.digest $tag $publication }
                $receipt.guest.baseKey = $test.baseKey
            }
            if ($test.key -eq '11-update') {
                $receipt.schema = @()
                Reject 'mismatched guest receipt' { Assert-GuestReceipt $test $receipt $manifest $baseline.digest $tag $publication }
                $receipt.schema = 2
                foreach ($field in 'status','sourceCommit','sourceRunId','sourceAttempt','version','scenario','runtime','previous','phase','tag') {
                    $original = $receipt.$field
                    $receipt.$field='other'
                    Reject 'mismatched guest receipt' { Assert-GuestReceipt $test $receipt $manifest $baseline.digest $tag $publication }
                    $receipt.$field=$original
                }
                $receipt.completedAt=$null
                Reject 'expired or out-of-order' { Assert-GuestReceipt $test $receipt $manifest $baseline.digest $tag $publication }
                $receipt.completedAt=$created
            }
            $entry = @{key=$test.key; baseKey=$receipt.guest.baseKey; name=$receipt.guest.name; receipt=$line
                runtime=$test.runtime; previous=$receipt.previous; completedAt=$created}
            if ($recovery) { $entry.startupRecovery = $receipt.startupRecovery }
            $entry
        }
        $expectedCount = if ($phase -eq 'candidate') { 24 } else { 7 }
        if ($guests.Count -ne $expectedCount) { throw "Wrong matrix size: $phase" }
        $record = @{
            schema=2; status='passed'; sourceCommit=$source; sourceRunId=$run; version=$version
            sourceAttempt=$attempt; completedAt=$created; createdAt=$created
            phase=$phase; tag=$tag; guests=$guests; upstream=if ($phase -eq 'candidate') { $catalog.version } else { @('6.0.2.47') }
            assets=$manifest.assets; baseline=$baseline.tag_name; baselineDigest=$baseline.digest
            releaseId=$publication.releaseId; verificationRunId=$publication.verificationRunId; verificationAttempt=$publication.verificationAttempt
        } | ConvertTo-Json -Depth 6 | ConvertFrom-Json
        $check = { Assert-Acceptance $record $manifest $phase $baseline $tag $publication }
        & $check
        $record.guests[0].baseKey = $null
        Reject 'Invalid guest result' $check
        $record.guests[0].baseKey = $guests[0].baseKey
        foreach ($field in 'schema','status') {
            $original = $record.$field
            $record.$field = @()
            Reject 'upgrade baseline' $check
            $record.$field = $original
        }
        foreach ($field in 'status','sourceCommit','sourceRunId','sourceAttempt','version','phase','tag','baseline') {
            $original = $record.$field
            $record.$field = 'changed'
            Reject 'upgrade baseline' $check
            $record.$field = $original
        }
        $record.completedAt = $created - 1
        Reject 'expired or out-of-order' $check
        $record.completedAt = $created + 86400
        Reject 'expired or out-of-order' $check
        $record.completedAt = $created
        $record.guests[1].key=$record.guests[0].key
        Reject 'Invalid guest result' $check
        $record.guests[1].key=$guests[1].key
        $record.guests[0].completedAt=$created - 1
        Reject 'expired or out-of-order' $check
        $record.guests[0].completedAt=$created
        $record.assets[0].sha256='d' * 64
        Reject 'Asset changed' $check
        $record.assets=$manifest.assets
        $record.guests[0].receipt='HF PASS probe'
        Reject 'Invalid guest result' $check
        $record.guests=@($guests | Select-Object -Skip 1)
        Reject 'Windows acceptance matrix incomplete' $check
        $record.guests=$guests
        $record.baselineDigest='e' * 64
        Reject 'upgrade baseline' $check
        $record.baselineDigest=$baseline.digest
        foreach ($key in $expectedUpgrades | Where-Object { $_ -like '*-upgrade' }) {
            $deployment = $record.guests | Where-Object key -ceq $key
            if ($deployment.runtime -cne '6.0.2.47') { throw "Expected primary runtime: $key" }
            foreach ($field in 'runtime','previous','receipt') {
                $original = $deployment.$field
                $deployment.$field = 'wrong'
                Reject "Invalid guest result: $key" $check
                $deployment.$field = $original
            }
            $record.guests = @($guests | Where-Object key -cne $key)
            Reject 'Windows acceptance matrix incomplete' $check
            $record.guests = $guests
        }
        if ($phase -eq 'candidate') {
            $record.guests = @($guests | Where-Object { $_.key -notin $maintenance })
            Reject 'Windows acceptance matrix incomplete' $check
            $record.guests = $guests
            foreach ($key in $maintenance) {
                $guest = $record.guests | Where-Object key -ceq $key
                $original = $guest.receipt
                $guest.receipt = $original.Replace('HF PASS ', 'HF DIAGNOSTIC PASS ')
                Reject "Invalid guest result: $key" $check
                $guest.receipt = $original
            }
            foreach ($recoveryKey in '11-managed','11-takeover') {
                $guest = $record.guests | Where-Object key -ceq $recoveryKey
                $guest.startupRecovery = $false
                Reject "Invalid guest result: $recoveryKey" $check
                $guest.startupRecovery = $true
            }
            $primary = $record.guests | Where-Object key -ceq '10-managed-primary'
            $compatible = $record.guests | Where-Object key -ceq '10-managed'
            if ($primary.runtime -cne '6.0.2.47' -or $compatible.runtime -cne '6.0.0.39') { throw 'Win10 managed pair missing' }
            $primary.runtime = $compatible.runtime
            Reject 'Invalid guest result: 10-managed-primary' $check
            $primary.runtime = '6.0.2.47'
            $record.guests = @($guests | Where-Object key -cne '10-managed-primary')
            Reject 'Windows acceptance matrix incomplete' $check
            $record.guests = $guests
            $record.upstream=@()
            Reject 'Upstream installer checks incomplete' $check
            $record.upstream=$catalog.version
        } else {
            $record.upstream = @()
            Reject 'Upstream installer checks incomplete' $check
            $record.upstream = @('6.0.2.47')
            foreach ($field in 'releaseId','verificationRunId','verificationAttempt') {
                $record.$field = 99
                Reject 'Publication identity changed' $check
                $record.$field = @()
                Reject 'Publication identity changed' $check
                $record.$field = $publication.$field
            }
        }
        & $check
        if ($phase -eq 'candidate') { $candidateRecord = $record | ConvertTo-Json -Depth 6 -Compress }
        Write-Host "PASS $phase matrix recovered: $($guests.Count) guest results"
    }

    & {
        $checked = [Collections.Generic.List[string]]::new()
        function git { $source }
        function Check-Base {
            if ($args[1] -ne 'check' -or $args[2] -ne '11' -or $args[4] -ne 'ordinary') { throw "Unexpected guest: $args" }
            $checked.Add($args[4])
        }
        function pwsh {
            if ($args[2] -notlike '*/Check-Upstream.ps1' -or $args[4] -ne 'primary.exe') { throw "Unexpected command: $args" }
            $checked.Add($args[6])
        }
        Set-Alias -Name (Join-Path $lab 'py/Scripts/python.exe') -Value Check-Base
        $runner = "$eng/Run-WindowsLab.ps1"
        $options = @{Lab=$lab; Packages=$packages; Manifest="$packages/release-manifest.json"; Baseline=$previous; Tag=$tag; AcceptXiaomiTerms=$true}
        $preRun = { & $runner @options -Phase candidate -BaseKey '11' }
        $verified = @(& $preRun 6>&1 | Where-Object { "$_" -like 'Verified *' })
        if ($verified.Count -ne 9 -or ($checked -join ',') -cne 'ordinary,6.0.2.47') { throw 'Wrong Win11 pre-run scope' }
        if (Test-Path "$lab/candidate.json") { throw 'Pre-run wrote an acceptance summary' }
        Write-Host 'PASS candidate pre-run: 9 verified ordinary Win11 receipts'
        Reject 'only available for candidate' { & $runner @options -Phase published -BaseKey '11' }
        Reject 'No candidate cases' { & $runner @options -Phase candidate -BaseKey '11-clean' }
        Reject 'BaseKey' { & $runner @options -Phase candidate -BaseKey '' }
        try {
            & $runner @options -Phase candidate -BaseKey '11' -Output "$lab/candidate.json"
            throw 'Pre-run accepted an output path'
        } catch [Management.Automation.ParameterBindingException] {
            if ($_.FullyQualifiedErrorId -notlike 'AmbiguousParameterSet,*') { throw }
        }
        Reject 'Missing inputs.json bases.10' { & $runner @options -Phase candidate -Output "$lab/candidate.json" }
        $last = "$lab/$tag-$run-$attempt-candidate-11-update/acceptance-receipt.json"
        $wrong = Get-Content $last -Raw | ConvertFrom-Json
        $wrong.guest.baseKey = '11-oem'
        $wrong | ConvertTo-Json -Depth 6 | Set-Content $last
        Reject 'mismatched guest receipt: 11-update' $preRun
    }

    $testEnv = @{
        GITHUB_EVENT_NAME='workflow_dispatch'; GITHUB_REF='refs/heads/main'; GITHUB_REPOSITORY='example/project'
        GITHUB_ACTIONS='true'; GITHUB_WORKFLOW_REF='example/project/.github/workflows/verify.yml@refs/heads/main'
        RUNNER_TEMP=$folder.FullName; GITHUB_SHA=$source; GITHUB_OUTPUT=(Join-Path $folder.FullName 'outputs.txt')
        HF_ACCEPTANCE=$candidateRecord
    }
    $originalEnv = @{}
    try {
        foreach ($name in $testEnv.Keys) {
            $originalEnv[$name] = [Environment]::GetEnvironmentVariable($name)
            [Environment]::SetEnvironmentVariable($name, $testEnv[$name])
        }
        Reject 'RcNumber' { Get-PackageVersion '0.6.5' }
        $env:GITHUB_EVENT_NAME = 'push'
        if ((Get-PackageVersion '0.6.5') -cne '0.6.5') { throw 'Main push lost formal version' }
        $env:GITHUB_ACTIONS = ''
        Reject 'RcNumber' { Get-PackageVersion '0.6.5' }
        $env:GITHUB_EVENT_NAME = 'workflow_dispatch'
        Reject 'Direct publication' { & "$eng/Publish-Release.ps1" -Channel candidate -Version 0.6.6 -RcNumber hotfix }
        Reject 'Direct publication' { & "$eng/Publish-Release.ps1" -Channel stable -Version 0.6.7 -RcNumber hotfix }
        $recover = { & "$eng/Publish-Release.ps1" -Channel candidate -Version $version -RcNumber 1 -VerifyOnly }
        $env:HF_ACCEPTANCE = ''
        Reject 'Missing Windows acceptance' $recover
        $env:HF_ACCEPTANCE = $candidateRecord
        & $recover
        $outputs = Get-Content -LiteralPath $env:GITHUB_OUTPUT
        if ($outputs -cnotcontains "tag=$tag" -or $outputs -cnotcontains 'release_id=77') { throw 'Recovery dropped RC identity' }
        Write-Host 'PASS existing RC verified without creating a release (mock gh)'
    } finally {
        foreach ($name in $originalEnv.Keys) { [Environment]::SetEnvironmentVariable($name, $originalEnv[$name]) }
    }
}
finally { $folder.Delete($true) }
