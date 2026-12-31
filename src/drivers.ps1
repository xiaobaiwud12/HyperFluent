$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$action = $env:HF_PAD_ACTION
$source = $env:HF_PAD_SOURCE
$packageOnly = $env:HF_PAD_GROUP -in 'cast-drivers','camera-drivers'
if ($env:HF_PAD_GROUP -eq 'camera-drivers') {
    $owner = 'HKLM:\SOFTWARE\HyperFluent\CameraDrivers-' + $env:HF_RUNTIME_VERSION
    $folders = [ordered]@{ VirtualCamera='Camera' }
    $deviceIds = @('Xiaomi\VirtualCamera')
} elseif ($env:HF_PAD_GROUP -eq 'cast-drivers') {
    $owner = 'HKLM:\SOFTWARE\HyperFluent\CastDrivers-' + $env:HF_RUNTIME_VERSION
    $folders = [ordered]@{ VirtualDisplayDriver='Display'; VirtualAudio='Audio' }
    $deviceIds = 'Xiaomi\VirtualDisplayDriver','VirtualDisplayDriver','Xiaomi\VirtualAudio'
} elseif ($env:HF_PAD_GROUP -eq 'pad-drivers') {
    $owner = 'HKLM:\SOFTWARE\HyperFluent\PadDrivers-' + $env:HF_RUNTIME_VERSION
    $folders = [ordered]@{ XiaomiBusEnumerator='Bus'; VirtualHID='HID' }
} else { throw 'Unknown driver group.' }
$busId = 'Root\XiaomiBusEnumerator'
$hidId = 'Xiaomi\VirtualHID'
if (!$packageOnly) { $deviceIds = @($hidId) }
$pnp = Join-Path ([Environment]::SystemDirectory) 'pnputil.exe'

Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
using System.Text;
public static class PadSetup {
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool SetupGetInfPublishedName(string path, StringBuilder name, int size, out int required);
}
'@

function Get-PadPackages {
    $store = Join-Path ([Environment]::SystemDirectory) 'DriverStore\FileRepository'
    foreach ($service in $folders.Keys) {
        foreach ($directory in Get-ChildItem -LiteralPath $store -Directory -Filter "$service.inf_*") {
            $path = Join-Path $directory.FullName "$service.inf"
            $published = [Text.StringBuilder]::new(260)
            $required = 0
            if (![PadSetup]::SetupGetInfPublishedName($path, $published, $published.Capacity, [ref]$required)) {
                throw [ComponentModel.Win32Exception]::new([Runtime.InteropServices.Marshal]::GetLastWin32Error())
            }
            $name = [IO.Path]::GetFileName($published.ToString())
            if ($name -notmatch '^oem\d+\.inf$') { throw "Unexpected published INF: $name" }
            [pscustomobject]@{ Name=$name; Service=$service; Package=$directory.Name; Directory=$directory.FullName }
        }
    }
}

function Get-PadDevices {
    Get-CimInstance Win32_PnPEntity -Property DeviceID,HardwareID,Service,ConfigManagerErrorCode |
        Where-Object {
            if ($packageOnly) { $_.HardwareID | Where-Object { $_ -in $deviceIds } }
            else { $_.HardwareID -contains $busId }
        }
}

function Get-PadBinding($device) {
    (Get-PnpDeviceProperty -InstanceId $device.DeviceID -KeyName DEVPKEY_Device_DriverInfPath).Data
}

function Get-PadIdentity($package) {
    "$($package.Name)|$($package.Package)"
}

# Only packages recorded before installation may coexist with a managed group.
# Windows can reuse an oem*.inf name, so always compare the repository directory too.
function Get-PadSelection($record, $packages) {
    $prior = @($record.GetValue('PriorPackages') -split ';')
    foreach ($package in $packages) {
        $id = Get-PadIdentity $package
        if ($id -in $prior) {
            if ($record.GetValue("Reuse$($package.Service)") -eq $id) { $package }
        } elseif ($record.GetValue($package.Service) -eq $id) {
            $package
        } else {
            throw 'Driver package identity changed.'
        }
    }
}

