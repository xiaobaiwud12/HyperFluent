function Assert-DeploymentPreferences([string]$Mode) {
    $current = Get-ItemProperty -LiteralPath $prefs
    Require ($current.SetupMode -ceq $Mode -and $current.RuntimeVersion -ceq $runtime -and
        $current.ShareConsent -ceq $runtime) 'deployment mode, runtime and consent retained'
    Require ($current.Theme -eq 2 -and $current.KeepRunning -eq 0 -and
        $current.PSObject.Properties.Name -notcontains 'SetupDraft') 'theme and exit preference retained without setup draft'
}

function Assert-ManagedDeployment {
    $upgrade = $scenario -eq 'managed-upgrade'
    $expected = $serviceNames
    Require ((Core @('verify',$managed)).runtime -ceq $runtime) "verified managed runtime $runtime"
    if ($upgrade) {
        Require ((Core @('clients','status')).state -ceq 'registered') 'managed account and manager records'
        $expected += 'MiService'
    }
    foreach ($group in $groups) {
        $state = (Core @($group,'status')).state
        Require ($state -ceq 'installed') "$group state=$state"
    }
    # Observe automatic startup before the desktop can start or repair anything.
    Wait-For "all $($expected.Count) managed services running" {
        @(Get-Service -Name $expected | Where-Object Status -eq Running).Count -eq $expected.Count
    } 180 | Out-Null
    $services = Core @('services','status')
    foreach ($name in $expected) {
        $item = @($services | Where-Object name -eq $name)
        Require ($item.Count -eq 1 -and $item[0].state -ceq 'running' -and (!$upgrade -or $item[0].startType -eq 2)) `
            "owned $name state=$($item.state) startType=$($item.startType)"
    }
}

function Wait-ManagedServicesAfterExit {
    # On 19044 dist_service can exit with the host. Observe SCM recovery without starting it.
    $distName = (Get-Service dist_service).DisplayName
    $pending = Get-Service -Name $serviceNames | Where-Object Status -ne Running
    foreach ($service in $pending) { Write-Stage "after desktop exit $($service.Name) $($service.Status)" }
    # A first SCM snapshot can precede the failure. Revalidate the actual deployment after exit.
    Assert-ManagedDeployment
    Get-WinEvent -FilterHashtable @{LogName='System'; ProviderName='Service Control Manager'; Id=7031;
        StartTime=(Get-CimInstance Win32_OperatingSystem).LastBootUpTime} -ErrorAction SilentlyContinue |
        Where-Object { $_.Properties[0].Value -eq $distName } |
        ForEach-Object { Write-Stage "dist_service event 7031 at $($_.TimeCreated.ToString('HH:mm:ss.fff'))" }
}

function Open-DeploymentSettings($Window, [string]$Mode, [string]$Expected, [int]$Enabled = -1) {
    Wait-For 'desktop listening' { Find-Control $Window '独立互联已启动，正在监听设备和传输请求。' -ByName } | Out-Null
    Require ((Find-Control $Window Nav) -and !(Find-Control $Window SetupNext)) 'normal launch without setup'
    if ($Enabled -ge 0) {
        # v0.6.3 updates HomeFeatures at the end of the pending home page load.
        Wait-For 'previous home module count' {
            $modules = Find-Control $Window HomeFeatures
            $modules -and $modules.Current.Name -match "^已启用 $Enabled / [1-9]\d* 项$"
        } | Out-Null
        Write-Stage "ok previous home loaded with $Enabled enabled modules"
    }
    $settings = Wait-For 'settings' { Find-Control $Window Settings -ByName }
    $selection = $settings.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    $selection.Select()
    Wait-For 'interactive deployment settings' {
        $button = Find-Control $Window ConfigureButton
        $selection.Current.IsSelected -and $button -and $button.Current.IsEnabled -and
            !$button.Current.IsOffscreen -and $button.Current.HelpText -ceq "当前：$Mode"
    } | Out-Null
    Write-Stage "ok $Expected deployment settings opened"
}

function Start-DeploymentDesktop([string]$Mode, [string]$Root, [string]$Expected) {
    Assert-DeploymentPreferences $Mode
    Require (!(Get-Process XiaomiPCManager,MiSmartShareHost,HyperFluent.Desktop -ErrorAction SilentlyContinue)) 'no competing process'
    $desktop = Start-Process $exe -PassThru
    Assert-DeploymentDesktop $desktop $Mode $Root $Expected
    return $desktop
}

function Assert-DeploymentDesktop($Desktop, [string]$Mode, [string]$Root, [string]$Expected) {
    $window = App-Window $desktop
    Require ($desktop.Path -eq $exe -and $desktop.MainModule.FileVersionInfo.ProductVersion.Split('+')[0] -ceq $Expected) "normal launch $Expected"
    Wait-For 'interconnect host pipe' {
        if ($build -eq 26100) { Decline-Prompt 'Let Windows and apps access your location?' }
        [IO.Directory]::GetFiles('\\.\pipe\') -contains '\\.\pipe\xpm2_mi_smart_share_host_thrift_v1'
    } 120 | Out-Null
    if ($build -eq 19044) {
        Wait-For 'responsive deployment window' {
            $desktop.Refresh()
            $desktop.MainWindowHandle.ToInt64() -eq $window.Current.NativeWindowHandle -and
                $window.Current.IsEnabled -and !$window.Current.IsOffscreen -and $desktop.Responding
        } | Out-Null
    }
    Open-DeploymentSettings (Deployment-View $window) $Mode $Expected
    Assert-DeploymentPreferences $Mode
    $active = @(Get-CimInstance Win32_Process -Filter "Name='MiSmartShareHost.exe'")
    Require ($active.Count -eq 1 -and $active[0].ExecutablePath -eq "$Root\MiSmartShare\MiSmartShareHost.exe" -and
        $active[0].CommandLine -match "(?:^|\s)--owner-pid\s+$($desktop.Id)(?:\s|$)" -and
        !$desktop.HasExited -and !(Get-Process XiaomiPCManager -ErrorAction SilentlyContinue)) "live host owned by desktop pid=$($desktop.Id)"
}

function Install-AndLaunchUpgrade($Previous, [string]$Baseline) {
    . "$PSScriptRoot\Update.ps1" -HelpersOnly
    . "$PSScriptRoot\StartupRecovery.ps1" -StartupHelpersOnly
    $unlock = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock'
    if (!(Test-Path $unlock)) { New-Item $unlock | Out-Null }
    Set-ItemProperty $unlock AllowDevelopmentWithoutDevLicense 1 -Type DWord
    $extension = Join-Path (Split-Path $exe) 'MiDropExt'
    Add-AppxPackage -Register "$extension\AppxManifest.xml"
    Require ((Get-AppxPackage HyperFluent.MiDropExt).Version -eq "$Baseline.0") 'previous context menu registered'

    $since = [DateTime]::UtcNow.Ticks
    $msi = Start-Process msiexec.exe -ArgumentList "/i $PSScriptRoot\Candidate.msi /norestart /L*v $lab\finish.log" -PassThru
    Complete-InteractiveInstall -LaunchDesktop
    Require ($msi.WaitForExit(45000) -and $msi.ExitCode -eq 0 -and $Previous.HasExited) 'MSI upgraded and closed old desktop'
    $opened = Wait-For 'MSI launched desktop' { Get-Process HyperFluent.Desktop -ErrorAction SilentlyContinue }
    Assert-DeploymentDesktop $opened '接管互联' $official $version
    Wait-For 'context menu registration completed' { (Get-LoginStartupEvents $since) -contains '32/2' } | Out-Null
    $trace = @(Get-LoginStartupEvents $since)
    Write-Stage "MSI finish trace=$($trace -join ',')"
    Require (@($trace -eq '25/1').Count -eq 1 -and $trace -contains '20/2' -and
        [array]::IndexOf($trace,'20/2') -lt [array]::IndexOf($trace,'32/1')) 'first host ready before extension registration'
    $package = Get-AppxPackage HyperFluent.MiDropExt
    Require ($package.Version -eq (($version -split '-')[0] + '.0') -and $package.Status -eq 'Ok' -and
        $package.InstallLocation -eq $extension) 'updated context menu at installed path'
    Close-DeploymentDesktop $opened
}

function Close-DeploymentDesktop($Desktop) {
    # Get-Process does not retain a handle for a desktop launched by MSI or a task.
    $null = $Desktop.Handle
    $closed = $Desktop.CloseMainWindow()
    $exited = $closed -and $Desktop.WaitForExit(20000)
    if (!$exited -or $Desktop.ExitCode -ne 0) {
        Write-Stage "close pid=$($Desktop.Id) requested=$closed exited=$exited"
        if ($Desktop.HasExited) {
            Write-Stage "desktop exit code=$($Desktop.ExitCode)"
            Get-WinEvent -FilterHashtable @{LogName='Application'; StartTime=$Desktop.StartTime; Id=1000,1026} -ErrorAction SilentlyContinue |
                Where-Object { $_.Message -match 'HyperFluent\.Desktop' } |
                ForEach-Object {
                    if ($_.Id -eq 1000) { Write-Stage "fault $($_.Properties[3].Value) code=$($_.Properties[6].Value) pid=$($_.Properties[8].Value)" }
                    else { $_.Message -split "\r?\n" | Select-String 'Exception|at HyperFluent' | Select-Object -First 6 | ForEach-Object { Write-Stage $_.Line } }
                }
        }
        throw 'Failed: normal desktop exit'
    }
    Write-Stage "ok normal desktop exit pid=$($Desktop.Id) code=0"
    Wait-For 'owned host released' { !(Get-Process MiSmartShareHost -ErrorAction SilentlyContinue) } | Out-Null
}

function Stop-OriginalAutoRun {
    # The official installer starts a background client at the next logon.
    $client = Get-Process XiaomiPCManager -ErrorAction SilentlyContinue
    if (!$client) { return }
    $info = Get-CimInstance Win32_Process -Filter "Name='XiaomiPCManager.exe'"
    Require (@($info).Count -eq 1 -and $info.ProcessId -eq $client.Id -and
        $info.SessionId -eq (Get-Process -Id $PID).SessionId -and
        $info.ExecutablePath -eq "$official\XiaomiPCManager.exe" -and
        $info.CommandLine -eq ('"' + $info.ExecutablePath + '" --AutoRun=1') -and $client.MainWindowHandle -eq [IntPtr]::Zero -and
        !(Get-Process MiSmartShareHost -ErrorAction SilentlyContinue)) 'only the official background client at logon'
    $client | Stop-Process
    Require ($client.WaitForExit(20000)) 'official background client exited before takeover'
}

function Install-ManagedBaseline {
    Require (!(Test-Path $cache)) 'no existing cached installer'
    [IO.Directory]::CreateDirectory((Split-Path $cache)) | Out-Null
    Copy-Item -LiteralPath $original -Destination $cache
    $setup = @('setup',$cache,'--account') + $groups
    if ($build -eq 19044 -and $baseline -eq '0.6.3') {
        # The old core relies on system tar. Only use the signed-off ZIP core for provisioning.
        Write-Stage 'assisted provisioning with candidate ZIP core; original 0.6.3 will verify and reuse'
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = [IO.Compression.ZipFile]::OpenRead("$PSScriptRoot\Candidate.zip")
        try {
            $entry = $zip.GetEntry("HyperFluent-$version-win-x64/hyperfluent-core.exe")
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry,"$lab\provision.exe")
        } finally { $zip.Dispose() }
        & {
            $core = "$lab\provision.exe"
            Core $setup -AllowSetupRestart
        }
    } else {
        Write-Stage "native $baseline setup"
        Core $setup -AllowSetupRestart
    }
    Core (@('services','automatic') + $serviceNames)
}

function Test-DeploymentUpgrade {
    $takeover = $scenario -eq 'takeover-upgrade'
    $mode = if ($takeover) { '接管互联' } else { '独立部署' }
    $root = if ($takeover) { $official } else { $managed }
    $groups = 'pad-drivers','cast-drivers','camera-drivers'
    $state = "$lab\original.txt"
    $step = if (Test-Path $phase) { Get-Content $phase -Raw } else { 'install' }
    Write-Stage "deployment step $step"
    if ($step -eq 'install') {
        Assert-Clean
        Write-LifecycleSnapshot 'baseline'
        Require (!(Test-Path $managed) -and !(Test-Path $official) -and
            !(Get-Service -Name $serviceNames -ErrorAction SilentlyContinue)) 'no existing runtime or services'
        [IO.File]::WriteAllText($sentinel,'preserve')
        if (Test-Path "$PSScriptRoot\VcRedist.exe") { Install-VcRuntime }
        if ($takeover) { Install-Official }
        Install-Msi Previous
        $baseline = (Get-Item $exe).VersionInfo.ProductVersion.Split('+')[0]
        Require ([version](Get-MsiVersion $baseline) -lt [version](Get-MsiVersion $version) -and
            ($version -ne '0.6.4' -or $baseline -ceq '0.6.3')) "upgrade source $baseline"
        Assert-Product Previous $baseline
        Write-LifecycleSnapshot 'previous-installed'
        $source = Core @('inspect',$original)
        Require ($source.core -ceq $baseline -and $source.runtime -ceq $runtime) "original core and signed source $runtime"
        New-AccountFile
        if ($takeover) {
            Assert-OfficialRuntime
            [IO.File]::WriteAllText($state,(Official-State))
            $step = 'upgrade'
        } else {
            Install-ManagedBaseline
        }
    }
    switch -Exact ($step) {
        'install' { $next = 'upgrade' }
        'upgrade' {
            $baseline = (Get-Item $exe).VersionInfo.ProductVersion.Split('+')[0]
            Assert-Product Previous $baseline
            if (!$takeover) { Assert-ManagedDeployment }
            Configure-Deployment $mode $root -PreviousVersion $baseline
            if (!$takeover -and $build -eq 19044) {
                Wait-ManagedServicesAfterExit
            }
            $previous = Start-DeploymentDesktop $mode $root $baseline
            Write-LifecycleSnapshot 'previous-running'
            $images = "$managed\res\Image"
            $custom = "$images\CapsLock_Dark.png"
            $missing = "$images\WorkloadTurbo_Light@500.png"
            $testSupplement = !$takeover -and $baseline -in '0.6.5','0.6.6'
            if ($testSupplement) {
                Require ((Test-Path "$images\OSD_resource.7z") -and !(Test-Path $missing) -and
                    !(Test-Path $custom)) 'baseline has unexpanded OSD archive'
                [IO.File]::WriteAllText($custom, 'preserve')
            }
            if ($takeover -and $build -eq 26100) { Install-AndLaunchUpgrade $previous $baseline }
            else { Install-Msi Candidate }
            Require ($previous.HasExited) 'upgrade closed the running old desktop'
            Assert-Installed
            Assert-Product Candidate $version
            if ($testSupplement) {
                Require ((Get-Item $missing).Length -gt 0 -and [IO.File]::ReadAllText($custom) -ceq 'preserve') 'upgrade supplemented OSD without replacing custom image'
                Remove-Item -LiteralPath $custom
            }
            Assert-DeploymentPreferences $mode
            Require ((Get-Content $accountFile -Raw) -ceq 'preserve') 'account data retained'
            Write-LifecycleSnapshot 'upgraded'
            $next = 'verify'
        }
        'verify' {
            Assert-Installed
            Assert-Product Candidate $version
            Assert-Payload
            Write-LifecycleSnapshot 'upgraded-restart'
            Assert-DeploymentPreferences $mode
            if ($takeover) {
                Assert-OfficialRuntime
                $before = [IO.File]::ReadAllText($state)
                Require ((Official-State) -ceq $before -and !(Test-Path $managed)) 'original deployment retained'
                Stop-OriginalAutoRun
            } else {
                $source = Core @('inspect',$cache)
                # The Rust core reports CARGO_PKG_VERSION. The local RC suffix belongs to the desktop and MSI.
                $coreVersion = $version -creplace '-rc\.[1-9][0-9]?$', ''
                Require ($source.core -ceq $coreVersion -and $source.runtime -ceq $runtime) 'upgraded core and retained installer'
                Assert-ManagedDeployment
            }
            $desktop = Start-DeploymentDesktop $mode $root $version
            Close-DeploymentDesktop $desktop
            Assert-DeploymentPreferences $mode
            if ($takeover) { Remove-OfficialDesktop $before }
            else {
                Write-LifecycleSnapshot 'before-uninstall'
                Install-Msi Candidate /x @(0,3010)
            }
            $next = 'removed'
        }
        'removed' {
            Write-LifecycleSnapshot 'after-uninstall-restart'
            if ($takeover) {
                Assert-Clean
                Require ((Official-State) -ceq [IO.File]::ReadAllText($state) -and
                    (Test-Path "$official\XiaomiPCManager.exe") -and !(Test-Path $managed)) 'original installation retained after reboot'
            } else { Assert-Removed }
            Require ((Get-Content $sentinel -Raw) -ceq 'preserve' -and
                (Get-Content $accountFile -Raw) -ceq 'preserve') 'user and account files preserved'
            Write-Stage "PASS $scenario $version $build"
            shutdown.exe /s /t 0
            return
        }
        default { throw "Unknown deployment checkpoint: $step" }
    }
    [IO.File]::WriteAllText($phase,$next)
    Write-Stage "reboot before $next"
    shutdown.exe /r /t 0
}
