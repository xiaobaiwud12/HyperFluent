# Invoked only after Guest.ps1 verifies the disposable standard guest and evaluation window.
if ($scenario -cne 'recovery-064' -or $build -ne 26100 -or $version -cne '0.6.4' -or
    $env:COMPUTERNAME -ne 'HF-LAB' -or !$Serial -or !(Test-Path "$PSScriptRoot\Source.txt")) {
    throw 'Use the guarded 0.6.4 recovery diagnostic'
}
. "$PSScriptRoot\Payload.ps1"
. "$PSScriptRoot\Update.ps1" -HelpersOnly
Write-Stage (Get-Content "$PSScriptRoot\Source.txt" -Raw)
Require (@(Get-NetAdapter).Count -eq 0 -and !(Test-Path $phase)) 'fresh offline standard guest'
$review = Get-ProductCode Review
$mixed = Get-ProductCode Mixed
$fixed = Get-ProductCode Candidate
$msi = New-Object -ComObject WindowsInstaller.Installer
Require (@($review,$mixed,$fixed | Sort-Object -Unique).Count -eq 3) 'three different MSI products'

function Assert-LocalSettings([switch]$Restored) {
    $state = Get-ItemProperty $prefs
    Require ($state.SetupMode -ceq '仅本地功能' -and $state.PSObject.Properties.Name -notcontains 'SetupDraft') 'local mode without draft'
    if (!$Restored) { Require ($state.Theme -eq 2 -and $state.KeepRunning -eq 0) 'theme and close preference retained' }
    Require ((Get-Content $sentinel -Raw) -ceq 'preserve') 'user file preserved'
}

function Assert-MixedDeployment {
    $registrations = @(foreach ($path in 'SOFTWARE','SOFTWARE\WOW6432Node') {
        Get-ChildItem "HKLM:\$path\Microsoft\Windows\CurrentVersion\Uninstall" |
            ForEach-Object { Get-ItemProperty $_.PSPath } | Where-Object DisplayName -eq 'HyperFluent'
    })
    Require ($registrations.Count -eq 2 -and $msi.ProductState($fixed) -eq -1) 'exactly two old registrations'
    foreach ($code in $review,$mixed) {
        Require ($msi.ProductState($code) -eq 5 -and $code -in $registrations.PSChildName) "installed $code"
    }

    $prefix = "HyperFluent-$version-win-x64/"
    $root = Split-Path $exe
    $stale = 'HyperFluent.Desktop.exe','HyperFluent.Desktop.dll','HyperFluent.Hardware.dll','Plugins/ThinkBook/HyperFluent.ThinkBook.dll'
    $old = [IO.Compression.ZipFile]::OpenRead("$PSScriptRoot\Review.zip")
    $next = [IO.Compression.ZipFile]::OpenRead("$PSScriptRoot\Mixed.zip")
    try {
        $diff = @(foreach ($file in Get-ChildItem -LiteralPath $root -File -Recurse -Force) {
            $name = $file.FullName.Substring($root.Length+1).Replace('\','/')
            $entry = $next.GetEntry($prefix + $name)
            $actual = (Get-FileHash -LiteralPath $file.FullName).Hash
            if ($entry) {
                $stream = $entry.Open()
                try { $expected = (Get-FileHash -InputStream $stream).Hash }
                finally { $stream.Dispose() }
                if ($actual -ceq $expected) { continue }
            }
            $stream = $old.GetEntry($prefix + $name).Open()
            try { Require ((Get-FileHash -InputStream $stream).Hash -ceq $actual) "retained review file $name" }
            finally { $stream.Dispose() }
            if ($entry) { $name } else { 'extra' }
        })
        $expectedDiff = $stale + (@('extra') * 4)
        Require ($diff.Count -eq 8 -and !(Compare-Object $expectedDiff $diff)) 'four stale binaries and four obsolete files'
        foreach ($entry in $next.Entries) {
            if ($entry.Name -and !(Test-Path -LiteralPath (Join-Path $root $entry.FullName.Substring($prefix.Length)) -PathType Leaf)) {
                throw "Mixed install missing $($entry.FullName)"
            }
        }
    } finally { $old.Dispose(); $next.Dispose() }
}

function Close-LocalDesktop($App) {
    Require ($App.CloseMainWindow() -and $App.WaitForExit(20000) -and $App.ExitCode -eq 0) "desktop $($App.Id) exited 0"
    Require (!(Get-Process HyperFluent.Desktop -ErrorAction SilentlyContinue)) 'desktop stopped'
}

function Test-Entry([string]$Entry, [string]$Expected) {
    $app = Wait-For "$Entry desktop" { Get-Process HyperFluent.Desktop -ErrorAction SilentlyContinue } 60
    Require (@($app).Count -eq 1 -and $app.Path -eq $exe -and
        $app.MainModule.FileVersionInfo.ProductVersion.Split('+')[0] -ceq $Expected) "$Entry desktop $($app.Id) $Expected"
    $null = $app.Handle
    $window = App-Window $app
    Require ((Find-Control $window Nav) -and !(Find-Control $window SetupNext)) 'navigation without setup'
    $settings = Wait-For 'settings' { Find-Control $window Settings -ByName }
    $selection = $settings.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern)
    $selection.Select()
    Wait-For 'local settings' {
        $button = Find-Control $window ConfigureButton
        $selection.Current.IsSelected -and $button -and $button.Current.IsEnabled -and
            !$button.Current.IsOffscreen -and $button.Current.HelpText -ceq '当前：仅本地功能'
    } | Out-Null
    Require ($app.Responding -and !(Find-Control $window SetupNext)) "$Entry interactive settings"
    Close-LocalDesktop $app
    Assert-LocalSettings -Restored:($Expected -eq '0.6.3')
}

