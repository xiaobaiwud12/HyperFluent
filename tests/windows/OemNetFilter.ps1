# Guest.ps1 checks elevation, role, build and the evaluation window on each boot.
if ($env:COMPUTERNAME -cne 'HF-LAB' -or !$Serial -or $scenario -cne 'oem-netfilter' -or
    $build -ne 26100 -or $board.Manufacturer -cne 'Xiaomi' -or $board.Product -cne 'TM2420' -or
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

Assert-Clean
$client = "$clients\XiaomiPCManager"
$uninstaller = "$official\Uninstall.exe"
if (Test-Path -LiteralPath $phase) {
    Require ([IO.File]::ReadAllText($phase) -ceq "removed-$scenario-$runtime") 'matched OEM uninstall checkpoint'
    $final = Write-LifecycleSnapshot 'after-uninstall-restart'
    Require ($null -ne $final.Present) 'final OEM driver inventory'
    $result = if ($final.Present) { 'retained' } else { 'removed' }
    Require (!(Test-Path $client) -and !(Test-Path "$official\XiaomiPCManager.exe")) 'OEM client removed after reboot'
    Write-Stage "OEM control $result"
    Write-Stage "PASS $scenario $version $build"
    shutdown.exe /s /t 0
    return
}

$baseline = Write-LifecycleSnapshot 'baseline'
Require (!(Test-Path (Split-Path $official)) -and !(Test-Path $client) -and
    !(Get-Service -Name ($serviceNames + 'MiService','MiDeviceService') -ErrorAction SilentlyContinue) -and
    $baseline.Present -eq $false) 'clean OEM and network driver baseline'
Assert-XiaomiProgram $original 'Install.exe'
Write-Stage 'OEM control clean'
Install-Official | Out-Null
Assert-XiaomiProgram $uninstaller 'Uninstall.exe'
Require ((Get-ItemProperty $client).InstallPath.TrimEnd('\') -ieq $official) 'same installed OEM version directory'
Wait-For 'OEM netfilter2 loaded' {
    (Get-CimInstance Win32_SystemDriver -Filter "Name='netfilter2'").State -eq 'Running'
} 120 | Out-Null
$before = Write-LifecycleSnapshot 'before-uninstall'
Require $before.Active 'OEM driver active with matching package'
Write-Stage 'OEM control running'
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
