param([Parameter(Mandatory)][string]$AppFolder, [string]$RcNumber)

$ErrorActionPreference = 'Stop'
$folder = Get-Item -LiteralPath $AppFolder
. "$PSScriptRoot/../eng/PackageVersion.ps1"
$base = & "$PSScriptRoot/../eng/Check-Version.ps1"
$release = Get-PackageVersion $base $RcNumber
$productVersion = Get-MsiVersion $release
& "$PSScriptRoot/Check-AppVersion.ps1" -AppFolder $folder.FullName -Version $release
Get-Item -LiteralPath "$($folder.FullName)/Diagnostics/HyperFluent.Diagnostics.exe" | Out-Null
$name = "HyperFluent-$release-win-x64.msi"
$destination = Join-Path $folder.Parent.FullName $name
if (Test-Path -LiteralPath $destination) { throw "已存在 $destination" }
& "$PSScriptRoot/Check-Runtime.ps1" -AppFolder $folder.FullName
cargo build --manifest-path "$PSScriptRoot/../Cargo.toml" --lib --release --locked
if ($LASTEXITCODE -ne 0) { throw '无法生成卸载入口' }
& "$PSScriptRoot/Check-NativeDependencies.ps1" -AppFolder $folder.FullName
$license = Get-Content -LiteralPath (Join-Path $folder.FullName 'LICENSE') -Raw
$rtf = '{\rtf1\ansi{\fonttbl{\f0 Segoe UI;}}\f0\fs18 ' + ($license -replace '\r?\n', '\par ') + '}'
[IO.Directory]::CreateDirectory("$PSScriptRoot/obj") | Out-Null
[IO.File]::WriteAllText("$PSScriptRoot/obj/License.rtf", $rtf, [Text.Encoding]::ASCII)
dotnet build "$PSScriptRoot/HyperFluent.wixproj" -c Release --no-incremental -p:RestoreLockedMode=true `
    "-p:AppFolder=$($folder.FullName)" "-p:AppVersion=$release" "-p:BaseVersion=$base" "-p:MsiVersion=$productVersion" -v:minimal
if ($LASTEXITCODE -ne 0) { throw 'MSI 构建失败' }
Copy-Item -LiteralPath "$PSScriptRoot/bin/Release/$name" -Destination $destination
Get-Item -LiteralPath $destination | Select-Object FullName, Length
