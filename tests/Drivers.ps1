$ErrorActionPreference = 'Stop'

$sourcePath = Join-Path (Split-Path -Parent $PSScriptRoot) 'src\drivers.ps1'
$tokens = $null
$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($sourcePath, [ref]$tokens, [ref]$parseErrors)
if ($parseErrors.Count) {
    throw "Cannot parse drivers.ps1: $($parseErrors[0].Message)"
}

$statements = @($ast.EndBlock.Statements)

function Get-StatementIndex {
    param([string]$Pattern)
    $indices = @(for ($index = 0; $index -lt $statements.Count; $index++) {
        if ($statements[$index].Extent.Text -match $Pattern) {
            $index
        }
    })
    if ($indices.Count -ne 1) {
        throw "Expected one production statement matching '$Pattern', found $($indices.Count)."
    }
    $indices[0]
}

$configStart = Get-StatementIndex '^\$action = \$env:HF_PAD_ACTION'
$configEnd = Get-StatementIndex '^\$pnp = Join-Path'
$configText = (@($statements[$configStart..$configEnd]) | ForEach-Object { $_.Extent.Text }) -join "`n"

$requiredFunctions = @('Get-PadPackages', 'Get-PadDevices', 'Get-PadState', 'Get-PadBinding', 'Get-PadIdentity',
    'Get-PadSelection', 'Test-PadSource', 'Get-PadCastDiagnostic', 'Invoke-PadTool')
$functionTexts = foreach ($functionName in $requiredFunctions) {
    $matches = @($statements |
        Where-Object { $_ -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $_.Name -eq $functionName })
    if ($matches.Count -ne 1) {
        throw "Expected one production function named $functionName, found $($matches.Count)."
    }
    $matches[0].Extent.Text
}

$installIndex = Get-StatementIndex '^if \(\$action -eq ''install''\)'
$diagnoseIndex = Get-StatementIndex '^if \(\$action -eq ''diagnose''\)'
$removeIndex = Get-StatementIndex '^if \(\$action -ne ''remove'' -or \$state -notin ''installed'',''partial''\)'
$restartText = $statements[(Get-StatementIndex '^\$script:restartRequired = \$false\s*$')].Extent.Text

$configBlock = [scriptblock]::Create($configText)
$functionBlock = [scriptblock]::Create(($functionTexts -join "`n"))
$installBlock = [scriptblock]::Create($statements[$installIndex].Extent.Text)
$diagnoseBlock = [scriptblock]::Create($statements[$diagnoseIndex].Extent.Text)
$removeBlock = [scriptblock]::Create(((@($statements[$removeIndex..($statements.Count - 1)]) |
    ForEach-Object { $_.Extent.Text }) -join "`n"))
$restartBlock = [scriptblock]::Create($restartText)

if ($configText -match 'Add-Type') {
    throw 'The extracted driver configuration unexpectedly contains Add-Type.'
}

$originalEnvironment = @{
    HF_PAD_GROUP = $env:HF_PAD_GROUP
    HF_PAD_ACTION = $env:HF_PAD_ACTION
    HF_PAD_SOURCE = $env:HF_PAD_SOURCE
    HF_RUNTIME_VERSION = $env:HF_RUNTIME_VERSION
}

$script:passed = 0
$script:failures = [System.Collections.Generic.List[string]]::new()

function New-Package {
    param(
        [string]$Service,
        [string]$Name,
        [string]$Package
    )
    [pscustomobject]@{
        Service = $Service
        Name = $Name
        Package = $Package
        Directory = "C:\offline-driver-store\$Package"
    }
}

function New-OwnerRecord {
    param(
        [hashtable]$Values,
        [int]$SubKeyCount = 0
    )
    $record = [pscustomobject]@{
        SubKeyCount = $SubKeyCount
        Values = $Values
    }
    $record | Add-Member ScriptMethod GetValue {
        param($name)
        $this.Values[$name]
    }
    $record | Add-Member ScriptMethod GetValueNames {
        @($this.Values.Keys)
    }
    $record
}

function New-CastOwnerValues {
    param([object[]]$Packages)
    $values = @{ Managed = '1' }
    foreach ($package in $Packages) {
        $values[$package.Service] = "$($package.Name)|$($package.Package)"
    }
    $values
}

function Assert-Equal {
    param(
        [object]$Actual,
        [object]$Expected,
        [string]$Name = 'value'
    )
    if ($Actual -ne $Expected) {
        throw "Expected $Name '$Expected', got '$Actual'."
    }
}

function Assert-True {
    param(
        [bool]$Condition,
        [string]$Message
    )
    if (!$Condition) {
        throw $Message
    }
}

function Assert-Throws {
    param(
        [scriptblock]$Body,
        [string]$Pattern
    )
    try {
        & $Body
    } catch {
        if ($_.Exception.Message -notlike $Pattern) {
            throw "Expected error like '$Pattern', got '$($_.Exception.Message)'."
        }
        return
    }
    throw "Expected error like '$Pattern', but no error was thrown."
}

function Assert-Isolated {
    if ($pnp -ne 'MockPnp') {
        throw "Driver tool path escaped isolation: $pnp"
    }
    if (!(Get-Command -Name MockPnp -CommandType Function -ErrorAction SilentlyContinue)) {
        throw 'Driver tool mock is missing.'
    }
}

function Get-Calls {
    param([string]$Action)
    @($script:pnpCalls | Where-Object { $_.Arguments[0] -eq $Action })
}

function Set-RemovalMocks {
    param(
        [object[]]$Packages,
        [hashtable]$OwnerValues,
        [object[]]$PadDevices = @(),
        [object[]]$AllDevices = @(),
        [hashtable]$Properties = @{},
        [int[]]$ExitCodes = @(),
        [hashtable]$BusValues
    )
    $script:packages = @($Packages)
    $script:devices = @($PadDevices)
    $state = 'installed'
    $script:ownerRecord = New-OwnerRecord $OwnerValues
    $script:ownerExists = $true
    $script:busKey = "HKLM:\SOFTWARE\HyperFluent\PadDrivers-$env:HF_RUNTIME_VERSION"
    $script:busKeyExists = $true
    if ($PSBoundParameters.ContainsKey('BusValues')) {
        $script:padRecord = New-OwnerRecord $BusValues
    } else {
        $script:padRecord = $script:ownerRecord
    }
    $script:allDevices = @($AllDevices)
    $script:properties = $Properties
    foreach ($code in $ExitCodes) {
        $script:exitCodes.Enqueue($code)
    }

    function Test-Path {
        param(
            [string]$LiteralPath,
            [string]$Path
        )
        if ($LiteralPath -eq $owner) {
            return $script:ownerExists
        }
        if ($LiteralPath -eq $script:busKey) {
            return $script:busKeyExists
        }
        return $false
    }
    function Get-Item {
        param([string]$LiteralPath)
        if ($LiteralPath -eq $owner) {
            return $script:ownerRecord
        }
        if ($LiteralPath -eq $script:busKey) {
            return $script:padRecord
        }
        throw "Unexpected Get-Item: $LiteralPath"
    }
    function Get-PnpDevice {
        @($script:allDevices | Where-Object { $script:removedDevices -notcontains $_.InstanceId })
    }
    function Get-PnpDeviceProperty {
        param(
            [string]$InstanceId,
            [string]$KeyName
        )
        $propertyKey = "$InstanceId|$KeyName"
        if (!$script:properties.ContainsKey($propertyKey)) {
            throw "Unexpected property request: $propertyKey"
        }
        [pscustomobject]@{ Data = $script:properties[$propertyKey] }
    }
    function Remove-Item {
        param([string]$LiteralPath)
        if ($LiteralPath -ne $owner) {
            throw "Unexpected Remove-Item: $LiteralPath"
        }
        $script:ownerExists = $false
    }
    function MockPnp {
        $script:pnpCalls.Add([pscustomobject]@{ Arguments = [string[]]$args })
        if ($args[0] -eq '/remove-device') {
            $script:removedDevices.Add([string]$args[1])
        }
        if ($args[0] -eq '/delete-driver') {
            $script:deletedPackages.Add([string]$args[1])
        }
        $exitCode = 0
        if ($script:exitCodes.Count) {
            $exitCode = $script:exitCodes.Dequeue()
        }
        $global:LASTEXITCODE = $exitCode
    }
}

