# Loaded only by the guarded Guest.ps1. The old deployment is real, its completed setup preferences are a fixture.
function Assert-ManagedPreferences {
    $current = Get-ItemProperty -LiteralPath $prefs
    Require ($current.SetupMode -ceq '独立部署' -and $current.RuntimeVersion -ceq $runtime -and
        $current.ShareConsent -ceq $runtime) 'standalone mode, runtime and consent retained'
    Require ($current.Theme -eq 2 -and $current.KeepRunning -eq 0 -and
        $current.PSObject.Properties.Name -notcontains 'SetupDraft') 'theme and exit preference retained without setup draft'
}

function Assert-ManagedDeployment {
    Require ((Core @('verify',$managed)).runtime -ceq $runtime) "verified managed runtime $runtime"
    Require ((Core @('clients','status')).state -ceq 'registered') 'managed account and manager records'
    foreach ($group in $groups) {
        $state = (Core @($group,'status')).state
        Require ($state -ceq 'installed') "$group state=$state"
    }
    # Observe automatic startup before the desktop can start or repair anything.
    $expected = $serviceNames + 'MiService'
    Wait-For 'six interconnect services and MiService running' {
        @(Get-Service -Name $expected | Where-Object Status -eq Running).Count -eq $expected.Count
    } 180 | Out-Null
    $services = Core @('services','status')
    foreach ($name in $expected) {
        $item = @($services | Where-Object name -eq $name)
        Require ($item.Count -eq 1 -and $item[0].startType -eq 2 -and $item[0].state -ceq 'running') `
            "owned automatic $name state=$($item.state) startType=$($item.startType)"
    }
}

function Start-ManagedDesktop([string]$ExpectedVersion) {
    Require ((Get-Item $exe).VersionInfo.ProductVersion.Split('+')[0] -ceq $ExpectedVersion) "desktop $ExpectedVersion"
    $desktop = Start-Process -FilePath $exe -PassThru
    $window = App-Window $desktop
    Require ((Find-Control $window Nav) -and !(Find-Control $window SetupNext)) 'normal launch without setup'
    if ($ExpectedVersion -eq '0.6.3') { Invoke-Control $window '确认开启' -ByName }
    Wait-For 'managed interconnect host pipe' {
        Decline-Prompt 'Let Windows and apps access your location?'
        [IO.Directory]::GetFiles('\\.\pipe\') -contains '\\.\pipe\xpm2_mi_smart_share_host_thrift_v1'
    } 120 | Out-Null
    $settings = Wait-For 'settings' { Find-Control $window Settings -ByName }
    $selection = $settings.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    $selection.Select()
    Wait-For 'interactive standalone settings' {
        $button = Find-Control $window ConfigureButton
        $selection.Current.IsSelected -and $button -and $button.Current.IsEnabled -and
            !$button.Current.IsOffscreen -and $button.Current.HelpText -ceq '当前：独立部署'
    } | Out-Null
    Write-Stage "ok $ExpectedVersion standalone settings opened"
    Assert-ManagedPreferences
    $active = @(Get-CimInstance Win32_Process -Filter "Name='MiSmartShareHost.exe'")
    Require ($active.Count -eq 1 -and $active[0].ExecutablePath -eq "$managed\MiSmartShare\MiSmartShareHost.exe" -and
        $active[0].CommandLine -match "(?:^|\s)--owner-pid\s+$($desktop.Id)(?:\s|$)" -and
        !$desktop.HasExited -and $desktop.Path -eq $exe) "live managed host owned by desktop pid=$($desktop.Id)"
    return $desktop
}

function Test-ManagedUpgrade {
    Require ($build -eq 26100 -and $version -ceq '0.6.4' -and $runtime -ceq '6.0.2.47') 'Win11 managed upgrade diagnostic'
    Write-Stage (Get-Content "$PSScriptRoot\Source.txt" -Raw)
    $groups = 'pad-drivers','cast-drivers','camera-drivers'
    $step = if (Test-Path $phase) { Get-Content $phase -Raw } else { 'install' }
    Write-Stage "diagnostic step $step"
    switch -Exact ($step) {
        'install' {
            Assert-Clean
            [IO.File]::WriteAllText($sentinel,'preserve')
            Install-VcRuntime
            Install-Msi Previous
            Require ((Get-Item $exe).VersionInfo.ProductVersion.Split('+')[0] -ceq '0.6.3') 'original 0.6.3 desktop'
            $source = Core @('inspect',$original)
            Require ($source.core -ceq '0.6.3' -and $source.runtime -ceq $runtime) "old core and signed installer $runtime"
            Require (!(Test-Path $cache)) 'no existing cached installer'
            [IO.Directory]::CreateDirectory((Split-Path $cache)) | Out-Null
            Copy-Item -LiteralPath $original -Destination $cache
            Core (@('setup',$cache,'--account') + $groups) -AllowSetupRestart
            Core (@('services','automatic') + $serviceNames)
            Write-Stage 'fixture: completed standalone preferences, no setup wizard or account sign-in'
            New-Item -Path $prefs -Force | Out-Null
            Set-ItemProperty $prefs SetupMode '独立部署'
            Set-ItemProperty $prefs RuntimeVersion $runtime
            Set-ItemProperty $prefs Theme 2 -Type DWord
            Set-ItemProperty $prefs KeepRunning 0 -Type DWord
            $next = 'upgrade'
        }
        'upgrade' {
            Assert-ManagedDeployment
            $previous = Start-ManagedDesktop '0.6.3'
            Install-Msi Candidate
            Require ($previous.HasExited) 'upgrade closed the running 0.6.3 desktop'
            Assert-Installed
            Assert-ManagedPreferences
            $next = 'verify'
        }
        'verify' {
            Assert-Installed
            Assert-ManagedPreferences
            $source = Core @('inspect',$cache)
            Require ($source.core -ceq $version -and $source.runtime -ceq $runtime) "upgraded core $version and retained installer $runtime"
            Assert-ManagedDeployment
            $desktop = Start-ManagedDesktop $version
            Require ($desktop.CloseMainWindow() -and $desktop.WaitForExit(20000) -and $desktop.ExitCode -eq 0) 'normal exit'
            Assert-ManagedPreferences
            Install-Msi Candidate /x @(0,3010)
            $next = 'removed'
        }
        'removed' {
            Assert-Removed
            Require ((Get-Content $sentinel -Raw) -ceq 'preserve') 'uninstall preserved user file contents'
            Write-Stage "DIAGNOSTIC PASS $scenario $version $build"
            shutdown.exe /s /t 0
            return
        }
        default { throw "Unknown managed upgrade checkpoint: $step" }
    }
    [IO.File]::WriteAllText($phase,$next)
    Write-Stage "reboot before $next"
    shutdown.exe /r /t 0
}
