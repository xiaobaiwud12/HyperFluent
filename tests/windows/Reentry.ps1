# Loaded only after Guest.ps1 has checked the disposable guest and evaluation window.
if ($env:COMPUTERNAME -cne 'HF-LAB' -or !$Serial -or $scenario -cne 'reentry' -or
    $build -ne 26100 -or $runtime -cne '6.0.2.47' -or
    (Get-CimInstance Win32_BIOS).SerialNumber -cne 'HyperFluentDisposable' -or
    $version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+-rc\.[1-9][0-9]?$' -or
    !(Test-Path "$PSScriptRoot\Source.txt")) { throw 'Requires disposable local Win11 RC diagnostic' }

$parent = Split-Path $managed
$journal = "$parent\.removing-$runtime"
$groups = 'pad-drivers','cast-drivers','camera-drivers'
$script:reentryReboot = $false

function Assert-Preserved([string]$Root) {
    foreach ($path in $sentinel, $accountFile, "$Root\external.txt") {
        Require ([IO.File]::ReadAllText($path) -ceq 'preserve') "preserved $([IO.Path]::GetFileName($path))"
    }
}

function Assert-ReentryOwnership($Expected) {
    $current = Get-StartupOwnershipSet
    Assert-SameOwnershipSet $current.Hf $Expected.Hf 'managed ownership'
    Assert-SameOwnershipSet $current.Oem $Expected.Oem 'original ownership'
    Assert-SameOwnershipSet $current.HfTasks $Expected.HfTasks 'managed tasks'
    Assert-SameOwnershipSet $current.OemTasks $Expected.OemTasks 'original tasks'
}

function Stop-PartialDeployment {
    $job = Start-Process $core -ArgumentList "--runtime $runtime setup $original $($groups -join ' ')" -PassThru -WindowStyle Hidden
    $pending = "$parent\.installing-$($job.Id)"
    Wait-For 'installer writing the private staging directory' {
        if ($job.HasExited) { throw "setup exited before interruption: $($job.ExitCode)" }
        if (Test-Path -LiteralPath $pending) {
            Get-ChildItem -LiteralPath $pending -File -Recurse | Where-Object Length -gt 0 | Select-Object -First 1
        }
    } 180 | Out-Null
    Require ($job.Path -ieq $core -and !(Test-Path $managed)) 'setup is still extracting before commit'
    $job.Kill()
    Require ($job.WaitForExit(20000) -and $job.ExitCode -ne 0 -and (Test-Path $pending) -and
        !(Test-Path $managed) -and !(Get-Service -Name $serviceNames -ErrorAction SilentlyContinue)) 'partial deployment never activated'
    Write-Stage "interrupted setup pid=$($job.Id) staging=.installing-$($job.Id)"
    return $job.Id
}

function Test-ProtectedRepair {
    $dll = "$managed\XiaomiPCManager.dll"
    $other = "$managed\xpmcli.exe"
    $saved = "$lab\saved-xpmcli.exe"
    $hash = (Get-FileHash -LiteralPath $dll).Hash
    [IO.File]::Move($dll, "$lab\saved-manager.dll")
    [IO.File]::Move($other, $saved)
    try {
        Core @('repair-manager',$original,'missing') -ExpectedError 'xpmcli.exe'
        Require (!(Test-Path $dll) -and !(Get-ChildItem -LiteralPath $managed -Force -Filter '.repair-*')) 'failed repair left target absent and staging clean'
        Assert-Preserved $managed
        Assert-ReentryOwnership $deployed
        Write-LifecycleSnapshot 'repair-rejected'
        Write-Stage 'reentry repair protected'
    } finally {
        [IO.File]::Move($saved, $other)
    }
    Core @('repair-manager',$original,'missing') | Out-Null
    Require ((Get-FileHash -LiteralPath $dll).Hash -ceq $hash) 'repair restored exact original manager DLL'
    Assert-ManagedDeployment
    Assert-ReentryOwnership $deployed
    Assert-Preserved $managed
    Write-Stage 'reentry repair recovered'
}

