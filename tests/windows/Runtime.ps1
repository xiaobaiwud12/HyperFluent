param([switch]$HelpersOnly)
$runtime = Get-Content "$PSScriptRoot\Runtime.txt" -Raw
$original = "$PSScriptRoot\Xiaomi.exe"
$cache = "$env:LOCALAPPDATA\HyperFluent\Packages\XiaomiPCManager_$runtime.exe"
$managed = "$env:ProgramFiles\HyperFluent\Runtime\$runtime"
$official = "$env:ProgramFiles\MI\XiaomiPCManager\$runtime"
$core = Join-Path (Split-Path $exe) 'hyperfluent-core.exe'
$serviceNames = 'MAFSvr','XiaomiService','micont_service','DistributedService','handoff_service','dist_service'
$clients = 'HKLM:\SOFTWARE\Timi Personal Computing\Update\Clients'

function Core([string[]]$Arguments, [switch]$MissingRuntime, [switch]$AllowSetupRestart) {
    Write-Stage "core $($Arguments[0])"
    $argsText = (@('--runtime',$runtime)+($Arguments | ForEach-Object { '"' + $_ + '"' })) -join ' '
    $start = [Diagnostics.ProcessStartInfo]::new($core, $argsText)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardOutput = $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = $start.StandardErrorEncoding = [Text.Encoding]::UTF8
    $job = [Diagnostics.Process]::Start($start)
    $output = $job.StandardOutput.ReadToEndAsync()
    $failure = $job.StandardError.ReadToEndAsync()
    if (!$job.WaitForExit(900000)) { throw "Core timed out $($Arguments[0])" }
    if ($MissingRuntime) {
        Require ($job.ExitCode -eq 1 -and $failure.Result.Contains('Microsoft Visual C++ v14')) 'missing VC runtime reported before deployment'
        return
    }
    if ($AllowSetupRestart -and $Arguments[0] -eq 'setup' -and $job.ExitCode -eq 3010) {
        Write-Stage 'setup requested reboot (3010)'
        return
    }
    if ($job.ExitCode -ne 0) {
        $failure.Result -split "\r?\n" | Select-Object -First 4 | ForEach-Object { Write-Stage $_ }
        throw "core $($Arguments[0]) exit $($job.ExitCode)"
    }
    if ($Arguments[0] -eq 'setup' -or ($Arguments[0] -eq 'services' -and $Arguments[1] -ne 'status')) { return }
    return ($output.Result | ConvertFrom-Json)
}

function Assert-Removed {
    Assert-Clean
    Require (!(Test-Path $managed)) 'managed directory removed'
    Require (!(Get-Service -Name $serviceNames -ErrorAction SilentlyContinue)) 'owned services removed'
    $devices = @(Get-PnpDevice | Where-Object {
        $_.HardwareID -match '^(ROOT\\XiaomiBusEnumerator|Xiaomi\\Virtual(Audio|DisplayDriver|HID|Camera)|VirtualDisplayDriver)$'
    })
    Require ($devices.Count -eq 0) 'owned Xiaomi virtual devices removed including offline display'
    $driverPackages = @(Get-WindowsDriver -Online | Where-Object { $_.OriginalFileName -match '\\(VirtualAudio|VirtualDisplayDriver|VirtualHID|VirtualCamera|XiaomiBusEnumerator)\.inf$' })
    Require ($driverPackages.Count -eq 0) 'owned Xiaomi virtual driver packages removed'
    Require (!(Get-CimInstance Win32_SystemDriver | Where-Object { $_.Name -match '^(VirtualAudio|VirtualDisplayDriver|VirtualHID|VirtualCamera|XiaomiBusEnumerator)$' })) 'owned Xiaomi driver services removed'
    Require (!(Get-ChildItem 'HKLM:\SOFTWARE\HyperFluent' -ErrorAction SilentlyContinue | Where-Object PSChildName -like "*Drivers-$runtime")) 'driver ownership records removed'
    Require (!(Test-Path "$env:ProgramFiles\HyperFluent")) 'program files fully removed'
    if ($scenario -in 'account','device','managed-upgrade') {
        Require (!(Get-Service MiService -ErrorAction SilentlyContinue)) 'account service removed'
        Require (!(Test-Path "$clients\MiService") -and !(Test-Path "$clients\XiaomiPCManager")) 'managed client records removed'
    }
    if ($scenario -eq 'device') {
        Require (!(Get-Service MiDeviceService -ErrorAction SilentlyContinue)) 'device service removed'
        Require (!(Get-Process OSDUtility -ErrorAction SilentlyContinue)) 'OSD process exited'
    }
    Require ((Test-Path $cache) -and (Test-Path $sentinel)) 'unowned installer and user file preserved'
}