function Get-PadState([object[]]$packages = @(Get-PadPackages), [object[]]$devices = @(Get-PadDevices)) {
    if (!(Test-Path -LiteralPath $owner)) {
        $services = foreach ($service in $folders.Keys) {
            $key = "HKLM:\SYSTEM\CurrentControlSet\Services\$service"
            if (Test-Path -LiteralPath $key) { Get-Item -LiteralPath $key }
        }
        if ($services | Where-Object { $_.GetValue('DeleteFlag') -eq 1 }) { return 'pending' }
        if (!$packageOnly) {
            $hid = @(Get-PnpDevice -PresentOnly | Where-Object { $_.HardwareID -contains $hidId })
            if (!$devices.Count -and $hid.Count) { return 'external' }
        }
        if (!$packages.Count -and !$devices.Count -and !$services) { return 'missing' }
        if (!$packageOnly) {
            # HID is created on demand. A live endpoint must not be rebound by a repair.
            if (!$devices.Count -and $packages.Count) { return 'external-no-bus' }
            if ($devices.Count -eq 1 -and $devices[0].Service -eq 'XiaomiBusEnumerator' -and
                $devices[0].ConfigManagerErrorCode -eq 0) {
                $bound = Get-PadBinding $devices[0]
                if ($bound -and $bound -in @($packages | Where-Object Service -eq 'XiaomiBusEnumerator').Name) {
                    $hidInfs = @($packages | Where-Object Service -eq 'VirtualHID').Name
                    foreach ($endpoint in $hid) {
                        if ($endpoint.Service -ne 'VirtualHID' -or $endpoint.ConfigManagerErrorCode -ne 0 -or
                            (Get-PadBinding $endpoint) -notin $hidInfs) { return 'external' }
                    }
                    if ($hid.Count) { return 'external-ready' }
                    if ($hidInfs) { return 'external-hid' }
                    return 'external-no-hid'
                }
            }
        } elseif ($env:HF_PAD_GROUP -eq 'cast-drivers' -and $packages.Count -and !$devices.Count) {
            return 'external-cast'
        } elseif ($env:HF_PAD_GROUP -eq 'camera-drivers' -and $packages.Count) {
            # A staged camera normally has no live device until collaboration starts.
            if (!$devices.Count) { return 'external-camera' }
            if ($devices.Count -eq 1 -and $devices[0].Service -eq 'VirtualCamera' -and
                $devices[0].ConfigManagerErrorCode -eq 0 -and (Get-PadBinding $devices[0]) -in $packages.Name) {
                return 'external-ready'
            }
        }
        return 'external'
    }
    $record = Get-Item -LiteralPath $owner
    $allowed = @('Managed','PriorPackages') + $folders.Keys
    if ($env:HF_PAD_GROUP -eq 'cast-drivers') { $allowed += 'ReuseVirtualDisplayDriver','ReuseVirtualAudio' }
    if (!$packageOnly) { $allowed += 'Instance','ReuseInstance','ReuseXiaomiBusEnumerator','ReuseVirtualHID' }
    if ($record.GetValue('Managed') -ne '1' -or $record.SubKeyCount -or
        ($record.GetValueNames() | Where-Object { $_ -notin $allowed })) { return 'changed' }
    try { $selected = @(Get-PadSelection $record $packages) }
    catch { return 'changed' }
    if ($packageOnly) {
        if ($env:HF_PAD_GROUP -eq 'camera-drivers' -and $devices.Count -and
            ($devices.Count -ne 1 -or $devices[0].Service -ne 'VirtualCamera' -or
             $devices[0].ConfigManagerErrorCode -ne 0 -or (Get-PadBinding $devices[0]) -notin $selected.Name)) {
            return 'binding-error'
        }
        if ($devices.Count) { return 'in-use' }
        if ($selected.Count -eq $folders.Count) { return 'installed' }
        return 'partial'
    }
    $instance = $record.GetValue('Instance')
    if ($record.GetValue('ReuseInstance')) {
        if ($instance) { return 'changed' }
        $instance = $record.GetValue('ReuseInstance')
    }
    if ($devices.Count -gt 1 -or ($devices.Count -and ($devices[0].DeviceID -ne $instance -or
        $devices[0].Service -ne 'XiaomiBusEnumerator'))) { return 'changed' }
    if ($devices.Count) {
        $bound = Get-PadBinding $devices[0]
        if (!$bound -or $bound -ne ($selected | Where-Object Service -eq 'XiaomiBusEnumerator').Name) { return 'changed' }
        if ($devices[0].ConfigManagerErrorCode -eq 0 -and $selected.Service -contains 'VirtualHID') {
            $hidInf = ($selected | Where-Object Service -eq 'VirtualHID').Name
            foreach ($endpoint in Get-PnpDevice -PresentOnly | Where-Object { $_.HardwareID -contains $hidId }) {
                if ($endpoint.Service -ne 'VirtualHID' -or $endpoint.ConfigManagerErrorCode -ne 0 -or
                    (Get-PadBinding $endpoint) -ne $hidInf) { return 'binding-error' }
            }
            return 'installed'
        }
    }
    return 'partial'
}

