param([Parameter(Mandatory)][string]$AppFolder)

$ErrorActionPreference = 'Stop'
$folder = New-Item -ItemType Directory -Path (Join-Path $AppFolder 'Diagnostics')
$compiler = Join-Path $env:SystemRoot 'Microsoft.NET/Framework64/v4.0.30319/csc.exe'
& $compiler /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /reference:System.IO.Compression.dll `
    "/win32manifest:$PSScriptRoot\..\desktop\app.manifest" "/out:$($folder.FullName)\HyperFluent.Diagnostics.exe" `
    "$PSScriptRoot\DiagnosticTool.cs" "$PSScriptRoot\..\desktop\DiagnosticSnapshot.cs" "$PSScriptRoot\..\desktop\DiagnosticHistory.cs"
if ($LASTEXITCODE) { throw '独立诊断工具构建失败' }