function Test-DeviceService {
    $device = Get-CimInstance Win32_Service -Filter "Name='MiDeviceService'"
    Require ($device.StartMode -eq 'Auto' -and $device.State -eq 'Running' -and
        $device.PathName.Trim('"') -eq "$managed\MiService\MiDeviceService\MiDeviceService.exe") 'managed automatic device service'
    $record = Get-ItemProperty "$clients\XiaomiPCManager"
    Require ($record.AppId -eq '35' -and $record.InstallPath -eq $managed -and $record.HyperFluentManaged -eq '1') 'managed OSD path'
    Require (!(Get-Service MiService -ErrorAction SilentlyContinue) -and !(Test-Path "$clients\MiService")) 'no implicit account service'
    $session = (Get-Process -Id $PID).SessionId
    $utility = @(Wait-For 'native OSD in current session' {
        Get-Process OSDUtility -ErrorAction SilentlyContinue | Where-Object SessionId -eq $session
    })
    Require ($utility.Count -eq 1 -and $utility[0].Path -eq "$managed\OSDUtility.exe") 'single managed OSD process'
    Core @('deploy-account',$original) | Out-Null
    Core @('services','start','MiService') | Out-Null
    Require ((Core @('clients','status')).state -eq 'registered' -and (Get-Service MiService).Status -eq 'Running') 'account added after device'
    Require ((Get-Service MiDeviceService).Status -eq 'Running' -and !(Get-Process XiaomiPCManager -ErrorAction SilentlyContinue)) 'device service independent of original client'
}

function Test-AccountConflict {
    $record = 'HKLM:\SOFTWARE\Timi Personal Computing\Update\Clients\MiService'
    Require (!(Test-Path $record)) 'no prior account record'
    New-Item $record -Force | Out-Null
    Set-ItemProperty $record Name 'preserve'
    [IO.Directory]::CreateDirectory((Split-Path $cache)) | Out-Null
    Copy-Item -LiteralPath $original -Destination $cache
    New-Item $prefs -Force | Out-Null
    Set-ItemProperty $prefs SetupMode '独立部署'
    $desktop = Start-Process $exe -PassThru
    $window = App-Window $desktop
    Invoke-Control $window '取消' -ByName
    $settings = Wait-For 'settings' { Find-Control $window Settings -ByName }
    $settings.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Control $window '启用并登录' -ByName
    Invoke-Control $window '选择安装包' -ByName
    Invoke-Control $window '检查安装包' -ByName
    Wait-For 'account registration error' {
        $notice = Find-Control $window Notice
        if (!$notice) { return }
        $labels = $notice.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
        ($labels.Current.Name -join ' ') -match '登记并启动小米账号服务未完成（退出码 1）。.*已有其他安装记录'
    } 300 | Out-Null
    Write-Stage 'ok account UI kept registration failure reason'
    Require ((Get-ItemProperty $record).Name -eq 'preserve' -and !(Get-Service MiService -ErrorAction SilentlyContinue)) 'foreign registration preserved'
    Invoke-Control $window DiagnosticsButton
    $report = Wait-For 'diagnostic preview' { Find-Control $window DiagnosticPreview } 120
    $text = $report.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
    Require ($text -match '登记并启动小米账号服务 · 退出码 1' -and $text -notmatch '已有其他安装记录|[a-z]:\\|HF-LAB|LabUser|HyperFluent/?Disposable') 'redacted account failure'
    Invoke-Control $window '取消' -ByName
    Require ($desktop.CloseMainWindow() -and $desktop.WaitForExit(20000)) 'account UI exit'
    Remove-Item -LiteralPath $record
    Remove-Item -LiteralPath $cache -Force
}