function Invoke-Isolated {
    param(
        [string]$Group,
        [string]$Action,
        [scriptblock]$Body,
        [string]$Runtime = '9.9.9'
    )
    $env:HF_PAD_GROUP = $Group
    $env:HF_PAD_ACTION = $Action
    $env:HF_PAD_SOURCE = 'C:\offline-source'
    $env:HF_RUNTIME_VERSION = $Runtime

    # SystemDirectory is empty off Windows. No real pnputil or driver store is used.
    function Join-Path {
        param([string]$Path, [string]$ChildPath)
        if (!$Path -and $ChildPath -eq 'pnputil.exe') { return 'MockPnp' }
        Microsoft.PowerShell.Management\Join-Path $Path $ChildPath
    }
    . $configBlock
    . $restartBlock
    . $functionBlock

    $pnp = 'MockPnp'
    $global:LASTEXITCODE = 0
    $script:packages = @()
    $script:devices = @()
    $script:ownerRecord = $null
    $script:ownerExists = $false
    $script:busKey = "HKLM:\SOFTWARE\HyperFluent\PadDrivers-$Runtime"
    $script:busKeyExists = $false
    $script:padRecord = $null
    $script:allDevices = @()
    $script:properties = @{}
    $script:exitCodes = [System.Collections.Generic.Queue[int]]::new()
    $script:pnpCalls = [System.Collections.Generic.List[object]]::new()
    $script:removedDevices = [System.Collections.Generic.List[string]]::new()
    $script:deletedPackages = [System.Collections.Generic.List[string]]::new()

    function Get-PadPackages {
        @($script:packages | Where-Object { $script:deletedPackages -notcontains $_.Name })
    }
    function Get-PadDevices {
        @($script:devices | Where-Object { $script:removedDevices -notcontains $_.DeviceID })
    }
    function Test-Path {
        param(
            [string]$LiteralPath,
            [string]$Path
        )
        throw "Unexpected Test-Path: $LiteralPath $Path"
    }
    function Get-Item {
        param([string]$LiteralPath)
        throw "Unexpected Get-Item: $LiteralPath"
    }
    function Get-PnpDevice {
        throw 'Unexpected Get-PnpDevice.'
    }
    function Get-PnpDeviceProperty {
        param(
            [string]$InstanceId,
            [string]$KeyName
        )
        throw "Unexpected property request: $InstanceId $KeyName"
    }
    function MockPnp {
        throw "Unexpected driver tool call: $($args -join ' ')"
    }

    & $Body
}

function Invoke-Test {
    param(
        [string]$Name,
        [scriptblock]$Body
    )
    try {
        & $Body
        $script:passed++
        Write-Host "PASS $Name"
    } catch {
        $script:failures.Add("$Name`: $($_.Exception.Message)")
        Write-Host "FAIL $Name" -ForegroundColor Red
    }
}

function Set-CastDiagnosticMocks {
    param(
        [string]$OwnerPath,
        [object[]]$Packages = @(),
        [hashtable]$OwnerValues = @{},
        [bool]$OwnerExists = $true,
        [object[]]$ActiveDevices = @(),
        [hashtable]$Properties = @{},
        [hashtable]$BusValues
    )
    $script:diagnosticOwnerPath = $OwnerPath
    $script:diagnosticPackages = @($Packages)
    $script:diagnosticOwnerExists = $OwnerExists
    $script:diagnosticOwner = if ($OwnerExists) { New-OwnerRecord $OwnerValues } else { $null }
    $script:diagnosticActive = @($ActiveDevices)
    $script:diagnosticProperties = $Properties
    $script:diagnosticPadKey = "HKLM:\SOFTWARE\HyperFluent\PadDrivers-$env:HF_RUNTIME_VERSION"
    $script:diagnosticBus = if ($PSBoundParameters.ContainsKey('BusValues')) { New-OwnerRecord $BusValues } else { $null }
    $script:diagnosticPresentOnly = $false
    function Get-PadPackages { $script:diagnosticPackages }
    function Test-Path {
        param([string]$LiteralPath)
        if ($LiteralPath -eq $script:diagnosticOwnerPath) { return $script:diagnosticOwnerExists }
        if ($LiteralPath -eq $script:diagnosticPadKey) { return $null -ne $script:diagnosticBus }
        throw "Unexpected Test-Path: $LiteralPath"
    }
    function Get-Item {
        param([string]$LiteralPath)
        if ($LiteralPath -eq $script:diagnosticOwnerPath) { return $script:diagnosticOwner }
        if ($LiteralPath -eq $script:diagnosticPadKey) { return $script:diagnosticBus }
        throw "Unexpected Get-Item: $LiteralPath"
    }
    function Get-PnpDevice {
        param([switch]$PresentOnly)
        $script:diagnosticPresentOnly = $PresentOnly
        @($script:diagnosticActive)
    }
    function Get-PnpDeviceProperty {
        param(
            [string]$InstanceId,
            [string]$KeyName
        )
        $key = "$InstanceId|$KeyName"
        if (!$script:diagnosticProperties.ContainsKey($key)) { throw "Property unavailable: $key" }
        $value = $script:diagnosticProperties[$key]
        if ($value -is [hashtable] -and $value.ContainsKey('Throw')) { throw 'Property query failed.' }
        [pscustomobject]@{ Data = $value }
    }
}

$displayPackage = New-Package 'VirtualDisplayDriver' 'oem10.inf' 'virtualdisplaydriver.inf_amd64_offline'
$audioPackage = New-Package 'VirtualAudio' 'oem11.inf' 'virtualaudio.inf_amd64_offline'

Invoke-Test 'cast state installed' {
    Invoke-Isolated 'cast-drivers' 'status' {
        $script:packages = @($displayPackage, $audioPackage)
        $ownerValues = New-CastOwnerValues @($displayPackage, $audioPackage)
        $script:ownerRecord = New-OwnerRecord $ownerValues
        $script:ownerExists = $true
        function Test-Path {
            param([string]$LiteralPath)
            $LiteralPath -eq $owner
        }
        function Get-Item {
            param([string]$LiteralPath)
            if ($LiteralPath -ne $owner) {
                throw "Unexpected Get-Item: $LiteralPath"
            }
            $script:ownerRecord
        }
        Assert-Equal (Get-PadState) 'installed' 'state'
    }
}

Invoke-Test 'cast state in use' {
    Invoke-Isolated 'cast-drivers' 'status' {
        $script:packages = @($displayPackage, $audioPackage)
        $script:devices = @([pscustomobject]@{ DeviceID = 'DISPLAY-PRESENT' })
        $ownerValues = New-CastOwnerValues @($displayPackage, $audioPackage)
        $script:ownerRecord = New-OwnerRecord $ownerValues
        $script:ownerExists = $true
        function Test-Path {
            param([string]$LiteralPath)
            $LiteralPath -eq $owner
        }
        function Get-Item {
            param([string]$LiteralPath)
            $script:ownerRecord
        }
        Assert-Equal (Get-PadState) 'in-use' 'state'
    }
}

Invoke-Test 'cast state partial' {
    Invoke-Isolated 'cast-drivers' 'status' {
        $script:packages = @($displayPackage)
        $ownerValues = New-CastOwnerValues @($displayPackage)
        $script:ownerRecord = New-OwnerRecord $ownerValues
        $script:ownerExists = $true
        function Test-Path {
            param([string]$LiteralPath)
            $LiteralPath -eq $owner
        }
        function Get-Item {
            param([string]$LiteralPath)
            $script:ownerRecord
        }
        Assert-Equal (Get-PadState) 'partial' 'state'
    }
}

Invoke-Test 'external package without owner is preserved' {
    Invoke-Isolated 'cast-drivers' 'status' {
        $script:packages = @($displayPackage)
        $script:ownerExists = $false
        function Test-Path {
            param([string]$LiteralPath)
            $false
        }
        Assert-Equal (Get-PadState) 'external-cast' 'staged only'
        $script:devices = @([pscustomobject]@{ HardwareID = @('Xiaomi\VirtualDisplayDriver') })
        Assert-Equal (Get-PadState) 'external' 'present device'
    }
}

Invoke-Test 'service delete flag reports pending' {
    Invoke-Isolated 'cast-drivers' 'status' {
        $script:ownerExists = $false
        $servicePath = 'HKLM:\SYSTEM\CurrentControlSet\Services\VirtualDisplayDriver'
        $serviceRecord = New-OwnerRecord @{ DeleteFlag = 1 }
        function Test-Path {
            param([string]$LiteralPath)
            $LiteralPath -eq $servicePath
        }
        function Get-Item {
            param([string]$LiteralPath)
            $serviceRecord
        }
        Assert-Equal (Get-PadState) 'pending' 'state'
    }
}

