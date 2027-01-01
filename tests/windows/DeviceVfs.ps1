# Dot-sourced only after the per-boot Guest.ps1 evaluation, OEM and elevation checks.
if ($env:COMPUTERNAME -cne 'HF-LAB' -or !$Serial -or $scenario -cne 'device-vfs' -or
    $build -ne 26100 -or $board.Manufacturer -cne 'Xiaomi' -or $board.Product -cne 'TM2420' -or
    (Get-CimInstance Win32_BIOS).SerialNumber -cne 'HyperFluent/Disposable' -or
    $runtime -cne '6.0.2.47' -or $version -cnotmatch '^\d+\.\d+\.\d+-rc\.[1-9]\d?$' -or
    !(Test-Path "$PSScriptRoot\Source.txt") -or ![Environment]::Is64BitProcess) {
    throw 'Requires a disposable Win11 device diagnostic'
}

$driver = 'VirtualFileSystem2'
$key = "HKLM:\SYSTEM\CurrentControlSet\Services\$driver"
$systemFile = "$env:SystemRoot\System32\drivers\$driver.sys"
$image = "\??\$systemFile"
$source = "$managed\MiSmartShare\Drivers\distfile\$driver.sys"
$library = "$managed\MiSmartShare\dokan2.dll"
$copy = "$lab\dokan2.dll"

function Assert-NoVfs([switch]$Retained) {
    $services = @(Get-CimInstance Win32_SystemDriver | Where-Object {
        $_.Name -in 'VirtualFileSystem2','VirtualFileSystem','dokan2' -or $_.PathName -like '*\VirtualFileSystem2.sys'
    })
    $file = Test-Path -LiteralPath $systemFile
    Write-Stage "device driver count=$($services.Count) key=$(Test-Path $key) file=$file"
    Require (!$services.Count -and !(Test-Path $key) -and $file -eq $Retained.IsPresent) 'expected VFS baseline'
}

function Assert-VfsFile {
    Require ((Get-FileHash -LiteralPath $source).Hash -ceq (Get-FileHash -LiteralPath $systemFile).Hash -and
        !((Get-Item -LiteralPath $systemFile).Attributes -band [IO.FileAttributes]::ReparsePoint)) 'same system VFS image'
}

function Assert-VfsRegistration {
    $config = Get-ItemProperty -LiteralPath $key
    $service = Get-CimInstance Win32_SystemDriver -Filter "Name='VirtualFileSystem2'"
    Write-Stage "device VFS state=$($service.State) type=$($config.Type) start=$($config.Start) error=$($config.ErrorControl) image=$($config.ImagePath)"
    Require ($config.ImagePath -ieq $image -and $config.Type -eq 2 -and $config.Start -eq 2 -and
        $config.ErrorControl -eq 0 -and !$config.Group -and !$config.DependOnService -and
        $service.State -eq 'Running') 'exact OEM VFS registration running'
    Assert-VfsFile
}

function Invoke-Probe([string]$Stage) {
    $signature = Get-AuthenticodeSignature -LiteralPath $copy
    Require ($signature.Status -eq 'Valid' -and $signature.SignerCertificate.GetNameInfo('SimpleName',$false) -ceq '北京小米智能科技有限公司' -and
        (Get-Item -LiteralPath $copy).VersionInfo.FileVersion -ceq '2.1.0.1000' -and
        (Get-FileHash -LiteralPath $copy).Hash -ceq (Get-FileHash -LiteralPath $library).Hash) 'same signed Xiaomi dokan2.dll 2.1.0.1000'
    [OemVfs]::Probe(($Stage -eq 'installed'), [Action[string]]{ param($line) Write-Stage "VFS $Stage $line" })
    Write-Stage "VFS complete $Stage"
}

Add-Type -TypeDefinition ([IO.File]::ReadAllText("$PSScriptRoot\OemVfs.cs"))
if (Test-Path -LiteralPath $phase) {
    Require ([IO.File]::ReadAllText($phase) -ceq "$scenario-$version-$runtime") 'VFS removal checkpoint'
    Assert-Installed
    Require ((Core @('verify',$managed)).runtime -eq $runtime) 'same HF deployment after restart'
    Assert-NoVfs -Retained
    Assert-VfsFile
    Write-Stage 'VFS registration absent image retained'
    Invoke-Probe 'removed'
    Write-Stage "PASS $scenario $version $build"
    shutdown.exe /s /t 0
    return
}

Assert-Clean
Assert-NoVfs
Require (!(Test-Path $official) -and !(Test-Path $managed) -and !(Test-Path $copy)) 'clean device guest'
[IO.File]::WriteAllText($sentinel,'preserve')
Install-Msi Candidate
Assert-Installed
Assert-Product Candidate $version
Assert-Payload
Require ((Core @('inspect',$original)).runtime -eq $runtime) 'signed primary installer'
Core @('setup',$original,'--device-service=TM2420') | Out-Null
Require ((Core @('verify',$managed)).runtime -eq $runtime) 'HF managed deployment verified'
Write-LifecycleSnapshot 'managed-vfs-baseline'
Write-Stage "device payload dll=$(Test-Path $library) sys=$(Test-Path $source)"
Assert-NoVfs
[IO.File]::Copy($library, $copy)
Write-Stage 'VFS baseline clean'
Invoke-Probe 'baseline'
$signature = Get-AuthenticodeSignature -LiteralPath $source
Write-Stage "device VFS source signature=$($signature.Status) version=$((Get-Item $source).VersionInfo.FileVersion)"
Require ($signature.Status -eq 'Valid' -and $signature.SignerCertificate.GetNameInfo('SimpleName',$false) -ceq 'Xiaomi Communications Co., Ltd.' -and
    (Get-Item $source).VersionInfo.FileVersion -ceq '2.1.0.1001') 'signed original VFS driver'
Assert-NoVfs
[IO.File]::Copy($source, $systemFile)
Assert-VfsFile
& "$env:SystemRoot\System32\sc.exe" create $driver type= filesys start= auto error= ignore binPath= $image
Require ($LASTEXITCODE -eq 0) "create VFS code=$LASTEXITCODE"
& "$env:SystemRoot\System32\sc.exe" start $driver
Require ($LASTEXITCODE -eq 0) "start VFS code=$LASTEXITCODE"
Assert-VfsRegistration
Write-Stage 'VFS only driver added'
Invoke-Probe 'installed'
Assert-VfsRegistration
& "$env:SystemRoot\System32\sc.exe" delete $driver
Require ($LASTEXITCODE -eq 0) "delete VFS code=$LASTEXITCODE"
Write-Stage 'VFS only driver deleted'
[IO.File]::WriteAllText($phase,"$scenario-$version-$runtime")
Write-Stage 'reboot before checking VFS removal'
shutdown.exe /r /t 0
