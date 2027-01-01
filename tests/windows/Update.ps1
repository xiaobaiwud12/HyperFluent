param([switch]$HelpersOnly)
Add-Type -AssemblyName System.IO.Compression.FileSystem

function Open-Update([string]$App, [string]$Extension) {
    $script:client = Start-Process $App -PassThru
    $window = App-Window $client
    $settings = Wait-For 'settings' { Find-Control $window Settings -ByName }
    $settings.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Control $window CheckUpdateButton
    $button = Wait-For 'available release' { Find-Control $window DownloadUpdate }
    $expected = if ($Extension -eq 'zip') { '下载 ZIP' } else { '下载并安装' }
    Require ($button.Current.Name -eq $expected) "$Extension update action"
    Require ((Find-Control $window UpdateNotes).Current.Name -eq 'Lab release') 'release notes'
    Invoke-Control $window DownloadUpdate
    $destination = Join-Path "$env:USERPROFILE\Downloads" "$prefix.$Extension"
    Wait-For "$Extension download" { Test-Path $destination } 180 | Out-Null
    Require ((Get-FileHash $destination).Hash -eq (Get-FileHash "$PSScriptRoot\Candidate.$Extension").Hash) "$Extension download matches candidate"
    $window
}

function Installer-Control([string]$Pattern, [int]$Seconds = 90) {
    Wait-For "MSI $Pattern" {
        $root = [System.Windows.Automation.AutomationElement]::RootElement
        $all = [System.Windows.Automation.Condition]::TrueCondition
        foreach ($dialog in $root.FindAll([System.Windows.Automation.TreeScope]::Children,$all)) {
            if ($dialog.Current.Name -notmatch 'HyperFluent' -or (Get-Process -Id $dialog.Current.ProcessId).Name -ne 'msiexec') { continue }
            foreach ($child in $dialog.FindAll([System.Windows.Automation.TreeScope]::Descendants,$all)) {
                if ($child.Current.Name -match $Pattern -and $child.Current.IsEnabled -and !$child.Current.IsOffscreen) {
                    Write-Stage "installer $($dialog.Current.ClassName) $($child.Current.AutomationId)"
                    return $child
                }
            }
        }
    } $Seconds
}

function Complete-InteractiveInstall([switch]$LaunchDesktop) {
    $accept = Installer-Control '^我接受许可协议'
    $accept.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern).Toggle()
    $install = Installer-Control '^安装\('
    $install.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
    $finish = Installer-Control '^完成\(' 600
    if ($LaunchDesktop) {
        $open = Installer-Control '^启动 HyperFluent'
        $toggle = $open.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
        if ($toggle.Current.ToggleState -eq 'Off') { $toggle.Toggle() }
        Require ($toggle.Current.ToggleState -eq 'On') 'MSI launch checked'
    }
    $finish.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

if ($HelpersOnly) { return }
Assert-Clean
[IO.File]::WriteAllText($sentinel,'preserve')
$prefix = "HyperFluent-$version-win-x64"
$assets = foreach ($ext in 'msi','zip') {
    $asset = Get-Item "$PSScriptRoot\Candidate.$ext"
    $id = if ($ext -eq 'msi') { 1 } else { 2 }
    @{ id=$id; name="$prefix.$ext"; size=$asset.Length; digest="sha256:$((Get-FileHash $asset.FullName).Hash)" }
}
$release = @{ tag_name="v$version"; draft=$false; prerelease=$false; body='Lab release'; assets=$assets }
[IO.File]::WriteAllText("$lab\release.json", ($release | ConvertTo-Json -Depth 4))
[IO.Compression.ZipFile]::ExtractToDirectory("$PSScriptRoot\Candidate.zip","$lab\portable")
$portable = "$lab\portable\$prefix"
$module = 'HyperFluent.Desktop.dll'
$expectedModule = (Get-FileHash "$portable\$module").Hash
$fixture = "$PSScriptRoot\Offline.dll"
Require ([version](Get-Item $fixture).VersionInfo.FileVersion -lt [version]$version) 'test client has previous version'
Copy-Item $fixture "$portable\$module" -Force
New-Item $prefs -Force | Out-Null
Set-ItemProperty $prefs SetupMode '仅本地功能'
Set-ItemProperty $prefs Theme 2 -Type DWord
$zipWindow = Open-Update "$portable\HyperFluent.Desktop.exe" zip
Wait-For 'ZIP reveal' { Find-Control $zipWindow RevealUpdate } | Out-Null
Require ($client.CloseMainWindow() -and $client.WaitForExit(20000) -and !(Test-Path $exe)) 'ZIP client exits without installation'
Install-Msi Previous
Require ((Get-Item $exe).VersionInfo.FileVersion -eq (Get-Item $fixture).VersionInfo.FileVersion) 'installed baseline version'
$folder = Split-Path $exe
foreach ($file in $module,'App.xbf','MainWindow.xbf','HyperFluent.Desktop.pri') {
    Copy-Item -LiteralPath "$portable\$file" -Destination "$folder\$file" -Force
    (Get-Item "$folder\$file").IsReadOnly = $false
}
$msiWindow = Open-Update $exe msi
Complete-InteractiveInstall
Require ($client.HasExited) 'installed update closed the old client'
Assert-Installed
Require ((Get-FileHash "$folder\$module").Hash -eq $expectedModule) 'installed DLL is the production payload'
Require ((Get-ItemProperty $prefs).Theme -eq 2 -and (Get-ItemProperty $prefs).SetupMode -eq '仅本地功能') 'in-app update retained preferences'
Write-LifecycleSnapshot 'updated'
Install-Msi Candidate /x
Assert-Clean
