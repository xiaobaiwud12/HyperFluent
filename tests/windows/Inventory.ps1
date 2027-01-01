$script:LifecycleServiceNames = @(
    'MAFSvr',
    'XiaomiService',
    'micont_service',
    'DistributedService',
    'handoff_service',
    'dist_service',
    'MiService',
    'MiDeviceService',
    'MiPlayCastService',
    'XiaomiIoTSvc',
    'MiRemoteDeskService'
)

$script:LifecycleKernelServices = @(
    'VirtualAudio',
    'VirtualDisplayDriver',
    'VirtualHID',
    'VirtualCamera',
    'XiaomiBusEnumerator',
    'xiaomisysmon',
    'MiServiceDaemon',
    'netfilter2',
    'VirtualFileSystem2',
    'VirtualFileSystem',
    'XiaomiEcIo',
    'VirtualControlHID',
    'VHid',
    'IoTDriver',
    'mtkwlex',
    'MTKBTFilterx64',
    'rtwlane601',
    'RtkBtFilter',
    'RtkBtManServ',
    'dokan2'
)

$script:LifecycleInfNames = @(
    'XiaomiBusEnumerator.inf',
    'VirtualHID.inf',
    'VirtualDisplayDriver.inf',
    'VirtualAudio.inf',
    'VirtualCamera.inf',
    'VirtualControlHID.inf',
    'VHid.inf',
    'XiaomiEcIo.inf',
    'VirtualFileSystem.inf',
    'VirtualFileSystem2.inf',
    'netfilter2.inf',
    'IoTDriver.inf',
    'mtkwl6ex.inf',
    'mtkbtfilter.inf',
    'netrtwlane601.inf',
    'rtkfilter.inf',
    'xiaomisysmon.inf',
    'MiServiceDaemon.inf'
)

$script:LifecycleFilterNames = @('xiaomisysmon', 'netfilter2', 'VirtualFileSystem2', 'VirtualFileSystem', 'MiServiceDaemon')

function Get-InventoryCommandPath([string]$Command) {
    if ([string]::IsNullOrWhiteSpace($Command)) { return '' }
    $text = $Command.Trim()
    if ($text.StartsWith('"')) {
        $end = $text.IndexOf('"', 1)
        if ($end -gt 1) { return $text.Substring(1, $end - 1) }
        return ''
    }
    $match = [regex]::Match($text, '^(.*?\.(?:exe|sys|dll))(?=\s|$)', [Text.RegularExpressions.RegexOptions]::IgnoreCase)
    if ($match.Success) { return $match.Groups[1].Value }
    return ($text -split '\s+', 2)[0]
}

