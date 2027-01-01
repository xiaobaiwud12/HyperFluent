$ErrorActionPreference = 'Stop'
# Exercise the actual stage ledger with synthetic inventory, without importing the guest entry point.
$source = [IO.File]::ReadAllText("$PSScriptRoot\Runtime.ps1")
$HelpersOnly = $false
. ([scriptblock]::Create([IO.File]::ReadAllText("$PSScriptRoot\StartupRecovery.ps1"))) -StartupHelpersOnly
if ($HelpersOnly) { throw 'Startup helpers suppressed deployment' }
$first = $source.IndexOf('function Get-StartupOwnershipSet')
. ([scriptblock]::Create($source.Substring($first, $source.IndexOf('function Core(') - $first)))
. ([scriptblock]::Create([IO.File]::ReadAllText("$PSScriptRoot\Inventory.ps1")))
function Require($Condition, $Message) { if (!$Condition) { throw $Message } }
function Write-Stage($Message) { $script:messages += $Message }
function Get-StartupTransferValue { return $null }
function Get-LifecycleInventory { $script:inventory }

& {
    function Get-PnpDevice {
        [pscustomobject]@{ InstanceId='private-1'; Service='BTHUSB'; HardwareID='USB\VID_0E8D&PID_7961&MI_00' }
        [pscustomobject]@{ InstanceId='private-2'; Service='BTHUSB'; HardwareID='USB\VID_0CB8&PID_C558' }
        [pscustomobject]@{ InstanceId='private-3'; Service='BTHUSB'; HardwareID='other' }
        [pscustomobject]@{ InstanceId='private-4'; Service='Other'; HardwareID='other' }
        [pscustomobject]@{ InstanceId='private-5'; Service='UnrelatedNic'; HardwareID='PCI\VEN_8086&DEV_100E' }
        [pscustomobject]@{ InstanceId='private-6'; HardwareID='ACPI\IOTD0000' }
    }
    function Get-CimInstance {
        [pscustomobject]@{ DeviceID='private-4'; InfName='oem7.inf'; DriverProviderName='MediaTek' }
        [pscustomobject]@{ DeviceID='private-1'; InfName='bth.inf'; DriverProviderName='Microsoft' }
    }
    function Get-PnpDeviceProperty($InstanceId, $KeyName) {
        if ($KeyName -contains 'DEVPKEY_Device_LowerFilters') {
            if ($InstanceId -eq 'private-1') {
                [pscustomobject]@{ KeyName='DEVPKEY_Device_LowerFilters'; Data=@('private-filter','MTKBTFilterX64') }
            }
            if ($InstanceId -eq 'private-3') {
                [pscustomobject]@{ KeyName='DEVPKEY_Device_UpperFilters'; Data=@('RtkBtFilter') }
            }
        }
        if ($InstanceId -eq 'private-4' -and $KeyName -contains 'DEVPKEY_Device_DriverInfPath') {
            [pscustomobject]@{ Data='oem7.inf' }
        }
    }
    $packages = @(@{ Driver='oem7.inf'; Inf='mtkwl6ex.inf'; Owner='external' },@{ Driver='oem8.inf'; Inf='rtkfilter.inf' })
    $kernel = @([pscustomobject]@{ Name='MTKBTFilterx64'; State='Stopped' },[pscustomobject]@{ Name='RtkBtFilter'; State='Running' })
    $rows = @(Get-InventoryBindings $packages '' '' $kernel)
    Require ($rows.Count -eq 5 -and $rows.Hardware -contains 'ACPI\IOTD0000') 'unexpected device selection'
    Require (($rows | Where-Object Hardware -eq 'MediaTek-BT').Filters -ceq 'LowerFilters=MTKBTFilterx64/Stopped') 'bound but inactive'
    Require (($rows | Where-Object Hardware -eq 'Realtek-BT').Filters -ceq 'none') 'staged package is not a binding'
    Require ($rows.Filters -contains 'UpperFilters=RtkBtFilter/Running') 'active filter on another BTHUSB'
    Require (($rows | Where-Object Inf -eq 'oem7.inf').Owner -eq 'external') 'published package mapping'
    Require (($rows | ConvertTo-Json) -notmatch 'private|UnrelatedNic|VID_|VEN_') 'unrelated or identifying data'
    Require ((Get-WirelessTarget 'PCI\VEN_14C3&DEV_0616&SUBSYS_E0D1105B') -eq 'MediaTek-WLAN') 'subsystem match'
    Require ((Get-WirelessTarget 'PCI\VEN_10EC&DEV_B852&SUBSYS_00000000') -eq 'WLAN-trigger-only') 'script only'
    Require (!(Get-WirelessTarget 'USB\VID_0CB8&PID_C549') -and !(Get-WirelessTarget 'USB\VID_0E8D&PID_7961&MI_01')) 'unsupported USB'
    'PASS wireless package, filter state, hardware selection and redaction'
}

