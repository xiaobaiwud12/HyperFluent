$ErrorActionPreference = 'Stop'
$source = Get-Content -LiteralPath "$PSScriptRoot\..\src\clients.ps1" -Raw -Encoding UTF8

class EmptyRegistry {
    static [EmptyRegistry] OpenBaseKey([string]$hive, [string]$view) { return [EmptyRegistry]::new() }
    [object] OpenSubKey([string]$path) { return $null }
    [void] Dispose() {}
}

class ClientKey {
    [hashtable]$Values = @{}
    [int]$SubKeyCount
    [int]$ValueCount
    [string] GetValue([string]$name) { return $this.Values[$name] }
}

$operation = [scriptblock]::Create($source.Replace('[Microsoft.Win32.RegistryKey]', '[EmptyRegistry]'))
$parent = 'HKLM:\SOFTWARE\Timi Personal Computing\Update\Clients'
$manager = "$parent\XiaomiPCManager"
$account = "$parent\MiService"
$records = @{ $parent = [ClientKey]::new() }
function Test-Path($LiteralPath) { $records.ContainsKey($LiteralPath) }
function Get-Item($LiteralPath) { $records[$LiteralPath] }
function New-Item($Path) { $records.Add($Path, [ClientKey]::new()) }
function New-ItemProperty($LiteralPath, $Name, $Value, $PropertyType) {
    $records[$LiteralPath].Values.Add($Name, $Value)
    $records[$LiteralPath].ValueCount++
}
function Remove-Item($LiteralPath) { $records.Remove($LiteralPath) }

function Invoke-Clients($Action, $Expected, [switch]$WithAccount) {
    $env:HF_CLIENT_ACTION = $Action
    $env:HF_ACCOUNT_VERSION = if ($WithAccount) { '4.1.1.870' } else { '' }
    $actual = & $operation
    if ($actual -ne $Expected) { throw "$Action returned '$actual', expected '$Expected'" }
}

$env:HF_MANAGED_ROOT = 'C:\Program Files\HyperFluent\Runtime\6.0.2.47'
$env:HF_RUNTIME_VERSION = '6.0.2.47'
Invoke-Clients status missing
Invoke-Clients register registered
Invoke-Clients register registered
Invoke-Clients status registered
if ($records.ContainsKey($account) -or $records[$manager].GetValue('AppId') -ne '35' -or
    $records[$manager].GetValue('InstallPath') -ne $env:HF_MANAGED_ROOT) {
    throw 'Device-only registration must publish just the manager path'
}
Invoke-Clients status missing -WithAccount
Invoke-Clients register registered -WithAccount
Invoke-Clients status registered -WithAccount
if ($records[$account].GetValue('AppId') -ne '2') { throw 'Account registration missing' }
Invoke-Clients remove missing -WithAccount
if ($records.Count -ne 1) { throw 'Managed registrations remained after removal' }

$external = [ClientKey]::new()
$records.Add($account, $external)
Invoke-Clients register registered
Invoke-Clients remove missing -WithAccount
if ($records.ContainsKey($manager) -or $records[$account] -ne $external -or $external.ValueCount) {
    throw 'Device-only setup or removal touched an external account registration'
}
$records.Add($manager, $external)
$rejected = $false
try { Invoke-Clients register registered } catch { $rejected = $_.Exception.Message.StartsWith('XiaomiPCManager ') }
if (!$rejected -or $records[$manager] -ne $external) { throw 'External manager registration was not protected' }
Write-Host 'PASS: device-only client registration, account addition, removal and external ownership'
