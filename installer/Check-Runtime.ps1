param([Parameter(Mandatory)][string]$AppFolder)

$ErrorActionPreference = 'Stop'
$project = [xml](Get-Content -LiteralPath "$PSScriptRoot/../desktop/HyperFluent.Desktop.csproj" -Raw)
$expected = $project.Project.PropertyGroup.BundledRuntimeVersion
$config = Get-Content -LiteralPath "$AppFolder/HyperFluent.Desktop.runtimeconfig.json" -Raw | ConvertFrom-Json
$deps = Get-Content -LiteralPath "$AppFolder/HyperFluent.Desktop.deps.json" -Raw | ConvertFrom-Json -AsHashtable
$target = $deps.targets[$deps.runtimeTarget.name]
foreach ($framework in 'Microsoft.NETCore.App','Microsoft.WindowsDesktop.App') {
    $runtime = $config.runtimeOptions.includedFrameworks | Where-Object name -ceq $framework
    $pack = $target["runtimepack.$framework.Runtime.win-x64/$expected"]
    if ($runtime.version -cne $expected -or !$pack.runtime.Count) { throw "需要自包含 $framework $expected" }
    if ($framework -eq 'Microsoft.NETCore.App' -and !$pack.native.'hostpolicy.dll') { throw '自包含清单缺少 hostpolicy.dll' }
    foreach ($files in $pack.runtime, $pack.native) {
        foreach ($name in $files.Keys) {
            $file = Get-Item -LiteralPath (Join-Path $AppFolder $name)
            if ($file.VersionInfo.FileVersionRaw.ToString() -cne $files[$name].fileVersion) {
                throw "$framework $expected 文件版本不匹配：$name"
            }
        }
    }
    # Satellite assemblies are shipped alongside the pack but absent from deps.json.
    foreach ($resource in Get-ChildItem -LiteralPath $AppFolder -Depth 1 -File -Filter '*.resources.dll') {
        $parent = $pack.runtime[$resource.Name.Replace('.resources.dll','.dll')]
        if ($parent -and $resource.VersionInfo.FileVersionRaw.ToString() -cne $parent.fileVersion) {
            throw "$framework $expected 语言资源版本不匹配：$($resource.FullName)"
        }
    }
}
Write-Host "自包含 .NET Core 与 Windows Desktop $expected 版本检查通过"