function Official-DriverPackages {
    $packages = @(Get-WindowsDriver -Online | Where-Object { $_.ProviderName -match 'Xiaomi|Timi' } |
        Sort-Object Driver | ForEach-Object {
            $inf = [IO.Path]::GetFileName($_.OriginalFileName)
            Write-Stage "official package $($_.Driver) $inf $($_.Version)"
            "$($_.Driver)|$inf|$($_.Version)"
        })
    Require ([bool]($packages -match '\|virtualhid\.inf\|')) 'original virtual HID package present'
    $packages -join "`n"
}

function Official-State {
    $services = @(Get-CimInstance Win32_Service | Where-Object Name -in ($serviceNames + @('MiService','MiDeviceService','MiPlayCastService')) |
        Sort-Object Name | ForEach-Object { "$($_.Name)|$($_.StartMode)|$($_.PathName)" })
    $drivers = @(Get-CimInstance Win32_PnPSignedDriver | Where-Object { $_.DriverProviderName -match 'Xiaomi|Timi' } |
        Sort-Object DeviceID | ForEach-Object {
            Write-Stage "official driver $($_.DeviceClass) $($_.InfName) $($_.DriverVersion)"
            "$($_.DeviceID)|$($_.InfName)|$($_.DriverVersion)"
        })
    Write-Stage "official services=$($services.Count) drivers=$($drivers.Count)"
    Require ($services.Count -ge $serviceNames.Count -and $drivers.Count -gt 0) 'original services and drivers registered'
    if ($scenario -eq 'takeover') {
        Require ([bool]($drivers -match '^Xiaomi\\VirtualHID\\')) 'original virtual HID device enumerated'
    }
    $records = foreach ($client in 'MiService','XiaomiPCManager') {
        $entry = Get-ItemProperty "$clients\$client"
        Require ($entry.InstallPath -and !$entry.HyperFluentManaged) "original $client registration"
        "$client|$($entry.InstallPath)|$($entry.AppId)"
    }
    ($services + $drivers + $records) -join "`n"
}

function Start-OfficialClient {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER = "$lab\WebView"
    [IO.Compression.ZipFile]::ExtractToDirectory("$PSScriptRoot\WebView.zip",$env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER)
    $browser = Get-Item "$env:WEBVIEW2_BROWSER_EXECUTABLE_FOLDER\msedgewebview2.exe"
    $signature = Get-AuthenticodeSignature -LiteralPath $browser.FullName
    Require ($signature.Status -eq 'Valid' -and $signature.SignerCertificate.Subject -like 'CN=Microsoft Corporation,*') "WebView2 $($browser.VersionInfo.FileVersion)"
    $client = Start-Process "$official\XiaomiPCManager.exe" -WorkingDirectory $official -PassThru
    $byProcess = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $client.Id)
    $window = Wait-For 'official privacy policy' {
        if ($client.HasExited) { throw "Original client exited $($client.ExitCode)" }
        foreach ($root in [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,$byProcess)) {
            if (Find-Control $root '小米电脑管家隐私政策' -ByName) { return $root }
        }
    } 120
    Invoke-Control $window '同意' -ByName
    Wait-For 'official interconnect host after consent' {
        if ($client.HasExited) { throw "Original client exited $($client.ExitCode)" }
        if ($build -eq 26100) { Decline-Prompt 'Let Windows and apps access your location?' }
        [IO.Directory]::GetFiles('\\.\pipe\') -contains '\\.\pipe\xpm2_mi_smart_share_host_thrift_v1'
    } 120 | Out-Null
    Write-Stage 'ok official client started interconnect'
    $hostProcess = @(Get-Process MiSmartShareHost)
    Require ($hostProcess.Count -eq 1 -and $hostProcess[0].Path -eq "$official\MiSmartShare\MiSmartShareHost.exe") 'single official interconnect host before setup'
    if ($build -eq 19044) {
        # This first-run notification covers the next button on the 1280x800 guest.
        $intro = Wait-For 'original clipboard introduction' {
            foreach ($root in [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,$byProcess)) {
                if ($root.Current.Name -eq 'Notification' -and (Find-Control $root 'Cross-device Clipboard' -ByName)) { return $root }
            }
        }
        Invoke-Control $intro 'Got it' -ByName
        Write-Stage 'dismissed original clipboard introduction'
    }
    return $hostProcess[0]
}