Invoke-Test 'user owner value reports changed' {
    Invoke-Isolated 'cast-drivers' 'status' {
        $ownerValues = New-CastOwnerValues @($displayPackage, $audioPackage)
        $ownerValues['VendorOwner'] = 'user'
        $script:ownerRecord = New-OwnerRecord $ownerValues
        $script:ownerExists = $true
        function Test-Path {
            param([string]$LiteralPath)
            $LiteralPath -eq $owner
        }
        function Get-Item {
            param([string]$LiteralPath)
            $script:ownerRecord
        }
        Assert-Equal (Get-PadState) 'changed' 'state'
    }
}

Invoke-Test 'user owner subkey reports changed' {
    Invoke-Isolated 'cast-drivers' 'status' {
        $ownerValues = New-CastOwnerValues @($displayPackage, $audioPackage)
        $script:ownerRecord = New-OwnerRecord $ownerValues 1
        $script:ownerExists = $true
        function Test-Path {
            param([string]$LiteralPath)
            $LiteralPath -eq $owner
        }
        function Get-Item {
            param([string]$LiteralPath)
            $script:ownerRecord
        }
        Assert-Equal (Get-PadState) 'changed' 'state'
    }
}

Invoke-Test 'pad state installed' {
    Invoke-Isolated 'pad-drivers' 'status' {
        function Get-PnpDevice { @() }
        $busPackage = New-Package 'XiaomiBusEnumerator' 'oem20.inf' 'xiaomibusenumerator.inf_amd64_offline'
        $hidPackage = New-Package 'VirtualHID' 'oem21.inf' 'virtualhid.inf_amd64_offline'
        $script:packages = @($busPackage, $hidPackage)
        $script:devices = @([pscustomobject]@{
            DeviceID = 'Root\XiaomiBusEnumerator'
            HardwareID = @('Root\XiaomiBusEnumerator')
            Service = 'XiaomiBusEnumerator'
            ConfigManagerErrorCode = 0
        })
        $ownerValues = @{
            Managed = '1'
            XiaomiBusEnumerator = "$($busPackage.Name)|$($busPackage.Package)"
            VirtualHID = "$($hidPackage.Name)|$($hidPackage.Package)"
            Instance = 'Root\XiaomiBusEnumerator'
        }
        $script:ownerRecord = New-OwnerRecord $ownerValues
        $script:ownerExists = $true
        function Test-Path {
            param([string]$LiteralPath)
            $LiteralPath -eq $owner
        }
        function Get-Item {
            param([string]$LiteralPath)
            $script:ownerRecord
        }
        function Get-PnpDeviceProperty {
            param(
                [string]$InstanceId,
                [string]$KeyName
            )
            [pscustomobject]@{ Data = 'oem20.inf' }
        }
        Assert-Equal (Get-PadState) 'installed' 'state'
    }
}

Invoke-Test 'pad state changed on driver inf mismatch' {
    Invoke-Isolated 'pad-drivers' 'status' {
        $busPackage = New-Package 'XiaomiBusEnumerator' 'oem20.inf' 'xiaomibusenumerator.inf_amd64_offline'
        $hidPackage = New-Package 'VirtualHID' 'oem21.inf' 'virtualhid.inf_amd64_offline'
        $script:packages = @($busPackage, $hidPackage)
        $script:devices = @([pscustomobject]@{
            DeviceID = 'Root\XiaomiBusEnumerator'
            HardwareID = @('Root\XiaomiBusEnumerator')
            Service = 'XiaomiBusEnumerator'
            ConfigManagerErrorCode = 0
        })
        $ownerValues = @{
            Managed = '1'
            XiaomiBusEnumerator = "$($busPackage.Name)|$($busPackage.Package)"
            VirtualHID = "$($hidPackage.Name)|$($hidPackage.Package)"
            Instance = 'Root\XiaomiBusEnumerator'
        }
        $script:ownerRecord = New-OwnerRecord $ownerValues
        $script:ownerExists = $true
        function Test-Path {
            param([string]$LiteralPath)
            $LiteralPath -eq $owner
        }
        function Get-Item {
            param([string]$LiteralPath)
            $script:ownerRecord
        }
        function Get-PnpDeviceProperty {
            param(
                [string]$InstanceId,
                [string]$KeyName
            )
            [pscustomobject]@{ Data = 'oem99.inf' }
        }
        Assert-Equal (Get-PadState) 'changed' 'state'
    }
}

# Run the production install block without invoking a driver tool or touching HKLM.
function Set-InstallMocks {
    $script:ownerRecord = New-OwnerRecord @{}
    $script:bound = 'oem20.inf'
    $script:bus = [pscustomobject]@{
        DeviceID = 'ROOT-BUS'; HardwareID = @('Root\XiaomiBusEnumerator')
        Service = 'XiaomiBusEnumerator'; ConfigManagerErrorCode = 0
    }
    $script:busPackage = New-Package 'XiaomiBusEnumerator' 'oem20.inf' 'xiaomibusenumerator.inf_original'
    $script:hidPackage = New-Package 'VirtualHID' 'oem21.inf' 'virtualhid.inf_original'
    $script:cameraPackage = New-Package 'VirtualCamera' 'oem22.inf' 'virtualcamera.inf_original'
    $script:castDisplay = New-Package 'VirtualDisplayDriver' 'oem23.inf' 'virtualdisplaydriver.inf_original'
    $script:castAudio = New-Package 'VirtualAudio' 'oem24.inf' 'virtualaudio.inf_original'
    $script:oldHid = New-Package 'VirtualHID' 'oem4.inf' 'virtualhid.inf_amd64_1b69f7e3afddef6c'
    function Test-Path {
        param([string]$LiteralPath)
        if ($LiteralPath -eq $owner) { return $script:ownerExists }
        return $LiteralPath -eq 'HKLM:\SOFTWARE\HyperFluent'
    }
    function Get-Item {
        param([string]$LiteralPath)
        if ($LiteralPath -ne $owner) { throw "Unexpected Get-Item: $LiteralPath" }
        $script:ownerRecord
    }
    function New-Item {
        param([string]$Path)
        if ($Path -ne $owner -or $script:ownerExists) { throw "Unexpected New-Item: $Path" }
        $script:ownerExists = $true
    }
    function Set-ItemProperty {
        param([string]$LiteralPath, [string]$Name, [string]$Value)
        if ($LiteralPath -ne $owner -or !$script:ownerExists) { throw "Unexpected write: $LiteralPath" }
        $script:ownerRecord.Values[$Name] = $Value
    }
    function Get-PnpDevice { $script:allDevices }
    function Get-PnpDeviceProperty {
        param([string]$InstanceId, [string]$KeyName)
        if ($InstanceId -eq 'HID-1' -and $KeyName -eq 'DEVPKEY_Device_DriverInfPath') {
            return [pscustomobject]@{ Data = $script:hidBound }
        }
        if ($InstanceId -ne 'ROOT-BUS' -or $KeyName -ne 'DEVPKEY_Device_DriverInfPath') { throw 'Unexpected binding' }
        [pscustomobject]@{ Data = $script:bound }
    }
    function Get-AuthenticodeSignature {
        param([string]$LiteralPath)
        [pscustomobject]@{ Status='Valid'; SignerCertificate=@{Subject='CN=Microsoft Windows Hardware Compatibility Publisher, C=US'} }
    }
    function Test-PadSource($package) { $package.Package.EndsWith('_original') }
    function Invoke-PadTool([string]$program, [string[]]$parameters) {
        $script:pnpCalls.Add([pscustomobject]@{ Arguments = $parameters })
        if ($program -eq "$source\devcon.exe") {
            if ($script:devices.Count) { throw 'Duplicate bus' }
            $script:devices = @($script:bus)
            if ($script:packages.Name -notcontains $script:busPackage.Name) { $script:packages += $script:busPackage }
        } elseif ($program -eq 'MockPnp' -and $parameters[0] -eq '/add-driver') {
            if ($parameters[1] -like '*VirtualHID.inf') {
                if (!$script:hidPackage) { throw 'HID failed' }
                $script:packages += $script:hidPackage
            }
            elseif ($parameters[1] -like '*VirtualCamera.inf') { $script:packages += $script:cameraPackage }
            elseif ($parameters[1] -like '*VirtualDisplayDriver.inf') { $script:packages += $script:castDisplay }
            elseif ($parameters[1] -like '*VirtualAudio.inf') { $script:packages += $script:castAudio }
            else { throw 'Unexpected package' }
        } else { throw "Unexpected call: $program" }
    }
}

