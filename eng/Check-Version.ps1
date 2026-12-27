param([string]$Version)
$ErrorActionPreference = 'Stop'
Push-Location "$PSScriptRoot/.."
try {
    $app = ([xml](Get-Content -LiteralPath desktop/HyperFluent.Desktop.csproj -Raw)).Project.PropertyGroup.VersionPrefix
    if ($app -notmatch '^\d+\.\d+\.\d+$' -or ($Version -and $app -cne $Version)) {
        throw "期望 $Version，桌面版本为 $app"
    }
    if (([xml](Get-Content desktop/app.manifest -Raw)).assembly.assemblyIdentity.version -cne "$app.0") {
        throw "desktop/app.manifest 与桌面版本 $app 不一致"
    }
    foreach ($manifest in 'Cargo.toml','midrop/Cargo.toml') {
        $metadata = cargo metadata --manifest-path $manifest --locked --no-deps --format-version 1
        if ($LASTEXITCODE -or ($metadata | ConvertFrom-Json).packages[0].version -cne $app) {
            throw "$manifest 与桌面版本 $app 不一致"
        }
    }
    $catalog = Get-Content compatibility/runtimes.json -Raw | ConvertFrom-Json
    $matrix = @(Get-Content docs/compatibility.md | Where-Object { $_ -match '^\| \d+\.' })
    if ($catalog.Count -ne $matrix.Count -or ($catalog.version | Sort-Object -Unique).Count -ne $catalog.Count -or
        @($catalog | Where-Object tier -eq 'primary').Count -ne 1) { throw '版本矩阵行数、唯一版本或主维护版本不正确' }
    foreach ($runtime in $catalog) {
        $tier = switch -CaseSensitive ($runtime.tier) {
            primary { '主维护' }
            compatible { '兼容维护' }
            experimental { '实验性' }
            default { throw "未知级别 $($runtime.tier)" }
        }
        $line = "| $($runtime.version) | $tier | $($runtime.service) | $($runtime.mainFiles) | $($runtime.models) |"
        if (!$matrix.Where({$_.StartsWith($line)}) -or $runtime.version -notmatch '^\d+(\.\d+){3}$' -or
            $runtime.service -notmatch '^\d+(\.\d+){3}$' -or $runtime.modernTm2431 -isnot [bool] -or
            $runtime.managerSha256 -cnotmatch '^[0-9A-F]{64}$' -or
            $runtime.id -cne "pcmanager-$($runtime.version)/v2" -or $runtime.download -cnotmatch '^https://cdn\.cnbj1\.fds\.api\.mi-img\.com/[^?#]+\.(exe|zip)$') {
            throw "原厂资料或公开矩阵不匹配：$line"
        }
    }
    $app
}
finally { Pop-Location }