function Install-Official {
    $board = Get-CimInstance Win32_BaseBoard
    Require ([bool]$board.Product) 'virtual motherboard reported'
    $source = "$lab\XiaomiPCManager_$runtime.exe"
    Copy-Item -LiteralPath $original -Destination $source
    (Get-Item $source).IsReadOnly = $false
    $setup = Start-Process $source -ArgumentList '/Silent' -WorkingDirectory $lab -PassThru -WindowStyle Hidden
    if (!$setup.WaitForExit(900000)) { throw 'Official installer timeout' }
    Write-Stage "official installer exit $($setup.ExitCode)"
    if (!(Test-Path "$official\XiaomiPCManager.exe")) {
        Get-Content "$env:ProgramData\MI\AIot\Log\MiShareInstaller.log.txt" -Tail 8 -ErrorAction SilentlyContinue | ForEach-Object { Write-Stage $_ }
        Get-WinEvent -FilterHashtable @{LogName='Application'; StartTime=$setup.StartTime; Id=1000} -MaxEvents 2 -ErrorAction SilentlyContinue |
            ForEach-Object { Write-Stage "setup fault $($_.Properties[3].Value) $($_.Properties[6].Value)" }
    }
    Require ($setup.ExitCode -eq 0 -and (Test-Path "$official\XiaomiPCManager.exe")) 'official installation'
}

function Assert-OfficialRuntime {
    Require ((Core @('verify',$official)).runtime -eq $runtime) 'signed official runtime'
    $external = @((Core @('services','status')) | Where-Object { $_.name -in $serviceNames -and $_.state -eq 'external' })
    Require ($external.Count -eq $serviceNames.Count) 'official services not owned'
}

$accountFile = "$env:APPDATA\MI\MiSmartShare\clipboard_file\1234567890123.bmp"

function New-AccountFile {
    Require (!(Test-Path $accountFile)) 'no prior account data in guest'
    [IO.Directory]::CreateDirectory((Split-Path $accountFile)) | Out-Null
    [IO.File]::WriteAllText($accountFile,'preserve')
}

function Watch-TakeoverHost($Startup) {
    if (!$Startup.process) {
        $process = Get-Process MiSmartShareHost -ErrorAction SilentlyContinue
        if (!$process) { return }
        # Retain a handle so exit time and status survive an early host exit.
        $null = $process.Handle
        $Startup.process = $process
        Write-Stage "takeover host pid=$($process.Id) started=$($process.StartTime.ToString('HH:mm:ss.fff'))"
    }
    $process = $Startup.process
    if ($process.HasExited) {
        $duration = [int]($process.ExitTime - $process.StartTime).TotalMilliseconds
        throw "Takeover host exited code=$($process.ExitCode) after $duration ms, pipe observed=$([bool]$Startup.pipe)"
    }
    if (!$Startup.pipe -and [IO.Directory]::GetFiles('\\.\pipe\') -contains '\\.\pipe\xpm2_mi_smart_share_host_thrift_v1') {
        $Startup.pipe = $true
        Write-Stage "takeover pipe ready after $([int]((Get-Date) - $process.StartTime).TotalMilliseconds) ms"
    }
}

function Dismiss-HostFirewallPrompt([string]$Root) {
    $alert = [System.Windows.Automation.AutomationElement]::RootElement.FindFirst([System.Windows.Automation.TreeScope]::Children,
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty,'Windows Security Alert'))
    if (!$alert) { return }
    $nodes = $alert.FindAll([System.Windows.Automation.TreeScope]::Descendants,[System.Windows.Automation.Condition]::TrueCondition)
    if ($nodes | Where-Object { $_.Current.Name -eq "$Root\MiSmartShare\MiSmartShareHost.exe" }) {
        Invoke-Control $alert Cancel -ByName
        Write-Stage 'declined firewall access for the interconnect host'
    }
}

