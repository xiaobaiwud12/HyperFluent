$ErrorActionPreference = 'Stop'
if ($env:COMPUTERNAME -ne 'HF-LAB' -or (Get-CimInstance Win32_BIOS).SerialNumber -cne '__LAB_SERIAL__') {
    throw 'Not an isolated HyperFluent guest'
}
$serial = [System.IO.Ports.SerialPort]::new('COM1', 115200)
$serial.Open()
try {
    $media = Get-CimInstance Win32_LogicalDisk -Filter 'DriveType=5' | Where-Object VolumeName -eq 'HFTEST'
    if (!$media) { throw 'No test disc' }
    $serial.WriteLine("HF BOOT $([Environment]::OSVersion.Version.Build)")
    & ($media.DeviceID + '\Guest.ps1') -Serial $serial
}
catch {
    $serial.WriteLine("HF FAIL at $($_.InvocationInfo.ScriptLineNumber): $($_.Exception.Message)")
    throw
}
finally {
    $serial.Close()
}
