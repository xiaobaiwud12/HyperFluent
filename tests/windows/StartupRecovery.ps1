# Executed after the real deployment wizard has exited.
param(
    [switch]$StartupHelpersOnly,
    [ValidateSet('Fault','LoginEnabled','LoginDisabled')][string]$Stage = 'Fault'
)
$ErrorActionPreference = 'Stop'

function Get-LoginStartupValue {
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Run')
    if (!$key) { return $null }
    try {
        if ($key.GetValueNames() -notcontains 'HyperFluent') { return $null }
        if ($key.GetValueKind('HyperFluent') -ne [Microsoft.Win32.RegistryValueKind]::String) {
            throw 'HyperFluent Run value is not REG_SZ'
        }
        return $key.GetValue('HyperFluent', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
    } finally {
        $key.Dispose()
    }
}

function Get-LoginStartupEvents([long]$FromTicks) {
    $data = (Get-ItemProperty -LiteralPath 'HKCU:\Software\HyperFluent').DiagnosticHistoryV1
    if ($null -eq $data) { return @() }
    $events = @()
    for ($i = 0; $i -lt $data.Length; $i += 12) {
        if ([BitConverter]::ToInt64($data, $i) -ge $FromTicks) {
            $events += "$($data[$i+8])/$($data[$i+9])"
        }
    }
    return $events
}

function Find-LoginStartupToggle($Parent) {
    $condition = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::NameProperty, '登录后启动互联')
    foreach ($item in @($Parent.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition))) {
        $pattern = $null
        if ($item.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$pattern)) {
            return $item
        }
    }
}

function Dismiss-XiaomiFirewall {
    $rootElement = [System.Windows.Automation.AutomationElement]::RootElement
    $windows = $rootElement.FindAll([System.Windows.Automation.TreeScope]::Children,
        [System.Windows.Automation.Condition]::TrueCondition)
    foreach ($window in $windows) {
        if ($window.Current.Name -notlike 'Windows Security*') { continue }
        $labels = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name }
        if (($labels -match '小米|Xiaomi|MiSmartShare') -and ($labels -match 'firewall|public and private networks')) {
            Invoke-Control $window Cancel -ByName
            Write-Stage 'declined Windows Security firewall prompt for Xiaomi guest app'
        }
    }
}

function Invoke-LimitedLoginProcess {
    param(
        [Parameter(Mandatory)][string]$Executable,
        [string]$Arguments = '',
        [Parameter(Mandatory)][string]$Lab,
        [int]$TimeoutSeconds = 30
    )
    $receipt = Join-Path $Lab ('login-startup-' + [guid]::NewGuid().ToString('N') + '.exit')
    $escapedTarget = $Executable.Replace("'", "''")
    $escapedReceipt = $receipt.Replace("'", "''")
    $argumentClause = if ($Arguments) {
        " -ArgumentList '$($Arguments.Replace("'", "''"))'"
    } else {
        ''
    }
    $command = "`$p = Start-Process -FilePath '$escapedTarget'$argumentClause -PassThru; " +
        "if (`$p.WaitForExit($($TimeoutSeconds * 1000))) { [IO.File]::WriteAllText('$escapedReceipt', [string]`$p.ExitCode) } " +
        "else { [IO.File]::WriteAllText('$escapedReceipt', 'timeout') }"
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
    $taskName = 'HyperFluentLoginStartupActivation'
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -WindowStyle Hidden -EncodedCommand $encoded"
    try {
        Register-ScheduledTask -TaskName $taskName -User ([Environment]::UserName) -RunLevel Limited -Action $action -Force | Out-Null
        Start-ScheduledTask -TaskName $taskName
        Wait-For 'limited login activation' { Test-Path -LiteralPath $receipt } ($TimeoutSeconds + 15) | Out-Null
        $exit = (Get-Content -LiteralPath $receipt -Raw).Trim()
        Require ($exit -eq '0') "limited login activation exit=$exit"
        Wait-For 'limited activation task finished' {
            (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue).State -eq 'Ready'
        } 10 | Out-Null
    } finally {
        Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath $receipt -Force -ErrorAction SilentlyContinue
    }
}