& {
    $script:attempts = 0
    function Get-ScheduledTask {
        $script:attempts++
        if ($script:attempts -eq 1) {
            [pscustomobject]@{ TaskName = 'HyperFluentTransient'; Actions = @() }
            throw [IO.FileNotFoundException]::new()
        }
        [pscustomobject]@{ TaskName = 'HyperFluentLab'; Actions = @() }
    }
    function Get-Item { return $null }
    $rows = @(Get-InventoryTasks 'C:\HF' 'C:\OEM')
    Require ($script:attempts -eq 2 -and $rows.Count -eq 1 -and $rows[0].Name -eq 'HyperFluentLab') 'Partial task list retained'
    $script:attempts = 0
    function Get-ScheduledTask {
        $script:attempts++
        throw [IO.FileNotFoundException]::new()
    }
    try { Get-InventoryTasks 'C:\HF' 'C:\OEM'; throw 'Incomplete task inventory accepted' }
    catch [IO.FileNotFoundException] {}
    Require ($script:attempts -eq 2) 'Unexpected number of attempts'
    function Get-ScheduledTask { throw [UnauthorizedAccessException]::new() }
    try { Get-InventoryTasks 'C:\HF' 'C:\OEM'; throw 'Unexpected success' }
    catch [UnauthorizedAccessException] {}
}

