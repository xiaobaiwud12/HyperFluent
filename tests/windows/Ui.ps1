Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
if ([Environment]::OSVersion.Version.Build -eq 19044) {
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
public static class LabInput {
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern System.IntPtr FindWindowEx(System.IntPtr parent, System.IntPtr last, string className, string title);
    [DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, int extra);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(int handle);
    [DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern System.IntPtr WindowFromPoint(long point);
    [DllImport("user32.dll")] public static extern System.IntPtr GetAncestor(System.IntPtr handle, uint flags);
}
'@
}

function Deployment-View($Window) {
    if ($build -ne 19044) { return $Window }
    # On 19044 the WinUI subtree is exposed on the input site, not its top-level HWND.
    Wait-For 'deployment WinUI input site' {
        $owner = [IntPtr]$Window.Current.NativeWindowHandle
        $bridge = [LabInput]::FindWindowEx($owner,0,'Microsoft.UI.Content.DesktopChildSiteBridge',$null)
        if (!$bridge.ToInt64()) { return }
        $child = [LabInput]::FindWindowEx($bridge,0,'InputSiteWindowClass',$null)
        if (!$child.ToInt64()) { return }
        $view = [System.Windows.Automation.AutomationElement]::FromHandle($child)
        if ($view.Current.ProcessId -eq $Window.Current.ProcessId -and [LabInput]::GetAncestor($child,2) -eq $owner) { $view }
    }
}

function Click-Setup($Window, [int]$Left, [int]$Top) {
    if ($scenario -in 'takeover','takeover-upgrade','coexist') { Decline-Prompt 'Networks' }
    $rect = $Window.Current.BoundingRectangle
    if ($rect.Width -lt 900 -or $rect.Height -lt 580) { throw "Unexpected setup layout: $rect" }
    $handle = $Window.Current.NativeWindowHandle
    [LabInput]::SetForegroundWindow($handle) | Out-Null
    if ($Left -lt 0) { $Left += $rect.Width }
    if ($Top -lt 0) { $Top += $rect.Height }
    $point = [System.Drawing.Point]::new($rect.Left+$Left, $rect.Top+$Top)
    $packed = ([long]$point.Y -shl 32) -bor $point.X
    Wait-For 'unobstructed setup click in foreground app' {
        [LabInput]::GetForegroundWindow().ToInt64() -eq $handle -and
            [LabInput]::GetAncestor([LabInput]::WindowFromPoint($packed),2).ToInt64() -eq $handle
    } | Out-Null
    [System.Windows.Forms.Cursor]::Position = $point
    [LabInput]::mouse_event(2,0,0,0,0)
    [LabInput]::mouse_event(4,0,0,0,0)
}

function Decline-Prompt([string]$Name) {
    $desktopRoot = [System.Windows.Automation.AutomationElement]::RootElement
    $prompt = $desktopRoot.FindFirst([System.Windows.Automation.TreeScope]::Children,
        [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::NameProperty,
            $Name))
    if (!$prompt) { return }
    $deny = Find-Control $prompt 'No' -ByName
    if ($deny -and $deny.Current.IsEnabled) {
        $deny.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Write-Stage "declined guest prompt: $Name"
    }
}

function Wait-For([string]$Label, [scriptblock]$Probe, [int]$Seconds = 45) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        $result = & $Probe
        if ($result) { return $result }
        Start-Sleep -Milliseconds 350
    } while ($timer.Elapsed.TotalSeconds -lt $Seconds)
    throw "Timeout: $Label"
}

function App-Window($Process) {
    Wait-For 'WinUI window' {
        $Process.Refresh()
        if ($Process.HasExited) {
            $events = Get-WinEvent -FilterHashtable @{LogName='Application'; StartTime=$Process.StartTime; Level=2} -MaxEvents 4 -ErrorAction SilentlyContinue
            foreach ($event in $events) {
                Write-Stage "$($event.ProviderName) $($event.Id)"
                $event.Message -split "\r?\n" | Select-Object -First 12 | ForEach-Object { Write-Stage $_ }
            }
            throw "Desktop exited $($Process.ExitCode)"
        }
        $byProcess = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $Process.Id)
        foreach ($root in [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $byProcess)) {
            if ($build -eq 19044 -and $root.Current.ClassName -eq 'WinUIDesktopWin32WindowClass') { return $root }
            if ((Find-Control $root 'SetupNext') -or (Find-Control $root 'Nav')) {
                Write-Stage "WinUI ready process $($Process.Id)"
                return $root
            }
        }
    } 90
}

