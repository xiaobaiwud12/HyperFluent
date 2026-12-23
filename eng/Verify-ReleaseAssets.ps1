param(
    [Parameter(Mandatory)][string]$ArtifactDirectory,
    [Parameter(Mandatory)][string]$Manifest,
    [Parameter(Mandatory)][ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version,
    [Parameter(Mandatory)][ValidatePattern('^[1-9]\d*$')][string]$SourceRunId,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$SourceCommit,
    [Parameter(Mandatory)][ValidatePattern('^[1-9]\d*$')][string]$SourceAttempt
)

$ErrorActionPreference = 'Stop'
$root = (Get-Item -LiteralPath $ArtifactDirectory).FullName
$record = Get-Content -LiteralPath $Manifest -Raw | ConvertFrom-Json
. "$PSScriptRoot/Acceptance.ps1"
if ($record.schema -ne 2 -or $Version -cne $record.version -or $record.assets.Count -ne 2 -or
    $SourceRunId -cne $record.sourceRunId -or $SourceCommit -cne $record.sourceCommit -or $SourceAttempt -cne $record.sourceAttempt) {
    throw '构建清单与指定的成功 CI 运行不一致'
}
Assert-EvidenceTime $record.createdAt
$expected = @("HyperFluent-$Version-win-x64.msi", "HyperFluent-$Version-win-x64.zip")
$manifestPath = (Get-Item -LiteralPath $Manifest).FullName
$actual = @(Get-ChildItem -LiteralPath $root -Force | Where-Object FullName -ne $manifestPath | ForEach-Object Name)
if ($actual.Count -ne 2 -or (Compare-Object $expected $actual -CaseSensitive)) {
    throw "发行资产集合不匹配：$($actual -join ', ')"
}
foreach ($name in $expected) {
    $asset = @($record.assets | Where-Object name -ceq $name)
    if ($asset.Count -ne 1) { throw "清单中的资产缺失或重复：$name" }
    $asset = $asset[0]
    $path = Join-Path $root $name
    $file = Get-Item -LiteralPath $path
    if ($file.PSIsContainer -or $file.Length -le 0 -or $file.Length -ne $asset.size -or
        (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() -cne $asset.sha256) {
        throw "发行资产与构建清单不一致：$($asset.name)"
    }
}
Write-Host "发行资产验证通过：$Version / run $SourceRunId / $SourceCommit"