Invoke-Test 'old HID alone permits bus repair and survives removal' {
    Invoke-Isolated 'pad-drivers' 'install' {
        . Set-InstallMocks
        $script:packages = @($script:oldHid)
        $state = Get-PadState
        Assert-Equal $state 'external-no-bus'
        Assert-Equal (& $script:installBlock) 'installed'
        Assert-Equal @(Get-Calls 'install').Count 1
        Assert-Equal @(Get-Calls '/add-driver').Count 1
        Assert-Equal $script:ownerRecord.Values.VirtualHID (Get-PadIdentity $script:hidPackage)
        Assert-Equal $script:ownerRecord.Values.PriorPackages (Get-PadIdentity $script:oldHid)
        $state = Get-PadState
        Assert-Equal $state 'installed'
        $action = 'remove'
        Remove-Item -LiteralPath Function:Invoke-PadTool
        . Set-RemovalMocks -Packages $script:packages -OwnerValues $script:ownerRecord.Values -PadDevices $script:devices `
            -Properties @{ 'ROOT-BUS|DEVPKEY_Device_DriverInfPath' = 'oem20.inf'; 'ROOT-BUS|DEVPKEY_Device_Children' = @() }
        Assert-Equal (& $script:removeBlock) 'external-no-bus'
        Assert-Equal ($script:deletedPackages -join ',') 'oem20.inf,oem21.inf'
        Assert-Equal $script:removedDevices.Count 1
        Assert-Equal $script:ownerExists $false
    }
}

Invoke-Test 'matching staged packages are reused, only the new bus instance is removed' {
    Invoke-Isolated 'pad-drivers' 'install' {
        . Set-InstallMocks
        $script:packages = @($script:busPackage, $script:hidPackage)
        $state = Get-PadState
        Assert-Equal (& $script:installBlock) 'installed'
        Assert-Equal @(Get-Calls '/add-driver').Count 0
        Assert-Equal $script:ownerRecord.Values.Instance 'ROOT-BUS'
        Assert-Equal $script:ownerRecord.Values.VirtualHID $null
        $action = 'remove'
        Remove-Item -LiteralPath Function:Invoke-PadTool
        . Set-RemovalMocks -Packages $script:packages -OwnerValues $script:ownerRecord.Values -PadDevices $script:devices `
            -Properties @{ 'ROOT-BUS|DEVPKEY_Device_DriverInfPath' = 'oem20.inf'; 'ROOT-BUS|DEVPKEY_Device_Children' = @() }
        Assert-Equal (& $script:removeBlock) 'external-no-bus'
        Assert-Equal $script:deletedPackages.Count 0
        Assert-Equal $script:removedDevices.Count 1
    }
}

Invoke-Test 'live external bus without HID is never recreated or removed' {
    Invoke-Isolated 'pad-drivers' 'install' {
        . Set-InstallMocks
        $script:devices = @($script:bus)
        $script:packages = @($script:busPackage)
        $state = Get-PadState
        Assert-Equal $state 'external-no-hid'
        Assert-Equal (& $script:installBlock) 'installed'
        Assert-Equal @(Get-Calls 'install').Count 0
        Assert-Equal $script:ownerRecord.Values.Instance $null
        Assert-Equal $script:ownerRecord.Values.ReuseInstance 'ROOT-BUS'
        $action = 'remove'
        Remove-Item -LiteralPath Function:Invoke-PadTool
        . Set-RemovalMocks -Packages $script:packages -OwnerValues $script:ownerRecord.Values -PadDevices $script:devices `
            -Properties @{ 'ROOT-BUS|DEVPKEY_Device_DriverInfPath' = 'oem20.inf' }
        Assert-Equal (& $script:removeBlock) 'external-no-hid'
        Assert-Equal ($script:deletedPackages -join ',') 'oem21.inf'
        Assert-Equal $script:removedDevices.Count 0
    }
}

Invoke-Test 'external bus reuse requires a healthy unique device and matching published INF' {
    Invoke-Isolated 'pad-drivers' 'status' {
        . Set-InstallMocks
        $script:devices = @($script:bus)
        $script:packages = @($script:busPackage, $script:hidPackage)
        Assert-Equal (Get-PadState) 'external-hid'
        $script:allDevices = @([pscustomobject]@{
            HardwareID=@('Xiaomi\VirtualHID'); Service='VirtualHID'; DeviceID='HID-1'; ConfigManagerErrorCode=0
        })
        $script:hidBound = 'oem21.inf'
        Assert-Equal (Get-PadState) 'external-ready'
        $script:hidBound = 'oem4.inf'
        Assert-Equal (Get-PadState) 'external'
        $script:hidBound = 'oem21.inf'
        $script:bound = 'oem90.inf'
        Assert-Equal (Get-PadState) 'external'
        $script:bound = 'oem20.inf'
        $script:bus.ConfigManagerErrorCode = 10
        Assert-Equal (Get-PadState) 'external'
        $script:bus.ConfigManagerErrorCode = 0
        $script:devices += $script:bus
        Assert-Equal (Get-PadState) 'external'
    }
}

Invoke-Test 'healthy external bus and identical staged HID need no driver changes' {
    Invoke-Isolated 'pad-drivers' 'install' {
        . Set-InstallMocks
        $script:devices = @($script:bus)
        $script:packages = @($script:busPackage, $script:hidPackage)
        $state = Get-PadState
        Assert-Equal (& $script:installBlock) 'external-hid'
        Assert-Equal $script:pnpCalls.Count 0
        Assert-Equal $script:ownerExists $false
    }
}

Invoke-Test 'a stale HID can coexist with a new package without replacing the live external bus' {
    Invoke-Isolated 'pad-drivers' 'install' {
        . Set-InstallMocks
        $script:devices = @($script:bus)
        $script:packages = @($script:busPackage, $script:oldHid)
        $state = Get-PadState
        Assert-Equal $state 'external-hid'
        Assert-Equal (& $script:installBlock) 'installed'
        Assert-Equal @(Get-Calls 'install').Count 0
        Assert-Equal @(Get-Calls '/add-driver').Count 1
        Assert-Equal $script:ownerRecord.Values.ReuseInstance 'ROOT-BUS'
        $script:allDevices = @([pscustomobject]@{
            HardwareID=@('Xiaomi\VirtualHID'); Service='VirtualHID'; DeviceID='HID-1'; ConfigManagerErrorCode=0
        })
        $script:hidBound = 'oem4.inf'
        Assert-Equal (Get-PadState) 'binding-error'
        $script:hidBound = 'oem21.inf'
        Assert-Equal (Get-PadState) 'installed'
        $script:allDevices[0].ConfigManagerErrorCode = 10
        Assert-Equal (Get-PadState) 'binding-error'
        $action = 'remove'
        Remove-Item -LiteralPath Function:Invoke-PadTool
        . Set-RemovalMocks -Packages $script:packages -OwnerValues $script:ownerRecord.Values -PadDevices $script:devices `
            -Properties @{ 'ROOT-BUS|DEVPKEY_Device_DriverInfPath' = 'oem20.inf' }
        Assert-Equal (& $script:removeBlock) 'external-hid'
        Assert-Equal ($script:deletedPackages -join ',') 'oem21.inf'
        Assert-Equal $script:removedDevices.Count 0
    }
}

Invoke-Test 'orphan HID without packages must not be treated as a clean installation' {
    Invoke-Isolated 'pad-drivers' 'install' {
        . Set-InstallMocks
        $script:allDevices = @([pscustomobject]@{ HardwareID=@('Xiaomi\VirtualHID') })
        Assert-Equal (Get-PadState) 'external'
    }
}

Invoke-Test 'an active managed camera must use the recorded package and report no error' {
    Invoke-Isolated 'camera-drivers' 'install' {
        . Set-InstallMocks
        $state = Get-PadState
        Assert-Equal (& $script:installBlock) 'installed'
        $script:devices = @([pscustomobject]@{
            Service='VirtualCamera'; DeviceID='CAM-1'; ConfigManagerErrorCode=0
        })
        function Get-PadBinding { $script:bound }
        Assert-Equal (Get-PadState) 'binding-error'
        $script:bound = 'oem22.inf'
        Assert-Equal (Get-PadState) 'in-use'
        $script:devices[0].ConfigManagerErrorCode = 10
        Assert-Equal (Get-PadState) 'binding-error'
    }
}

Invoke-Test 'pending deletion overrides a stale HID package' {
    Invoke-Isolated 'pad-drivers' 'status' {
        . Set-InstallMocks
        $script:packages = @($script:oldHid)
        function Test-Path { param([string]$LiteralPath) $LiteralPath.EndsWith('Services\VirtualHID') }
        function Get-Item { New-OwnerRecord @{DeleteFlag=1} }
        Assert-Equal (Get-PadState) 'pending'
    }
}

