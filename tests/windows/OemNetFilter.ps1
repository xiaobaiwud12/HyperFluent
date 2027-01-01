# Guest.ps1 checks elevation, role, build and the evaluation window on each boot.
$expectedBoard = if ($scenario -ceq 'oem-tm2424') { 'TM2424' } else { 'TM2420' }
if ($env:COMPUTERNAME -cne 'HF-LAB' -or !$Serial -or $scenario -cnotin 'oem-netfilter','oem-tm2424' -or
    $build -ne 26100 -or $board.Manufacturer -cne 'Xiaomi' -or $board.Product -cne $expectedBoard -or
    (Get-CimInstance Win32_BIOS).SerialNumber -cne 'HyperFluentDisposable' -or
    $runtime -cne '6.0.2.47' -or $version -cne $runtime -or !(Test-Path "$PSScriptRoot\Source.txt") -or
    (Test-Path "$PSScriptRoot\Candidate.msi") -or (Test-Path "$PSScriptRoot\Candidate.zip")) {
    throw 'Requires a disposable Win11 OEM control guest'
}

function Assert-XiaomiProgram([string]$Path, [string]$Name) {
    $info = (Get-Item -LiteralPath $Path).VersionInfo
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    Require ($signature.Status -eq 'Valid' -and $signature.SignerCertificate.GetNameInfo('SimpleName',$false) -ceq '北京小米智能科技有限公司' -and
        $info.FileVersion -ceq $runtime -and $info.OriginalFilename -ieq $Name) "signed OEM $Name $runtime"
}

function Write-OemConfiguration([string]$Stage) {
    $services = 'HKLM:\SYSTEM\CurrentControlSet\Services'
    foreach ($name in 'MiRemoteDeskService','XiaomiIoTSvc','VirtualFileSystem2','XiaomiEcIo','VirtualControlHID',
        'IoTDriver','MiServiceDaemon','xiaomisysmon','netfilter2','mtkwlex','MTKBTFilterx64','rtwlane601','RtkBtFilter','RtkBtManServ') {
        if (!(Test-Path -LiteralPath "$services\$name")) {
            Write-Stage "OEM $Stage $name absent"
            continue
        }
        $entry = Get-ItemProperty -LiteralPath "$services\$name"
        $command = $entry.ImagePath
        $image = (Get-InventoryCommandPath $command) -replace '^\\\?\?\\','' -replace '^\\SystemRoot\\',"$env:SystemRoot\"
        if ($image -like 'System32\*') { $image = "$env:SystemRoot\$image" }
        $exists = Test-Path -LiteralPath $image -PathType Leaf
        $dependencies = $entry.DependOnService -join ','
        Write-Stage "OEM $Stage $name type=$($entry.Type) start=$($entry.Start) delayed=$($entry.DelayedAutoStart) error=$($entry.ErrorControl) group=$($entry.Group) deps=$dependencies account=$($entry.ObjectName) exists=$exists command=$command"
        if ($name -eq 'MiRemoteDeskService') {
            $service = Get-CimInstance Win32_Service -Filter "Name='MiRemoteDeskService'"
            if ($service.ProcessId) {
                $process = Get-CimInstance Win32_Process -Filter "ProcessId=$($service.ProcessId)"
                Write-Stage "OEM $Stage remote state=$($service.State) process=$($process.CommandLine)"
            }
        }
        if ($name -eq 'VirtualFileSystem2') {
            $source = "$official\MiSmartShare\Drivers\distfile\VirtualFileSystem2.sys"
            $match = if ($exists -and (Test-Path -LiteralPath $source)) {
                (Get-FileHash -LiteralPath $image).Hash -ceq (Get-FileHash -LiteralPath $source).Hash
            } else { 'unknown' }
            Write-Stage "OEM $Stage VFS packageMatch=$match image=$image"
        }
    }
}

