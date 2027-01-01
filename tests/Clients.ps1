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
& {
    $records[$manager] | Add-Member NoteProperty PSChildName 'XiaomiPCManager'
    function Get-ChildItem($LiteralPath, $Filter) {
        if ($Filter) { return $package }
        $records[$manager]
    }
    function Get-Process($Name, $ErrorAction) { if ($process) { $process } }
    $process = $package = $null
    Invoke-Clients netfilter-scope exclusive
    Invoke-Clients vfs-scope exclusive
    $records[$manager].Values.HyperFluentManaged = '0'
    Invoke-Clients netfilter-scope $null
    $records[$manager].Values.HyperFluentManaged = '1'
    $records[$manager].Values.InstallPath = 'C:\Other'
    Invoke-Clients netfilter-scope $null
    Invoke-Clients vfs-scope $null
    $records[$manager].Values.InstallPath = $env:HF_MANAGED_ROOT
    $process = @{ ProcessName = 'XiaomiPcHost'; Path = 'C:\Other\XiaomiPcHost.exe' }
    Invoke-Clients netfilter-scope $null
    $process.Path = "$env:HF_MANAGED_ROOT\XiaomiPcHost.exe"
    Invoke-Clients netfilter-scope exclusive
    $package = 'netfilter2.inf_amd64_external'
    Invoke-Clients netfilter-scope $null
    $package = $null
    $official = "$env:ProgramFiles\MI\XiaomiPCManager"
    $records[$official] = $true
    Invoke-Clients netfilter-scope $null
    Invoke-Clients vfs-scope $null
    $records.Remove($official)
    'PASS netfilter2 external registration, process, package and official installation'
}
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

# Exercise only the task policy with an in-memory scheduler folder.
. ([scriptblock]::Create($source.Substring($source.IndexOf('function Get-DeviceTask'),
    $source.IndexOf("if (`$action -in 'check-device-task'") - $source.IndexOf('function Get-DeviceTask'))))
class DeviceFolder {
    [object]$Task
    [string]$Replace
    [int]$Deletes
    [object] GetTask([string]$Name) {
        if ($Name -cne 'XiaomiPCHostTask') { throw 'Wrong task' }
        if (!$this.Task) { throw [IO.FileNotFoundException]::new() }
        $current = $this.Task
        if ($this.Replace) { $this.Task = @{ Xml = $this.Replace; Path = $current.Path } }
        return $current
    }
    [void] DeleteTask([string]$Name, [int]$Flags) {
        if ($Name -cne 'XiaomiPCHostTask' -or $Flags) { throw 'Unexpected delete' }
        $this.Deletes++
        $this.Task = $null
    }
}
$folder = [DeviceFolder]::new()
$root = $env:HF_MANAGED_ROOT
$xml = @"
<Task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
<RegistrationInfo><URI>\XiaomiPCHostTask</URI></RegistrationInfo>
<Triggers><LogonTrigger><Enabled>true</Enabled></LogonTrigger></Triggers>
<Principals><Principal id="Author"><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
<Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><ExecutionTimeLimit>PT0S</ExecutionTimeLimit></Settings>
<Actions Context="Author"><Exec><Command>"$root\XiaomiPcHost.exe"</Command><Arguments>--startup</Arguments></Exec></Actions>
</Task>
"@
$folder.Task = @{ Path = '\XiaomiPCHostTask'; Xml = $xml }
Remove-DeviceTask $folder $root $false
if ($folder.Deletes) { throw 'Preflight changed task' }
Remove-DeviceTask $folder $root $true
Remove-DeviceTask $folder $root $true
if ($folder.Deletes -ne 1) { throw 'Expected one deletion even after resume' }
foreach ($foreign in 'C:\Program Files\MI\XiaomiPCManager\6.0.2.47', "$root-other") {
    $folder.Task = @{ Path = '\XiaomiPCHostTask'; Xml = $xml.Replace($root,$foreign) }
    Remove-DeviceTask $folder $root $true
}
foreach ($changed in $xml.Replace('--startup','--other'), $xml.Replace('XiaomiPcHost.exe','other.exe'),
    $xml.Replace('</Actions>','<Exec><Command>other.exe</Command></Exec></Actions>'),
    $xml.Replace('</Triggers>','<BootTrigger/></Triggers>'), $xml.Replace('PT0S','PT30M'),
    $xml.Replace('</Exec>','<WorkingDirectory>C:\Other</WorkingDirectory></Exec>'),
    $xml.Replace('LogonTrigger','BootTrigger'), $xml.Replace('HighestAvailable','LeastPrivilege'), $xml) {
    $folder.Task = @{ Path = '\XiaomiPCHostTask'; Xml = $changed }
    if ($changed -ceq $xml) { $folder.Replace = $xml.Replace('--startup','--changed') }
    try { Remove-DeviceTask $folder $root $true; throw 'Changed task accepted' }
    catch { if ($_.Exception.Message -notlike 'XiaomiPCHostTask *') { throw } }
}
if ($folder.Deletes -ne 1) { throw 'External or changed task removed' }
Write-Host 'PASS: exact device logon task, preflight, resume, external and changed definitions'