Invoke-Test 'matching cast pair stays external without writes' {
    Invoke-Isolated 'cast-drivers' 'install' {
        . Set-InstallMocks
        $script:packages = @($script:castDisplay, $script:castAudio)
        $state = Get-PadState
        Assert-Equal (& $script:installBlock) 'external-cast'
        Assert-Equal $script:pnpCalls.Count 0
        Assert-Equal $script:ownerExists $false
    }
}

Invoke-Test 'diagnose active WUDFRd display with managed bus and external staged audio' {
    Invoke-Isolated 'cast-drivers' 'diagnose' {
        $ownerValues = New-CastOwnerValues @($displayPackage)
        $ownerValues['PriorPackages'] = Get-PadIdentity $audioPackage
        $ownerValues['ReuseVirtualAudio'] = Get-PadIdentity $audioPackage
        . Set-CastDiagnosticMocks -OwnerPath $owner -Packages @($displayPackage, $audioPackage) `
            -OwnerValues $ownerValues `
            -ActiveDevices @([pscustomobject]@{
                InstanceId = 'DISPLAY-ACTIVE'
                HardwareID = @('Xiaomi\VirtualDisplayDriver')
                Service = 'WUDFRd'
            }) `
            -Properties @{
                'DISPLAY-ACTIVE|DEVPKEY_Device_Parent' = 'ROOT-BUS'
                'DISPLAY-ACTIVE|DEVPKEY_Device_DriverInfPath' = $displayPackage.Name
                'DISPLAY-ACTIVE|DEVPKEY_Device_ProblemCode' = [uint32]0
            } `
            -BusValues @{ Managed = '1'; Instance = 'ROOT-BUS' }
        $lines = @(& $script:diagnoseBlock)
        Assert-Equal $lines.Count 15 'line count'
        Assert-Equal ($lines -contains 'schema=1') $true 'schema'
        Assert-Equal ($lines -contains 'display.state=in-use') $true 'display state'
        Assert-Equal ($lines -contains 'display.parent=managed') $true 'display parent'
        Assert-Equal ($lines -contains 'display.inf=managed') $true 'display inf'
        Assert-Equal ($lines -contains 'display.repository=managed') $true 'display repository'
        Assert-Equal ($lines -contains 'display.service=WUDFRd') $true 'display service'
        Assert-Equal ($lines -contains 'display.problem=0') $true 'display problem'
        Assert-Equal ($lines -contains 'display.protected=yes') $true 'display protection'
        Assert-Equal ($lines -contains 'audio.state=not-enumerated') $true 'audio state'
        Assert-Equal ($lines -contains 'audio.repository=external') $true 'audio repository'
        Assert-Equal ($lines -contains 'audio.protected=no') $true 'audio protection'
        Assert-Equal $script:diagnosticPresentOnly $true 'present only'
        $joined = $lines -join "`n"
        Assert-True (!$joined.Contains('DISPLAY-ACTIVE') -and !$joined.Contains('ROOT-BUS') -and
            !$joined.Contains('oem10.inf') -and !$joined.Contains('offline-driver-store')) 'Device identifier leaked'
    }
}

Invoke-Test 'diagnose accepts WUDFRd only for display and reports audio problem code' {
    Invoke-Isolated 'cast-drivers' 'diagnose' {
        $ownerValues = New-CastOwnerValues @($displayPackage, $audioPackage)
        . Set-CastDiagnosticMocks -OwnerPath $owner -Packages @($displayPackage, $audioPackage) `
            -OwnerValues $ownerValues `
            -ActiveDevices @(
                [pscustomobject]@{
                    InstanceId = 'DISPLAY-ACTIVE'
                    HardwareID = @('Xiaomi\VirtualDisplayDriver')
                    Service = 'WUDFRd'
                },
                [pscustomobject]@{
                    InstanceId = 'AUDIO-ACTIVE'
                    HardwareID = @('Xiaomi\VirtualAudio')
                    Service = 'WUDFRd'
                }
            ) `
            -Properties @{
                'DISPLAY-ACTIVE|DEVPKEY_Device_Parent' = 'ROOT-BUS'
                'DISPLAY-ACTIVE|DEVPKEY_Device_DriverInfPath' = $displayPackage.Name
                'DISPLAY-ACTIVE|DEVPKEY_Device_ProblemCode' = [uint32]0
                'AUDIO-ACTIVE|DEVPKEY_Device_Parent' = 'ROOT-BUS'
                'AUDIO-ACTIVE|DEVPKEY_Device_DriverInfPath' = $audioPackage.Name
                'AUDIO-ACTIVE|DEVPKEY_Device_ProblemCode' = [uint32]10
            } `
            -BusValues @{ Managed = '1'; Instance = 'ROOT-BUS' }
        $lines = @(& $script:diagnoseBlock)
        Assert-Equal ($lines -contains 'display.state=in-use') $true 'display WUDFRd'
        Assert-Equal ($lines -contains 'audio.state=error') $true 'audio error'
        Assert-Equal ($lines -contains 'audio.service=other') $true 'audio service'
        Assert-Equal ($lines -contains 'audio.problem=10') $true 'audio problem'
        Assert-Equal ($lines -contains 'audio.protected=yes') $true 'audio protection'
    }
}

Invoke-Test 'diagnose reports external active endpoint and preserves protection' {
    Invoke-Isolated 'cast-drivers' 'diagnose' {
        . Set-CastDiagnosticMocks -OwnerPath $owner -OwnerExists $false -Packages @($displayPackage, $audioPackage) `
            -ActiveDevices @(
                [pscustomobject]@{
                    InstanceId = 'DISPLAY-EXTERNAL'
                    HardwareID = @('Xiaomi\VirtualDisplayDriver')
                    Service = 'VirtualDisplayDriver'
                },
                [pscustomobject]@{
                    InstanceId = 'BUS-EXTERNAL'
                    HardwareID = @('Root\XiaomiBusEnumerator')
                    Service = 'XiaomiBusEnumerator'
                }
            ) `
            -Properties @{
                'DISPLAY-EXTERNAL|DEVPKEY_Device_Parent' = 'BUS-EXTERNAL'
                'DISPLAY-EXTERNAL|DEVPKEY_Device_DriverInfPath' = $displayPackage.Name
                'DISPLAY-EXTERNAL|DEVPKEY_Device_ProblemCode' = [uint32]0
            }
        $lines = @(& $script:diagnoseBlock)
        Assert-Equal ($lines -contains 'display.state=external') $true 'display external'
        Assert-Equal ($lines -contains 'display.parent=external') $true 'external bus'
        Assert-Equal ($lines -contains 'display.inf=external') $true 'external inf'
        Assert-Equal ($lines -contains 'display.repository=external') $true 'external repository'
        Assert-Equal ($lines -contains 'display.protected=yes') $true 'external protection'
        Assert-Equal ($lines -contains 'audio.state=not-enumerated') $true 'audio state'
        Assert-Equal ($lines -contains 'audio.repository=external') $true 'audio repository'
        Assert-Equal ($lines -contains 'audio.protected=no') $true 'audio protection'
        $joined = $lines -join "`n"
        Assert-True (!$joined.Contains('DISPLAY-EXTERNAL') -and !$joined.Contains('BUS-EXTERNAL') -and
            !$joined.Contains('oem10.inf')) 'External identifier leaked'
    }
}

