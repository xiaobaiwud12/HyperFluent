param([string]$Destination = "$PSScriptRoot\release", [string]$RcNumber)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    . "$PSScriptRoot/eng/PackageVersion.ps1"
    $base = & "$PSScriptRoot/eng/Check-Version.ps1"
    $version = Get-PackageVersion $base $RcNumber
    $output = [IO.Path]::GetFullPath((Join-Path $Destination "HyperFluent-$version-win-x64"))
    if ((Test-Path -LiteralPath $output) -or (Test-Path -LiteralPath "$output.zip") -or (Test-Path -LiteralPath "$output.msi")) {
        throw "请指定新的发布目录，已有文件保留在 $Destination"
    }
    & "$PSScriptRoot\midrop\Prepare.ps1"
    $extensionVersion = ([xml](Get-Content -LiteralPath midrop/target/source/AppxManifest.xml -Raw)).Package.Identity.Version
    if ($extensionVersion -ne "$base.0") { throw "MiDropExt $extensionVersion 与桌面 $base 版本不一致" }
    cargo build --manifest-path midrop/Cargo.toml --release --locked
    if ($LASTEXITCODE -ne 0) { throw 'MiDropExt 构建失败' }
    dotnet publish desktop/HyperFluent.Desktop.csproj -c Release -r win-x64 --self-contained true `
        "-p:DesktopRcNumber=$RcNumber" -p:WindowsAppSDKSelfContained=true -p:DebugType=None -p:RestoreLockedMode=true -o $output -v:minimal
    if ($LASTEXITCODE -ne 0) { throw '桌面应用发布失败' }
    & "$PSScriptRoot/installer/Build-Diagnostics.ps1" -AppFolder $output
    $pluginOutput = New-Item -ItemType Directory -Path "$output\Plugins\ThinkBook"
    Copy-Item -LiteralPath plugins/ThinkBook/bin/Release/net10.0-windows/HyperFluent.ThinkBook.dll,plugins/ThinkBook/plugin.json -Destination $pluginOutput
    foreach ($name in 'HyperFluent.Desktop.exe','hyperfluent-core.exe','App.xbf','MainWindow.xbf','HyperFluent.Desktop.pri','Thrift.dll',
        'Assets/HyperFluent.ico','Assets/HyperFluent.png','Assets/Clipboard.ico','Assets/Icons/Fluent-LICENSE.txt',
        'HyperFluent.Hardware.dll','Plugins/ThinkBook/HyperFluent.ThinkBook.dll','Plugins/ThinkBook/plugin.json','System.Management.dll','System.ServiceProcess.ServiceController.dll') {
        Get-Item -LiteralPath (Join-Path $output $name) | Out-Null
    }
    foreach ($icon in Get-ChildItem -LiteralPath desktop/Assets/Icons -Filter '*.svg') {
        Get-Item -LiteralPath (Join-Path $output 'Assets/Icons' $icon.Name) | Out-Null
    }
    Copy-Item -LiteralPath README.md,LICENSE,THIRD-PARTY.md -Destination $output
    $extension = New-Item -ItemType Directory -Path "$output\MiDropExt"
    Copy-Item -LiteralPath desktop/Assets/MiDrop.ico,desktop/Assets/Logo.png -Destination $extension
    Copy-Item -LiteralPath midrop/target/release/MiDropShare.exe,midrop/target/release/mipcplus_midrop.dll,midrop/target/source/AppxManifest.xml,midrop/target/source/LICENSE,midrop/target/source/midrop/NOTICE.txt -Destination $extension
    $sources = New-Item -ItemType Directory -Path "$output\MiDropExt-source\target\source"
    Copy-Item -LiteralPath midrop/target/source/src -Recurse -Destination $sources
    Copy-Item -LiteralPath midrop/target/source/exports.def,midrop/target/source/AppxManifest.xml -Destination $sources
    Copy-Item -LiteralPath midrop/build.rs,midrop/Cargo.toml,midrop/Cargo.lock,midrop/Prepare.ps1,midrop/dispatch.rs,midrop/target/source/LICENSE,midrop/README.md,rust-toolchain.toml -Destination "$output\MiDropExt-source"
    $licenses = New-Item -Path (Join-Path $output 'licenses') -ItemType Directory
    $metadata = cargo metadata --offline --locked --filter-platform x86_64-pc-windows-msvc --format-version 1 | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) { throw '无法读取 Rust 依赖许可' }
    $shellMetadata = cargo metadata --manifest-path midrop/Cargo.toml --locked --filter-platform x86_64-pc-windows-msvc --format-version 1 | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) { throw '无法读取 MiDropExt 依赖许可' }
    foreach ($package in ($metadata.packages + $shellMetadata.packages) | Where-Object source | Sort-Object id -Unique) {
        $directory = Split-Path $package.manifest_path
        foreach ($file in Get-ChildItem -LiteralPath $directory -File -Filter 'license*') {
            Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $licenses "$($package.name)-$($package.version)-$($file.Name).txt")
        }
    }
    $assets = Get-Content -LiteralPath desktop/obj/project.assets.json -Raw | ConvertFrom-Json -AsHashtable
    $nuget = $assets.packageFolders.Keys | Select-Object -First 1
    $dependencies = Get-Content -LiteralPath "$output/HyperFluent.Desktop.deps.json" -Raw | ConvertFrom-Json -AsHashtable
    foreach ($key in $dependencies.libraries.Keys) {
        $folder = $key -replace '^runtimepack\.',''
        $source = Join-Path $nuget $folder
        if (Test-Path -LiteralPath $source) {
            foreach ($file in Get-ChildItem -LiteralPath $source -File | Where-Object Name -Match 'license|notice') {
                Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $licenses "$($folder.Replace('/','-'))-$($file.Name)")
            }
        }
    }
    & "$PSScriptRoot/installer/Build.ps1" -AppFolder $output -RcNumber $RcNumber
    [IO.Compression.ZipFile]::CreateFromDirectory($output, "$output.zip", [IO.Compression.CompressionLevel]::Optimal, $true)
    Get-Item -LiteralPath "$output.zip" | Select-Object FullName, Length
}
finally {
    Pop-Location
}
