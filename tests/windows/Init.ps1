$ErrorActionPreference = 'Stop'
if ($env:COMPUTERNAME -ne 'HF-LAB' -or (Get-CimInstance Win32_BIOS).SerialNumber -cne '__LAB_SERIAL__') {
    throw 'Not an isolated HyperFluent guest'
}
$serial = [System.IO.Ports.SerialPort]::new('COM1', 115200)
$serial.Open()
try {
    $serial.WriteLine("HF INIT $([Environment]::OSVersion.Version)")
    $boot = 'C:\HyperFluentLab'
    New-Item -Path $boot -ItemType Directory | Out-Null
    Copy-Item -LiteralPath "$PSScriptRoot\Boot.ps1" -Destination $boot
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument '-NoProfile -ExecutionPolicy RemoteSigned -File C:\HyperFluentLab\Boot.ps1'
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User 'LabUser'
    Register-ScheduledTask -TaskName HyperFluentLab -User 'LabUser' -Action $action -Trigger $trigger -RunLevel Highest | Out-Null
    $role = if ('__LAB_SERIAL__' -ceq 'HyperFluent/Disposable') { ' device' }
    $serial.WriteLine("HF BASE READY $([Environment]::OSVersion.Version.Build)$role")
}
catch {
    $serial.WriteLine("HF FAIL Init: $($_.Exception.Message)")
    throw
}
finally {
    $serial.Close()
}
shutdown.exe /s /t 0