Invoke-Test 'diagnose reports repository and INF mismatch as abnormal binding' {
    Invoke-Isolated 'cast-drivers' 'diagnose' {
        $ownerValues = @{
            Managed = '1'
            VirtualDisplayDriver = 'oem99.inf|virtualdisplaydriver.inf_amd64_stale'
        }
        . Set-CastDiagnosticMocks -OwnerPath $owner -Packages @($displayPackage) -OwnerValues $ownerValues `
            -ActiveDevices @([pscustomobject]@{
                InstanceId = 'DISPLAY-ACTIVE'
                HardwareID = @('Xiaomi\VirtualDisplayDriver')
                Service = 'VirtualDisplayDriver'
            }) `
            -Properties @{
                'DISPLAY-ACTIVE|DEVPKEY_Device_Parent' = 'ROOT-BUS'
                'DISPLAY-ACTIVE|DEVPKEY_Device_DriverInfPath' = $displayPackage.Name
                'DISPLAY-ACTIVE|DEVPKEY_Device_ProblemCode' = [uint32]0
            } `
            -BusValues @{ Managed = '1'; Instance = 'ROOT-BUS' }
        $lines = @(& $script:diagnoseBlock)
        Assert-Equal ($lines -contains 'display.state=error') $true 'display error'
        Assert-Equal ($lines -contains 'display.inf=mismatch') $true 'inf mismatch'
        Assert-Equal ($lines -contains 'display.repository=mismatch') $true 'repository mismatch'
        Assert-Equal ($lines -contains 'display.protected=yes') $true 'protected'
    }
}

Invoke-Test 'diagnose reports other parent and property query failure without hiding occupancy' {
    Invoke-Isolated 'cast-drivers' 'diagnose' {
        $ownerValues = New-CastOwnerValues @($displayPackage)
        . Set-CastDiagnosticMocks -OwnerPath $owner -Packages @($displayPackage) -OwnerValues $ownerValues `
            -ActiveDevices @(
                [pscustomobject]@{
                    InstanceId = 'DISPLAY-ACTIVE'
                    HardwareID = @('Xiaomi\VirtualDisplayDriver')
                    Service = 'VirtualDisplayDriver'
                },
                [pscustomobject]@{
                    InstanceId = 'OTHER-PARENT'
                    HardwareID = @('USB\VID_FFFF')
                    Service = 'OtherService'
                }
            ) `
            -Properties @{
                'DISPLAY-ACTIVE|DEVPKEY_Device_Parent' = 'OTHER-PARENT'
                'DISPLAY-ACTIVE|DEVPKEY_Device_DriverInfPath' = $displayPackage.Name
                'DISPLAY-ACTIVE|DEVPKEY_Device_ProblemCode' = @{ Throw = $true }
            }
        $lines = @(& $script:diagnoseBlock)
        Assert-Equal ($lines -contains 'display.parent=other') $true 'other parent'
        Assert-Equal ($lines -contains 'display.problem=unknown') $true 'unknown problem'
        Assert-Equal ($lines -contains 'display.state=error') $true 'error state'
        Assert-Equal ($lines -contains 'display.protected=yes') $true 'protected'
        Assert-True (!(($lines -join "`n").Contains('Property query failed'))) 'Query exception leaked'
    }
}

Invoke-Test 'diagnose reports unknown parent property as unknown occupancy' {
    Invoke-Isolated 'cast-drivers' 'diagnose' {
        $ownerValues = New-CastOwnerValues @($displayPackage)
        . Set-CastDiagnosticMocks -OwnerPath $owner -Packages @($displayPackage) -OwnerValues $ownerValues `
            -ActiveDevices @([pscustomobject]@{
                InstanceId = 'DISPLAY-ACTIVE'
                HardwareID = @('Xiaomi\VirtualDisplayDriver')
                Service = 'VirtualDisplayDriver'
            }) `
            -Properties @{
                'DISPLAY-ACTIVE|DEVPKEY_Device_DriverInfPath' = $displayPackage.Name
                'DISPLAY-ACTIVE|DEVPKEY_Device_ProblemCode' = [uint32]0
            }
        $lines = @(& $script:diagnoseBlock)
        Assert-Equal ($lines -contains 'display.parent=unknown') $true 'unknown parent'
        Assert-Equal ($lines -contains 'display.state=unknown') $true 'unknown state'
        Assert-Equal ($lines -contains 'display.protected=yes') $true 'protected'
    }
}

Invoke-Test 'diagnose separates staged packages from unenumerated endpoints' {
    Invoke-Isolated 'cast-drivers' 'diagnose' {
        $ownerValues = New-CastOwnerValues @($displayPackage, $audioPackage)
        . Set-CastDiagnosticMocks -OwnerPath $owner -Packages @($displayPackage, $audioPackage) `
            -OwnerValues $ownerValues -ActiveDevices @()
        $lines = @(& $script:diagnoseBlock)
        Assert-Equal ($lines -contains 'display.state=not-enumerated') $true 'display state'
        Assert-Equal ($lines -contains 'display.repository=managed') $true 'display repository'
        Assert-Equal ($lines -contains 'display.protected=no') $true 'display protection'
        Assert-Equal ($lines -contains 'audio.state=not-enumerated') $true 'audio state'
        Assert-Equal ($lines -contains 'audio.repository=managed') $true 'audio repository'
        Assert-Equal ($lines -contains 'audio.protected=no') $true 'audio protection'
    }
}

Invoke-Test 'diagnose reports missing packages and refuses non-cast groups' {
    Invoke-Isolated 'cast-drivers' 'diagnose' {
        . Set-CastDiagnosticMocks -OwnerPath $owner -OwnerExists $false -Packages @() -ActiveDevices @()
        $lines = @(& $script:diagnoseBlock)
        Assert-Equal ($lines -contains 'display.state=not-enumerated') $true 'display state'
        Assert-Equal ($lines -contains 'display.repository=none') $true 'display repository'
        Assert-Equal ($lines -contains 'audio.repository=none') $true 'audio repository'
    }
    Invoke-Isolated 'pad-drivers' 'diagnose' {
        Assert-Throws { & $script:diagnoseBlock } 'Unsupported diagnostic group.'
    }
}

foreach ($existing in 'VirtualAudio','VirtualDisplayDriver') {
    Invoke-Test "preserve $existing when supplementing and removing the other cast package" {
        Invoke-Isolated 'cast-drivers' 'install' {
            . Set-InstallMocks
            $keep, $add = if ($existing -eq 'VirtualAudio') {
                $script:castAudio, $script:castDisplay
            } else {
                $script:castDisplay, $script:castAudio
            }
            $script:packages = @($keep)
            $state = Get-PadState
            Assert-Equal (& $script:installBlock) 'installed'
            Assert-Equal @(Get-Calls '/add-driver').Count 1
            Assert-Equal $script:ownerRecord.Values["Reuse$existing"] (Get-PadIdentity $keep)
            Assert-Equal $script:ownerRecord.Values[$add.Service] (Get-PadIdentity $add)
            $action = 'remove'
            Remove-Item -LiteralPath Function:Invoke-PadTool
            . Set-RemovalMocks -Packages $script:packages -OwnerValues $script:ownerRecord.Values
            Assert-Equal (& $script:removeBlock) 'external-cast'
            Assert-Equal ($script:deletedPackages -join ',') $add.Name
        }
    }
}

Invoke-Test 'matching external camera needs no second package or ownership key' {
    Invoke-Isolated 'camera-drivers' 'install' {
        . Set-InstallMocks
        $script:packages = @($script:cameraPackage)
        $state = Get-PadState
        Assert-Equal $state 'external-camera'
        Assert-Equal (& $script:installBlock) 'external-camera'
        Assert-Equal $script:pnpCalls.Count 0
        Assert-Equal $script:ownerExists $false
    }
}

Invoke-Test 'older camera survives a managed addition and removal' {
    Invoke-Isolated 'camera-drivers' 'install' {
        . Set-InstallMocks
        $old = New-Package 'VirtualCamera' 'oem75.inf' 'virtualcamera.inf_amd64_68e8c8323936db73'
        $script:packages = @($old)
        $state = Get-PadState
        Assert-Equal (& $script:installBlock) 'installed'
        $action = 'remove'
        Remove-Item -LiteralPath Function:Invoke-PadTool
        . Set-RemovalMocks -Packages $script:packages -OwnerValues $script:ownerRecord.Values
        Assert-Equal (& $script:removeBlock) 'external-camera'
        Assert-Equal ($script:deletedPackages -join ',') 'oem22.inf'
    }
}

Invoke-Test 'recycled published INF is not mistaken for saved package' {
    Invoke-Isolated 'pad-drivers' 'install' {
        . Set-InstallMocks
        $script:packages = @($script:oldHid)
        $state = Get-PadState
        Assert-Equal (& $script:installBlock) 'installed'
        $script:oldHid.Package = 'virtualhid.inf_amd64_replaced'
        Assert-Equal (Get-PadState) 'changed'
    }
}

Invoke-Test 'HID failure leaves only the newly added bus available for cleanup' {
    Invoke-Isolated 'pad-drivers' 'install' {
        . Set-InstallMocks
        $script:packages = @($script:oldHid)
        $script:hidPackage = $null
        $state = Get-PadState
        Assert-Throws { & $script:installBlock } 'HID failed'
        Assert-Equal (Get-PadState) 'partial'
        Assert-Equal $script:ownerRecord.Values.Instance 'ROOT-BUS'
        Assert-Equal $script:ownerRecord.Values.XiaomiBusEnumerator (Get-PadIdentity $script:busPackage)
        Assert-Equal $script:ownerRecord.Values.VirtualHID $null
    }
}

Invoke-Test 'live orphan HID prevents installing another bus' {
    Invoke-Isolated 'pad-drivers' 'install' {
        . Set-InstallMocks
        $script:packages = @($script:oldHid)
        $script:allDevices = @([pscustomobject]@{HardwareID=@('Xiaomi\VirtualHID'); Service='VirtualHID'})
        $state = Get-PadState
        Assert-Equal $state 'external'
        Assert-Throws { & $script:installBlock } 'Existing driver state: external'
        Assert-Equal $script:pnpCalls.Count 0
    }
}

Invoke-Test 'new package differing from signed source is never claimed' {
    Invoke-Isolated 'pad-drivers' 'install' {
        . Set-InstallMocks
        $script:hidPackage.Package = 'virtualhid.inf_unexpected'
        $state = Get-PadState
        Assert-Throws { & $script:installBlock } 'Unexpected driver package: VirtualHID'
        Assert-Equal $script:ownerRecord.Values.VirtualHID $null
        Assert-Equal (Get-PadState) 'changed'
    }
}

Invoke-Test 'install refuses existing state' {
    Invoke-Isolated 'cast-drivers' 'install' {
        $state = 'installed'
        Assert-Throws { & $script:installBlock } 'Existing driver state: installed'
    }
}

Invoke-Test 'remove refuses external state' {
    Invoke-Isolated 'cast-drivers' 'remove' {
        $state = 'external'
        Assert-Throws { & $script:removeBlock } 'Cannot remove driver state: external'
    }
}

Invoke-Test 'pnputil restart code records pending' {
    Invoke-Isolated 'cast-drivers' 'remove' {
        function MockPnp {
            $global:LASTEXITCODE = 3010
        }
        Invoke-PadTool $pnp @('/delete-driver', 'oem10.inf')
        Assert-Equal $script:restartRequired $true 'restart flag'
    }
}

Invoke-Test 'devcon restart code records pending' {
    Invoke-Isolated 'pad-drivers' 'remove' {
        function MockDevcon {
            $global:LASTEXITCODE = 1
        }
        Invoke-PadTool 'MockDevcon' @('install', 'offline.inf', 'Root\Offline')
        Assert-Equal $script:restartRequired $true 'restart flag'
    }
}

Invoke-Test 'pnputil failure throws' {
    Invoke-Isolated 'cast-drivers' 'remove' {
        function MockPnp {
            $global:LASTEXITCODE = 5
        }
        Assert-Throws { Invoke-PadTool $pnp @('/delete-driver', 'oem10.inf') } 'Driver operation failed (5)*'
    }
}

Invoke-Test 'offline vendor display WUDFRd is removed' {
    Invoke-Isolated 'cast-drivers' 'remove' {
        $ownerValues = New-CastOwnerValues @($displayPackage, $audioPackage)
        . Set-RemovalMocks -Packages @($displayPackage, $audioPackage) -OwnerValues $ownerValues `
            -AllDevices @([pscustomobject]@{
                HardwareID = @('Xiaomi\VirtualDisplayDriver')
                Service = 'WUDFRd'
                InstanceId = 'DISPLAY-OFFLINE'
                Present = $false
            }) `
            -Properties @{
                'DISPLAY-OFFLINE|DEVPKEY_Device_Parent' = 'ROOT-BUS'
                'DISPLAY-OFFLINE|DEVPKEY_Device_DriverInfPath' = $displayPackage.Name
            } `
            -BusValues @{ Managed = '1'; Instance = 'ROOT-BUS' }
        Assert-Isolated
        $result = & $script:removeBlock
        Assert-Equal $result 'missing' 'result'
        $removeCalls = @(Get-Calls '/remove-device')
        Assert-Equal $removeCalls.Count 1 'remove count'
        Assert-Equal $removeCalls[0].Arguments[1] 'DISPLAY-OFFLINE' 'removed device'
    }
}