function Test-PadSource($package) {
    $folder = $folders[$package.Service]
    $binary = if ($package.Service -eq 'VirtualDisplayDriver') { 'dll' } else { 'sys' }
    $files = foreach ($extension in 'inf','cat',$binary) { "$($package.Service).$extension" }
    if ($package.Service -eq 'VirtualCamera') { $files += 'VirtualCameraMft0.dll' }
    foreach ($file in $files) {
        $path = "$($package.Directory)\$file"
        if (![IO.File]::Exists($path)) { return $false }
        $original = [IO.File]::ReadAllBytes("$source\Drivers\$folder\$file")
        if (![Linq.Enumerable]::SequenceEqual($original,[IO.File]::ReadAllBytes($path))) { return $false }
    }
    return $true
}

$script:restartRequired = $false
function Invoke-PadTool([string]$program, [string[]]$parameters) {
    $output = & $program @parameters
    $restartCode = if ($program -eq $pnp) { 3010 } else { 1 }
    if ($LASTEXITCODE -eq $restartCode) {
        $script:restartRequired = $true
        return
    }
    if ($LASTEXITCODE -ne 0) { throw "Driver operation failed ($LASTEXITCODE) $output" }
}

$state = Get-PadState
if ($action -eq 'status') { $state; return }
if (Get-Process -Name XiaomiPCManager,MiSmartShareHost -ErrorAction SilentlyContinue) {
    throw 'Close XiaomiPCManager and MiSmartShareHost first.'
}
if (Test-Path -Path "$env:ProgramFiles\MI\XiaomiPCManager\*\XiaomiPCManager.exe") {
    throw 'An official installation is present.'
}
if ($action -eq 'install') {
    if ($state -notin 'missing','external-no-bus','external-no-hid','external-hid','external-camera','external-cast') { throw "Existing driver state: $state" }
    foreach ($service in $folders.Keys) {
        $catalog = "$($folders[$service])\$service.cat"
        $signature = Get-AuthenticodeSignature -LiteralPath "$source\Drivers\$catalog"
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notlike 'CN=Microsoft Windows Hardware Compatibility Publisher,*') {
            throw "Invalid driver catalog: $catalog"
        }
    }
    $before = @(Get-PadPackages)
    $devices = @(Get-PadDevices)
    if ((Get-PadState $before $devices) -ne $state) { throw 'Driver state changed before installation.' }
    $prior = @($before | ForEach-Object { Get-PadIdentity $_ })
    $reuse = @{}
    foreach ($package in $before) {
        $service = $package.Service
        if ($state -in 'external-no-hid','external-hid' -and $service -eq 'XiaomiBusEnumerator') {
            if ($package.Name -ne (Get-PadBinding $devices[0])) { continue }
        } elseif (!(Test-PadSource $package)) { continue }
        if ($reuse.ContainsKey($service)) { throw "Ambiguous driver package: $service" }
        $reuse[$service] = Get-PadIdentity $package
    }
    if ($packageOnly -and $reuse.Count -eq $folders.Count) { $state; return }
    if ($state -in 'external-no-hid','external-hid' -and !$reuse.XiaomiBusEnumerator) { throw 'Bus binding changed.' }
    if ($state -eq 'external-hid' -and $reuse.VirtualHID) { $state; return }
    if (!$packageOnly -and !$devices.Count) {
        $oldBusIds = @((Get-PnpDevice | Where-Object { $_.HardwareID -contains $busId }).InstanceId)
    }
    if (!(Test-Path 'HKLM:\SOFTWARE\HyperFluent')) { New-Item -Path 'HKLM:\SOFTWARE\HyperFluent' | Out-Null }
    New-Item -Path $owner | Out-Null
    Set-ItemProperty -LiteralPath $owner -Name Managed -Value '1'
    if ($prior.Count) { Set-ItemProperty -LiteralPath $owner -Name PriorPackages -Value ($prior -join ';') }
    foreach ($service in $reuse.Keys) {
        Set-ItemProperty -LiteralPath $owner -Name "Reuse$service" -Value $reuse[$service]
    }
    if ($devices.Count) { Set-ItemProperty -LiteralPath $owner -Name ReuseInstance -Value $devices[0].DeviceID }
    $attempted = @()
    try {
        if ($packageOnly) {
            foreach ($service in $folders.Keys) {
                if ($reuse.ContainsKey($service)) { continue }
                $attempted += $service
                Invoke-PadTool $pnp @('/add-driver',"$source\Drivers\$($folders[$service])\$service.inf")
            }
        } else {
            if (!$devices.Count) {
                $attempted += 'XiaomiBusEnumerator'
                Invoke-PadTool "$source\devcon.exe" @('install',"$source\Drivers\Bus\XiaomiBusEnumerator.inf",$busId)
            }
            if (!$reuse.VirtualHID) {
                $attempted += 'VirtualHID'
                Invoke-PadTool $pnp @('/add-driver',"$source\Drivers\HID\VirtualHID.inf",'/install')
            }
        }
    } finally {
        # Capture only this operation's additions, including partial installs.
        $added = @{}
        foreach ($package in Get-PadPackages) {
            $id = Get-PadIdentity $package
            if ($id -in $prior) { continue }
            $service = $package.Service
            if ($service -notin $attempted -or $reuse.ContainsKey($service) -or $added.ContainsKey($service) -or
                !(Test-PadSource $package)) { throw "Unexpected driver package: $service" }
            $added[$service] = $id
        }
        foreach ($service in $added.Keys) {
            Set-ItemProperty -LiteralPath $owner -Name $service -Value $added[$service]
        }
        if ('XiaomiBusEnumerator' -in $attempted) {
            $bus = @(Get-PadDevices)
            if ($bus.Count -eq 1 -and $bus[0].Service -eq 'XiaomiBusEnumerator' -and $bus[0].DeviceID -notin $oldBusIds) {
                $expected = if ($reuse.XiaomiBusEnumerator) { $reuse.XiaomiBusEnumerator } else { $added.XiaomiBusEnumerator }
                if ($expected -and (Get-PadBinding $bus[0]) -eq ($expected -split '\|')[0]) {
                    Set-ItemProperty -LiteralPath $owner -Name Instance -Value $bus[0].DeviceID
                }
            }
        }
    }
    $state = Get-PadState
    if ($script:restartRequired -and $state -in 'partial','installed') { 'pending'; return }
    if ($state -ne 'installed') { throw "Driver installation incomplete: $state" }
    $state
    return
}
if ($action -ne 'remove' -or $state -notin 'installed','partial') { throw "Cannot remove driver state: $state" }
$ownership = Get-Item -LiteralPath $owner
$prior = @($ownership.GetValue('PriorPackages') -split ';')
$packages = @(Get-PadSelection $ownership @(Get-PadPackages))
$bus = @(Get-PadDevices)
$removeBus = !$packageOnly -and $bus.Count -and !$ownership.GetValue('ReuseInstance')
if ($removeBus -and ($bus.Count -ne 1 -or $bus[0].DeviceID -ne $ownership.GetValue('Instance') -or
    $bus[0].Service -ne 'XiaomiBusEnumerator' -or
    (Get-PadBinding $bus[0]) -ne ($packages | Where-Object Service -eq 'XiaomiBusEnumerator').Name)) {
    throw 'Bus identity changed.'
}
if ($packageOnly -and $bus.Count) { throw 'A matching virtual device is present.' }
if ($removeBus) {
    $children = Get-PnpDeviceProperty -InstanceId $bus[0].DeviceID -KeyName DEVPKEY_Device_Children
    foreach ($child in $children.Data) {
        $ids = Get-PnpDeviceProperty -InstanceId $child -KeyName DEVPKEY_Device_HardwareIds
        if ($ids.Data -notcontains $hidId) { throw 'The virtual bus has other devices.' }
    }
}
$busKey = 'HKLM:\SOFTWARE\HyperFluent\PadDrivers-' + $env:HF_RUNTIME_VERSION
if (Test-Path -LiteralPath $busKey) {
    $record = Get-Item -LiteralPath $busKey
    $instance = $record.GetValue('Instance')
    if ($instance -and $record.GetValue('Managed') -eq '1') {
        foreach ($device in Get-PnpDevice) {
            $hardwareId = $device.HardwareID | Where-Object { $_ -in $deviceIds } | Select-Object -First 1
            if (!$hardwareId) { continue }
            $driver = ($hardwareId -split '\\')[-1]
            if ($device.Service -ne $driver -and !($driver -eq 'VirtualDisplayDriver' -and $device.Service -eq 'WUDFRd')) { continue }
            $parent = Get-PnpDeviceProperty -InstanceId $device.InstanceId -KeyName DEVPKEY_Device_Parent
            if ($parent.Data -ne $instance) { continue }
            if ($packageOnly -and $device.Present) { throw 'A matching virtual device is present.' }
            $inf = Get-PnpDeviceProperty -InstanceId $device.InstanceId -KeyName DEVPKEY_Device_DriverInfPath
            $package = $packages | Where-Object Service -eq $driver
            if (!$package -or $inf.Data -ne $package.Name) { throw 'Virtual device driver identity changed.' }
            Invoke-PadTool $pnp @('/remove-device',$device.InstanceId)
        }
    }
}
if ($removeBus) {
    Invoke-PadTool $pnp @('/remove-device',$bus[0].DeviceID)
}
foreach ($package in Get-PadPackages) {
    $id = Get-PadIdentity $package
    if ($id -in $prior) { continue }
    if ((Get-Item -LiteralPath $owner).GetValue($package.Service) -ne $id) {
        throw 'Driver package identity changed.'
    }
    Invoke-PadTool $pnp @('/delete-driver',$package.Name)
}
if ((!$ownership.GetValue('ReuseInstance') -and (Get-PadDevices)) -or
    (Get-PadPackages | Where-Object { (Get-PadIdentity $_) -notin $prior })) { throw 'Driver removal incomplete.' }
Remove-Item -LiteralPath $owner
$state = Get-PadState
if ($script:restartRequired) { 'pending' } else { $state }
