param([Parameter(Mandatory)][string]$AppFolder, [Parameter(Mandatory)][string]$Version)

$ErrorActionPreference = 'Stop'
$numeric = $Version.Split('-')[0] + '.0'
foreach ($file in 'HyperFluent.Desktop.exe','HyperFluent.Desktop.dll') {
    $info = (Get-Item -LiteralPath (Join-Path $AppFolder $file)).VersionInfo
    if ($info.ProductVersion.Split('+')[0] -cne $Version -or $info.FileVersion -cne $numeric) {
        throw "$file 与打包版本 $Version 不一致"
    }
}
$extension = ([xml](Get-Content -LiteralPath "$AppFolder/MiDropExt/AppxManifest.xml" -Raw)).Package.Identity.Version
if ($extension -cne $numeric) { throw "右键扩展 $extension 与打包版本 $Version 不一致" }
