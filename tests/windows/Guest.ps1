param([Parameter(Mandatory)]$Serial)
$ErrorActionPreference = 'Stop'
if ($env:COMPUTERNAME -ne 'HF-LAB' -or (Get-CimInstance Win32_BIOS).SerialNumber -cne '__LAB_SERIAL__' -or
    !([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole('Administrators')) {
    throw 'Requires a disposable elevated HyperFluent guest'
}

function Write-Stage([string]$Label) {
    if ($Label.StartsWith('PASS ') -and (Test-Path "$PSScriptRoot\Source.txt")) { $Label = "DIAGNOSTIC $Label" }
    $Serial.WriteLine("HF $Label")
}
function Get-EvaluationDeadline($License, $Window, [long]$Installed, [DateTimeOffset]$Now) {
    if ($Installed -le 0 -or $Installed -gt $Now.ToUnixTimeSeconds() -or
        ($Window -and ($Installed -ne $Window.installDate -or $Installed -lt $Window.start -or $Installed -gt $Window.ready))) {
        throw 'Windows install time does not match provisioning'
    }
    $limits = @(
        if ($Window) { $Window.until }
        # WMI can report an unset FILETIME as 1601-01-01.
        if ($License.EvaluationEndDate.Year -gt 1601) {
            ([DateTimeOffset]$License.EvaluationEndDate).ToUnixTimeSeconds()
        }
        if ($License.GracePeriodRemaining -gt 0) {
            $Now.AddMinutes($License.GracePeriodRemaining).ToUnixTimeSeconds()
        }
    )
    if (!$limits.Count) { throw 'Missing evidence of the permitted evaluation period' }
    $end = [Math]::Min([long]($limits | Sort-Object | Select-Object -First 1), ($Installed + 90 * 86400))
    if ($end -le $Now.ToUnixTimeSeconds()) { throw 'Evaluation period ended' }
    $end
}
function Require([bool]$Result, [string]$Label) {
    if (!$Result) { throw "Failed: $Label" }
    Write-Stage "ok $Label"
}
function Install-Msi([string]$Name, [string]$Action = '/i', [int[]]$Expected = @(0)) {
    $package = Join-Path $PSScriptRoot "$Name.msi"
    $suffix = if ($Expected -contains 1603) { '-missing-source' }
    $log = "$lab\$Name-$($Action.Substring(1))$suffix.log"
    $process = Start-Process -FilePath msiexec.exe -ArgumentList "$Action $package /qn /norestart /L*v $log" -PassThru -WindowStyle Hidden
    if (!$process.WaitForExit(900000)) { throw "Installer timeout $Name $Action" }
    if ($Action -eq '/x') {
        $level = Select-String -LiteralPath $log -CaseSensitive -Pattern '\bUILevel = (\d+)\s*$' | Select-Object -Last 1
        if ($level) {
            Write-Stage "msi uninstall$suffix UILevel=$($level.Matches[0].Groups[1].Value)"
        }
    }
    if ($process.ExitCode -notin $Expected) {
        Get-WinEvent -FilterHashtable @{LogName='Application'; StartTime=$process.StartTime; Level=2} -ErrorAction SilentlyContinue |
            Where-Object ProviderName -in '.NET Runtime','Application Error' | ForEach-Object {
                Write-Stage "$($_.ProviderName) $($_.Id)"
                $_.Message -split "\r?\n" | Select-Object -First 10 | ForEach-Object { Write-Stage $_ }
            }
        $lines = Get-Content -LiteralPath $log
        $failure = $lines | Select-String 'Return value 3|返回值\s*3|returned actual error code|Error 172[0-3]|Note: 1: 172[0-3]' | Select-Object -First 1
        $lines | Select-String 'action ended|Action start|custom action|error [1-9]\d{3}|PrepareInstall|Exception|ErrorCode|actual error|Return value 3|返回值\s*3' |
            Select-Object -Last 15 | ForEach-Object { Write-Stage $_.Line }
        $end = if ($failure) { $failure.LineNumber } else { $lines.Count }
        $lines | Select-Object -First $end | Select-Object -Last 18 | ForEach-Object { Write-Stage $_ }
    }
    Require ($process.ExitCode -in $Expected) "msi $Action $Name code=$($process.ExitCode) expected=$Expected"
    $script:msiCode = $process.ExitCode
}
function Assert-Clean {
    Require (!(Get-Service HyperFluentHandoffRecovery -ErrorAction SilentlyContinue)) 'recovery service absent'
    Require (!(Test-Path $exe) -and !(Test-Path $link) -and !(Test-Path $prefs)) 'app shortcuts and preferences absent'
    $uninstallRoots = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall','HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall'
    $registration = foreach ($root in $uninstallRoots) {
        Get-ChildItem $root -ErrorAction SilentlyContinue | ForEach-Object { Get-ItemProperty $_.PSPath }
    }
    Require (!(Test-Path (Split-Path (Split-Path $exe)) -PathType Container) -and !($registration | Where-Object DisplayName -eq 'HyperFluent')) 'program files and MSI registration absent'
    Require (!(Get-Process -Name HyperFluent.Desktop -ErrorAction SilentlyContinue)) 'desktop stopped'
}
function Assert-Installed {
    Require ((Get-Item $exe).VersionInfo.ProductVersion.Split('+')[0] -eq $version) 'candidate version'
    Require (Test-Path $link) 'start menu shortcut'
    Require ((Get-Content $sentinel -Raw) -eq 'preserve') 'user file preserved'
}
function Set-SendLink([string]$Target) {
    # WScript uses the system code page for .lnk paths on the en-US guest.
    $temporary = Join-Path (Split-Path $sendTo) ([guid]::NewGuid().ToString() + '.lnk')
    $shortcut = (New-Object -ComObject WScript.Shell).CreateShortcut($temporary)
    $shortcut.TargetPath = $Target
    $shortcut.WorkingDirectory = Split-Path $Target
    $shortcut.Arguments = '--send'
    $shortcut.Save()
    [IO.File]::Move($temporary, $sendTo)
}
function Get-SendLink {
    $folder = (New-Object -ComObject Shell.Application).NameSpace((Split-Path $sendTo))
    $folder.ParseName((Split-Path $sendTo -Leaf)).GetLink
}
function Test-SendLink([string]$Target) {
    if (!(Test-Path -LiteralPath $sendTo)) { return $false }
    $shortcut = Get-SendLink
    $shortcut.Path -eq $Target -and $shortcut.WorkingDirectory -eq (Split-Path $Target) -and $shortcut.Arguments -ceq '--send'
}

function Test-SendEntry([string]$Target) {
    $shortcut = Get-SendLink
    $process = Start-Process -FilePath $shortcut.Path -ArgumentList ('--send', ('"' + $sentinel + '"')) -PassThru
    $window = App-Window $process
    Require ($window -ne $null) 'SendTo entry launches the desktop window'
    if (!$process.HasExited) {
        Require ($process.CloseMainWindow() -and $process.WaitForExit(20000)) 'SendTo entry closes cleanly'
    }
}

. "$PSScriptRoot\Ui.ps1"
$lab = 'C:\HyperFluentLab'
$version = Get-Content "$PSScriptRoot\Version.txt" -Raw
$scenario = Get-Content "$PSScriptRoot\Scenario.txt" -Raw
$build = [Environment]::OSVersion.Version.Build
$exe = "$env:ProgramFiles\HyperFluent\App\HyperFluent.Desktop.exe"
$link = "$env:ProgramData\Microsoft\Windows\Start Menu\Programs\HyperFluent.lnk"
$sendTo = Join-Path ([Environment]::GetFolderPath('SendTo')) '小米互传 (HyperFluent).lnk'
$prefs = 'HKCU:\Software\HyperFluent'
$sentinel = "$env:USERPROFILE\Downloads\manual.txt"
$phase = "$lab\restart.txt"
Write-Stage "start $scenario $version $build"
if (Test-Path "$PSScriptRoot\Source.txt") { Write-Stage (Get-Content "$PSScriptRoot\Source.txt" -Raw) }
Require ($build -eq '__LAB_BUILD__') 'expected Windows build'
$board = Get-CimInstance Win32_BaseBoard
Require ($board.Manufacturer -ceq '__LAB_VENDOR__' -and $board.Product -ceq '__LAB_BOARD__') 'expected __LAB_ROLE__ motherboard'
$licenses = @(Get-CimInstance SoftwareLicensingProduct -Property Description,LicenseStatus,GracePeriodRemaining,EvaluationEndDate `
    -Filter "ApplicationID='55c92734-d682-4d71-983e-d6ec3f16059f' AND PartialProductKey IS NOT NULL")
$os = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion'
$edition = $os.EditionID
$approval = "$PSScriptRoot\Evaluation.json"
if ($edition -like '*Eval' -or $licenses.Description -match 'TIMEBASED_EVAL' -or (Test-Path $approval)) {
    $expectedEdition = if ($build -eq 19044) { 'EnterpriseSEval' } else { 'IoTEnterpriseSEval' }
    Require ($edition -ceq $expectedEdition -and $licenses.Count -eq 1 -and
        $licenses[0].Description -match 'TIMEBASED_EVAL') 'expected temporary Windows evaluation'
    $license = $licenses[0]
    Write-Stage "evaluation $edition status=$($license.LicenseStatus) remaining=$($license.GracePeriodRemaining)"
    $evaluation = if (Test-Path $approval) { Get-Content $approval -Raw | ConvertFrom-Json }
    $deadline = Get-EvaluationDeadline $license $evaluation $os.InstallDate ([DateTimeOffset]::UtcNow)
    Write-Stage "evaluation until $deadline"
} else {
    Require ([bool]($licenses | Where-Object { $_.LicenseStatus -eq 1 -or $_.GracePeriodRemaining -gt 0 })) 'Windows license or grace period active'
}
function Install-VcRuntime {
    $prereq = Start-Process "$PSScriptRoot\VcRedist.exe" -ArgumentList '/install /quiet /norestart' -PassThru -Wait -WindowStyle Hidden
    Require ($prereq.ExitCode -eq 0) "VC runtime prerequisite: $($prereq.ExitCode)"
}
if ($scenario -in 'lifecycle','update' -and !(Test-Path $phase) -and (Test-Path "$PSScriptRoot\VcRedist.exe")) {
    Install-VcRuntime
}
function Assert-ControlSource {
    $source = "$PSScriptRoot\Source.txt"
    $candidate = "$PSScriptRoot\Candidate.txt"
    $escaped = [regex]::Escape($version)
    if (Test-Path $source) {
        if ((Test-Path $candidate) -or $version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+-rc\.[1-9][0-9]?$' -or
            [IO.File]::ReadAllText($source) -cnotmatch "^diagnostic scripts=[0-9a-f]{40} local=$escaped\z") {
            throw 'Invalid local control source'
        }
        return
    }
    $identity = [IO.File]::ReadAllText($candidate)
    if ($scenario -cnotin 'reentry','device-vfs-cli','device-vfs-external' -or
        $version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+$' -or
        $identity -cnotmatch "^candidate v$escaped-rc\.[1-9][0-9]* commit=[0-9a-f]{40} run=[1-9][0-9]* attempt=[1-9][0-9]*\z") {
        throw 'Invalid candidate control source'
    }
    Write-Stage $identity
}
if ($scenario -in 'device-vfs','device-vfs-cli','device-vfs-external','device-vfs-restart') {
    . "$PSScriptRoot\Payload.ps1"
    . "$PSScriptRoot\Runtime.ps1" -HelpersOnly
    . "$PSScriptRoot\DeviceVfs.ps1"
    return
}
if ($scenario -in 'oem-netfilter','oem-tm2424') {
    . "$PSScriptRoot\Runtime.ps1" -HelpersOnly
    . "$PSScriptRoot\OemNetFilter.ps1"
    return
}
if ($scenario -eq 'reentry') {
    . "$PSScriptRoot\Payload.ps1"
    . "$PSScriptRoot\Deployment.ps1"
    . "$PSScriptRoot\Runtime.ps1" -HelpersOnly
    . "$PSScriptRoot\Reentry.ps1"
    if ($script:reentryReboot) {
        Write-Stage 'reboot before reentry cleanup check'
        shutdown.exe /r /t 0
        return
    }
    Write-Stage "PASS $scenario $version $build"
    shutdown.exe /s /t 0
    return
}
if ($scenario -eq 'recovery-064') {
    . "$PSScriptRoot\Recovery064.ps1"
    Write-Stage "PASS $scenario $version $build"
    shutdown.exe /s /t 0
    return
}
if ($scenario -in 'clean','pickers','update','interrupt','lifecycle') {
    . "$PSScriptRoot\Inventory.ps1"
    if (Test-Path $phase) { Write-LifecycleSnapshot 'restarted' }
    else { Write-LifecycleSnapshot 'baseline' }
}
if ($scenario -in 'pickers','update') {
    if ($scenario -eq 'pickers') { . "$PSScriptRoot\Pickers.ps1" }
    else { . "$PSScriptRoot\Update.ps1" }
    Write-LifecycleSnapshot 'after-uninstall'
    Write-Stage "PASS $scenario $version $build"
    shutdown.exe /s /t 0
    return
}
if ($scenario -eq 'interrupt') {
    Assert-Clean
    [IO.File]::WriteAllText($sentinel,'preserve')
    Install-Msi Candidate
    Assert-Installed
    $process = Start-Process $exe -PassThru
    $window = App-Window $process
    Wait-Step $window 0
    Invoke-Control $window SetupNext
    Stop-Process -Id $process.Id -Force
    $process.WaitForExit()
    Start-Sleep -Seconds 2
    $process = Start-Process $exe -PassThru
    $window = App-Window $process
    $draft = (Get-ItemProperty $prefs).SetupDraft | ConvertFrom-Json
    Require ($draft.Step -in 0,1) 'setup interruption left a recoverable step'
    Write-Stage "reopened setup draft step=$($draft.Step) pid=$($process.Id)"
    Write-LifecycleSnapshot 'interrupted'
    if ($draft.Step -eq 1) { Invoke-Control $window SetupBack }
    Configure-Local $window
    Install-Msi Candidate /x
    Assert-Clean
    Write-LifecycleSnapshot 'after-uninstall'
    Write-Stage "PASS $scenario $version $build"
    shutdown.exe /s /t 0
    return
}
if ($scenario -in 'managed','account','device','takeover','coexist','managed-upgrade','takeover-upgrade') {
    . "$PSScriptRoot\Payload.ps1"
    . "$PSScriptRoot\Deployment.ps1"
    if ($scenario -in 'managed-upgrade','takeover-upgrade') {
        . "$PSScriptRoot\Runtime.ps1" -HelpersOnly
        Test-DeploymentUpgrade
        return
    }
    $freshTakeover = $scenario -eq 'takeover' -and !(Test-Path $phase)
    $script:startupReboot = $false
    $script:startupRebootMessage = ''
    . "$PSScriptRoot\Runtime.ps1"
    if ($script:startupReboot) {
        Write-Stage $script:startupRebootMessage
        shutdown.exe /r /t 0
        return
    }
    if ($freshTakeover) {
        Write-Stage 'reboot before checking original devices and uninstalling'
        shutdown.exe /r /t 0
        return
    }
    if ($script:msiCode -eq 3010) {
        [IO.File]::WriteAllText($phase,"$version-$scenario")
        Write-Stage 'pending removal, reboot requested'
        shutdown.exe /r /t 0
        return
    }
    Write-Stage "PASS $scenario $version $build"
    shutdown.exe /s /t 0
    return
}
if ($scenario -eq 'clean') {
    Assert-Clean
    [IO.File]::WriteAllText($sentinel,'preserve')
    Write-Stage "system VC runtime present: $(Test-Path $env:SystemRoot\System32\vcruntime140.dll)"
    Install-Msi Candidate
    Assert-Installed
    $process = Start-Process $exe -PassThru
    $window = App-Window $process
    Configure-Local $window
    if ($build -eq 26100) { Test-Diagnostics $window }
    Write-LifecycleSnapshot 'configured'
    Install-Msi Candidate /x
    Assert-Clean
    Write-LifecycleSnapshot 'after-uninstall'
    Write-Stage "PASS $scenario $version $build"
    shutdown.exe /s /t 0
    return
}
if ($scenario -ne 'lifecycle') { throw 'Unknown scenario' }
. "$PSScriptRoot\PackageVersion.ps1"
function Assert-UpgradedPreferences {
    $current = Get-ItemProperty -LiteralPath $prefs
    Require ($current.SetupMode -ceq '仅本地功能' -and $current.Theme -eq 2) 'upgraded local mode and theme retained'
    Require ($current.PSObject.Properties.Name -notcontains 'SetupDraft') 'no setup draft after upgrade'
}

function Test-UpgradedLaunch {
    $desktop = Start-Process -FilePath $exe -PassThru
    $window = App-Window $desktop
    if ($build -eq 26100) {
        Require ((Find-Control $window Nav) -and !(Find-Control $window SetupNext)) 'normal launch opened navigation without setup'
        $settings = Wait-For 'settings' { Find-Control $window Settings -ByName }
        $selection = $settings.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
        $selection.Select()
        Wait-For 'upgraded settings page' {
            $button = Find-Control $window ConfigureButton
            $selection.Current.IsSelected -and $button -and $button.Current.IsEnabled -and !$button.Current.IsOffscreen
        } | Out-Null
        Write-Stage 'ok normal launch opened settings'
    } else {
        Wait-For 'responsive upgraded WinUI window' {
            $desktop.Refresh()
            $desktop.MainWindowHandle.ToInt64() -eq $window.Current.NativeWindowHandle -and
                $window.Current.IsEnabled -and !$window.Current.IsOffscreen -and $desktop.Responding
        } | Out-Null
        Write-Stage 'ok normal launch responsive WinUI window'
    }
    Require ($desktop.CloseMainWindow() -and $desktop.WaitForExit(20000) -and $desktop.ExitCode -eq 0) 'normal launch clean exit'
    Assert-UpgradedPreferences
}

if (!(Test-Path $phase)) {
    Assert-Clean
    [IO.File]::WriteAllText($sentinel,'preserve')
    Install-Msi Previous
    $baseline = (Get-Item $exe).VersionInfo.ProductVersion.Split('+')[0]
    Require ([version](Get-MsiVersion $baseline) -lt [version](Get-MsiVersion $version) -and
        ($version -ne '0.6.4' -or $baseline -ceq '0.6.3')) "upgrade source $baseline"
    $process = Start-Process $exe -PassThru
    $window = App-Window $process
    Wait-Step $window 0
    Invoke-Control $window SetupNext
    Wait-Step $window 1
    Stop-Process -Id $process.Id
    $process.WaitForExit()
    $process = Start-Process $exe -PassThru
    $window = App-Window $process
    Wait-Step $window 1
    Invoke-Control $window SetupBack
    Configure-Local $window
    Require (!(Test-Path -LiteralPath $sendTo)) 'send shortcut absent before test'
    Set-SendLink $exe
    Set-ItemProperty -LiteralPath $prefs -Name Theme -Value 2 -Type DWord
    Install-Msi Candidate
    Assert-Installed
    Require ($process.HasExited) 'upgrade stopped running app'
    Write-LifecycleSnapshot 'upgraded'
    Require (Test-SendLink $exe) 'send shortcut preserved across upgrade'
    Assert-UpgradedPreferences
    [IO.File]::WriteAllText($phase,$version)
    Write-Stage 'reboot requested'
    shutdown.exe /r /t 0
    return
}
Require ((Get-Content $phase -Raw) -eq $version) 'restart checkpoint'
Assert-Installed
Assert-UpgradedPreferences
Require (Test-SendLink $exe) 'send shortcut preserved across restart'
Test-UpgradedLaunch
Test-SendEntry $exe
Install-Msi Candidate /x
Assert-Clean
Require (!(Test-Path -LiteralPath $sendTo)) 'owned send shortcut removed'
Install-Msi Candidate
Assert-Installed
$foreign = "$env:SystemRoot\System32\notepad.exe"
Set-SendLink $foreign
$process = Start-Process $exe -PassThru
$window = App-Window $process
Configure-Local $window
Install-Msi Candidate /x
Assert-Clean
Require (Test-SendLink $foreign) 'foreign shortcut with same name preserved'
Require ((Get-Content $sentinel -Raw) -eq 'preserve') 'uninstall preserved user file'
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::ExtractToDirectory("$PSScriptRoot\Candidate.zip","$lab\portable")
$portable = "$lab\portable\HyperFluent-$version-win-x64\HyperFluent.Desktop.exe"
$process = Start-Process $portable -PassThru
$window = App-Window $process
Wait-Step $window 0
if (!$process.CloseMainWindow() -or !$process.WaitForExit(20000)) { throw 'ZIP close failed' }
Require (!(Test-Path $link) -and !(Test-Path $exe)) 'ZIP did not install MSI or shortcut'
Write-LifecycleSnapshot 'after-portable-exit'
Write-Stage "PASS $scenario $version $build"
shutdown.exe /s /t 0
