# Dot-sourced only after the per-boot Guest.ps1 evaluation, OEM and elevation checks.
if ($env:COMPUTERNAME -cne 'HF-LAB' -or !$Serial -or $scenario -cnotin 'device-vfs','device-vfs-cli','device-vfs-external','device-vfs-restart' -or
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

function Assert-DeploymentIdentity([string]$Stage) {
    Require ((Core @('verify',$managed)).runtime -ceq $runtime) "verified managed runtime $Stage"
    $id = & fsutil.exe file queryfileid $managed
    Require ($LASTEXITCODE -eq 0 -and $id -match '0x[0-9a-f]+') 'runtime directory file ID'
    $identity = "$lab\managed-id.txt"
    if ($Stage -eq 'previous') {
        [IO.File]::WriteAllText($identity,$id)
    } else {
        Require ($id -ceq [IO.File]::ReadAllText($identity)) 'original runtime directory retained'
    }
    $services = Core @('services','status')
    $expected = if ($Stage -eq 'restarted') { 'stopped' } else { 'running' }
    foreach ($name in $serviceNames) {
        $item = @($services | Where-Object name -eq $name)
        Require ($item.Count -eq 1 -and $item[0].startType -eq 3 -and
            $item[0].state -ceq $expected) "owned manual $name $($item.state) expected=$expected"
    }
    $device = @($services | Where-Object name -eq 'MiDeviceService')
    Require ($device.Count -eq 1 -and $device[0].startType -eq 2 -and $device[0].state -eq 'running') 'owned automatic MiDeviceService running'
    Write-Stage "VFS deployment $Stage"
}

function Invoke-Probe([string]$Stage) {
    $signature = Get-AuthenticodeSignature -LiteralPath $copy
    Require ($signature.Status -eq 'Valid' -and $signature.SignerCertificate.GetNameInfo('SimpleName',$false) -ceq '北京小米智能科技有限公司' -and
        (Get-Item -LiteralPath $copy).VersionInfo.FileVersion -ceq '2.1.0.1000' -and
        (Get-FileHash -LiteralPath $copy).Hash -ceq (Get-FileHash -LiteralPath $library).Hash) 'same signed Xiaomi dokan2.dll 2.1.0.1000'
    [OemVfs]::Probe(($Stage -eq 'installed'), [Action[string]]{
        param($line)
        Write-Stage "VFS $Stage $line"
        if ($scenario -eq 'device-vfs-cli' -and $line -ceq 'mounted=list/1') {
            Core @('vfs-drivers','remove') -ExpectedError '仍有挂载'
            Core @('uninstall-preview',$original) -ExpectedError '仍有挂载'
            Write-Stage 'VFS protected mount'
        }
    })
    Write-Stage "VFS complete $Stage"
}

Add-Type -TypeDefinition ([IO.File]::ReadAllText("$PSScriptRoot\OemVfs.cs"))
function Complete-VfsMsi {
    [IO.File]::Copy($source,"$lab\reference.sys")
    Invoke-ManagedRemoval
    Require ($script:msiCode -eq 3010) 'device MSI restart'
    [IO.File]::WriteAllText($phase, "msi-$scenario-$version-$runtime")
    Write-Stage 'reboot before checking VFS MSI removal'
    shutdown.exe /r /t 0
}

if (Test-Path -LiteralPath $phase) {
    if ($scenario -ne 'device-vfs' -and [IO.File]::ReadAllText($phase) -ceq "msi-$scenario-$version-$runtime") {
        $source = "$lab\reference.sys"
        Write-LifecycleSnapshot 'after-uninstall-restart'
        Assert-Removed
        if ($scenario -eq 'device-vfs-external') {
            Assert-VfsRegistration
            Write-Stage 'VFS external registration retained'
        } else {
            Assert-NoVfs -Retained
            Assert-VfsFile
            Write-Stage 'VFS MSI registration removed'
        }
        Write-Stage "PASS $scenario $version $build"
        shutdown.exe /s /t 0
        return
    }
    if ($scenario -eq 'device-vfs-restart') {
        Require ([IO.File]::ReadAllText($phase) -ceq "registered-$version-$runtime") 'VFS registered checkpoint'
        Assert-Installed
        Assert-Product Candidate $version
        Write-LifecycleSnapshot 'after-registered-restart'
        Assert-VfsRegistration
        Assert-DeploymentIdentity 'restarted'
        $state = (Core @('vfs-drivers','status')).state
        Write-Stage "VFS registered status=$state"
        Require ($state -ceq 'installed') 'registered driver still owned after restart'
        Invoke-Probe 'installed'
        Complete-VfsMsi
        return
    }
    Require ([IO.File]::ReadAllText($phase) -ceq "$scenario-$version-$runtime") 'VFS removal checkpoint'
    Assert-Installed
    Require ((Core @('verify',$managed)).runtime -eq $runtime) 'same HF deployment after restart'
    Assert-NoVfs -Retained
    Assert-VfsFile
    Write-Stage 'VFS registration absent image retained'
    Invoke-Probe 'removed'
    if ($scenario -eq 'device-vfs-cli') {
        Core @('services','start','XiaomiService','dist_service') | Out-Null
        Require ((Core @('vfs-drivers','status')).state -ceq 'missing') 'detached image reusable'
        Require ((Core @('vfs-drivers','install',$original)).state -ceq 'installed') 'reinstall with retained image'
        Assert-VfsRegistration
        Write-Stage 'VFS reinstalled'
        Complete-VfsMsi
        return
    }
    Write-Stage "PASS $scenario $version $build"
    shutdown.exe /s /t 0
    return
}

Assert-Clean
Assert-NoVfs
Require (!(Test-Path $official) -and !(Test-Path $managed) -and !(Test-Path $copy)) 'clean device guest'
[IO.File]::WriteAllText($sentinel,'preserve')
if ($scenario -eq 'device-vfs-restart') {
    Install-Msi Previous
    Assert-Product Previous '0.6.6'
    Require ((Core @('inspect',$original)).runtime -eq $runtime) 'previous signed primary installer'
    Core @('setup',$original,'--device-service=TM2420') | Out-Null
    Assert-DeploymentIdentity 'previous'
}
Install-Msi Candidate
Assert-Installed
Assert-Product Candidate $version
Assert-Payload
Require ((Core @('inspect',$original)).runtime -eq $runtime) 'signed primary installer'
if ($scenario -eq 'device-vfs-restart') {
    Assert-DeploymentIdentity 'upgraded'
} else {
    Core @('setup',$original,'--device-service=TM2420') | Out-Null
    Require ((Core @('verify',$managed)).runtime -eq $runtime) 'HF managed deployment verified'
}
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
if ($scenario -in 'device-vfs-cli','device-vfs-restart') {
    Require ((Core @('vfs-drivers','status')).state -ceq 'missing') 'initial VFS missing'
    Require ((Core @('vfs-drivers','install',$original)).state -ceq 'installed') 'VFS CLI install'
    Assert-VfsRegistration
    Require ((Core @('vfs-drivers','status')).state -ceq 'installed') 'VFS installed readback'
    Write-Stage 'VFS CLI installed'
    if ($scenario -eq 'device-vfs-restart') {
        [IO.File]::WriteAllText($phase,"registered-$version-$runtime")
        Write-Stage 'reboot before checking registered VFS'
        shutdown.exe /r /t 0
        return
    }
    Invoke-Probe 'installed'
    Core @('services','remove','XiaomiService','dist_service') | Out-Null
    Require (!(Get-Service -Name XiaomiService,dist_service -ErrorAction SilentlyContinue)) 'base services detached'
    Core @('uninstall',$original) -ExpectedError '请先移除托管文件服务驱动'
    Core @('vfs-drivers','remove') -VfsRestart
    Require ((Core @('vfs-drivers','status')).state -ceq 'pending') 'VFS pending status'
    Write-Stage 'VFS detached after base services'
    [IO.File]::WriteAllText($phase,"$scenario-$version-$runtime")
    Write-Stage 'reboot before checking VFS removal'
    shutdown.exe /r /t 0
    return
}
[IO.File]::Copy($source, $systemFile)
Assert-VfsFile
if ($scenario -eq 'device-vfs-external') {
    Require ((Core @('vfs-drivers','status')).state -ceq 'external') 'external image alone'
    Core @('vfs-drivers','install',$original) -ExpectedError 'external'
    Assert-NoVfs -Retained
    Write-Stage 'VFS external image protected'
}
& "$env:SystemRoot\System32\sc.exe" create $driver type= filesys start= auto error= ignore binPath= $image
Require ($LASTEXITCODE -eq 0) "create VFS code=$LASTEXITCODE"
& "$env:SystemRoot\System32\sc.exe" start $driver
Require ($LASTEXITCODE -eq 0) "start VFS code=$LASTEXITCODE"
Assert-VfsRegistration
if ($scenario -eq 'device-vfs-external') {
    Require ((Core @('vfs-drivers','status')).state -ceq 'external') 'external service'
    Require ((Core @('vfs-drivers','remove')).state -ceq 'external') 'no external removal'
    Assert-VfsRegistration
    Write-Stage 'VFS external service protected'
    Complete-VfsMsi
    return
}
Write-Stage 'VFS only driver added'
Invoke-Probe 'installed'
Assert-VfsRegistration
& "$env:SystemRoot\System32\sc.exe" delete $driver
Require ($LASTEXITCODE -eq 0) "delete VFS code=$LASTEXITCODE"
Write-Stage 'VFS only driver deleted'
[IO.File]::WriteAllText($phase,"$scenario-$version-$runtime")
Write-Stage 'reboot before checking VFS removal'
shutdown.exe /r /t 0