function Select-Checkbox([string]$Pattern) {
    $box = Installer-Control $Pattern
    $toggle = $box.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    Require ($toggle.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::Off) "$Pattern initially off"
    $toggle.Toggle()
    Wait-For 'checkbox on' { $toggle.Current.ToggleState -eq [System.Windows.Automation.ToggleState]::On } | Out-Null
    Write-Stage "checked $Pattern"
}

Assert-Clean
Install-VcRuntime
[IO.File]::WriteAllText($sentinel,'preserve')
Install-Msi Review
Assert-Product Review $version
Assert-Payload Review
$app = Start-Process $exe -PassThru
Configure-Local (App-Window $app)
Close-LocalDesktop $app
Set-ItemProperty $prefs Theme 2 -Type DWord
Set-ItemProperty $prefs KeepRunning 0 -Type DWord
Install-Msi Mixed
Assert-MixedDeployment
Assert-LocalSettings

$log = "$lab\FullUI.log"
$ui = Start-Process msiexec.exe -ArgumentList "/i $PSScriptRoot\Candidate.msi /L*v $log" -PassThru
Select-Checkbox '^我接受许可协议'
$install = Installer-Control '^安装\('
$install.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
$finish = Installer-Control '^完成\(' 300
Require (!(Get-Process HyperFluent.Desktop -ErrorAction SilentlyContinue)) 'no desktop before Finish'
Select-Checkbox '^启动\s*HyperFluent'
$finish.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
Require ($ui.WaitForExit(90000) -and $ui.ExitCode -eq 0) 'full UI installer exited 0'
Require ((Select-String -LiteralPath $log -Pattern '\bUILevel = 5\s*$' -Quiet) -and
    (Select-String -LiteralPath $log -Pattern '\bOpenDesktop\b' -Quiet)) 'full UI OpenDesktop'
Assert-Installed
Assert-Product Candidate $version
Require ($msi.ProductState($review) -eq -1 -and $msi.ProductState($mixed) -eq -1) 'both old products removed'
Assert-Payload
Assert-LocalSettings
Test-Entry Finish $version
$shortcut = [Diagnostics.ProcessStartInfo]::new()
$shortcut.FileName = $link
$shortcut.UseShellExecute = $true
$shortcut.Verb = 'open'
[void][Diagnostics.Process]::Start($shortcut)
Test-Entry StartMenu $version

$log = "$lab\Downgrade.log"
$job = Start-Process msiexec.exe -ArgumentList "/i $PSScriptRoot\Previous.msi /qn /norestart /L*v $log" -PassThru
Require ($job.WaitForExit(180000) -and $job.ExitCode -eq 1603) 'direct downgrade refused 1603'
$lines = Get-Content -LiteralPath $log
$lines | Select-String 'WIX_DOWNGRADE_DETECTED|LaunchConditions|已安装更高版本|MainEngineThread is returning' |
    Select-Object -Last 15 | ForEach-Object { Write-Stage "downgrade log $($_.Line)" }
Require ([bool]($lines -match ('WIX_DOWNGRADE_DETECTED.*' + [regex]::Escape($fixed))) -and
    [bool]($lines -match 'LaunchConditions\D+3\D*$|已安装更高版本的 HyperFluent')) "downgrade blocked by $fixed"
Assert-Product Candidate $version
Assert-LocalSettings
Start-Process $exe
Test-Entry AfterRefusal $version
Install-Msi Candidate /x
Assert-Clean
Require ($msi.ProductState($fixed) -eq -1 -and (Get-Content $sentinel -Raw) -ceq 'preserve') 'candidate removed and user file preserved'
Install-Msi Previous
Assert-Product Previous '0.6.3'
Require (!(Test-Path $prefs)) 'fresh stable settings'
$app = Start-Process $exe -PassThru
Configure-Local (App-Window $app)
Close-LocalDesktop $app
Start-Process $exe
Test-Entry Restored '0.6.3'