$lab = Join-Path ([IO.Path]::GetTempPath()) ("hf-ledger-" + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($lab)
try {
    $serviceNames = 'MAFSvr','XiaomiService','micont_service','DistributedService','handoff_service','dist_service'
    foreach ($case in 'managed','restart','takeover') {
        $scenario = if ($case -eq 'takeover') { 'takeover' } else { 'managed' }
        $messages = @()
        $inventory = @{}
        Assert-StartupOwnership baseline
        $owner = if ($scenario -eq 'managed') { 'hf' } else { 'oem' }
        $services = @($serviceNames | ForEach-Object { @{ Name = $_; Owner = $owner } })
        $packages = @(@{ Driver = 'oem1.inf'; Inf = 'VirtualHID.inf'; Package = 'original'; Owner = $owner })
        if ($scenario -eq 'takeover') {
            $originalTask = @{ Owner = 'oem'; Kind = 'run'; Scope = 'machine'; Name = [string][char]0x5c0f + [char]0x7c73; Image = 'Launch.exe' }
            $inventory.Tasks = @($originalTask)
            $inventory.Services = $services
            $inventory.Packages = $packages
            $inventory.Accounts = @('MiService','XiaomiPCManager' | ForEach-Object {
                @{ Kind = 'client'; Name = $_; Owner = 'oem' }
            })
            Assert-StartupOwnership official-installed
        }
        Assert-StartupOwnership installed
        if ($scenario -eq 'managed') {
            $inventory.Services = $services
            $inventory.Packages = $packages
            $inventory.Ownership = @('PadDrivers','CameraDrivers','CastDrivers' | ForEach-Object {
                @{ Group = $_; State = 'present'; Owned = 1; Reused = 0 }
            })
            Assert-StartupOwnership deployed
        } else {
            $inventory.Tasks = @(@{ Owner = 'hf'; Kind = 'run'; Scope = 'user'; Name = 'HyperFluent'; Image = 'desktop.exe' })
        }
        Assert-StartupOwnership configured
        if ($scenario -eq 'managed') { $inventory.Ownership = $inventory.Ownership[0..1] }
        Assert-StartupOwnership after-startup-recovery
        $inventory.Tasks = @()
        Assert-StartupOwnership after-login-enabled
        Assert-StartupOwnership after-login-disabled
        Assert-StartupOwnership before-uninstall
        if ($scenario -eq 'managed') {
            Assert-StartupOwnership uninstall-missing-source
            $inventory = @{}
        } else {
            $inventory.Tasks = @($originalTask)
        }
        $last = if ($case -eq 'restart') { 'after-uninstall-restart' } else { 'after-uninstall' }
        try { Complete-StartupOwnership $last; throw 'Accepted incomplete ownership' }
        catch { if ($_.Exception.Message -notlike 'Failed: ownership stage sequence*') { throw } }
        Assert-StartupOwnership $last
        Complete-StartupOwnership $last
        Require ($messages[-1] -ceq "ownership verified $scenario") 'Missing verified marker'
        Remove-Item -LiteralPath (Get-StartupOwnershipLedgerPath)
    }
    $inventory = @{ Packages = @([pscustomobject]@{ Owner = 'external'; Identity = 'oem1.inf|original' }) }
    [IO.File]::WriteAllText("$lab\managed-packages.txt", 'oem1.inf|original')
    try { Assert-LifecycleHfRemoved; throw 'Accepted orphan package' }
    catch { if ($_.Exception.Message -notlike 'Failed: HF-owned lifecycle items remain: package:*') { throw } }
    'PASS lifecycle ownership, missing stage, reboot and orphan driver'
    & {
        $scenario = 'device'
        $managed = "$lab\managed"
        $package = "$managed\Plugins\netfilter2\netfilter2.sys"
        $image = "$lab\system\netfilter2.sys"
        [void][IO.Directory]::CreateDirectory((Split-Path $image))
        [void][IO.Directory]::CreateDirectory((Split-Path $package))
        function Get-ItemProperty($LiteralPath) { @{ ImagePath = '\SystemRoot\System32\drivers\netfilter2.sys' } }
        $fixture = (Get-Command Write-NetFilterEvidence).Definition.Replace(
            '$env:SystemRoot\System32\drivers\netfilter2.sys', '$lab\system\netfilter2.sys')
        $check = [scriptblock]::Create($fixture)
        & $check @{} baseline
        [IO.File]::WriteAllText($image, 'original')
        [IO.File]::WriteAllText($package, 'original')
        $devices = @{ KernelServices = @([pscustomobject]@{ Name = 'netfilter2' }) }
        & $check $devices device-before-account
        Require ($messages[-1].Contains('binding=system file=True packageMatch=True')) 'package match'
        [IO.File]::WriteAllText($image, 'different')
        & $check $devices after-uninstall-restart
        Require ($messages[-1].EndsWith('packageMatch=False')) 'changed driver'
        [IO.File]::Delete($image)
        & $check @{} after-uninstall-restart
        Require ($messages[-1].EndsWith('binding=absent file=False packageMatch=unknown')) 'driver missing'
        'PASS netfilter2 baseline, system path and package comparison'

        $scenario = 'oem-netfilter'
        $official = $managed
        $check = [scriptblock]::Create($fixture.Replace('HKLM:\SYSTEM\CurrentControlSet\Services\netfilter2', "$lab\key"))
        Require (!(& $check @{} baseline).Present) 'clean OEM control'
        [IO.File]::WriteAllText("$official\Plugins\PluginNetProtect.dll", 'plugin')
        [IO.File]::WriteAllText("$lab\key", 'registered')
        [IO.File]::WriteAllText($image, 'original')
        Require (!(& $check $devices official-installed).Active) 'file match alone cannot establish running state'
        $devices.KernelServices[0] | Add-Member NoteProperty State Running
        Require ((& $check $devices before-uninstall).Active) 'OEM plugin and matching active driver'
        [IO.File]::WriteAllText($image, 'different')
        Require (!(& $check $devices before-uninstall).Active) 'different driver cannot establish control'
        Require ((& $check @{} uninstaller-returned).Present) 'file retained'
        [IO.File]::Delete($image)
        Require ((& $check @{} after-uninstall).Present) 'registry key retained'
        [IO.File]::Delete("$lab\key")
        $remaining = @{ Packages = @([pscustomobject]@{ Inf = 'netfilter2.inf' }) }
        Require ((& $check $remaining after-uninstall-restart).Present) 'driver package retained'
        Require (!(& $check @{} after-uninstall-restart).Present) 'driver removed'
        'PASS OEM netfilter2 control observations'

        $scenario = 'device'
        $runtime = '6.0.2.47'
        $claim = "$managed\.hf-netfilter2.json"
        & $check @{} baseline
        $initial = [IO.File]::ReadAllText("$lab\netfilter2-device.json") | ConvertFrom-Json
        Require (!$initial.registered -and !$initial.key -and !$initial.file -and !$initial.packages.Count) "Unexpected device baseline: $($initial | ConvertTo-Json -Compress)"
        [IO.File]::WriteAllText($image, 'original')
        [IO.File]::WriteAllText("$lab\key", 'registered')
        [IO.File]::WriteAllText($claim, 'claim')
        & $check $devices device-before-account
        [IO.File]::Delete($claim)
        try { & $check $devices after-uninstall-restart; throw 'Accepted loaded netfilter2' }
        catch { if ($_.Exception.Message -notlike 'netfilter2 unregistered*') { throw } }
        [IO.File]::Delete("$lab\key")
        & $check @{} after-uninstall-restart
        [IO.File]::WriteAllText("$lab\key", 'registered')
        & $check $devices baseline
        & $check $devices device-before-account
        & $check $devices after-uninstall-restart
        try { & $check @{} after-uninstall; throw 'Accepted removal of external netfilter2' }
        catch { if ($_.Exception.Message -notlike 'pre-existing netfilter2*') { throw } }
        'PASS device netfilter2 removal and external preservation'
    }
} finally {
    [IO.Directory]::Delete($lab, $true)
}
