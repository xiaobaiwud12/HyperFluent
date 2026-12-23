param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$Output,
    [Parameter(Mandatory)][ValidatePattern('^[1-9]\d*$')][string]$SourceRunId,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-f]{40}$')][string]$SourceCommit,
    [Parameter(Mandatory)][ValidatePattern('^[1-9]\d*$')][string]$SourceAttempt
)

$ErrorActionPreference = 'Stop'
$directory = (Get-Item -LiteralPath $PackageDirectory).FullName
$files = foreach ($extension in 'msi', 'zip') {
    $path = @(Get-ChildItem -LiteralPath $directory -File -Filter "HyperFluent-*-win-x64.$extension")
    if ($path.Count -ne 1) { throw "发行目录中必须恰好有一个 .$extension 资产" }
    if ($path[0].Name -cnotmatch '^HyperFluent-(\d+\.\d+\.\d+)-win-x64\.(msi|zip)$') { throw "资产名称不符合发行规范：$($path[0].Name)" }
    [ordered]@{
        name = $path[0].Name
        size = $path[0].Length
        sha256 = (Get-FileHash -LiteralPath $path[0].FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}
$versions = @($files | ForEach-Object { $_.name -replace '^HyperFluent-(\d+\.\d+\.\d+)-win-x64\.(msi|zip)$','$1' } | Select-Object -Unique)
if ($versions.Count -ne 1) { throw 'MSI 和 ZIP 的版本不一致' }
$manifest = [ordered]@{
    schema = 2
    version = $versions[0]
    sourceCommit = $SourceCommit
    sourceRunId = $SourceRunId
    sourceAttempt = $SourceAttempt
    createdAt = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    assets = @($files)
}
$target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Output)
[IO.Directory]::CreateDirectory((Split-Path -Parent $target)) | Out-Null
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $target -Encoding utf8
Get-Item -LiteralPath $target | Select-Object FullName, Length