function Test-OemVfs([string]$Stage) {
    if (!(Test-Path -LiteralPath "$PSScriptRoot\OemVfs.cs")) { return }
    Require ($scenario -ceq 'oem-tm2424' -and [Environment]::Is64BitProcess) 'VFS control guest'
    $dll = "$lab\dokan2.dll"
    $record = "$lab\dokan2-reference.txt"
    $driver = Get-CimInstance Win32_SystemDriver -Filter "Name='VirtualFileSystem2'"
    if ($Stage -eq 'installed') {
        Require ($driver.State -eq 'Running' -and !(Test-Path -LiteralPath $dll)) 'VFS running before probe'
        $source = "$official\MiSmartShare\dokan2.dll"
        [IO.File]::WriteAllText($record, (Get-FileHash -LiteralPath $source).Hash)
        [IO.File]::Copy($source, $dll)
    } else {
        Require (!$driver -and !(Test-Path 'HKLM:\SYSTEM\CurrentControlSet\Services\VirtualFileSystem2')) 'VFS absent before control'
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $dll
    Require ($signature.Status -eq 'Valid' -and $signature.SignerCertificate.GetNameInfo('SimpleName',$false) -ceq '北京小米智能科技有限公司' -and
        (Get-Item -LiteralPath $dll).VersionInfo.FileVersion -ceq '2.1.0.1000' -and
        (Get-FileHash -LiteralPath $dll).Hash -ceq [IO.File]::ReadAllText($record)) 'same signed Xiaomi dokan2.dll 2.1.0.1000'
    Add-Type -TypeDefinition ([IO.File]::ReadAllText("$PSScriptRoot\OemVfs.cs"))
    [OemVfs]::Probe(($Stage -eq 'installed'), [Action[string]]{ param($line) Write-Stage "VFS $Stage $line" })
    Write-Stage "VFS complete $Stage"
}

Assert-Clean
$client = "$clients\XiaomiPCManager"
$uninstaller = "$official\Uninstall.exe"
$checkpoint = if (Test-Path -LiteralPath $phase) { [IO.File]::ReadAllText($phase) }
if ($checkpoint -ceq "removed-$scenario-$runtime") {
    $final = Write-LifecycleSnapshot 'after-uninstall-restart'
    Require ($null -ne $final.Present) 'final OEM driver inventory'
    $result = if ($final.Present) { 'retained' } else { 'removed' }
    Require (!(Test-Path $client) -and !(Test-Path "$official\XiaomiPCManager.exe")) 'OEM client removed after reboot'
    Test-OemVfs 'removed'
    Write-Stage "OEM control $result"
    Write-Stage "PASS $scenario $version $build"
    shutdown.exe /s /t 0
    return
}

if (Test-Path -LiteralPath $phase) {
    Require ($scenario -ceq 'oem-tm2424' -and $checkpoint -ceq "installed-$scenario-$runtime") 'matched OEM install checkpoint'
    Write-LifecycleSnapshot 'after-install-restart' | Out-Null
    Test-OemVfs 'installed'
} else {
    $baseline = Write-LifecycleSnapshot 'baseline'
    Require (!(Test-Path (Split-Path $official)) -and !(Test-Path $client) -and
        !(Get-Service -Name ($serviceNames + 'MiService','MiDeviceService') -ErrorAction SilentlyContinue) -and
        $baseline.Present -eq $false) 'clean OEM and network driver baseline'
    Assert-XiaomiProgram $original 'Install.exe'
    Write-Stage 'OEM control clean'
    Install-Official | Out-Null
    if ($scenario -eq 'oem-tm2424') {
        [IO.File]::WriteAllText($phase, "installed-$scenario-$runtime")
        Write-Stage 'reboot before checking OEM installation'
        shutdown.exe /r /t 0
        return
    }
}
Assert-XiaomiProgram $uninstaller 'Uninstall.exe'
Require ((Get-ItemProperty $client).InstallPath.TrimEnd('\') -ieq $official) 'same installed OEM version directory'
if ($scenario -eq 'oem-netfilter') {
    Wait-For 'OEM netfilter2 loaded' {
        (Get-CimInstance Win32_SystemDriver -Filter "Name='netfilter2'").State -eq 'Running'
    } 120 | Out-Null
    $before = Write-LifecycleSnapshot 'before-uninstall'
    Require $before.Active 'OEM driver active with matching package'
    Write-Stage 'OEM control running'
} else {
    Write-Stage 'OEM control installed TM2424'
}
$process = Start-Process -FilePath $uninstaller -ArgumentList '/Silent' -WorkingDirectory $official -PassThru
if (!$process.WaitForExit(900000)) { throw 'OEM uninstaller timed out' }
Write-Stage "OEM uninstaller exit $($process.ExitCode)"
Write-LifecycleSnapshot 'uninstaller-returned' | Out-Null
Require ($process.ExitCode -in 0,3010) 'OEM uninstaller returned successfully'
Wait-For 'OEM deregistration' { !(Test-Path -LiteralPath $client) } 300 | Out-Null
Write-LifecycleSnapshot 'after-uninstall' | Out-Null
Write-Stage 'OEM control uninstalled'
[IO.File]::WriteAllText($phase, "removed-$scenario-$runtime")
Write-Stage 'reboot before checking OEM removal'
shutdown.exe /r /t 0