function Test-InventoryPathPrefix([string]$Path, [string]$Root) {
    $trimmedRoot = $Root.TrimEnd('\')
    return $Path.Equals($trimmedRoot, [StringComparison]::OrdinalIgnoreCase) -or
        $Path.StartsWith($trimmedRoot + '\', [StringComparison]::OrdinalIgnoreCase)
}

function Get-InventoryOwner([string]$Value, [string]$HfRoot, [string]$OfficialRoot) {
    if ([string]::IsNullOrWhiteSpace($Value)) { return 'unknown' }
    $candidates = @($Value.Trim().Trim('"'), (Get-InventoryCommandPath $Value))
    foreach ($candidate in $candidates) {
        if (!$candidate) { continue }
        if (Test-InventoryPathPrefix $candidate $HfRoot) { return 'hf' }
        if (Test-InventoryPathPrefix $candidate $OfficialRoot) { return 'oem' }
    }
    return 'external'
}

function Get-InventoryDriverOwnership([string]$RuntimeVersion) {
    $owned = @{}
    $reuse = @{}
    $records = @()
    foreach ($group in 'PadDrivers', 'CastDrivers', 'CameraDrivers') {
        $keyPath = "HKLM:\SOFTWARE\HyperFluent\$group-$RuntimeVersion"
        $key = Get-Item -LiteralPath $keyPath -ErrorAction SilentlyContinue
        $ownedCount = 0
        $reuseCount = 0
        if ($key) {
            foreach ($valueName in $key.GetValueNames()) {
                $value = [string]$key.GetValue($valueName)
                if ($valueName -eq 'PriorPackages') {
                    foreach ($identity in ($value -split ';')) {
                        if ($identity -and !$reuse.ContainsKey($identity)) {
                            $reuse[$identity] = $true
                            $reuseCount++
                        }
                    }
                    continue
                }
                if ($valueName -in 'Managed', 'Instance', 'ReuseInstance') { continue }
                if ($valueName -like 'Reuse*') {
                    if ($value -match '\|' -and !$reuse.ContainsKey($value)) {
                        $reuse[$value] = $true
                        $reuseCount++
                    }
                    continue
                }
                if ($value -match '\|') {
                    if (!$owned.ContainsKey($value)) {
                        $owned[$value] = $true
                        $ownedCount++
                    }
                }
            }
        }
        $records += [pscustomobject]@{
            Group = $group
            State = if ($key) { 'present' } else { 'missing' }
            Owned = $ownedCount
            Reused = $reuseCount
        }
    }
    return [pscustomobject]@{ Owned = $owned; Reuse = $reuse; Records = $records }
}

function Get-InventoryPackages($Ownership) {
    $rows = foreach ($item in @(Get-WindowsDriver -Online)) {
        $provider = [string]$item.ProviderName
        $original = [string]$item.OriginalFileName
        $inf = if ($original) { [IO.Path]::GetFileName($original) } else { 'unknown' }
        $package = if ($original) { [IO.Path]::GetFileName([IO.Path]::GetDirectoryName($original)) } else { 'unknown' }
        $identity = "$($item.Driver)|$package"
        $relevant = ($provider -match 'Xiaomi|Timi') -or
            ($script:LifecycleInfNames -contains $inf) -or
            $Ownership.Owned.ContainsKey($identity) -or
            $Ownership.Reuse.ContainsKey($identity)
        if (!$relevant) { continue }
        $owner = if ($Ownership.Owned.ContainsKey($identity)) { 'hf' }
            elseif ($Ownership.Reuse.ContainsKey($identity)) { 'external' }
            elseif ($provider -match 'Xiaomi|Timi') { 'oem' }
            else { 'external' }
        [pscustomobject]@{
            Driver = [string]$item.Driver
            Inf = $inf
            Package = $package
            Identity = $identity
            Version = [string]$item.Version
            Provider = $provider
            Owner = $owner
            Reuse = if ($Ownership.Reuse.ContainsKey($identity)) { 1 } else { 0 }
        }
    }
    return @($rows | Sort-Object Driver, Inf, Package)
}

function Get-InventoryServices([string]$HfRoot, [string]$OfficialRoot) {
    $all = @(Get-CimInstance Win32_Service -ErrorAction Stop | Where-Object { $_.Name -in $script:LifecycleServiceNames })
    $byName = @{}
    foreach ($service in $all) { $byName[$service.Name] = $service }
    $rows = foreach ($name in $script:LifecycleServiceNames) {
        if (!$byName.ContainsKey($name)) {
            [pscustomobject]@{
                Name = $name
                State = 'missing'
                StartMode = ''
                Delayed = 0
                Owner = 'missing'
                Image = ''
                Dependencies = ''
            }
            continue
        }
        $service = $byName[$name]
        $delayed = 0
        $key = Get-Item -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$name" -ErrorAction SilentlyContinue
        if ($key -and $key.GetValue('DelayedAutoStart') -eq 1) { $delayed = 1 }
        $path = [string]$service.PathName
        [pscustomobject]@{
            Name = $name
            State = [string]$service.State
            StartMode = [string]$service.StartMode
            Delayed = $delayed
            Owner = Get-InventoryOwner $path $HfRoot $OfficialRoot
            Image = [IO.Path]::GetFileName((Get-InventoryCommandPath $path))
            Dependencies = if ($key) { @($key.GetValue('DependOnService') | Sort-Object) -join ',' } else { 'unknown' }
        }
    }
    return @($rows | Sort-Object Name)
}

function Get-InventoryPackageOwnerMap($Packages) {
    $map = @{}
    foreach ($package in $Packages) {
        $base = [IO.Path]::GetFileNameWithoutExtension($package.Inf)
        if (!$base -or $base -eq 'unknown') { continue }
        if ($package.Owner -eq 'hf' -or !$map.ContainsKey($base)) { $map[$base] = $package.Owner }
    }
    return $map
}

function Get-InventoryKernelServices($Packages, [string]$HfRoot, [string]$OfficialRoot) {
    $packageOwners = Get-InventoryPackageOwnerMap $Packages
    $aliases = @{
        VirtualFileSystem2 = 'VirtualFileSystem'
        MTKBTFilterx64 = 'mtkbtfilter'
        mtkwlex = 'mtkwl6ex'
        rtwlane601 = 'netrtwlane601'
        RtkBtFilter = 'rtkfilter'
        RtkBtManServ = 'rtkfilter'
    }
    $rows = foreach ($driver in @(Get-CimInstance Win32_SystemDriver -ErrorAction Stop)) {
        $name = [string]$driver.Name
        $path = [string]$driver.PathName
        $owner = Get-InventoryOwner $path $HfRoot $OfficialRoot
        if ($name -notin $script:LifecycleKernelServices -and $owner -notin 'hf', 'oem') { continue }
        if ($owner -notin 'hf', 'oem') {
            $base = if ($aliases.ContainsKey($name)) { $aliases[$name] } else { $name }
            if ($packageOwners.ContainsKey($base)) { $owner = $packageOwners[$base] }
        }
        [pscustomobject]@{
            Name = $name
            State = [string]$driver.State
            StartMode = [string]$driver.StartMode
            Owner = $owner
            Image = [IO.Path]::GetFileName((Get-InventoryCommandPath $path))
        }
    }
    return @($rows | Sort-Object Name)
}

function Get-InventoryFilters($Packages, [string]$HfRoot, [string]$OfficialRoot) {
    $fltmc = Join-Path ([Environment]::SystemDirectory) 'fltmc.exe'
    $filterLines = @(& $fltmc filters)
    if ($LASTEXITCODE -ne 0) { throw "fltmc filters exit $LASTEXITCODE" }
    $instanceLines = @(& $fltmc instances)
    if ($LASTEXITCODE -ne 0) { throw "fltmc instances exit $LASTEXITCODE" }
    $packageOwners = Get-InventoryPackageOwnerMap $Packages
    $filters = @()
    foreach ($line in $filterLines) {
        $match = [regex]::Match($line, '^\s*(\S+)\s+(\d+)\s+(\d+(?:\.\d+)?)\s+(\d+)\s*$')
        if (!$match.Success) { continue }
        $name = $match.Groups[1].Value
        $key = Get-Item -LiteralPath "HKLM:\SYSTEM\CurrentControlSet\Services\$name" -ErrorAction SilentlyContinue
        $imagePath = if ($key) { [string]$key.GetValue('ImagePath') } else { '' }
        $owner = if ($imagePath) { Get-InventoryOwner $imagePath $HfRoot $OfficialRoot } else { 'unknown' }
        if ($packageOwners.ContainsKey($name) -and $owner -notin 'hf', 'oem') { $owner = $packageOwners[$name] }
        $known = $script:LifecycleFilterNames -contains $name
        if (!$known -and $owner -notin 'hf', 'oem') { continue }
        $filters += [pscustomobject]@{
            Name = $name
            Owner = $owner
            Instances = [int]$match.Groups[2].Value
            Altitude = $match.Groups[3].Value
            Frame = $match.Groups[4].Value
        }
    }
    $filterOwners = @{}
    foreach ($filter in $filters) { $filterOwners[$filter.Name] = $filter.Owner }
    $selected = @($filters | ForEach-Object { $_.Name })
    $instances = @()
    foreach ($line in $instanceLines) {
        $match = [regex]::Match($line, '^\s*(\S+)\s+(\S+)\s+(\d+(?:\.\d+)?)\s+(.+?)\s+(\d+)(?:\s+\S+)?\s*$')
        if (!$match.Success) { continue }
        $filter = $match.Groups[1].Value
        if ($filter -notin $selected) { continue }
        $instances += [pscustomobject]@{
            Filter = $filter
            Owner = $filterOwners[$filter]
            Volume = if ($match.Groups[2].Value -eq $env:SystemDrive) { 'system' } else { 'other' }
            Altitude = $match.Groups[3].Value
            Instance = if ($match.Groups[4].Value -like "$filter*") { 'named' } else { 'other' }
            Frame = if ($match.Groups[5].Success) { $match.Groups[5].Value } else { '' }
        }
    }
    return [pscustomobject]@{
        Filters = @($filters | Sort-Object Name)
        Instances = @($instances | Sort-Object Filter, Volume, Altitude, Instance, Frame)
    }
}

# Driver_Install.cmd selects PCI products. The two WLAN INFs additionally require SUBSYS.
$script:WirelessSubsystems = @{
    '0B48&DEV_7922' = '79220B48'
    '14C3&DEV_0608' = '060814C3','E0C517AA','E0D0105B'
    '14C3&DEV_0616' = '061614C3','E0C617AA','E0C717AA','E0CB105B','E0CD105B','E0CF105B','E0D1105B'
    '14C3&DEV_7902' = '55201A3B','55211A3B','790214C3','E0DD17AA'
    '14C3&DEV_7920' = '792014C3'
    '14C3&DEV_7922' = '380411AD','51411A3B','53001A3B','53011A3B','59111A3B','59131A3B','792214C3'
    '14C3&DEV_7961' = '380211AD','381217AA','46801A3B','46811A3B','46821A3B','796114C3','E0B7105B','E0BC17AA'
    '10EC&DEV_B852' = '00AB1E26','24781057','485317AA','54701A3B','54711A3B','54721A3B','54731A3B',
        '54801A3B','88E3103C','B05210EC','B15210EC','B25210EC','B81111AD','B85210EC','B88510EC',
        'B88610EC','B88710EC','C8261D3E','E111105B'
    '10EC&DEV_B85B' = '88E6103C','B88110EC'
}

function Get-WirelessTarget($Hardware) {
    $trigger = $false
    foreach ($id in $Hardware) {
        if ($id -match '^USB\\VID_(0489&PID_E0(CD|D7|D8|D9|E5|F4)|04CA&PID_3812|0E8D&PID_(0608|0616|7902|7922|7961|A608)|13D3&PID_(3564|3576|3585|3598)|35F5&PID_7922)&MI_00$') {
            return 'MediaTek-BT'
        }
        if ($id -match '^USB\\VID_0CB8&PID_C55[89]$') { return 'Realtek-BT' }
        if ($id -notmatch '^PCI\\VEN_([A-F0-9]{4}&DEV_[A-F0-9]{4})(?:&SUBSYS_([A-F0-9]{8}))?(?:&REV_[A-F0-9]+)?$') { continue }
        $pci = $Matches[1]
        if ($pci -in '0B48&DEV_7922','14C3&DEV_7961','10EC&DEV_B852') { $trigger = $true }
        if ($Matches[2] -and $Matches[2] -in $script:WirelessSubsystems[$pci]) {
            if ($pci.StartsWith('10EC',[StringComparison]::OrdinalIgnoreCase)) { return 'Realtek-WLAN' }
            return 'MediaTek-WLAN'
        }
    }
    if ($trigger) { return 'WLAN-trigger-only' }
}

function Get-InventoryBindings($Packages, [string]$HfRoot, [string]$OfficialRoot, $Kernel) {
    $present = @(Get-PnpDevice -PresentOnly -ErrorAction Stop)
    $signed = @(Get-CimInstance Win32_PnPSignedDriver -ErrorAction Stop)
    $signedByDevice = @{}
    $signedCandidates = @{}
    $packageByDriver = @{}
    foreach ($package in $Packages) {
        if ($package.Driver) { $packageByDriver[$package.Driver] = $package }
    }
    foreach ($item in $signed) {
        if (!$item.DeviceID) { continue }
        $signedByDevice[[string]$item.DeviceID] = $item
        if ($item.DriverProviderName -match 'Xiaomi|Timi' -or
            $packageByDriver.ContainsKey([string]$item.InfName) -or
            $script:LifecycleInfNames -contains [string]$item.InfName -or
            $script:LifecycleKernelServices -contains [string]$item.Service) {
            $signedCandidates[[string]$item.DeviceID] = $true
        }
    }
    $knownIds = @(
        'ACPI\IOTD0000',
        'Xiaomi\VirtualHID',
        'Xiaomi\VirtualDisplayDriver',
        'Xiaomi\VirtualAudio',
        'Xiaomi\VirtualCamera',
        'Xiaomi\VirtualControlHID',
        'Root\XiaomiBusEnumerator',
        'VirtualDisplayDriver'
    )
    $candidates = @()
    $tokens = @{}
    $filters = @{}
    foreach ($device in $present) {
        $hardware = @($device.HardwareID)
        $instance = [string]$device.InstanceId
        $wireless = Get-WirelessTarget $hardware
        $bound = @()
        if ($device.Service -eq 'BTHUSB' -or $device.Class -eq 'Bluetooth' -or $wireless -like '*-BT') {
            $properties = Get-PnpDeviceProperty -InstanceId $instance -KeyName 'DEVPKEY_Device_LowerFilters','DEVPKEY_Device_UpperFilters' -ErrorAction SilentlyContinue
            $bound = @(foreach ($property in $properties) {
                foreach ($name in 'MTKBTFilterx64','RtkBtFilter') {
                    if ($property.Data -notcontains $name) { continue }
                    $driver = $Kernel | Where-Object Name -eq $name
                    $state = if ($driver) { $driver.State } else { 'missing' }
                    "$($property.KeyName.Substring('DEVPKEY_Device_'.Length))=$name/$state"
                }
            })
        }
        $isCandidate = $wireless -or $bound.Count -or ($device.Service -in $script:LifecycleKernelServices) -or
            $signedCandidates.ContainsKey($instance) -or
            $instance -match '^(Xiaomi\\|Root\\XiaomiBusEnumerator|ACPI\\IOTD0000\\)' -or
            [bool]($hardware | Where-Object { $_ -match '^(Xiaomi\\|Root\\XiaomiBusEnumerator$|VirtualDisplayDriver$|ACPI\\IOTD0000$)' })
        if (!$isCandidate) { continue }
        $filters[$instance] = if ($bound.Count) { $bound -join ',' } else { 'none' }
        $token = $wireless
        foreach ($known in $knownIds) {
            if ($instance.Equals($known, [StringComparison]::OrdinalIgnoreCase) -or
                $instance.StartsWith($known + '\', [StringComparison]::OrdinalIgnoreCase)) {
                $token = $known
                break
            }
        }
        if (!$token) {
            $matched = @($hardware | Where-Object { $knownIds -contains $_ } | Select-Object -First 1)
            if ($matched.Count) { $token = $matched[0] }
        }
        if (!$token) { $token = "$($device.Class)/$($device.Service)" }
        $candidates += $device
        $tokens[$instance] = $token
    }
    $rows = foreach ($device in $candidates) {
        $instance = [string]$device.InstanceId
        $infProperty = Get-PnpDeviceProperty -InstanceId $instance -KeyName 'DEVPKEY_Device_DriverInfPath' -ErrorAction SilentlyContinue
        $parentProperty = Get-PnpDeviceProperty -InstanceId $instance -KeyName 'DEVPKEY_Device_Parent' -ErrorAction SilentlyContinue
        $inf = if ($infProperty -and $infProperty.Data) { [string]$infProperty.Data } else { '' }
        $parentId = if ($parentProperty -and $parentProperty.Data) { [string]$parentProperty.Data } else { '' }
        $signedRow = if ($signedByDevice.ContainsKey($instance)) { $signedByDevice[$instance] } else { $null }
        $provider = if ($signedRow) { [string]$signedRow.DriverProviderName } else { '' }
        $version = if ($signedRow) { [string]$signedRow.DriverVersion } else { '' }
        $package = if ($packageByDriver.ContainsKey($inf)) { $packageByDriver[$inf] } else { $null }
        $owner = if ($package) { $package.Owner }
            elseif ($provider -match 'Xiaomi|Timi') { 'oem' }
            else { 'unknown' }
        $parent = if ($parentId -and $tokens.ContainsKey($parentId)) { $tokens[$parentId] }
            elseif ($parentId) { 'other' }
            else { 'none' }
        [pscustomobject]@{
            Class = [string]$device.Class
            Service = [string]$device.Service
            Inf = $inf
            Version = $version
            Status = [string]$device.Status
            Problem = [string]$device.ConfigManagerErrorCode
            Owner = $owner
            Parent = $parent
            Hardware = $tokens[$instance]
            Provider = $provider
            Filters = $filters[$instance]
        }
    }
    return @($rows | Sort-Object Hardware, Service, Inf, Status, Parent)
}

function Get-InventoryTasks([string]$HfRoot, [string]$OfficialRoot) {
    $rows = @()
    try {
        $tasks = @(Get-ScheduledTask -ErrorAction Stop)
    } catch {
        # A task may disappear between enumeration and opening it at logon.
        if ($_.FullyQualifiedErrorId -notmatch '0x80070002' -and $_.Exception.HResult -ne -2147024894) { throw }
        Write-Stage "task enumeration interrupted $($_.FullyQualifiedErrorId), restarting inventory"
        $tasks = @(Get-ScheduledTask -ErrorAction Stop)
    }
    foreach ($task in $tasks) {
        $actions = @($task.Actions)
        $actionPaths = @($actions | ForEach-Object { [string]$_.Execute } | Where-Object { $_ })
        $named = $task.TaskName -match 'Xiaomi|MiSmart|MiService|MiDevice|MiPlayCast|Timi|HyperFluent'
        $matchedActions = @($actionPaths | Where-Object { $_ -match 'Xiaomi|MiSmart|MiService|MiDevice|MiPlayCast|Timi|HyperFluent' })
        if (!$named -and !$matchedActions.Count) { continue }
        $owner = if ($task.TaskName -eq 'HyperFluentLab') { 'lab' }
            elseif (@($actionPaths | ForEach-Object { Get-InventoryOwner $_ $HfRoot $OfficialRoot }) -contains 'hf') { 'hf' }
            elseif (@($actionPaths | ForEach-Object { Get-InventoryOwner $_ $HfRoot $OfficialRoot }) -contains 'oem') { 'oem' }
            elseif ($task.TaskName -match 'Xiaomi|MiSmart|MiService|MiDevice|Timi') { 'unknown' }
            else { 'external' }
        $images = @($actionPaths | ForEach-Object { [IO.Path]::GetFileName((Get-InventoryCommandPath $_)) } |
            Where-Object { $_ } | Sort-Object -Unique) -join ','
        $rows += [pscustomobject]@{
            Kind = 'task'
            Scope = 'scheduled'
            Name = [string]$task.TaskName
            State = [string]$task.State
            Owner = $owner
            Image = $images
        }
    }
    $runKeys = @(
        @{ Scope = 'user'; Path = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' },
        @{ Scope = 'machine'; Path = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run' },
        @{ Scope = 'machine32'; Path = 'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run' }
    )
    foreach ($run in $runKeys) {
        $key = Get-Item -LiteralPath $run.Path -ErrorAction SilentlyContinue
        if (!$key) { continue }
        foreach ($name in $key.GetValueNames()) {
            $value = [string]$key.GetValue($name)
            $owner = Get-InventoryOwner $value $HfRoot $OfficialRoot
            if ($name -notmatch 'HyperFluent|Xiaomi|MiSmart|MiService|MiDevice|Timi' -and $owner -notin 'hf', 'oem') { continue }
            $rows += [pscustomobject]@{
                Kind = 'run'
                Scope = $run.Scope
                Name = $name
                State = 'present'
                Owner = $owner
                Image = [IO.Path]::GetFileName((Get-InventoryCommandPath $value))
            }
        }
    }
    return @($rows | Sort-Object Kind, Scope, Name)
}

function Get-InventoryAccounts([string]$AccountSentinel, [string]$HfRoot, [string]$OfficialRoot) {
    $rows = @()
    $bytes = 0
    $sentinelState = 'missing'
    if (Test-Path -LiteralPath $AccountSentinel -PathType Leaf) {
        $item = Get-Item -LiteralPath $AccountSentinel
        $bytes = $item.Length
        if ($bytes -le 1024 -and (Get-Content -LiteralPath $AccountSentinel -Raw) -ceq 'preserve') {
            $sentinelState = 'preserved'
        } else {
            $sentinelState = 'changed'
        }
    }
    $rows += [pscustomobject]@{
        Kind = 'accountFile'
        Name = 'clipboard_sentinel'
        State = $sentinelState
        Owner = 'external'
        AppId = ''
        Managed = 0
        Version = ''
        Detail = "bytes=$bytes"
    }
    $shared = Test-Path -LiteralPath "$env:ProgramData\MI\MiAccount" -PathType Container
    $rows += [pscustomobject]@{
        Kind = 'sharedAccount'
        Name = 'MiAccount'
        State = if ($shared) { 'present' } else { 'missing' }
        Owner = 'external'
        AppId = ''
        Managed = 0
        Version = ''
        Detail = ''
    }
    $clientsRoot = 'HKLM:\SOFTWARE\Timi Personal Computing\Update\Clients'
    foreach ($client in 'MiService', 'XiaomiPCManager') {
        $key = Get-Item -LiteralPath "$clientsRoot\$client" -ErrorAction SilentlyContinue
        if (!$key) {
            $rows += [pscustomobject]@{
                Kind = 'client'
                Name = $client
                State = 'missing'
                Owner = 'missing'
                AppId = ''
                Managed = 0
                Version = ''
                Detail = ''
            }
            continue
        }
        $installPath = [string]$key.GetValue('InstallPath')
        $managed = [string]$key.GetValue('HyperFluentManaged')
        $pathOwner = Get-InventoryOwner $installPath $HfRoot $OfficialRoot
        if ($client -eq 'MiService' -and $installPath -and $pathOwner -eq 'external' -and
            $key.GetValue('AppId') -eq '2' -and $managed -ne '1') {
            $scm = Get-CimInstance Win32_Service -Filter "Name='MiService'" -ErrorAction Stop
            if ($scm -and (Get-InventoryCommandPath $scm.PathName) -eq (Join-Path $installPath 'MiService.exe')) {
                $pathOwner = 'oem'
            }
        }
        $owner = if ($managed -eq '1' -or $pathOwner -eq 'hf') { 'hf' }
            elseif ($managed -ne '1' -and $pathOwner -eq 'oem') { 'oem' }
            else { 'external' }
        $rows += [pscustomobject]@{
            Kind = 'client'
            Name = $client
            State = 'present'
            Owner = $owner
            AppId = [string]$key.GetValue('AppId')
            Managed = if ($managed -eq '1') { 1 } else { 0 }
            Version = [string]$key.GetValue('Version')
            Detail = "path=$pathOwner"
        }
    }
    return @($rows | Sort-Object Kind, Name)
}

function Get-LifecycleInventory {
    [CmdletBinding()]
    param(
        [string]$Scenario,
        [string]$RuntimeVersion,
        [string]$HfRoot,
        [string]$OfficialRoot,
        [int]$Build,
        [string]$AccountSentinel
    )
    if (!$HfRoot) { $HfRoot = "$env:ProgramFiles\HyperFluent" }
    if (!$OfficialRoot) { $OfficialRoot = "$env:ProgramFiles\MI\XiaomiPCManager" }
    if (!$Build) { $Build = [Environment]::OSVersion.Version.Build }
    if (!$AccountSentinel) { $AccountSentinel = "$env:APPDATA\MI\MiSmartShare\clipboard_file\1234567890123.bmp" }
    $ownership = Get-InventoryDriverOwnership $RuntimeVersion
    $packages = @(Get-InventoryPackages $ownership)
    $services = @(Get-InventoryServices $HfRoot $OfficialRoot)
    $kernel = @(Get-InventoryKernelServices $packages $HfRoot $OfficialRoot)
    $filterData = Get-InventoryFilters $packages $HfRoot $OfficialRoot
    $bindings = @(Get-InventoryBindings $packages $HfRoot $OfficialRoot $kernel)
    $tasks = @(Get-InventoryTasks $HfRoot $OfficialRoot)
    $accounts = @(Get-InventoryAccounts $AccountSentinel $HfRoot $OfficialRoot)
    [pscustomobject]@{
        Scenario = $Scenario
        Runtime = $RuntimeVersion
        Build = $Build
        Ownership = @($ownership.Records)
        Services = $services
        KernelServices = $kernel
        Filters = @($filterData.Filters)
        FilterInstances = @($filterData.Instances)
        Packages = $packages
        Bindings = $bindings
        Tasks = $tasks
        Accounts = $accounts
    }
}

function Write-NetFilterEvidence($Inventory, [string]$Stage) {
    $state = "$lab\netfilter2-baseline.txt"
    $reference = "$lab\netfilter2-package.txt"
    $system = "$env:SystemRoot\System32\drivers\netfilter2.sys"
    $registered = @($Inventory.KernelServices | Where-Object Name -eq 'netfilter2').Count -gt 0
    $present = Test-Path -LiteralPath $system -PathType Leaf
    if ($Stage -eq 'baseline') {
        [IO.File]::WriteAllText($state, "registered=$registered file=$present")
    }
    $source = if ($scenario -eq 'device') { $managed } else { $official }
    $payload = "$source\Plugins\netfilter2\netfilter2.sys"
    if ($Stage -in 'device-before-account','official-installed' -and (Test-Path -LiteralPath $payload -PathType Leaf)) {
        [IO.File]::WriteAllText($reference, (Get-FileHash -LiteralPath $payload).Hash)
    }
    $binding = 'absent'
    if ($registered) {
        $image = (Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\netfilter2').ImagePath
        $binding = if ($image -in $system, "\??\$system", '\SystemRoot\System32\drivers\netfilter2.sys',
            'System32\drivers\netfilter2.sys') { 'system' } else { 'other' }
    }
    $same = 'unknown'
    if ($present -and (Test-Path -LiteralPath $reference)) {
        $same = (Get-FileHash -LiteralPath $system).Hash -ceq [IO.File]::ReadAllText($reference)
    }
    Write-Stage "lifecycle $Stage netfilter2 baseline=[$([IO.File]::ReadAllText($state))] binding=$binding file=$present packageMatch=$same"
    if ($scenario -eq 'device' -and $runtime -eq '6.0.2.47' -and
        $Stage -in 'baseline','device-before-account','after-uninstall','after-uninstall-restart') {
        $key = 'HKLM:\SYSTEM\CurrentControlSet\Services\netfilter2'
        $current = [ordered]@{
            registered = $registered
            key = Test-Path -LiteralPath $key
            image = if ($registered) { $image } else { '' }
            driver = @($Inventory.KernelServices | Where-Object Name -eq 'netfilter2' | Select-Object State,StartMode)
            file = if ($present) { (Get-FileHash -LiteralPath $system).Hash } else { '' }
            packages = @($Inventory.Packages | Where-Object Inf -eq 'netfilter2.inf' | ForEach-Object Identity)
        }
        $before = "$lab\netfilter2-device.json"
        $claim = Test-Path -LiteralPath "$managed\.hf-netfilter2.json" -PathType Leaf
        Write-Stage "device netfilter2 $Stage key=$($current.key) claim=$claim packages=$($current.packages.Count)"
        if ($Stage -eq 'baseline') {
            [IO.File]::WriteAllText($before, ($current | ConvertTo-Json -Compress))
            return
        }
        $saved = [IO.File]::ReadAllText($before)
        $old = $saved | ConvertFrom-Json
        if ($old.registered -or $old.key -or $old.file -or $old.packages.Count) {
            Require (!$claim -and $saved -ceq ($current | ConvertTo-Json -Compress)) 'pre-existing netfilter2 preserved'
        } elseif ($Stage -eq 'device-before-account') {
            Require ($claim -and $current.key -and $current.driver.State -eq 'Running' -and
                $binding -eq 'system' -and $same -eq $true) 'owned device netfilter2 running'
        } else {
            Require (!$registered -and !$current.key -and !$claim -and !$current.packages.Count -and
                $present -and $same -eq $true) 'netfilter2 unregistered and system image retained'
        }
    }
    if ($scenario -in 'oem-netfilter','oem-tm2424') {
        $key = Test-Path -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Services\netfilter2'
        $plugin = Test-Path -LiteralPath "$official\Plugins\PluginNetProtect.dll" -PathType Leaf
        $packages = @($Inventory.Packages | Where-Object Inf -eq 'netfilter2.inf')
        $running = @($Inventory.KernelServices | Where-Object { $_.Name -eq 'netfilter2' -and $_.State -eq 'Running' })
        Write-Stage "OEM netfilter2 $Stage scm=$registered key=$key file=$present packages=$($packages.Count) plugin=$plugin"
        [pscustomobject]@{
            Present = $registered -or $key -or $present -or $packages.Count -gt 0
            Active = $running.Count -eq 1 -and $key -and $plugin -and $binding -eq 'system' -and $same -eq $true
        }
    }
}

function Write-LifecycleSnapshot {
    [CmdletBinding()]
    param([Parameter(Mandatory)][ValidateNotNullOrEmpty()][string]$Stage)
    $inventory = Get-LifecycleInventory -Scenario $scenario -RuntimeVersion $runtime `
        -HfRoot "$env:ProgramFiles\HyperFluent" -OfficialRoot "$env:ProgramFiles\MI\XiaomiPCManager" `
        -Build $build -AccountSentinel $accountFile
    $prefix = "lifecycle $Stage"
    if ($Stage -eq 'before-uninstall') {
        $packageIds = @($inventory.Packages | Where-Object Owner -eq 'hf' | ForEach-Object Identity)
        [IO.File]::WriteAllLines("$lab\managed-packages.txt", [string[]]$packageIds)
    }
    Write-Stage "$prefix meta scenario=$($inventory.Scenario) runtime=$($inventory.Runtime) build=$($inventory.Build)"
    $ownershipText = if ($inventory.Ownership.Count) {
        ($inventory.Ownership | ForEach-Object {
            "$($_.Group)|$($_.State)|owned=$($_.Owned)|reused=$($_.Reused)"
        }) -join ';'
    } else { 'none' }
    Write-Stage "$prefix ownership $ownershipText"
    $serviceText = ($inventory.Services | ForEach-Object {
        "$($_.Name)|$($_.State)|$($_.StartMode)|delayed=$($_.Delayed)|$($_.Owner)|$($_.Image)|deps=$($_.Dependencies)"
    }) -join ';'
    Write-Stage "$prefix services $serviceText"
    $kernelText = if ($inventory.KernelServices.Count) {
        ($inventory.KernelServices | ForEach-Object {
            "$($_.Name)|$($_.State)|$($_.StartMode)|$($_.Owner)|$($_.Image)"
        }) -join ';'
    } else { 'none' }
    Write-Stage "$prefix kernel $kernelText"
    $filterText = if ($inventory.Filters.Count) {
        ($inventory.Filters | ForEach-Object {
            "$($_.Name)|$($_.Owner)|instances=$($_.Instances)|altitude=$($_.Altitude)|frame=$($_.Frame)"
        }) -join ';'
    } else { 'none' }
    Write-Stage "$prefix filters $filterText"
    $instanceText = if ($inventory.FilterInstances.Count) {
        ($inventory.FilterInstances | ForEach-Object {
            "$($_.Filter)|$($_.Owner)|$($_.Volume)|altitude=$($_.Altitude)|$($_.Instance)|frame=$($_.Frame)"
        }) -join ';'
    } else { 'none' }
    Write-Stage "$prefix filter-instances $instanceText"
    $packageText = if ($inventory.Packages.Count) {
        ($inventory.Packages | ForEach-Object {
            "$($_.Driver)|$($_.Inf)|$($_.Package)|v=$($_.Version)|$($_.Provider)|$($_.Owner)|reuse=$($_.Reuse)"
        }) -join ';'
    } else { 'none' }
    Write-Stage "$prefix packages $packageText"
    $bindingText = if ($inventory.Bindings.Count) {
        ($inventory.Bindings | ForEach-Object {
            "$($_.Class)|$($_.Service)|$($_.Inf)|v=$($_.Version)|$($_.Status)|problem=$($_.Problem)|$($_.Owner)|parent=$($_.Parent)|hw=$($_.Hardware)|provider=$($_.Provider)|filters=$($_.Filters)"
        }) -join ';'
    } else { 'none' }
    Write-Stage "$prefix bindings $bindingText"
    $taskText = if ($inventory.Tasks.Count) {
        ($inventory.Tasks | ForEach-Object {
            "$($_.Kind)|$($_.Scope)|$($_.Name)|$($_.State)|$($_.Owner)|$($_.Image)"
        }) -join ';'
    } else { 'none' }
    Write-Stage "$prefix tasks $taskText"
    $accountText = ($inventory.Accounts | ForEach-Object {
        "$($_.Kind)|$($_.Name)|$($_.State)|$($_.Owner)|app=$($_.AppId)|managed=$($_.Managed)|v=$($_.Version)|$($_.Detail)"
    }) -join ';'
    Write-Stage "$prefix accounts $accountText"
    if ($scenario -eq 'oem-tm2424') { Write-OemConfiguration $Stage }
    if ($scenario -in 'device','takeover','coexist','takeover-upgrade','oem-netfilter','oem-tm2424') {
        Write-NetFilterEvidence $inventory $Stage
    }
}

function Assert-LifecycleHfRemoved {
    $inventory = Get-LifecycleInventory -Scenario $scenario -RuntimeVersion $runtime `
        -HfRoot "$env:ProgramFiles\HyperFluent" -OfficialRoot "$env:ProgramFiles\MI\XiaomiPCManager" `
        -Build $build -AccountSentinel $accountFile
    $remaining = @()
    $prior = [IO.File]::ReadAllLines("$lab\managed-packages.txt")
    foreach ($row in $inventory.Ownership) {
        if ($row.State -eq 'present') { $remaining += "ownership:$($row.Group)" }
    }
    foreach ($row in $inventory.Services) {
        if ($row.Owner -eq 'hf') { $remaining += "service:$($row.Name)" }
    }
    foreach ($row in $inventory.KernelServices) {
        if ($row.Owner -eq 'hf') { $remaining += "kernel:$($row.Name)" }
    }
    foreach ($row in $inventory.Filters) {
        if ($row.Owner -eq 'hf') { $remaining += "filter:$($row.Name)" }
    }
    foreach ($row in $inventory.Packages) {
        if ($row.Owner -eq 'hf' -or $row.Identity -in $prior) { $remaining += "package:$($row.Driver)/$($row.Inf)" }
    }
    foreach ($row in $inventory.Bindings) {
        if ($row.Owner -eq 'hf') { $remaining += "binding:$($row.Hardware)/$($row.Service)" }
    }
    foreach ($row in $inventory.Tasks) {
        if ($row.Owner -eq 'hf') { $remaining += "task:$($row.Kind):$($row.Name)" }
    }
    foreach ($row in $inventory.Accounts) {
        if ($row.Owner -eq 'hf') { $remaining += "account:$($row.Name)" }
    }
    if ($remaining.Count) { throw "Failed: HF-owned lifecycle items remain: $($remaining -join ',')" }
    Write-Stage 'ok no HF-owned lifecycle items remain'
}
