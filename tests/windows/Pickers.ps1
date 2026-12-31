Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
public static class PickerWindow {
    [DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern System.IntPtr GetAncestor(System.IntPtr handle, uint flags);
}
'@

function File-Dialog($Owner) {
    Wait-For 'file picker' {
        $handle = [PickerWindow]::GetForegroundWindow()
        if ($handle -ne 0) {
            $dialog = [System.Windows.Automation.AutomationElement]::FromHandle($handle)
            if ($dialog.Current.ClassName -eq '#32770' -and $dialog.Current.ProcessId -eq $Owner.Id -and (Find-Control $dialog 'Cancel' -ByName)) {
                Write-Stage "picker $($dialog.Current.Name) app=$($Owner.Id) process=$($dialog.Current.ProcessId)"
                return $dialog
            }
        }
    }
}
function Choose-Paths($Dialog, [string]$Names) {
    $item = Wait-For 'file name' {
        $focus = [System.Windows.Automation.AutomationElement]::FocusedElement
        if ($focus.Current.ControlType -eq [System.Windows.Automation.ControlType]::Edit -and $focus.Current.ProcessId -eq $Dialog.Current.ProcessId) { return $focus }
    }
    $item.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue($Names)
    $action = if ($Names.StartsWith('"')) { 'Open' } else { 'Select Folder' }
    Invoke-Control $Dialog $action -ByName
}

Assert-Clean
[IO.File]::WriteAllText($sentinel,'preserve')
Install-Msi Candidate
Assert-Installed
New-Item $prefs -Force | Out-Null
Set-ItemProperty $prefs SetupMode '独立部署'
Set-ItemProperty $prefs KeepRunning 0 -Type DWord
$files = New-Item "$lab\photos" -ItemType Directory
[IO.File]::WriteAllText("$files\one.txt",'one')
[IO.File]::WriteAllText("$files\two.txt",'two')
foreach ($level in 'Highest','Limited') {
    $command = @'
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole('Administrators')
$app = Start-Process "$env:ProgramFiles\HyperFluent\App\HyperFluent.Desktop.exe" -PassThru
"$isAdmin $($app.Id)" | Set-Content "C:\HyperFluentLab\$isAdmin.txt"
'@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($command))
    $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -WindowStyle Hidden -EncodedCommand $encoded"
    $taskName = "HyperFluentPicker$level"
    Register-ScheduledTask -TaskName $taskName -User 'LabUser' -RunLevel $level -Action $action | Out-Null
    Start-ScheduledTask -TaskName $taskName
    $admin = $level -eq 'Highest'
    $receipt = Wait-For "$level launch" { Get-Content "$lab\$admin.txt" -ErrorAction SilentlyContinue }
    Require ($receipt.Split(' ')[0] -eq $admin.ToString()) "$level admin=$admin"
    $desktop = Get-Process -Id $receipt.Split(' ')[1]
    $window = App-Window $desktop
    $share = Wait-For 'share nav' { Find-Control $window ShareNav }
    $share.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $split = Wait-For 'send files' { Find-Control $window '选择文件' -ByName }
    # UIA may expose the InputSite child. GA_ROOT resolves the top-level owner before the picker opens.
    $ownerHwnd = [PickerWindow]::GetAncestor([IntPtr]$window.Current.NativeWindowHandle, 2)
    Require ($ownerHwnd -ne [IntPtr]::Zero) "$level picker owner hwnd=$ownerHwnd"
    $split.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $picker = File-Dialog $desktop
    Invoke-Control $picker 'Cancel' -ByName
    Wait-For 'picker closed' { [PickerWindow]::GetForegroundWindow() -eq $ownerHwnd } | Out-Null
    Start-Sleep -Milliseconds 700
    Wait-For 'cancel keeps selection empty' { (Find-Control $window FileTitle).Current.Name -eq '拖入文件或文件夹' } | Out-Null
    Write-Stage "ok $level cancel"
    $split.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $picker = File-Dialog $desktop
    Choose-Paths $picker ('"{0}\one.txt" "{0}\two.txt"' -f $files)
    Wait-For 'multi select' { (Find-Control $window FileTitle).Current.Name -eq '已选择 2 项' } | Out-Null
    Write-Stage "ok $level multi"
    $split.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    Invoke-Control ([System.Windows.Automation.AutomationElement]::RootElement) '选择文件夹' -ByName
    $picker = File-Dialog $desktop
    Choose-Paths $picker $files.FullName
    Wait-For 'selected folder' { (Find-Control $window FilesText).Current.Name -match 'photos' } | Out-Null
    Write-Stage "ok $level folder"
    $desktop.Refresh()
    Require ($desktop.CloseMainWindow() -and $desktop.WaitForExit(20000)) "$level clean exit"
    Unregister-ScheduledTask $taskName -Confirm:$false
}
Write-LifecycleSnapshot 'after-picker-exit'
Install-Msi Candidate /x
Assert-Clean