function Invoke-LoginStartupCase {
    param(
        [Parameter(Mandatory)][ValidateSet('Enabled','Disabled')][string]$Case,
        [Parameter(Mandatory)][ValidateSet('Prepare','Verify')][string]$Stage,
        [Parameter(Mandatory)][ValidateSet('managed','takeover')][string]$Scenario,
        [Parameter(Mandatory)][string]$Executable,
        [Parameter(Mandatory)][string]$RuntimeRoot,
        [Parameter(Mandatory)][string]$ExpectedVersion,
        [string]$Lab = 'C:\HyperFluentLab',
        [int]$WaitSeconds = 210,
        [int]$ObserveSeconds = 15
    )
    $prefs = 'HKCU:\Software\HyperFluent'
    $hostPath = Join-Path $RuntimeRoot 'MiSmartShare\MiSmartShareHost.exe'
    $command = '"' + $Executable + '" --background'
    $mode = if ($Scenario -eq 'managed') { '独立部署' } else { '接管互联' }
    $statePath = Join-Path $Lab "login-startup-$Scenario-$Case.json"

    if ($env:COMPUTERNAME -cne 'HF-LAB' -or (Get-CimInstance Win32_BIOS).SerialNumber -cne 'HyperFluentDisposable' -or
        [Environment]::UserName -cne 'LabUser') {
        throw 'Requires disposable HF-LAB LabUser guest'
    }
    if (!(Test-Path -LiteralPath $Executable -PathType Leaf) -or !(Test-Path -LiteralPath $hostPath -PathType Leaf)) {
        throw 'Login startup executable or host missing'
    }
    $record = Get-ItemProperty -LiteralPath $prefs
    if ($record.SetupMode -cne $mode -or $record.PSObject.Properties.Name -contains 'SetupDraft' -or
        $record.KeepRunning -ne 0) {
        throw 'Login startup fixture requires committed deployment with KeepRunning=0'
    }
    if ((Get-Item -LiteralPath $Executable).VersionInfo.ProductVersion.Split('+')[0] -cne $ExpectedVersion) {
        throw 'Login startup executable version mismatch'
    }

    if ($Stage -eq 'Prepare') {
        if (Test-Path -LiteralPath $statePath) { throw "Login startup checkpoint already exists: $statePath" }
        Require (!(Get-Process HyperFluent.Desktop,MiSmartShareHost,XiaomiPCManager -ErrorAction SilentlyContinue)) `
            'no competing desktop or host before login startup fixture'
        $current = Get-LoginStartupValue
        if ($Scenario -eq 'takeover') {
            $transferJson = Get-StartupTransferValue
            if ($transferJson) {
                $transfer = $transferJson | ConvertFrom-Json
                if ($Case -eq 'Enabled') {
                    if ($transfer.AddedTarget -ine $Executable) {
                        throw 'Takeover startup record does not match HyperFluent executable'
                    }
                    if ($current -ine $command) {
                        throw 'Takeover startup record lacks expected HyperFluent Run entry'
                    }
                } elseif ($null -ne $transfer.AddedTarget) {
                    throw 'Takeover startup record still targets HyperFluent before disabled case'
                }
            }
        }
        if ($Case -eq 'Enabled') {
            if ($null -ne $current -and $current -ine $command) {
                throw 'HyperFluent Run entry already points to a different command'
            }
            if ($current -ine $command) {
                Set-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name HyperFluent -Value $command -Type String
            }
            Require ((Get-LoginStartupValue) -ieq $command) 'product HKCU Run entry prepared'
        } else {
            if ($null -ne $current) {
                if ($current -ine $command) { throw 'HyperFluent Run entry points to a different command' }
                Remove-ItemProperty -LiteralPath 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name HyperFluent
            }
            Require ($null -eq (Get-LoginStartupValue)) 'product HKCU Run entry absent for negative case'
        }
        $bootTicks = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime().Ticks
        $state = [ordered]@{
            Case = $Case
            Scenario = $Scenario
            Executable = $Executable
            RuntimeRoot = $RuntimeRoot
            ExpectedVersion = $ExpectedVersion
            Command = $command
            PrepareUtcTicks = [DateTime]::UtcNow.Ticks
            BootTicks = $bootTicks
        }
        [IO.File]::WriteAllText($statePath, ($state | ConvertTo-Json -Depth 4))
        Write-Stage "login startup prepared case=$Case scenario=$Scenario enabled=$($Case -eq 'Enabled')"
        return
    }

    if (!(Test-Path -LiteralPath $statePath -PathType Leaf)) {
        throw "Missing login startup checkpoint: $statePath"
    }
    $saved = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
    if ($saved.Case -cne $Case -or $saved.Scenario -cne $Scenario -or
        $saved.Executable -ine $Executable -or $saved.RuntimeRoot -ine $RuntimeRoot -or
        $saved.ExpectedVersion -cne $ExpectedVersion -or $saved.Command -cne $command) {
        throw 'Login startup checkpoint does not match requested case'
    }
    $bootTicks = (Get-CimInstance Win32_OperatingSystem).LastBootUpTime.ToUniversalTime().Ticks
    Require ($bootTicks -gt [long]$saved.BootTicks) 'guest rebooted after login startup preparation'
    $since = [long]$saved.PrepareUtcTicks
    $session = (Get-Process -Id $PID).SessionId

    if ($Case -eq 'Disabled') {
        Require ($null -eq (Get-LoginStartupValue)) 'login startup entry remains absent'
        if ($Scenario -eq 'takeover') {
            $transferJson = Get-StartupTransferValue
            if ($transferJson) {
                $transfer = $transferJson | ConvertFrom-Json
                Require ($null -eq $transfer.AddedTarget) 'takeover startup record has no HyperFluent target during disabled login'
            }
        }
        Wait-For 'interactive Explorer at login' {
            @(Get-Process explorer -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session).Count -gt 0
        } 60 | Out-Null
        $watch = [Diagnostics.Stopwatch]::StartNew()
        while ($watch.Elapsed.TotalSeconds -lt $ObserveSeconds) {
            $unexpected = @(Get-CimInstance Win32_Process -Filter "Name='HyperFluent.Desktop.exe' OR Name='XiaomiPCManager.exe' OR Name='MiSmartShareHost.exe'")
            if ($unexpected.Count) {
                $names = ($unexpected | ForEach-Object { "$($_.Name):$($_.ProcessId)" }) -join ','
                throw "Unexpected login process $names"
            }
            Start-Sleep -Milliseconds 350
        }
        $trace = @(Get-LoginStartupEvents $since)
        Require (!($trace -contains '24/1' -or $trace -contains '20/1' -or $trace -contains '20/2')) `
            'no background or host launch during disabled login'
        Require (!(Get-Process HyperFluent.Desktop,XiaomiPCManager,MiSmartShareHost -ErrorAction SilentlyContinue)) `
            'no login startup process after disabled observation'
        Remove-Item -LiteralPath $statePath -Force
        Write-Stage "ok real login startup Disabled $Scenario observed=$ObserveSeconds s"
        Write-Stage "login disabled verified $Scenario"
        return
    }

    Require ((Get-LoginStartupValue) -ieq $command) 'login startup entry retained through reboot'
    $launch = @{ ProcessId = $null }
    $desktopInfo = Wait-For 'Windows login startup' {
        $clients = @(Get-CimInstance Win32_Process -Filter "Name='XiaomiPCManager.exe'")
        if ($clients.Count) { throw "Unexpected original client at login pid=$($clients[0].ProcessId)" }
        $items = @(Get-CimInstance Win32_Process -Filter "Name='HyperFluent.Desktop.exe'")
        if ($items.Count -gt 1) { throw "Duplicate login startup processes: $($items.ProcessId -join ',')" }
        if ($launch.ProcessId -and (!$items.Count -or $items[0].ProcessId -ne $launch.ProcessId)) {
            throw "Login startup desktop exited before its path was readable: $($launch.ProcessId)"
        }
        if ($items.Count -eq 0) { return $null }
        $item = $items[0]
        # At logon CIM can list the new process before exposing its image path.
        if (!$item.ExecutablePath) {
            if (!$launch.ProcessId) {
                $launch.ProcessId = $item.ProcessId
                Write-Stage "waiting for login executable path pid=$($item.ProcessId)"
            }
            return $null
        }
        if ($item.ExecutablePath -ine $Executable) { throw "Unexpected login startup path: $($item.ExecutablePath)" }
        if ($item.CommandLine -notmatch '(?:^|\s)--background(?:\s|$)') {
            throw "Unexpected login startup command: $($item.CommandLine)"
        }
        if ($item.SessionId -ne $session) { throw "Login startup session $($item.SessionId) != $session" }
        if ($item.ParentProcessId -eq $PID) { throw 'Login startup desktop was started by the lab task' }
        $parent = Get-CimInstance Win32_Process -Filter "ProcessId=$($item.ParentProcessId)"
        if (!$parent -or $parent.Name -ine 'explorer.exe') {
            throw "Login startup parent is $($parent.Name), expected explorer.exe"
        }
        $item
    } ([Math]::Min($WaitSeconds, 90))
    $desktop = Get-Process -Id $desktopInfo.ProcessId
    # Windows PowerShell needs an open handle to read ExitCode after an external process exits.
    [void]$desktop.Handle
    Require ($desktop.Path -ieq $Executable -and $desktop.StartTime.ToUniversalTime().Ticks -gt $since) `
        "new login desktop pid=$($desktop.Id)"
    Write-Stage "login startup desktop pid=$($desktop.Id) parent=explorer session=$($desktop.SessionId)"

    if ($Scenario -eq 'managed') {
        $loginServices = @(Get-CimInstance Win32_Service | Where-Object Name -in $serviceNames)
        foreach ($item in $loginServices) {
            Write-Stage "login service $($item.Name) $($item.StartMode) $($item.State)"
        }
        Require (@($loginServices | Where-Object StartMode -eq 'Auto').Count -eq $serviceNames.Count) 'automatic services retained through reboot'
    }
    try {
        Wait-For 'owned host ready at login' {
            if ($desktop.HasExited) { throw "Login desktop exited $($desktop.ExitCode)" }
            if ($Scenario -eq 'managed') { Dismiss-XiaomiFirewall }
            else {
                $client = @(Get-CimInstance Win32_Process -Filter "Name='XiaomiPCManager.exe'")
                if ($client.Count) { throw "Original client started during takeover login pid=$($client[0].ProcessId)" }
            }
            $events = @(Get-LoginStartupEvents $since)
            [IO.Directory]::GetFiles('\\.\pipe\') -contains '\\.\pipe\xpm2_mi_smart_share_host_thrift_v1' -and
                $events -contains '20/2'
        } $WaitSeconds | Out-Null
    } catch {
        Write-Stage "login startup trace $((Get-LoginStartupEvents $since) -join ',')"
        throw
    }
    $trace = @(Get-LoginStartupEvents $since)
    Require ($trace -contains '24/1' -and $trace -contains '20/2' -and @($trace -eq '24/1').Count -eq 1) `
        'real login background launch and host start recorded'
    Require (!$desktop.HasExited) 'login desktop remains running'
    $desktop.Refresh()
    Require ($desktop.MainWindowHandle -eq [IntPtr]::Zero -and $trace -notcontains '25/1' -and
        $trace -notcontains '27/1' -and $trace -notcontains '28/2') 'real login desktop remains hidden in background'
    $hosts = @(Get-CimInstance Win32_Process -Filter "Name='MiSmartShareHost.exe'" | Where-Object {
        $_.ExecutablePath -ieq $hostPath -and $_.SessionId -eq $session -and
        $_.CommandLine -match "(?:^|\s)--owner-pid\s+$($desktop.Id)(?:\s|$)"
    })
    Require ($hosts.Count -eq 1) "single login host owned by pid=$($desktop.Id)"
    $hostPid = [int]$hosts[0].ProcessId
    Write-Stage "login startup host pid=$hostPid owner=$($desktop.Id)"

    Invoke-LimitedLoginProcess -Executable $Executable -Arguments '--background' -Lab $Lab
    Wait-For 'duplicate background exited' {
        @(Get-CimInstance Win32_Process -Filter "Name='HyperFluent.Desktop.exe'").Count -eq 1
    } 15 | Out-Null
    $trace = @(Get-LoginStartupEvents $since)
    Require (@($trace -eq '24/1').Count -eq 1 -and $trace -notcontains '27/1' -and $trace -notcontains '28/2' -and
        !$desktop.HasExited) 'duplicate background keeps hidden primary instance'
    $sameHost = @(Get-CimInstance Win32_Process -Filter "ProcessId=$hostPid")
    Require ($sameHost.Count -eq 1 -and $sameHost[0].ExecutablePath -ieq $hostPath) 'duplicate background keeps same host'

    Invoke-LimitedLoginProcess -Executable $Executable -Lab $Lab
    Wait-For 'foreground activation redirect' {
        $events = @(Get-LoginStartupEvents $since)
        $events -contains '27/1' -and $events -contains '28/2'
    } 60 | Out-Null
    $trace = @(Get-LoginStartupEvents $since)
    Require (@($trace -eq '24/1').Count -eq 1 -and @($trace -eq '27/1').Count -eq 1 -and
        @($trace -eq '28/2').Count -eq 1) 'foreground activation reused background instance'
    $instances = @(Get-CimInstance Win32_Process -Filter "Name='HyperFluent.Desktop.exe'")
    Require ($instances.Count -eq 1 -and $instances[0].ProcessId -eq $desktop.Id -and !$desktop.HasExited) `
        'single desktop instance after duplicate activation'
    $sameHost = @(Get-CimInstance Win32_Process -Filter "ProcessId=$hostPid")
    Require ($sameHost.Count -eq 1 -and $sameHost[0].ExecutablePath -ieq $hostPath) `
        'same owned host after duplicate activation'
    $view = Deployment-View (App-Window $desktop)
    Open-DeploymentSettings $view $mode $Scenario
    $startupSettings = Wait-For 'startup settings section' { Find-Control $view StartupSettings } 30
    $expand = $startupSettings.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
    if ($expand.Current.ExpandCollapseState -ne [System.Windows.Automation.ExpandCollapseState]::Expanded) {
        $expand.Expand()
    }
    $toggle = Wait-For 'login startup switch' { Find-LoginStartupToggle $view } 30
    $togglePattern = $toggle.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    Require ($togglePattern.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On) `
        'login UI shows enabled startup switch'
    if ($Scenario -eq 'takeover' -and (Get-StartupTransferValue)) {
        Wait-For 'takeover startup restore action' { Find-Control $view '恢复启动项' -ByName } 30 | Out-Null
    }
    Write-Stage "login startup foreground trace=$($trace -join ',')"

    Require ((Get-LoginStartupValue) -ieq $command) 'login startup entry present before UI cleanup'
    $togglePattern.Toggle()
    Wait-For 'login startup UI disabled' {
        $togglePattern.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::Off
    } 30 | Out-Null
    Wait-For 'login startup entry removed by product UI' { $null -eq (Get-LoginStartupValue) } 30 | Out-Null
    if ($Scenario -eq 'takeover') {
        $transferJson = Get-StartupTransferValue
        if ($transferJson) {
            $transfer = $transferJson | ConvertFrom-Json
            Require ($null -eq $transfer.AddedTarget) 'takeover startup record cleared HyperFluent target'
        }
    }

    $closed = $desktop.CloseMainWindow()
    $exited = $closed -and $desktop.WaitForExit(20000)
    Write-Stage "login desktop close=$closed exited=$exited code=$($desktop.ExitCode)"
    Require ($exited -and $desktop.ExitCode -eq 0) 'login desktop clean exit'
    Wait-For 'login host released' { !(Get-Process -Id $hostPid -ErrorAction SilentlyContinue) } 20 | Out-Null
    Require (!(Get-Process HyperFluent.Desktop -ErrorAction SilentlyContinue)) 'no desktop left after login cleanup'
    Require ($null -eq (Get-LoginStartupValue)) 'login startup entry cleaned'
    Remove-Item -LiteralPath $statePath -Force
    Write-Stage "ok real login startup Enabled $Scenario"
    Write-Stage "login enabled verified $Scenario"
}

if ($StartupHelpersOnly) { return }

# The recovery script runs in a child script scope. Inventory uses script-scoped names.
. "$PSScriptRoot\Inventory.ps1"

$diagnostic = Test-Path "$PSScriptRoot\Source.txt"
$versionPattern = if ($diagnostic) { '^[0-9]+\.[0-9]+\.[0-9]+-rc\.[1-9][0-9]*$' } else { '^[0-9]+\.[0-9]+\.[0-9]+$' }
if ($env:COMPUTERNAME -cne 'HF-LAB' -or (Get-CimInstance Win32_BIOS).SerialNumber -cne 'HyperFluentDisposable' -or
    $build -ne 26100 -or $version -notmatch $versionPattern -or
    $runtime -cne '6.0.2.47' -or $scenario -notin 'managed','takeover') {
    throw 'Requires disposable Win11 startup recovery guest'
}

$runtimeRoot = if ($scenario -eq 'managed') { $managed } else { $official }
if ($Stage -eq 'LoginEnabled') {
    Invoke-LoginStartupCase -Case Enabled -Stage Verify -Scenario $scenario -Executable $exe `
        -RuntimeRoot $runtimeRoot -ExpectedVersion $version -Lab $lab
    Invoke-LoginStartupCase -Case Disabled -Stage Prepare -Scenario $scenario -Executable $exe `
        -RuntimeRoot $runtimeRoot -ExpectedVersion $version -Lab $lab
    return
}
if ($Stage -eq 'LoginDisabled') {
    Invoke-LoginStartupCase -Case Disabled -Stage Verify -Scenario $scenario -Executable $exe `
        -RuntimeRoot $runtimeRoot -ExpectedVersion $version -Lab $lab
    return
}

# DiagnosticHistoryV1 stores 12-byte records (UTC ticks, persisted step, result, code).
function Startup-Events {
    $data = (Get-ItemProperty -LiteralPath $prefs).DiagnosticHistoryV1
    for ($i = 0; $i -lt $data.Length; $i += 12) {
        if ([BitConverter]::ToInt64($data, $i) -ge $since) {
            "$($data[$i+8])/$($data[$i+9])"
        }
    }
}

function Assert-Listening($Desktop, $Root) {
    $seen = @{}
    Wait-For 'owned host ready' {
        if ($scenario -eq 'managed') {
            Dismiss-XiaomiFirewall
            $child = Get-Process MiSmartShareHost -ErrorAction SilentlyContinue
            if ($child -and !$seen.ContainsKey($child.Id)) {
                $seen[$child.Id] = $true
                Write-Stage "observed host pid=$($child.Id)"
            }
        }
        [IO.Directory]::GetFiles('\\.\pipe\') -contains '\\.\pipe\xpm2_mi_smart_share_host_thrift_v1' -and
            (Startup-Events) -contains '20/2'
    } 90 | Out-Null
    Require ($seen.Count -le 2 -and @((Startup-Events) -eq '30/1').Count -le 1) 'at most one host retry'
    $live = @(Get-CimInstance Win32_Process -Filter "Name='MiSmartShareHost.exe'")
    Require ($live.Count -eq 1 -and $live[0].ExecutablePath -eq "$Root\MiSmartShare\MiSmartShareHost.exe" -and
        $live[0].CommandLine -match "(?:^|\s)--owner-pid\s+$($Desktop.Id)(?:\s|$)" -and
        !$Desktop.HasExited) "one listening host pid=$($live[0].ProcessId) owned by HF pid=$($Desktop.Id)"
}

Require (!(Get-Process XiaomiPCManager,MiSmartShareHost,HyperFluent.Desktop -ErrorAction SilentlyContinue)) 'no competing desktop or host'
$since = [DateTime]::UtcNow.Ticks
if ($scenario -eq 'takeover') {
    Assert-DeploymentPreferences '接管互联'
    $desktop = Start-Process $exe -ArgumentList '--background' -PassThru
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $children = [Diagnostics.Process]::GetProcessesByName('MiSmartShareHost')
        if ($children.Length) { break }
        Start-Sleep -Milliseconds 10
    } while ($timer.Elapsed.TotalSeconds -lt 90)
    if ($children.Length -ne 1) { throw 'Expected a new single takeover host' }
    $first = $children[0]
    if ($first.Path -ne "$official\MiSmartShare\MiSmartShareHost.exe" -or $first.StartTime -lt $desktop.StartTime -or
        [IO.Directory]::GetFiles('\\.\pipe\') -contains '\\.\pipe\xpm2_mi_smart_share_host_thrift_v1') {
        throw 'Unexpected host identity or pipe already ready'
    }
    $first.Kill()
    Require ($first.WaitForExit(5000)) "injected early exit before pipe for new host pid=$($first.Id)"
    Wait-For 'login retry' { (Startup-Events) -contains '30/1' } 60 | Out-Null
    Assert-Listening $desktop $official
    $replacement = Get-Process MiSmartShareHost
    $duplicate = Start-Process $exe -ArgumentList '--background' -PassThru
    Require ($duplicate.WaitForExit(15000) -and $duplicate.ExitCode -eq 0) 'duplicate background launch exited'
    Start-Sleep -Seconds 2
    $desktop.Refresh()
    $trace = @(Startup-Events)
    Write-Stage "login trace $($trace -join ',')"
    Require ($trace -contains '24/1' -and $trace -contains '20/3' -and @($trace -eq '30/1').Count -eq 1 -and
        @($trace -eq '20/1').Count -eq 2 -and $replacement.Id -ne $first.Id -and !$replacement.HasExited) 'one retry replaced failed child'
    Require ($desktop.MainWindowHandle -eq [IntPtr]::Zero -and $trace -notcontains '27/1' -and
        $trace -notcontains '28/2') 'no main window or redirected foreground request'
    $foreground = Start-Process $exe -PassThru
    Require ($foreground.WaitForExit(15000) -and $foreground.ExitCode -eq 0) 'explicit foreground activation redirected'
    $view = Deployment-View (App-Window $desktop)
    Wait-For 'foreground shows recovered session' {
        Find-Control $view '独立互联已启动，正在监听设备和传输请求。' -ByName
    } | Out-Null
    $trace = @(Startup-Events)
    Require ($trace -contains '27/1' -and $trace -contains '28/2' -and !$replacement.HasExited) 'main window shown on request with same host'
    Close-DeploymentDesktop $desktop
    Write-Stage 'startup recovery verified takeover'
    Assert-StartupOwnership 'after-startup-recovery'
    Invoke-LoginStartupCase -Case Enabled -Stage Prepare -Scenario $scenario -Executable $exe `
        -RuntimeRoot $runtimeRoot -ExpectedVersion $version -Lab $lab
    return
}
function Test-CastSupplement {
    $castKey = "HKLM:\SOFTWARE\HyperFluent\CastDrivers-$runtime"
    $display = (Get-ItemProperty -LiteralPath $castKey).VirtualDisplayDriver -split '\|'
    Require ($display[0] -match '^oem\d+\.inf$') 'registered display INF before fixture'
    $export = New-Item -ItemType Directory -Path "$lab\CastDisplay"
    & pnputil.exe /export-driver $display[0] $export.FullName | Out-Null
    Require ($LASTEXITCODE -eq 0) 'exported original signed display package'
    $inf = @(Get-ChildItem $export.FullName -Recurse -Filter 'VirtualDisplayDriver.inf')
    Require ($inf.Count -eq 1) 'unique display fixture'
    Require ((Core @('cast-drivers','remove')).state -eq 'missing') 'released managed pair before staging external display'
    & pnputil.exe /add-driver $inf[0].FullName | Out-Null
    Require ($LASTEXITCODE -eq 0) 'staged only external display'
    $prior = @(Get-WindowsDriver -Online | Where-Object OriginalFileName -like '*\VirtualDisplayDriver.inf')
    Require ($prior.Count -eq 1 -and $prior[0].Driver -match '^oem\d+\.inf$' -and
        (Core @('cast-drivers','status')).state -eq 'external-cast') 'external cast package eligible for supplement'
    Core @('setup-drivers',$original,'cast-drivers') | Out-Null
    $record = Get-ItemProperty -LiteralPath $castKey
    Require (($record.ReuseVirtualDisplayDriver -split '\|')[0] -eq $prior[0].Driver -and
        !$record.VirtualDisplayDriver -and $record.VirtualAudio -and
        (Core @('cast-drivers','status')).state -eq 'installed') 'reused display and added only audio'
    Require ((Core @('cast-drivers','remove')).state -eq 'external-cast') 'removed managed audio only'
    $left = @(Get-WindowsDriver -Online | Where-Object OriginalFileName -match '\\(VirtualDisplayDriver|VirtualAudio)\.inf$')
    Require ($left.Count -eq 1 -and $left[0].Driver -eq $prior[0].Driver -and
        $left[0].OriginalFileName -eq $prior[0].OriginalFileName -and !(Test-Path $castKey)) 'external display identity preserved'
    & pnputil.exe /delete-driver $prior[0].Driver | Out-Null
    Require ($LASTEXITCODE -eq 0) 'removed only the guest display fixture'
}

Assert-DeploymentPreferences '独立部署'
Test-CastSupplement
Require ((Core @('lan','apply')).state -eq 'applied') 'applied delayed start and micont dependency'
$service = Get-Service handoff_service
Require ($service.ServicesDependedOn.Name -contains 'micont_service' -and
    (Get-ItemProperty 'HKLM:\SYSTEM\CurrentControlSet\Services\handoff_service').DelayedAutoStart -eq 1) 'handoff delayed automatic with micont dependency'
$micont = (Get-CimInstance Win32_Service -Filter "Name='micont_service'").ProcessId
Require ($micont -gt 0) "micont running pid=$micont"

# Hold the genuine worker after ServiceMain reports progress, not in the
# initial SCM dispatch. Only this disposable guest's managed handoff is targeted.
Add-Type -TypeDefinition @'
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ComponentModel;
using System.Threading;

public static class HandoffFixture {
    [DllImport("advapi32.dll", SetLastError=true)]
    static extern bool QueryServiceStatusEx(IntPtr service, int level, [Out] int[] status, int bytes, out int needed);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern IntPtr OpenThread(int rights, bool inherit, int id);
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern uint SuspendThread(IntPtr thread);
    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr handle);

    public static int[] Hold(IntPtr service, string image) {
        var status = new int[9];
        var timer = Stopwatch.StartNew();
        int needed;
        while (timer.Elapsed.TotalSeconds < 30) {
            if (!QueryServiceStatusEx(service, 0, status, 36, out needed)) throw new Win32Exception();
            if (status[1] == 4) throw new Exception("Handoff completed before checkpoint capture");
            if (status[1] == 2 && status[5] > 0 && status[7] > 0) {
                using (var worker = Process.GetProcessById(status[7])) {
                    if (worker.SessionId != 0 || !String.Equals(worker.MainModule.FileName, image, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("Unexpected service worker");
                    foreach (ProcessThread item in worker.Threads) {
                        IntPtr thread = OpenThread(2, false, item.Id);
                        if (thread == IntPtr.Zero) throw new Win32Exception();
                        try {
                            if (SuspendThread(thread) == uint.MaxValue) throw new Win32Exception();
                        } finally { CloseHandle(thread); }
                    }
                }
                return status;
            }
            Thread.Sleep(1);
        }
        throw new Exception("No SCM start checkpoint: " + String.Join(",", status));
    }
}
'@
Stop-Service handoff_service
$service.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(30))
$handle = $service.ServiceHandle
$start = Start-Process sc.exe -ArgumentList 'start handoff_service' -WindowStyle Hidden -PassThru
$held = [HandoffFixture]::Hold($handle.DangerousGetHandle(), "$managed\MiSmartShare\handoff\handoff_svc.exe")
$oldId = $held[7]
$oldWorker = Get-Process -Id $oldId
Write-Stage "SCM held handoff PID=$oldId state=$($held[1]) controls=$($held[2]) checkpoint=$($held[5]) waitHint=$($held[6])"
$handoff = Core @('services','status') | Where-Object name -eq handoff_service
Require ($handoff.state -eq 'starting' -and $handoff.pendingHandoffPid -eq $oldId) 'core sees same pending handoff'
$probe = [Diagnostics.ProcessStartInfo]::new($core, "--runtime $runtime services repair-handoff $oldId")
$probe.UseShellExecute = $false
$probe.RedirectStandardError = $true
$probe.StandardErrorEncoding = [Text.Encoding]::UTF8
$probe.CreateNoWindow = $true
$guard = [Diagnostics.Process]::Start($probe)
$reason = $guard.StandardError.ReadToEndAsync()
Require ($guard.WaitForExit(60000) -and $guard.ExitCode -eq 1 -and $reason.Result.Contains('启动未满 3 分钟') -and
    !$oldWorker.HasExited) 'premature repair rejected and worker preserved'
$helper = Get-CimInstance Win32_Service -Filter "Name='HyperFluentHandoffRecovery'"
Require ($helper.StartMode -eq 'Manual' -and $helper.State -eq 'Stopped') 'demand recovery service idle'
$task = 'HyperFluentLimitedHandoff'
$action = New-ScheduledTaskAction -Execute $exe -Argument '--background'
try {
    Register-ScheduledTask -TaskName $task -User ([Environment]::UserName) -RunLevel Limited -Action $action | Out-Null
    Start-ScheduledTask -TaskName $task
    $desktop = Wait-For 'limited background desktop' { Get-Process HyperFluent.Desktop -ErrorAction SilentlyContinue }
} finally {
    Unregister-ScheduledTask -TaskName $task -Confirm:$false
}
Wait-For 'automatic service wait' { (Startup-Events) -contains '29/1' } | Out-Null
Require (!(Get-Process MiSmartShareHost -ErrorAction SilentlyContinue)) 'background defers host while SCM pending'
Write-Stage 'waiting for real 180s deadline'
Wait-For 'service timeout diagnostic' {
    Dismiss-XiaomiFirewall
    (Startup-Events) -contains '29/5'
} 215 | Out-Null
Wait-For 'repair result' {
    Dismiss-XiaomiFirewall
    $trace = @(Startup-Events)
    if ($trace -contains '33/3') {
        $state = Get-CimInstance Win32_Service -Filter "Name='HyperFluentHandoffRecovery'"
        throw "repair failed: $trace service=$($state.State) exit=$($state.ExitCode)"
    }
    $trace -contains '33/2'
} 135 | Out-Null
Write-Stage "repair trace $((Startup-Events) -join ',')"
$after = Get-CimInstance Win32_Service | Where-Object Name -in $serviceNames
$new = $after | Where-Object Name -eq 'handoff_service'
Require ($oldWorker.HasExited -and $new.ProcessId -ne $oldId -and $new.ProcessId -gt 0 -and
    @($after | Where-Object State -eq 'Running').Count -eq 6) "six running with replacement handoff PID=$($new.ProcessId)"
Require (($after | Where-Object Name -eq 'micont_service').ProcessId -eq $micont -and
    (Core @('lan','status')).state -eq 'applied') 'micont PID and LAN policy retained'
try {
    Assert-Listening $desktop $managed
    $desktop.Refresh()
    $trace = @(Startup-Events)
    Require ($desktop.MainWindowHandle -eq [IntPtr]::Zero -and $trace -contains '24/1' -and
        @($trace -eq '33/1').Count -eq 1 -and $trace -notcontains '31/1' -and $trace -notcontains '28/2' -and
        (Get-Service HyperFluentHandoffRecovery).Status -eq 'Stopped') 'silent recovery once under limited login'
    Invoke-LimitedLoginProcess -Executable $exe -Lab $lab
    $view = Deployment-View (App-Window $desktop)
    Wait-For 'recovered dashboard' { Find-Control $view '独立互联已启动，正在监听设备和传输请求。' -ByName } | Out-Null
} finally {
    Write-Stage "managed trace $((Startup-Events) -join ',')"
}
Close-DeploymentDesktop $desktop
Require ((Core @('lan','restore')).state -eq 'restored') 'restored original service configuration'
Write-Stage 'startup recovery verified managed'
Assert-StartupOwnership 'after-startup-recovery'
# Login starts the desktop. Start the managed services through SCM at boot.
Core (@('services','automatic') + $serviceNames)
$automatic = @(Get-CimInstance Win32_Service | Where-Object { $_.Name -in $serviceNames -and $_.StartMode -eq 'Auto' })
Require ($automatic.Count -eq $serviceNames.Count) 'managed services configured for automatic start before login'
Invoke-LoginStartupCase -Case Enabled -Stage Prepare -Scenario $scenario -Executable $exe `
    -RuntimeRoot $runtimeRoot -ExpectedVersion $version -Lab $lab
