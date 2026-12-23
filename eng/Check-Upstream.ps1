param(
    [Parameter(Mandatory)][string]$Installer,
    [Parameter(Mandatory)][string]$Version
)
$ErrorActionPreference = 'Stop'
$source = (Get-Item -LiteralPath $Installer).FullName
$oldSource = $env:HF_INSPECT_INSTALLER
$oldTarget = $env:HF_EXPECT_RUNTIME
Push-Location "$PSScriptRoot/.."
try {
    cargo test --release --locked --bin hyperfluent-core regression::upstream_rejects_same_count_replacements -- --exact
    if ($LASTEXITCODE -ne 0) {
        throw "同数替换回归失败：$Version"
    }
    $env:HF_INSPECT_INSTALLER = $source
    $env:HF_EXPECT_RUNTIME = $Version
    $output = cargo test --release --locked --bin hyperfluent-core regression::upstream -- --exact --ignored --nocapture | Tee-Object -Variable results
    $output | Write-Host
    if ($LASTEXITCODE -ne 0 -or !($results -match 'test result: ok\. 1 passed')) {
        throw "原包验证失败或未执行：$Version"
    }
}
finally {
    Pop-Location
    $env:HF_INSPECT_INSTALLER = $oldSource
    $env:HF_EXPECT_RUNTIME = $oldTarget
}