Invoke-Test 'offline generic display WUDFRd is removed' {
    Invoke-Isolated 'cast-drivers' 'remove' {
        $ownerValues = New-CastOwnerValues @($displayPackage, $audioPackage)
        . Set-RemovalMocks -Packages @($displayPackage, $audioPackage) -OwnerValues $ownerValues `
            -AllDevices @([pscustomobject]@{
                HardwareID = @('VirtualDisplayDriver')
                Service = 'WUDFRd'
                InstanceId = 'DISPLAY-GENERIC'
                Present = $false
            }) `
            -Properties @{
                'DISPLAY-GENERIC|DEVPKEY_Device_Parent' = 'ROOT-BUS'
                'DISPLAY-GENERIC|DEVPKEY_Device_DriverInfPath' = $displayPackage.Name
            } `
            -BusValues @{ Managed = '1'; Instance = 'ROOT-BUS' }
        Assert-Isolated
        $result = & $script:removeBlock
        Assert-Equal $result 'missing' 'result'
        $removeCalls = @(Get-Calls '/remove-device')
        Assert-Equal $removeCalls.Count 1 'remove count'
        Assert-Equal $removeCalls[0].Arguments[1] 'DISPLAY-GENERIC' 'removed device'
    }
}

Invoke-Test 'external service device is preserved' {
    Invoke-Isolated 'cast-drivers' 'remove' {
        $ownerValues = New-CastOwnerValues @($displayPackage, $audioPackage)
        . Set-RemovalMocks -Packages @($displayPackage, $audioPackage) -OwnerValues $ownerValues `
            -AllDevices @(
                [pscustomobject]@{
                    HardwareID = @('Xiaomi\VirtualDisplayDriver')
                    Service = 'OtherVendorService'
                    InstanceId = 'DISPLAY-EXTERNAL'
                    Present = $false
                },
                [pscustomobject]@{
                    HardwareID = @('USB\VID_FFFF')
                    Service = 'OtherVendorService'
                    InstanceId = 'USB-EXTERNAL'
                    Present = $false
                }
            ) `
            -Properties @{} `
            -BusValues @{ Managed = '1'; Instance = 'ROOT-BUS' }
        Assert-Isolated
        $result = & $script:removeBlock
        Assert-Equal $result 'missing' 'result'
        Assert-Equal @(Get-Calls '/remove-device').Count 0 'remove count'
    }
}

Invoke-Test 'WUDFRd is not accepted for virtual audio' {
    Invoke-Isolated 'cast-drivers' 'remove' {
        $ownerValues = New-CastOwnerValues @($displayPackage, $audioPackage)
        . Set-RemovalMocks -Packages @($displayPackage, $audioPackage) -OwnerValues $ownerValues `
            -AllDevices @([pscustomobject]@{
                HardwareID = @('Xiaomi\VirtualAudio')
                Service = 'WUDFRd'
                InstanceId = 'AUDIO-EXTERNAL'
                Present = $false
            }) `
            -Properties @{} `
            -BusValues @{ Managed = '1'; Instance = 'ROOT-BUS' }
        Assert-Isolated
        $result = & $script:removeBlock
        Assert-Equal $result 'missing' 'result'
        Assert-Equal @(Get-Calls '/remove-device').Count 0 'remove count'
    }
}

Invoke-Test 'device with another parent is preserved' {
    Invoke-Isolated 'cast-drivers' 'remove' {
        $ownerValues = New-CastOwnerValues @($displayPackage, $audioPackage)
        . Set-RemovalMocks -Packages @($displayPackage, $audioPackage) -OwnerValues $ownerValues `
            -AllDevices @([pscustomobject]@{
                HardwareID = @('Xiaomi\VirtualDisplayDriver')
                Service = 'WUDFRd'
                InstanceId = 'DISPLAY-OTHER-PARENT'
                Present = $false
            }) `
            -Properties @{
                'DISPLAY-OTHER-PARENT|DEVPKEY_Device_Parent' = 'OTHER-BUS'
            } `
            -BusValues @{ Managed = '1'; Instance = 'ROOT-BUS' }
        Assert-Isolated
        $result = & $script:removeBlock
        Assert-Equal $result 'missing' 'result'
        Assert-Equal @(Get-Calls '/remove-device').Count 0 'remove count'
    }
}