function Interrupt-FullRemoval {
    # Hold only the real journal against deletion. The core can read it and clean the
    # deployment, but cannot finalize the transaction until this handle is released.
    $log = "$lab\reentry-first-uninstall.log"
    $msi = Start-Process msiexec.exe -ArgumentList "/x $PSScriptRoot\Candidate.msi /qn /norestart /L*v $log" `
        -PassThru -WindowStyle Hidden
    Wait-For 'full removal journal committed' {
        if ($msi.HasExited) { throw "uninstall ended before checkpoint: $($msi.ExitCode)" }
        (Test-Path -LiteralPath $journal -PathType Leaf) -and
            !(Get-ChildItem -LiteralPath $parent -Filter '.removing-*.tmp' -Force)
    } 900 | Out-Null
    $hold = [IO.File]::Open($journal, 'Open', 'Read', 'ReadWrite')
    try {
        $record = [IO.File]::ReadAllText($journal) | ConvertFrom-Json
        $retained = "$managed-保留-$([uint32]$record.suffix)"
        Require ($msi.WaitForExit(900000) -and $msi.ExitCode -eq 1603) 'interrupted CompleteUninstall returned 1603'
        Write-LifecycleSnapshot 'removal-interrupted'
        $originalExists = Test-Path -LiteralPath $managed
        $renamed = Test-Path -LiteralPath $retained
        Write-Stage "removal state journal=$(Test-Path $journal) original=$originalExists retained=$renamed"
        Require (Select-String -LiteralPath $log -SimpleMatch 'CompleteUninstall' -Quiet) 'MSI invoked full cleanup'
        Require ((Test-Path $journal) -and ($originalExists -xor $renamed)) 'one recoverable deployment and its journal'
        Require (!(Get-Service -Name $serviceNames -ErrorAction SilentlyContinue)) 'managed services removed before interruption'
        if ($renamed) {
            Require (!(Test-Path "$retained\XiaomiPCManager.dll")) 'manager removed after rename'
            Assert-Preserved $retained
        } else {
            Assert-Preserved $managed
        }
        Assert-Installed
        Assert-Product Candidate $version
        Write-Stage 'reentry removal interrupted'
        return $retained
    } finally { $hold.Dispose() }
}

if (Test-Path $phase) {
    $checkpoint = [IO.File]::ReadAllText($phase) | ConvertFrom-Json
    Require ($checkpoint.version -ceq $version -and $checkpoint.suffix -match '^[1-9][0-9]*$') 'matching removal checkpoint'
    $retained = "$managed-保留-$($checkpoint.suffix)"
    Write-LifecycleSnapshot 'resumed-after-reboot'
    Require (!(Test-Path $exe) -and !(Test-Path $link) -and !(Test-Path $prefs) -and
        !(Test-Path $managed) -and !(Test-Path $journal) -and !(Get-Service -Name $serviceNames -ErrorAction SilentlyContinue)) 'application, journal and managed services removed'
    $installer = New-Object -ComObject WindowsInstaller.Installer
    Require ($installer.ProductState((Get-ProductCode Candidate)) -eq -1) 'MSI registration removed'
    Require (!(Test-Path (Split-Path $exe)) -and (Test-Path $cache)) 'application directory removed and external source retained'
    Require (!(Get-CimInstance Win32_SystemDriver | Where-Object Name -in 'VirtualAudio','VirtualDisplayDriver','VirtualHID','VirtualCamera','XiaomiBusEnumerator')) 'managed kernel services removed'
    Require (!(Get-PnpDevice | Where-Object {
        $_.HardwareID -match '^(ROOT\\XiaomiBusEnumerator|Xiaomi\\Virtual(Audio|DisplayDriver|HID|Camera)|VirtualDisplayDriver)$'
    })) 'managed virtual devices removed including offline devices'
    Assert-LifecycleHfRemoved
    Assert-Preserved $retained
    $staging = "$parent\.installing-$([uint32]$checkpoint.interruptedPid)"
    Write-Stage "abandoned setup staging after reboot=$(Test-Path -LiteralPath $staging)"
    Require (!(Get-ChildItem -LiteralPath $retained -Recurse -File -Force | Where-Object Name -in 'XiaomiPCManager.exe','XiaomiPCManager.dll','WorkloadTurbo_Light@500.png')) 'original payload removed from retained directory'
    Write-Stage 'reentry cleanup verified'
    return
}

Assert-Clean
Require (!(Test-Path $official) -and !(Test-Path $parent) -and !(Test-Path $cache) -and
    !(Get-Service -Name $serviceNames -ErrorAction SilentlyContinue)) 'no existing deployment or source cache'
[IO.File]::WriteAllText($sentinel,'preserve')
New-AccountFile
Install-Msi Candidate
Assert-Installed
Assert-Product Candidate $version
Assert-Payload
Require ((Core @('inspect',$original)).runtime -ceq $runtime) 'signed primary source'
foreach ($group in $groups) { Require ((Core @($group,'status')).state -eq 'missing') "$group absent before setup" }
$baseline = Get-StartupOwnershipSet
Write-LifecycleSnapshot 'before-interrupt'
$interruptedPid = Stop-PartialDeployment
Assert-Product Candidate $version
Assert-ReentryOwnership $baseline
Require ([IO.File]::ReadAllText($sentinel) -ceq 'preserve' -and
    [IO.File]::ReadAllText($accountFile) -ceq 'preserve') 'external files intact after interrupted setup'
Write-Stage 'reentry deployment interrupted'
Core (@('setup',$original) + $groups)
Assert-ManagedDeployment
Write-Stage "interrupted staging still present=$(Test-Path -LiteralPath "$parent\.installing-$interruptedPid")"
$deployed = Get-StartupOwnershipSet
[IO.File]::WriteAllText("$managed\external.txt",'preserve')
Write-LifecycleSnapshot 'redeployed'
Write-Stage 'reentry deployment recovered'
Test-ProtectedRepair
[void][IO.Directory]::CreateDirectory((Split-Path $cache))
Copy-Item -LiteralPath $original -Destination $cache
Write-LifecycleSnapshot 'before-uninstall'
$retained = Interrupt-FullRemoval
$preview = Core @('uninstall-preview',$cache)
Require ($preview.resuming -eq $true -and 'external.txt' -in $preview.preserved) 'core recognized retained deployment and external file'
Install-Msi Candidate /x @(0,3010)
Require (!(Test-Path $journal)) 'resumed MSI completed removal journal'
if (Test-Path $managed) {
    Require ($script:msiCode -eq 3010 -and !(Test-Path $retained)) 'original directory awaits reboot'
    $moves = (Get-ItemProperty -LiteralPath 'HKLM:\SYSTEM\CurrentControlSet\Control\Session Manager' -Name PendingFileRenameOperations).PendingFileRenameOperations
    $queued = $false
    for ($i = 0; $i + 1 -lt $moves.Count; $i += 2) {
        # Win11 26100 prefixes both paths of this MoveFileExW pair with *1.
        if ($moves[$i] -ieq "*1\??\$managed" -and $moves[$i+1] -ieq "*1\??\$retained") { $queued = $true }
    }
    Require $queued 'exact managed directory rename queued for reboot'
    Assert-Preserved $managed
} else {
    Assert-Preserved $retained
}
Write-Stage 'reentry removal resumed'
$next = @{ version = $version.ToString(); suffix = ($retained -split '-')[-1]; interruptedPid = $interruptedPid }
[IO.File]::WriteAllText($phase, ($next | ConvertTo-Json))
$saved = [IO.File]::ReadAllText($phase) | ConvertFrom-Json
Require ($saved.version -ceq $version -and "$managed-保留-$($saved.suffix)" -ceq $retained) 'serialized removal checkpoint'
$script:reentryReboot = $true