function Find-Control($Parent, [string]$Key, [switch]$ByName) {
    $property = if ($ByName) { [System.Windows.Automation.AutomationElement]::NameProperty }
        else { [System.Windows.Automation.AutomationElement]::AutomationIdProperty }
    $condition = [System.Windows.Automation.PropertyCondition]::new($property, $Key)
    $Parent.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Invoke-Control($Parent, [string]$Key, [switch]$ByName) {
    if ($build -eq 19044 -and $Key -in 'SetupNext','SetupBack') {
        # A restored draft and the top-level HWND can both precede the live wizard buttons.
        $view = Deployment-View $Parent
        Wait-For "visible and enabled $Key" {
            $button = Find-Control $view $Key
            $button -and $button.Current.IsEnabled -and !$button.Current.IsOffscreen
        } | Out-Null
        Write-Stage "ready $Key pid=$($view.Current.ProcessId)"
        $left = if ($Key -eq 'SetupNext') { -88 } else { -206 }
        Click-Setup $Parent $left -43
        return
    }
    $control = Wait-For "button $Key" {
        $item = Find-Control $Parent $Key -ByName:$ByName
        if ($item -and $item.Current.IsEnabled) { $item }
    }
    $control.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Wait-Step($Parent, [int]$Step) {
    $startup = @{}
    Wait-For "setup step $Step" {
        if ($build -eq 26100 -and $Step -eq 6 -and $scenario -in 'takeover','takeover-upgrade','coexist','managed','managed-upgrade') {
            Decline-Prompt 'Let Windows and apps access your location?'
        }
        if ($Step -eq 6 -and $scenario -in 'takeover','takeover-upgrade') { Watch-TakeoverHost $startup }
        $draft = (Get-ItemProperty -LiteralPath $prefs -Name SetupDraft -ErrorAction SilentlyContinue).SetupDraft
        if (!$draft -or ($draft | ConvertFrom-Json).Step -ne $Step) { return }
        if ($build -eq 19044 -and $Parent.Current.ClassName -eq 'WinUIDesktopWin32WindowClass') { return $Parent.Current.IsEnabled }
        $next = Find-Control $Parent 'SetupNext'
        $next -and $next.Current.IsEnabled
    } | Out-Null
    if ($build -eq 19044) { Start-Sleep -Milliseconds 850 }
    Write-Stage "step $Step"
}

function Configure-Local($Window) {
    Wait-Step $Window 0
    Invoke-Control $Window SetupNext
    Wait-Step $Window 1
    if ($build -eq 19044) { Click-Setup $Window 286 375 }
    else {
        $radio = Wait-For 'local mode' { Find-Control $Window '仅本地功能' -ByName }
        $radio.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    }
    Wait-For 'local mode selected' { ((Get-ItemProperty $prefs).SetupDraft | ConvertFrom-Json).Mode -eq '仅本地功能' } | Out-Null
    Invoke-Control $Window SetupNext
    Wait-Step $Window 4
    Invoke-Control $Window SetupNext
    Wait-Step $Window 6
    Invoke-Control $Window SetupNext
    Wait-For 'local setup commit' {
        $record = Get-ItemProperty -LiteralPath $prefs
        $record.SetupMode -eq '仅本地功能' -and !$record.SetupDraft
    } | Out-Null
    Write-Stage 'local setup completed'
}

function Test-Diagnostics($Window) {
    Add-Type -AssemblyName System.Windows.Forms
    [System.Windows.Forms.Clipboard]::SetText('HF-clipboard-sentinel')
    $settings = Wait-For 'settings' { Find-Control $Window 'Settings' -ByName }
    $settings.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Control $Window DiagnosticsButton
    $report = Wait-For 'diagnostic preview' { Find-Control $Window DiagnosticPreview } 120
    $text = $report.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).Current.Value
    Write-Stage "preview length=$($text.Length) lines=$(($text -split '\r\n?|\n').Count)"
    Require ($text -match '### HyperFluent') 'diagnostic title'
    Require ($text.Contains($version) -and $text -match '仅本地功能') 'diagnostic version and mode'
    Require ($text -match 'MiService' -and $text -match '待重启') 'diagnostic service and reboot status'
    Require ($text -notmatch 'HF-clipboard-sentinel|LabUser|HF-LAB|HyperFluent/?Disposable|[a-z]:\\') 'redacted preview'
    Require ([System.Windows.Forms.Clipboard]::GetText() -eq 'HF-clipboard-sentinel') 'no automatic copy'
    Invoke-Control $Window '复制 Markdown' -ByName
    Wait-For 'diagnostic copy' { ([System.Windows.Forms.Clipboard]::GetText() -replace "\r\n?",[char]10) -ceq ($text -replace "\r\n?",[char]10) } | Out-Null
    Write-Stage 'ok clipboard matches approved preview'
    Invoke-Control $Window ConfigureButton
    Wait-Step $Window 0
    Invoke-Control $Window SetupNext
    Wait-Step $Window 1
    Require (((Get-ItemProperty $prefs).SetupDraft | ConvertFrom-Json).Mode -eq '仅本地功能') 'reconfigure retained local mode'
    Invoke-Control $Window SetupBack
    Configure-Local $Window
}
