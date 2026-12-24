param(
    [Parameter(Mandatory)][string]$Zip,
    [Parameter(Mandatory, ParameterSetName='Extract')][string]$Destination,
    [Parameter(Mandatory, ParameterSetName='Installed')][switch]$Installed
)

$ErrorActionPreference = 'Stop'
$archive = Get-Item -LiteralPath $Zip
if ($archive.Name -cnotmatch '^HyperFluent-(\d+\.\d+\.\d+)-win-x64\.zip$') { throw 'ZIP 文件名不符合发行规范' }
$version = $Matches[1]
if ($Installed) {
    $root = Join-Path $env:ProgramW6432 'HyperFluent/App'
    $source = '安装目录'
}
else {
    $msi = Get-Item -LiteralPath ([IO.Path]::ChangeExtension($archive.FullName, '.msi'))
    & "$PSScriptRoot/VerifyUpgrade.ps1" -Msi $msi.FullName -Version $version
    $target = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Destination)
    if (Test-Path -LiteralPath $target) { throw "请指定未使用的管理提取目录：$target" }
    [IO.Directory]::CreateDirectory($target) | Out-Null
    $log = Join-Path $target 'extract.log'
    $arguments = '/a "{0}" /qn /norestart TARGETDIR="{1}" /L*v "{2}"' -f $msi.FullName, $target, $log
    $process = Start-Process -FilePath "$env:SystemRoot\System32\msiexec.exe" -ArgumentList $arguments -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -ne 0) { throw "MSI 管理提取失败：$($process.ExitCode)，见 $log" }
    $root = Join-Path $target 'PFiles64/HyperFluent/App'
    $source = 'MSI 管理映像'
}
$desktop = (Get-Item -LiteralPath "$root/HyperFluent.Desktop.exe").VersionInfo.FileVersion
$extension = ([xml](Get-Content -LiteralPath "$root/MiDropExt/AppxManifest.xml" -Raw)).Package.Identity.Version
if ($desktop -cne "$version.0" -or $extension -cne "$version.0") {
    throw "桌面版本 $desktop 或右键扩展 $extension 与文件名 $version 不一致"
}
$files = @{}
foreach ($file in Get-ChildItem -LiteralPath $root -File -Recurse -Force) {
    $relative = [IO.Path]::GetRelativePath($root, $file.FullName).Replace('\', '/')
    $files.Add($relative, $file)
}
$package = [IO.Compression.ZipFile]::OpenRead($archive.FullName)
try {
    $prefix = $archive.BaseName + '/'
    $count = 0
    foreach ($entry in $package.Entries) {
        if (!$entry.Name) { continue }
        if (!$entry.FullName.StartsWith($prefix, [StringComparison]::Ordinal)) { throw "ZIP 根目录错误：$($entry.FullName)" }
        $relative = $entry.FullName.Substring($prefix.Length)
        if ($relative -match '(^|/)(\.local|\.git|\.codex-attachments|Runtime|MiSmartShare|MiService|XiaomiPCManager)(/|$)|(^|/)(XiaomiPCManager.*\.exe|MiService\.exe|MiSmartShareHost\.exe)$|\.(pfx|p12|key|log|dmp|qcow2|iso|vhdx|pdb)$') {
            throw "发行包包含禁止发布的文件：$relative"
        }
        $file = $files[$relative]
        if (!$file) { throw "$source 缺少文件或 ZIP 条目重复：$relative" }
        if ($entry.Length -ne $file.Length) { throw "文件大小不一致：$relative" }
        $stream = $entry.Open()
        try {
            $bytes = [byte[]]::new($entry.Length)
            $stream.ReadExactly($bytes, 0, $bytes.Length)
            if (![Linq.Enumerable]::SequenceEqual($bytes, [IO.File]::ReadAllBytes($file.FullName))) {
                throw "文件内容不一致：$relative"
            }
        }
        finally { $stream.Dispose() }
        $files.Remove($relative)
        $count++
    }
    if ($files.Count) { throw "$source 多出文件：$($files.Keys -join '、')" }
    if (!$count) { throw '发布包为空。' }
    Write-Host "ZIP 与 $source 的 $count 个文件相对路径和内容一致：$root"
}
finally { $package.Dispose() }