function Configure-Deployment([string]$Mode, [string]$Root, [string]$PreviousVersion) {
    $coexist = $scenario -eq 'coexist'
    Require (!(Test-Path $prefs)) 'no prior setup or consent'
    if ($build -eq 19044) { Decline-Prompt 'Networks' }
    Require (!(Get-Process XiaomiPCManager,MiSmartShareHost -ErrorAction SilentlyContinue)) 'original client and interconnect host initially closed'
    if ($coexist) { $originalHost = Start-OfficialClient }
    else {
        # Only appearance and close policy are test inputs. The wizard commits mode and consent.
        New-Item -Path $prefs | Out-Null
        Set-ItemProperty $prefs Theme 2 -Type DWord
        Set-ItemProperty $prefs KeepRunning 0 -Type DWord
    }
    Write-Stage "official processes: $((Get-Process XiaomiPCManager,XiaomiHost,MiSmartShareHost -ErrorAction SilentlyContinue).Name -join ',')"
    $desktop = Start-Process $exe -PassThru
    $window = App-Window $desktop
    $view = Deployment-View $window
    Wait-Step $view 0
    if ($coexist -and $build -eq 19044) { (Find-Control $view SetupNext).SetFocus() }
    Invoke-Control $window SetupNext
    Wait-Step $view 1
    if ($scenario -eq 'coexist') {
        $advanced = Wait-For 'coexist expander' { Find-Control $view '继续由原版管家运行互联' -ByName }
        $advanced.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
        $button = Wait-For 'coexist option' { Find-Control $view '保留原版入口（高级）' -ByName }
        $button.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    Wait-For 'deployment mode selected' { ((Get-ItemProperty $prefs).SetupDraft | ConvertFrom-Json).Mode -eq $mode } | Out-Null
    foreach ($step in 2,3,4,5) {
        Invoke-Control $window SetupNext
        Wait-Step $view $step
    }
    Write-Stage "before verification: $((Get-Process XiaomiPCManager,XiaomiHost,MiSmartShareHost -ErrorAction SilentlyContinue).Name -join ',')"
    if (!$coexist) {
        Require (!(Get-Process XiaomiPCManager,MiSmartShareHost -ErrorAction SilentlyContinue)) 'deployment ready without competing client or host'
    }
    Invoke-Control $window SetupNext
    if (!$coexist) { Invoke-Control $view '确认开启' -ByName }
    try { Wait-Step $view 6 }
    catch {
        Write-Stage "after verification: $((Get-Process XiaomiPCManager,XiaomiHost,MiSmartShareHost -ErrorAction SilentlyContinue).Name -join ',')"
        Get-Service -Name ($serviceNames + 'MiService') -ErrorAction SilentlyContinue | ForEach-Object { Write-Stage "$($_.Name) $($_.Status)" }
        Get-ChildItem "$env:ProgramData\MI\PCManager\logs\mi_smart_share_host\log*" -File -ErrorAction SilentlyContinue |
            Select-String 'owner.pid|service_checker|startup|\[error\]' | Select-Object -Last 12 | ForEach-Object { Write-Stage $_.Line }
        Get-Content "$env:ProgramData\MI\AIot\Log\smart_share_log.txt" -Tail 60 -Encoding utf8 -ErrorAction SilentlyContinue |
            Select-String 'dllmain|ERROR|FATAL|exception|quit|firewall' | ForEach-Object { Write-Stage $_.Line }
        Get-WinEvent -FilterHashtable @{ LogName='Application'; StartTime=$desktop.StartTime; Level=2 } -MaxEvents 5 -ErrorAction SilentlyContinue |
            ForEach-Object { Write-Stage "event $($_.ProviderName) $($_.Id) $($_.Properties[0].Value)" }
        throw
    }
    if ($build -eq 19044) { Dismiss-HostFirewallPrompt $Root }
    $draft = (Get-ItemProperty $prefs).SetupDraft | ConvertFrom-Json
    Require ($null -ne $draft.Selection) "module selection read back, enabled=$($draft.Selection.Count)"
    Invoke-Control $window SetupNext
    Wait-For 'deployment setup commit' {
        $record = Get-ItemProperty -LiteralPath $prefs
        $record.SetupMode -eq $mode -and $record.RuntimeVersion -eq $runtime -and !$record.SetupDraft
    } | Out-Null
    Write-Stage 'ok deployment mode committed'
    $active = @(Get-CimInstance Win32_Process -Filter "Name='MiSmartShareHost.exe'")
    Require ($active.Count -eq 1 -and $active[0].ExecutablePath -eq "$Root\MiSmartShare\MiSmartShareHost.exe") 'single active host executable'
    if ($scenario -eq 'coexist') {
        Require (!$originalHost.HasExited -and $originalHost.Id -eq $active[0].ProcessId) 'coexist retained original interconnect host'
    } else {
        Require ($active[0].CommandLine -match "(?:^|\s)--owner-pid\s+$($desktop.Id)(?:\s|$)") 'host owned by desktop'
    }
    Require ([bool](Get-Process XiaomiPCManager -ErrorAction SilentlyContinue) -eq ($scenario -eq 'coexist')) 'expected original client ownership'
    if (!$coexist) {
        Assert-DeploymentPreferences $Mode
        if ($PreviousVersion) {
            # The old wizard commits its preferences before navigation and page loading.
            Open-DeploymentSettings $view $Mode $PreviousVersion $draft.Selection.Count
            Write-Stage "ok previous desktop ready after setup pid=$($desktop.Id)"
        }
        Close-DeploymentDesktop $desktop
    }
}

function Remove-OfficialDesktop([string]$Before) {
    $startup = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    Set-ItemProperty $startup HyperFluent ('"' + $exe + '" --background')
    if ($scenario -eq 'takeover') {
        Require ((Official-State) -ceq $Before) 'original services and drivers intact before uninstall'
    }
    Install-Msi Candidate /x
    Assert-Clean
    Require (!(Get-ItemProperty $startup -Name HyperFluent -ErrorAction SilentlyContinue)) 'own startup removed'
    Require ((Official-State) -ceq $before) 'original services and drivers preserved'
    if ($scenario -eq 'takeover') {
        Require ((Official-DriverPackages) -ceq [IO.File]::ReadAllText("$lab\packages.txt")) 'original driver packages preserved'
    }
    Require ((Test-Path "$official\XiaomiPCManager.exe") -and !(Test-Path $managed)) 'original client preserved, no managed install'
    Require ((Get-Content $accountFile -Raw) -eq 'preserve') 'original user data preserved'
}

if ($HelpersOnly) { return }
if (Test-Path $phase) {
    Require ((Get-Content $phase -Raw) -eq "$version-$scenario") 'runtime removal checkpoint'
    if ($scenario -eq 'takeover') {
        Assert-Installed
        Assert-OfficialRuntime
        Remove-OfficialDesktop ([IO.File]::ReadAllText("$lab\original.txt"))
        return
    }
    Assert-Removed
    return
}
Assert-Clean
[IO.File]::WriteAllText($sentinel,'preserve')
Require (!(Test-Path $managed) -and !(Test-Path $official)) 'no existing runtime'
Require (!(Get-Service -Name $serviceNames -ErrorAction SilentlyContinue)) 'no previous interconnect services'
if ($scenario -eq 'takeover') { Install-Official }
Install-Msi Candidate
Assert-Installed
if ($scenario -eq 'takeover' -or ($scenario -eq 'managed' -and $runtime -eq '6.0.2.47')) {
    Assert-Product Candidate $version
    Assert-Payload
}
Require ((Core @('inspect',$original)).runtime -eq $runtime) "signed source $runtime"
if ($scenario -in 'managed','account','device') {
    if (Test-Path "$PSScriptRoot\VcRedist.exe") {
        Require (!(Test-Path "$env:SystemRoot\System32\vcruntime140.dll")) 'clean guest without system VC runtime'
        Core @('setup',$original) -MissingRuntime
        Require (!(Test-Path $managed) -and !(Get-Service -Name $serviceNames -ErrorAction SilentlyContinue)) 'no partial deployment before prerequisites'
        Install-VcRuntime
    }
    $setupArgs = @('setup',$original)
    if ($scenario -eq 'device') { $setupArgs += '--device-service=TM2420' }
    if ($scenario -eq 'managed') {
        $groups = 'pad-drivers','cast-drivers','camera-drivers'
        foreach ($group in $groups) { Require ((Core @($group,'status')).state -eq 'missing') "$group initially absent" }
        $setupArgs += $groups
    }
    Core $setupArgs | Out-Null
    if ($scenario -eq 'managed') {
        foreach ($group in $groups) { Require ((Core @($group,'status')).state -eq 'installed') "$group installed" }
    }
    Require ((Core @('verify',$managed)).runtime -eq $runtime) 'managed runtime verified'
    $services = @((Core @('services','status')) | Where-Object { $_.name -in $serviceNames })
    foreach ($item in $services) { Write-Stage "service $($item.name): $($item.state)" }
    $running = @($services | Where-Object state -eq 'running')
    if ($running.Count -ne $serviceNames.Count) {
        Get-CimInstance Win32_Service | Where-Object Name -in $serviceNames | ForEach-Object {
            Write-Stage "$($_.Name) $($_.State) exit $($_.ExitCode) service code $($_.ServiceSpecificExitCode)"
        }
        Get-WinEvent -FilterHashtable @{LogName='Application'; Id=1000} -MaxEvents 4 -ErrorAction SilentlyContinue |
            ForEach-Object { Write-Stage "fault $($_.Properties[0].Value) $($_.Properties[3].Value) $($_.Properties[6].Value)" }
    }
    Require ($running.Count -eq $serviceNames.Count) 'six managed services running'
    if ($scenario -eq 'device') { Test-DeviceService }
    if ($scenario -eq 'account') {
        Require (!(Get-Service MiService -ErrorAction SilentlyContinue)) 'MiService initially absent'
        Test-AccountConflict
        Require (Test-Path "$managed\MiService\MiService.exe") 'account service payload present'
        Core @('services','start','MiService') | Out-Null
        Require ((Get-Service MiService).Status -eq 'Running') 'MiService started'
        Require ((Core @('clients','status')).state -eq 'registered') 'managed account and manager client records'
    }
    if ($scenario -eq 'managed' -and $runtime -eq '6.0.2.47') {
        Configure-Deployment '独立部署' $managed
        if (Test-Path "$PSScriptRoot\StartupRecovery.ps1") { & "$PSScriptRoot\StartupRecovery.ps1" }
        if ($build -eq 19044) { Wait-ManagedServicesAfterExit }
        $app = Start-DeploymentDesktop '独立部署' $managed $version
        Close-DeploymentDesktop $app
    }
    Require (!(Test-Path -LiteralPath $cache)) 'uninstall source absent'
    Install-Msi Candidate /x 1603
    Assert-Installed
    Require (Test-Path $managed) 'missing uninstall source retained runtime'
    [IO.Directory]::CreateDirectory((Split-Path $cache)) | Out-Null
    Copy-Item -LiteralPath $original -Destination $cache
    Require ((Get-Item -LiteralPath $cache).Length -eq (Get-Item -LiteralPath $original).Length) 'uninstall source restored'
    Install-Msi Candidate /x @(0,3010)
    if ($script:msiCode -eq 0) { Assert-Removed }
}
else {
    if ($scenario -eq 'coexist') { Install-Official }
    Assert-OfficialRuntime
    $before = Official-State
    New-AccountFile
    if ($scenario -eq 'coexist') { Configure-Deployment '与原版共存' $official }
    else {
        $packages = Official-DriverPackages
        Configure-Deployment '接管互联' $official
        if (Test-Path "$PSScriptRoot\StartupRecovery.ps1") { & "$PSScriptRoot\StartupRecovery.ps1" }
        $app = Start-DeploymentDesktop '接管互联' $official $version
        Close-DeploymentDesktop $app
        # VirtualHID can be unplugged when the original host exits. Compare the driver store
        # immediately and the complete live PnP inventory after enumeration at boot.
        Require ((Official-DriverPackages) -ceq $packages) 'original packages intact after host exit'
        [IO.File]::WriteAllText("$lab\packages.txt",$packages)
        [IO.File]::WriteAllText("$lab\original.txt",$before)
        [IO.File]::WriteAllText($phase,"$version-$scenario")
        return
    }
    Remove-OfficialDesktop $before
}
