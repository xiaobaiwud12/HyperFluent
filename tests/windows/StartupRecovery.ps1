# Executed from the diagnostic ISO after the real deployment wizard has exited.
$ErrorActionPreference = 'Stop'
if ($env:COMPUTERNAME -cne 'HF-LAB' -or (Get-CimInstance Win32_BIOS).SerialNumber -cne 'HyperFluentDisposable' -or
    !(Test-Path "$PSScriptRoot\Source.txt") -or $build -ne 26100 -or $version -notmatch '-rc\.\d+$' -or
    $runtime -cne '6.0.2.47' -or $scenario -notin 'managed','takeover') {
    throw 'Requires disposable Win11 diagnostic RC guest'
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
$desktop = Start-Process $exe -PassThru
$view = Deployment-View (App-Window $desktop)
Wait-For 'automatic service wait' { (Startup-Events) -contains '29/1' } | Out-Null
Require (!(Get-Process MiSmartShareHost -ErrorAction SilentlyContinue)) 'foreground defers host while SCM pending'
Write-Stage 'waiting for real 180s deadline'
Wait-For 'service timeout diagnostic' {
    Dismiss-XiaomiFirewall
    (Startup-Events) -contains '29/5'
} 215 | Out-Null
Require (!$oldWorker.HasExited -and !(Get-Process MiSmartShareHost -ErrorAction SilentlyContinue)) 'timeout did not kill or launch anything'
Wait-For 'repair on home' { (Find-Control $view SetupAction).Current.Name -eq '修复应用接力' } | Out-Null
Invoke-Control $view SetupAction
Invoke-Control $view '检查并修复' -ByName
Write-Stage 'confirmed repair via real WinUI'
Wait-For 'repair result' {
    Dismiss-XiaomiFirewall
    $trace = @(Startup-Events)
    if ($trace -contains '31/3') {
        $texts = $view.FindAll([System.Windows.Automation.TreeScope]::Descendants,
            [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name } |
            Where-Object { $_ -match '退出码|未完成|失败' }
        Write-Stage ('repair failure UTF8base64=' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes(($texts -join ' '))))
        throw 'repair failed'
    }
    $trace -contains '31/2'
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
    Wait-For 'recovered dashboard' { Find-Control $view '独立互联已启动，正在监听设备和传输请求。' -ByName } | Out-Null
} finally {
    Write-Stage "managed trace $((Startup-Events) -join ',')"
}
Close-DeploymentDesktop $desktop
Require ((Core @('lan','restore')).state -eq 'restored') 'restored original service configuration'
Write-Stage 'startup recovery verified managed'
