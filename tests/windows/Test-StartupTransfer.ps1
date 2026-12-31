$ErrorActionPreference = 'Stop'

$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$sourcePath = Join-Path $root 'desktop\StartupTransfer.cs'
$source = [IO.File]::ReadAllText($sourcePath)
$policy = [regex]::Match($source, '(?s)#region StartupTransferPolicy\r?\n(.*?)\r?\n#endregion')
if (!$policy.Success) { throw 'StartupTransferPolicy region is missing.' }

if (-not ('HyperFluent.Desktop.StartupTransferPolicy' -as [type])) {
    $testPolicy = $policy.Groups[1].Value -replace '\binternal\b', 'public'
    Add-Type -TypeDefinition ("namespace HyperFluent.Desktop {`n" + $testPolicy + "`n}") -Language CSharp
}

function Require([bool]$Condition, [string]$Message) {
    if (!$Condition) { throw "FAIL: $Message" }
}

function Assert-SourceState([string]$Expected, [string]$Source, [string]$ExpectedRoot, [string]$Name) {
    $actual = [HyperFluent.Desktop.StartupTransferPolicy]::InspectSource($Source, $ExpectedRoot).ToString()
    Require ($actual -eq $Expected) "$Name expected $Expected, got $actual"
}

$temp = Join-Path ([IO.Path]::GetTempPath()) ('hf-startup-transfer-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
try {
    $present = Join-Path $temp '6.0.2.47'
    New-Item -ItemType Directory -Path $present | Out-Null
    [IO.File]::WriteAllText((Join-Path $present 'XiaomiPCManager.exe'), 'fixture')
    Assert-SourceState 'Present' $present $present 'present source'
    Assert-SourceState 'Present' ($present + '\') $present 'trailing separator'
    Assert-SourceState 'Protected' $present (Join-Path $temp 'other') 'mismatched official root'
    Assert-SourceState 'Protected' 'relative\6.0.2.47' 'relative\6.0.2.47' 'relative source'

    $missing = Join-Path $temp '6.0.0.39'
    Assert-SourceState 'Removed' $missing $missing 'missing source directory'

    $empty = Join-Path $temp 'empty-version'
    New-Item -ItemType Directory -Path $empty | Out-Null
    Assert-SourceState 'Removed' $empty $empty 'missing client executable'

    $file = Join-Path $temp 'not-a-directory'
    [IO.File]::WriteAllText($file, 'fixture')
    Assert-SourceState 'Protected' $file $file 'source replaced by file'

    $badClient = Join-Path $temp 'bad-client'
    New-Item -ItemType Directory -Path $badClient | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $badClient 'XiaomiPCManager.exe') | Out-Null
    Assert-SourceState 'Protected' $badClient $badClient 'client replaced by directory'

    $added = Join-Path $temp 'App\HyperFluent.Desktop.exe'
    $changed = Join-Path $temp 'Other\HyperFluent.Desktop.exe'
    Require ([HyperFluent.Desktop.StartupTransferPolicy]::CanRemoveAddedTarget($added, $added.ToUpperInvariant())) 'exact added target should match case-insensitively'
    Require (![HyperFluent.Desktop.StartupTransferPolicy]::CanRemoveAddedTarget($added, $changed)) 'changed target must be preserved'
    Require (![HyperFluent.Desktop.StartupTransferPolicy]::CanRemoveAddedTarget($null, $added)) 'missing added target must be preserved'
    Require (![HyperFluent.Desktop.StartupTransferPolicy]::CanRemoveAddedTarget($added, $null)) 'missing current target must be preserved'

}
finally {
    Remove-Item -LiteralPath $temp -Recurse -Force
}

Write-Host 'PASS StartupTransfer offline policy'
