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
} finally {
    [IO.Directory]::Delete($lab, $true)
}