Invoke-Test 'device driver identity mismatch aborts removal' {
    Invoke-Isolated 'cast-drivers' 'remove' {
        $ownerValues = New-CastOwnerValues @($displayPackage, $audioPackage)
        . Set-RemovalMocks -Packages @($displayPackage, $audioPackage) -OwnerValues $ownerValues `
            -AllDevices @([pscustomobject]@{
                HardwareID = @('Xiaomi\VirtualDisplayDriver')
                Service = 'WUDFRd'
                InstanceId = 'DISPLAY-STALE'
                Present = $false
            }) `
            -Properties @{
                'DISPLAY-STALE|DEVPKEY_Device_Parent' = 'ROOT-BUS'
                'DISPLAY-STALE|DEVPKEY_Device_DriverInfPath' = 'oem99.inf'
            } `
            -BusValues @{ Managed = '1'; Instance = 'ROOT-BUS' }
        Assert-Isolated
        Assert-Throws { & $script:removeBlock } 'Virtual device driver identity changed.'
        Assert-Equal @(Get-Calls '/remove-device').Count 0 'remove count'
        Assert-Equal @(Get-Calls '/delete-driver').Count 0 'delete count'
    }
}

Invoke-Test 'present virtual display aborts removal' {
    Invoke-Isolated 'cast-drivers' 'remove' {
        $ownerValues = New-CastOwnerValues @($displayPackage, $audioPackage)
        . Set-RemovalMocks -Packages @($displayPackage, $audioPackage) -OwnerValues $ownerValues `
            -AllDevices @([pscustomobject]@{
                HardwareID = @('Xiaomi\VirtualDisplayDriver')
                Service = 'WUDFRd'
                InstanceId = 'DISPLAY-PRESENT'
                Present = $true
            }) `
            -Properties @{
                'DISPLAY-PRESENT|DEVPKEY_Device_Parent' = 'ROOT-BUS'
            } `
            -BusValues @{ Managed = '1'; Instance = 'ROOT-BUS' }
        Assert-Isolated
        Assert-Throws { & $script:removeBlock } 'A matching virtual device is present.'
        Assert-Equal @(Get-Calls '/remove-device').Count 0 'remove count'
    }
}

Invoke-Test 'changed owner blocks removal' {
    Invoke-Isolated 'cast-drivers' 'remove' {
        $ownerValues = @{ Managed = '1'; VendorOwner = 'user' }
        $script:ownerRecord = New-OwnerRecord $ownerValues
        $script:ownerExists = $true
        function Test-Path {
            param([string]$LiteralPath)
            $LiteralPath -eq $owner
        }
        function Get-Item {
            param([string]$LiteralPath)
            $script:ownerRecord
        }
        $state = Get-PadState
        Assert-Equal $state 'changed' 'state'
        Assert-Throws { & $script:removeBlock } 'Cannot remove driver state: changed'
        Assert-Equal @(Get-Calls '/delete-driver').Count 0 'delete count'
    }
}

Invoke-Test 'pad bus with another child aborts removal' {
    Invoke-Isolated 'pad-drivers' 'remove' {
        $busPackage = New-Package 'XiaomiBusEnumerator' 'oem20.inf' 'xiaomibusenumerator.inf_amd64_offline'
        $hidPackage = New-Package 'VirtualHID' 'oem21.inf' 'virtualhid.inf_amd64_offline'
        $ownerValues = @{
            Managed = '1'
            XiaomiBusEnumerator = "$($busPackage.Name)|$($busPackage.Package)"
            VirtualHID = "$($hidPackage.Name)|$($hidPackage.Package)"
            Instance = 'ROOT-BUS'
        }
        $busDevice = [pscustomobject]@{
            DeviceID = 'ROOT-BUS'
            HardwareID = @('Root\XiaomiBusEnumerator')
            Service = 'XiaomiBusEnumerator'
        }
        . Set-RemovalMocks -Packages @($busPackage, $hidPackage) -OwnerValues $ownerValues `
            -PadDevices @($busDevice) -AllDevices @($busDevice) `
            -Properties @{
                'ROOT-BUS|DEVPKEY_Device_DriverInfPath' = 'oem20.inf'
                'ROOT-BUS|DEVPKEY_Device_Children' = @('CHILD-HID', 'CHILD-OTHER')
                'CHILD-HID|DEVPKEY_Device_HardwareIds' = @('Xiaomi\VirtualHID')
                'CHILD-OTHER|DEVPKEY_Device_HardwareIds' = @('USB\VID_FFFF')
            }
        Assert-Isolated
        Assert-Throws { & $script:removeBlock } 'The virtual bus has other devices.'
        Assert-Equal @(Get-Calls '/remove-device').Count 0 'remove count'
    }
}

Invoke-Test 'pad removal removes managed HID child and bus' {
    Invoke-Isolated 'pad-drivers' 'remove' {
        $busPackage = New-Package 'XiaomiBusEnumerator' 'oem20.inf' 'xiaomibusenumerator.inf_amd64_offline'
        $hidPackage = New-Package 'VirtualHID' 'oem21.inf' 'virtualhid.inf_amd64_offline'
        $ownerValues = @{
            Managed = '1'
            XiaomiBusEnumerator = "$($busPackage.Name)|$($busPackage.Package)"
            VirtualHID = "$($hidPackage.Name)|$($hidPackage.Package)"
            Instance = 'ROOT-BUS'
        }
        $busDevice = [pscustomobject]@{
            DeviceID = 'ROOT-BUS'
            HardwareID = @('Root\XiaomiBusEnumerator')
            Service = 'XiaomiBusEnumerator'
        }
        $childDevice = [pscustomobject]@{
            HardwareID = @('Xiaomi\VirtualHID')
            Service = 'VirtualHID'
            InstanceId = 'CHILD-HID'
            Present = $true
        }
        . Set-RemovalMocks -Packages @($busPackage, $hidPackage) -OwnerValues $ownerValues `
            -PadDevices @($busDevice) -AllDevices @($busDevice, $childDevice) `
            -Properties @{
                'ROOT-BUS|DEVPKEY_Device_DriverInfPath' = 'oem20.inf'
                'ROOT-BUS|DEVPKEY_Device_Children' = @('CHILD-HID')
                'CHILD-HID|DEVPKEY_Device_HardwareIds' = @('Xiaomi\VirtualHID')
                'CHILD-HID|DEVPKEY_Device_Parent' = 'ROOT-BUS'
                'CHILD-HID|DEVPKEY_Device_DriverInfPath' = $hidPackage.Name
            }
        Assert-Isolated
        $result = & $script:removeBlock
        Assert-Equal $result 'missing' 'result'
        $removeCalls = @(Get-Calls '/remove-device')
        Assert-Equal $removeCalls.Count 2 'remove count'
        Assert-Equal $removeCalls[0].Arguments[1] 'CHILD-HID' 'child removal'
        Assert-Equal $removeCalls[1].Arguments[1] 'ROOT-BUS' 'bus removal'
    }
}

Invoke-Test 'package identity mismatch aborts removal' {
    Invoke-Isolated 'cast-drivers' 'remove' {
        $ownerValues = New-CastOwnerValues @($displayPackage, $audioPackage)
        $ownerValues['VirtualDisplayDriver'] = 'oem99.inf|virtualdisplaydriver.inf_amd64_stale'
        . Set-RemovalMocks -Packages @($displayPackage, $audioPackage) -OwnerValues $ownerValues `
            -BusValues @{ Managed = '1'; Instance = 'ROOT-BUS' }
        Assert-Isolated
        Assert-Throws { & $script:removeBlock } 'Driver package identity changed.'
        Assert-Equal @(Get-Calls '/delete-driver').Count 0 'delete count'
        Assert-Equal $script:ownerExists $true 'owner'
    }
}

Invoke-Test 'restart required after removal reports pending' {
    Invoke-Isolated 'cast-drivers' 'remove' {
        $ownerValues = New-CastOwnerValues @($displayPackage, $audioPackage)
        . Set-RemovalMocks -Packages @($displayPackage, $audioPackage) -OwnerValues $ownerValues `
            -ExitCodes @(0, 3010) `
            -BusValues @{ Managed = '1'; Instance = 'ROOT-BUS' }
        Assert-Isolated
        $result = & $script:removeBlock
        Assert-Equal $result 'pending' 'result'
        Assert-Equal $script:restartRequired $true 'restart flag'
        Assert-Equal $script:ownerExists $false 'owner'
    }
}

try {
    $exitCode = if ($script:failures.Count) { 1 } else { 0 }
} finally {
    foreach ($environmentName in $originalEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($environmentName, $originalEnvironment[$environmentName], 'Process')
    }
}

if ($script:failures.Count) {
    foreach ($failure in $script:failures) {
        Write-Host "FAIL $failure" -ForegroundColor Red
    }
    Write-Host "$($script:failures.Count) driver test(s) failed; $($script:passed) passed."
    exit $exitCode
}

Write-Host "$($script:passed) driver tests passed."
