param([switch]$HelpersOnly)
. "$PSScriptRoot\Inventory.ps1"
$runtime = Get-Content "$PSScriptRoot\Runtime.txt" -Raw
$original = "$PSScriptRoot\Xiaomi.exe"
$cache = "$env:LOCALAPPDATA\HyperFluent\Packages\XiaomiPCManager_$runtime.exe"
$managed = "$env:ProgramFiles\HyperFluent\Runtime\$runtime"
$official = "$env:ProgramFiles\MI\XiaomiPCManager\$runtime"
$core = Join-Path (Split-Path $exe) 'hyperfluent-core.exe'
$serviceNames = 'MAFSvr','XiaomiService','micont_service','DistributedService','handoff_service','dist_service'
$clients = 'HKLM:\SOFTWARE\Timi Personal Computing\Update\Clients'
$startupRecoveryPath = Join-Path $PSScriptRoot 'StartupRecovery.ps1'
$startupRecovery = $scenario -in 'managed','takeover' -and (Test-Path -LiteralPath $startupRecoveryPath)
if ($startupRecovery) { . $startupRecoveryPath -StartupHelpersOnly }

function Get-StartupPhase([string]$Stage) {
    "startup-$Stage|$version|$scenario"
}

function Get-StartupTransferValue {
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Software\HyperFluent')
    if (!$key) { return $null }
    try {
        $value = $key.GetValue('StartupTransfer', $null)
        if ($null -eq $value) { return $null }
        return [string]$value
    } finally {
        $key.Dispose()
    }
}

function Enable-TakeoverLoginStartup($Window, $View) {
    $button = Wait-For 'takeover startup option' { Find-Control $View '接管启动项' -ByName } 30
    Invoke-Control $View '接管启动项' -ByName
    $outcome = Wait-For 'takeover startup choice' {
        $confirm = Find-Control $Window '接管' -ByName
        if ($confirm -and $confirm.Current.IsEnabled) {
            return [pscustomobject]@{ Kind = 'confirm'; Control = $confirm }
        }
        $notice = Find-Control $Window SetupNotice
        if ($notice) {
            $labels = @($notice.FindAll([System.Windows.Automation.TreeScope]::Descendants,
                [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name })
            if (($labels -join ' ') -match '原版开机自启动已关闭，未修改登录启动项') {
                return [pscustomobject]@{ Kind = 'off'; Control = $notice }
            }
        }
    } 30
    if ($outcome.Kind -eq 'confirm') {
        $outcome.Control.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        $command = '"' + $exe + '" --background'
        Wait-For 'takeover startup transfer' {
            (Get-LoginStartupValue) -ieq $command -and (Get-StartupTransferValue)
        } 120 | Out-Null
        Wait-For 'takeover startup option refreshed' {
            Find-Control $View '恢复启动项' -ByName
        } 30 | Out-Null
        Write-Stage 'ok product UI transferred original startup'
    } else {
        Require ($null -eq (Get-LoginStartupValue)) 'no HyperFluent Run entry when original startup is off'
        Require ($null -eq (Get-StartupTransferValue)) 'no takeover startup record when original startup is off'
        Write-Stage 'ok original startup already off'
    }
}

function Get-StartupOwnershipSet {
    $inventory = Get-LifecycleInventory -Scenario $scenario -RuntimeVersion $runtime `
        -HfRoot "$env:ProgramFiles\HyperFluent" -OfficialRoot "$env:ProgramFiles\MI\XiaomiPCManager" `
        -Build $build -AccountSentinel $accountFile
    $hf = @()
    $oem = @()
    foreach ($row in $inventory.Ownership) {
        if ($row.State -eq 'present') {
            $hf += "ownership:$($row.Group):$($row.State):owned=$($row.Owned):reused=$($row.Reused)"
        }
    }
    foreach ($row in $inventory.Services) {
        if ($row.Owner -eq 'hf') { $hf += "service:$($row.Name)" }
        elseif ($row.Owner -eq 'oem') { $oem += "service:$($row.Name)" }
    }
    foreach ($row in $inventory.KernelServices) {
        if ($row.Owner -eq 'hf') { $hf += "kernel:$($row.Name)" }
        elseif ($row.Owner -eq 'oem') { $oem += "kernel:$($row.Name)" }
    }
    foreach ($row in $inventory.Filters) {
        if ($row.Owner -eq 'hf') { $hf += "filter:$($row.Name)" }
        elseif ($row.Owner -eq 'oem') { $oem += "filter:$($row.Name)" }
    }
    foreach ($row in $inventory.Packages) {
        $token = "package:$($row.Driver)|$($row.Inf)|$($row.Package)"
        if ($row.Owner -eq 'hf') { $hf += $token }
        elseif ($row.Owner -eq 'oem') { $oem += $token }
    }
    foreach ($row in $inventory.Bindings) {
        $token = "binding:$($row.Hardware)|$($row.Service)|$($row.Inf)"
        if ($row.Owner -eq 'hf') { $hf += $token }
        elseif ($row.Owner -eq 'oem') { $oem += $token }
    }
    foreach ($row in $inventory.Accounts) {
        $token = "account:$($row.Kind):$($row.Name)"
        if ($row.Owner -eq 'hf') { $hf += $token }
        elseif ($row.Owner -eq 'oem') { $oem += $token }
    }
    $hfTasks = @()
    $oemTasks = @()
    foreach ($row in $inventory.Tasks) {
        $token = "task:$($row.Kind):$($row.Scope):$($row.Name):$($row.Image)"
        if ($row.Owner -eq 'hf') { $hfTasks += $token }
        elseif ($row.Owner -eq 'oem') { $oemTasks += $token }
    }
    [pscustomobject]@{
        Hf = @($hf | Sort-Object -Unique)
        Oem = @($oem | Sort-Object -Unique)
        HfTasks = @($hfTasks | Sort-Object -Unique)
        OemTasks = @($oemTasks | Sort-Object -Unique)
    }
}

function Select-StartupOwnershipCore($Values) {
    return @($Values | Where-Object { $_ -notlike 'filter:*' -and $_ -notlike 'binding:*' })
}

function Assert-SameOwnershipSet($Actual, $Expected, [string]$Label) {
    $actualSorted = @($Actual | Sort-Object -Unique)
    $expectedSorted = @($Expected | Sort-Object -Unique)
    $missing = @($expectedSorted | Where-Object { $_ -notin $actualSorted })
    $extra = @($actualSorted | Where-Object { $_ -notin $expectedSorted })
    if ($missing.Count -or $extra.Count) {
        throw "Failed: $Label (missing=$($missing -join ','); extra=$($extra -join ','))"
    }
}

function Get-StartupOwnershipLedgerPath {
    Join-Path $lab 'startup-ownership.json'
}

function Read-StartupOwnershipLedger {
    $path = Get-StartupOwnershipLedgerPath
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { return @() }
    $raw = [IO.File]::ReadAllText($path) | ConvertFrom-Json
    if ($null -eq $raw) { return @() }
    return @($raw)
}

function Get-StartupOwnershipStage([string]$Stage) {
    $rows = @(Read-StartupOwnershipLedger)
    $match = @($rows | Where-Object { $_.Stage -ceq $Stage })
    if ($match.Count -ne 1) { throw "Missing or duplicate ownership stage: $Stage" }
    return $match[0]
}

function Save-StartupOwnershipStage([string]$Stage, $Set) {
    $rows = @(Read-StartupOwnershipLedger)
    if (@($rows | Where-Object { $_.Stage -ceq $Stage }).Count) {
        throw "Duplicate ownership stage: $Stage"
    }
    $rows += [pscustomobject]@{
        Stage = $Stage
        Hf = @($Set.Hf)
        Oem = @($Set.Oem)
        HfTasks = @($Set.HfTasks)
        OemTasks = @($Set.OemTasks)
    }
    $json = ConvertTo-Json -InputObject @($rows) -Depth 6
    [IO.File]::WriteAllText((Get-StartupOwnershipLedgerPath), $json)
}

function Assert-StartupOwnership([string]$Stage) {
    $set = Get-StartupOwnershipSet
    switch ($Stage) {
        'baseline' {
            Require (@($set.Hf).Count -eq 0 -and @($set.HfTasks).Count -eq 0) 'baseline has no HyperFluent ownership'
        }
        'official-installed' {
            Require ($scenario -eq 'takeover') 'official ownership stage requires takeover'
            Require (@($set.Hf).Count -eq 0 -and @($set.HfTasks).Count -eq 0) 'official installation has no HyperFluent ownership'
            foreach ($name in $serviceNames) {
                Require (@($set.Oem) -contains "service:$name") "original $name ownership recorded"
            }
            Require (@($set.Oem) -contains 'account:client:MiService' -and
                @($set.Oem) -contains 'account:client:XiaomiPCManager') 'original client ownership recorded'
            Require (@($set.Oem | Where-Object { $_ -like 'package:*' }).Count -gt 0) 'original driver package ownership recorded'
        }
        'installed' {
            Require (@($set.Hf).Count -eq 0 -and @($set.HfTasks).Count -eq 0) 'MSI installation adds no lifecycle ownership'
            if ($scenario -eq 'takeover') {
                $official = Get-StartupOwnershipStage 'official-installed'
                Assert-SameOwnershipSet (Select-StartupOwnershipCore $set.Oem) (Select-StartupOwnershipCore $official.Oem) 'original core ownership retained after MSI installation'
            }
        }
        'deployed' {
            Require ($scenario -eq 'managed') 'deployed ownership stage requires managed'
            Require (@($set.Oem).Count -eq 0 -and @($set.OemTasks).Count -eq 0) 'managed deployment has no original ownership'
            foreach ($name in $serviceNames) {
                Require (@($set.Hf) -contains "service:$name") "managed $name ownership recorded"
            }
            foreach ($group in 'PadDrivers','CastDrivers','CameraDrivers') {
                Require (@($set.Hf | Where-Object { $_ -like "ownership:${group}:present:*" }).Count -eq 1) "managed $group ownership recorded"
            }
            Require (@($set.Hf | Where-Object { $_ -like 'package:*' }).Count -gt 0) 'managed driver package ownership recorded'
            Require (@($set.HfTasks).Count -eq 0) 'managed deployment adds no login task'
        }
        'configured' {
            if ($scenario -eq 'managed') {
                Require (@($set.Oem).Count -eq 0 -and @($set.OemTasks).Count -eq 0) 'managed configuration has no original ownership'
                $deployed = Get-StartupOwnershipStage 'deployed'
                Assert-SameOwnershipSet (Select-StartupOwnershipCore $set.Hf) (Select-StartupOwnershipCore $deployed.Hf) 'managed core ownership retained after configuration'
                Require (@($set.HfTasks).Count -eq 0) 'managed configuration adds no login task'
            } else {
                Require (@($set.Hf).Count -eq 0) 'takeover configuration adds no HyperFluent lifecycle ownership'
                $official = Get-StartupOwnershipStage 'official-installed'
                Assert-SameOwnershipSet (Select-StartupOwnershipCore $set.Oem) (Select-StartupOwnershipCore $official.Oem) 'original core ownership retained after takeover configuration'
                foreach ($task in $set.HfTasks) {
                    Require ($task -like 'task:run:user:HyperFluent:*') "takeover login task ownership $task"
                }
            }
        }
        'after-startup-recovery' {
            if ($scenario -eq 'managed') {
                Require (@($set.Oem).Count -eq 0 -and @($set.OemTasks).Count -eq 0 -and @($set.HfTasks).Count -eq 0) 'managed startup recovery leaves no foreign or login ownership'
                foreach ($name in $serviceNames) {
                    Require (@($set.Hf) -contains "service:$name") "managed $name ownership retained after startup recovery"
                }
                foreach ($group in 'PadDrivers','CameraDrivers') {
                    Require (@($set.Hf | Where-Object { $_ -like "ownership:${group}:present:*" }).Count -eq 1) "managed $group ownership retained after startup recovery"
                }
                Require (@($set.Hf | Where-Object { $_ -like 'ownership:CastDrivers:present:*' }).Count -eq 0) 'managed cast ownership released by supplement drill'
                Require (@($set.Hf | Where-Object { $_ -like 'package:*' }).Count -gt 0) 'remaining managed package ownership recorded'
            } else {
                Require (@($set.Hf).Count -eq 0) 'takeover startup recovery adds no HyperFluent lifecycle ownership'
                $official = Get-StartupOwnershipStage 'official-installed'
                Assert-SameOwnershipSet (Select-StartupOwnershipCore $set.Oem) (Select-StartupOwnershipCore $official.Oem) 'original core ownership retained after startup recovery'
                foreach ($task in $set.HfTasks) {
                    Require ($task -like 'task:run:user:HyperFluent:*') "takeover recovery login task ownership $task"
                }
            }
        }
        'after-login-enabled' {
            if ($scenario -eq 'managed') {
                $recovered = Get-StartupOwnershipStage 'after-startup-recovery'
                Assert-SameOwnershipSet (Select-StartupOwnershipCore $set.Hf) (Select-StartupOwnershipCore $recovered.Hf) 'managed core ownership retained after enabled login'
                Require (@($set.Oem).Count -eq 0 -and @($set.OemTasks).Count -eq 0 -and @($set.HfTasks).Count -eq 0) 'managed enabled login cleanup has no foreign or login ownership'
            } else {
                Require (@($set.Hf).Count -eq 0 -and @($set.HfTasks).Count -eq 0) 'takeover enabled login cleanup leaves no HyperFluent ownership'
                $official = Get-StartupOwnershipStage 'official-installed'
                Assert-SameOwnershipSet (Select-StartupOwnershipCore $set.Oem) (Select-StartupOwnershipCore $official.Oem) 'original core ownership retained after enabled login'
            }
        }
        'after-login-disabled' {
            if ($scenario -eq 'managed') {
                $recovered = Get-StartupOwnershipStage 'after-startup-recovery'
                Assert-SameOwnershipSet (Select-StartupOwnershipCore $set.Hf) (Select-StartupOwnershipCore $recovered.Hf) 'managed core ownership retained after disabled login'
                Require (@($set.Oem).Count -eq 0 -and @($set.OemTasks).Count -eq 0 -and @($set.HfTasks).Count -eq 0) 'managed disabled login has no foreign or login ownership'
            } else {
                Require (@($set.Hf).Count -eq 0 -and @($set.HfTasks).Count -eq 0) 'takeover disabled login leaves no HyperFluent ownership'
                $official = Get-StartupOwnershipStage 'official-installed'
                Assert-SameOwnershipSet (Select-StartupOwnershipCore $set.Oem) (Select-StartupOwnershipCore $official.Oem) 'original core ownership retained after disabled login'
            }
        }
        'before-uninstall' {
            if ($scenario -eq 'managed') {
                $recovered = Get-StartupOwnershipStage 'after-startup-recovery'
                Assert-SameOwnershipSet (Select-StartupOwnershipCore $set.Hf) (Select-StartupOwnershipCore $recovered.Hf) 'managed core ownership intact before uninstall'
                Require (@($set.Oem).Count -eq 0 -and @($set.OemTasks).Count -eq 0 -and @($set.HfTasks).Count -eq 0) 'managed pre-uninstall ownership clean'
            } else {
                Require (@($set.Hf).Count -eq 0 -and @($set.HfTasks).Count -eq 0) 'takeover pre-uninstall leaves no HyperFluent ownership'
                $official = Get-StartupOwnershipStage 'official-installed'
                Assert-SameOwnershipSet (Select-StartupOwnershipCore $set.Oem) (Select-StartupOwnershipCore $official.Oem) 'original core ownership intact before uninstall'
            }
        }
        'uninstall-missing-source' {
            Require ($scenario -eq 'managed') 'missing-source uninstall stage requires managed'
            $recovered = Get-StartupOwnershipStage 'after-startup-recovery'
            Assert-SameOwnershipSet (Select-StartupOwnershipCore $set.Hf) (Select-StartupOwnershipCore $recovered.Hf) 'managed core ownership intact after missing-source rejection'
            Require (@($set.Oem).Count -eq 0 -and @($set.OemTasks).Count -eq 0 -and @($set.HfTasks).Count -eq 0) 'managed missing-source rejection keeps ownership clean'
        }
        { $_ -eq 'after-uninstall' -or $_ -eq 'after-uninstall-restart' } {
            Require (@($set.Hf).Count -eq 0 -and @($set.HfTasks).Count -eq 0) "ownership $Stage removed all HyperFluent items"
            if ($scenario -eq 'takeover') {
                $official = Get-StartupOwnershipStage 'official-installed'
                Assert-SameOwnershipSet (Select-StartupOwnershipCore $set.Oem) (Select-StartupOwnershipCore $official.Oem) "original core ownership retained after $Stage"
                Assert-SameOwnershipSet $set.OemTasks $official.OemTasks "original startup tasks restored after $Stage"
                Require ($null -eq (Get-StartupTransferValue)) 'takeover startup transfer record removed by uninstall'
            } else {
                Require (@($set.Oem).Count -eq 0 -and @($set.OemTasks).Count -eq 0) 'managed uninstall leaves no original ownership'
            }
        }
        default { throw "Unknown ownership stage: $Stage" }
    }
    Save-StartupOwnershipStage $Stage $set
    Write-Stage "ownership stage $Stage hf=$(@($set.Hf).Count) hfTasks=$(@($set.HfTasks).Count) oem=$(@($set.Oem).Count) oemTasks=$(@($set.OemTasks).Count)"
}

function Complete-StartupOwnership([string]$FinalStage) {
    $rows = @(Read-StartupOwnershipLedger)
    $observed = @($rows | ForEach-Object { $_.Stage })
    $expected = if ($scenario -eq 'managed') {
        @('baseline','installed','deployed','configured','after-startup-recovery','after-login-enabled','after-login-disabled','before-uninstall','uninstall-missing-source',$FinalStage)
    } else {
        @('baseline','official-installed','installed','configured','after-startup-recovery','after-login-enabled','after-login-disabled','before-uninstall',$FinalStage)
    }
    if (($observed -join '|') -cne ($expected -join '|')) {
        throw "Failed: ownership stage sequence $($observed -join ',') expected $($expected -join ',')"
    }
    $last = $rows[$rows.Count - 1]
    if ($last.Stage -cne $FinalStage -or @($last.Hf).Count -ne 0 -or @($last.HfTasks).Count -ne 0) {
        throw "Failed: final ownership verification $FinalStage"
    }
    Write-Stage "ownership verified $scenario"
}

function Core([string[]]$Arguments, [switch]$MissingRuntime, [switch]$AllowSetupRestart, [string]$ExpectedError, [switch]$VfsRestart) {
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
    if ($VfsRestart) {
        Require (($Arguments -join ' ') -ceq 'vfs-drivers remove' -and $job.ExitCode -eq 3010 -and
            ($output.Result | ConvertFrom-Json).state -ceq 'pending') 'VFS pending removal 3010'
        return
    }
    if ($ExpectedError) {
        Write-Stage "core $($Arguments[0]) exit=$($job.ExitCode) stderr=$($failure.Result.Trim())"
        Require ($job.ExitCode -eq 1) "$($Arguments[0]) failed as expected"
        Require ($failure.Result.Contains($ExpectedError)) "reported missing $ExpectedError"
        return
    }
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
    Assert-LifecycleHfRemoved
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
    Write-LifecycleSnapshot 'device-before-account'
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
    $serviceRows = @(Get-CimInstance Win32_Service | Where-Object Name -in ($serviceNames + @('MiService','MiDeviceService','MiPlayCastService')) |
        Sort-Object Name)
    $services = @($serviceRows | ForEach-Object { "$($_.Name)|$($_.StartMode)|$($_.PathName)" })
    $drivers = @(Get-CimInstance Win32_PnPSignedDriver | Where-Object { $_.DriverProviderName -match 'Xiaomi|Timi' } |
        Sort-Object DeviceID | ForEach-Object {
            Write-Stage "official driver $($_.DeviceClass) $($_.InfName) $($_.DriverVersion)"
            "$($_.DeviceID)|$($_.InfName)|$($_.DriverVersion)"
        })
    Write-Stage "official services=$($services.Count) drivers=$($drivers.Count)"
    $presentServiceNames = @($serviceRows | ForEach-Object { $_.Name })
    $missingServices = @($serviceNames | Where-Object { $_ -notin $presentServiceNames })
    Require ($missingServices.Count -eq 0 -and $drivers.Count -gt 0) 'original services and drivers registered'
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
    $networkServices = @(Get-Service -Name netprofm,NlaSvc)
    foreach ($service in $networkServices) {
        Write-Stage "preinstall network service $($service.Name) $($service.Status)"
    }
    $setup = Start-Process $source -ArgumentList '/Silent' -WorkingDirectory $lab -PassThru -WindowStyle Hidden
    if (!$setup.WaitForExit(900000)) { throw 'Official installer timeout' }
    Write-Stage "official installer exit $($setup.ExitCode)"
    if (!(Test-Path "$official\XiaomiPCManager.exe")) {
        Get-Content "$env:ProgramData\MI\AIot\Log\MiShareInstaller.log.txt" -Tail 8 -ErrorAction SilentlyContinue | ForEach-Object { Write-Stage $_ }
        Get-WinEvent -FilterHashtable @{LogName='Application'; StartTime=$setup.StartTime; Id=1000} -MaxEvents 2 -ErrorAction SilentlyContinue |
            ForEach-Object { Write-Stage "setup fault $($_.Properties[3].Value) $($_.Properties[6].Value)" }
        Get-WinEvent -FilterHashtable @{LogName='System'; ProviderName='Service Control Manager'; StartTime=$setup.StartTime; Id=7031,7034,7036} -ErrorAction SilentlyContinue |
            Where-Object { $_.Properties[0].Value -in $networkServices.DisplayName } |
            ForEach-Object { Write-Stage "setup network event $($_.Id) $($_.Properties[0].Value) $($_.Properties[1].Value)" }
    }
    Require ($setup.ExitCode -eq 0 -and (Test-Path "$official\XiaomiPCManager.exe")) 'official installation'
    Write-LifecycleSnapshot 'official-installed'
    if ($startupRecovery) { Assert-StartupOwnership 'official-installed' }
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
    if ($scenario -eq 'takeover' -and $startupRecovery) {
        Enable-TakeoverLoginStartup $window $view
    }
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
    Write-LifecycleSnapshot 'configured'
    if ($startupRecovery) { Assert-StartupOwnership 'configured' }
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
    Write-LifecycleSnapshot 'before-uninstall'
    if ($startupRecovery) { Assert-StartupOwnership 'before-uninstall' }
    $startup = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    $seedStartup = $true
    if ($startupRecovery -and $scenario -eq 'takeover') {
        $transferJson = Get-StartupTransferValue
        if ($transferJson) {
            $transfer = $transferJson | ConvertFrom-Json
            if ($null -eq $transfer.AddedTarget) {
                # This record means the product already disabled its own login entry.
                # Injecting an unowned value here would become foreign state the product preserves.
                Require ($null -eq (Get-LoginStartupValue)) 'takeover login startup absent while transfer target is disabled'
                $seedStartup = $false
            } elseif ($transfer.AddedTarget -ine $exe) {
                throw 'Takeover startup transfer target does not match HyperFluent'
            }
        }
    }
    if ($seedStartup) {
        Set-ItemProperty $startup HyperFluent ('"' + $exe + '" --background')
    }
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
    Write-LifecycleSnapshot 'after-uninstall'
    if ($startupRecovery) { Assert-StartupOwnership 'after-uninstall' }
}

function Invoke-ManagedRemoval {
    Require (!(Test-Path -LiteralPath $cache)) 'uninstall source absent'
    Write-LifecycleSnapshot 'before-uninstall'
    if ($startupRecovery) { Assert-StartupOwnership 'before-uninstall' }
    Install-Msi Candidate /x 1603
    Assert-Installed
    Require (Test-Path $managed) 'missing uninstall source retained runtime'
    Write-LifecycleSnapshot 'uninstall-missing-source'
    if ($startupRecovery) { Assert-StartupOwnership 'uninstall-missing-source' }
    [IO.Directory]::CreateDirectory((Split-Path $cache)) | Out-Null
    Copy-Item -LiteralPath $original -Destination $cache
    Require ((Get-Item -LiteralPath $cache).Length -eq (Get-Item -LiteralPath $original).Length) 'uninstall source restored'
    Install-Msi Candidate /x @(0,3010)
    if ($script:msiCode -eq 0) {
        Write-LifecycleSnapshot 'after-uninstall'
        Assert-Removed
        if ($startupRecovery) {
            Assert-StartupOwnership 'after-uninstall'
            Complete-StartupOwnership 'after-uninstall'
        }
    } else {
        Write-LifecycleSnapshot 'uninstall-pending-restart'
    }
}

function Complete-ManagedDeployment {
    if ($build -eq 19044) { Wait-ManagedServicesAfterExit }
    $app = Start-DeploymentDesktop '独立部署' $managed $version
    Close-DeploymentDesktop $app
    Invoke-ManagedRemoval
}

function Complete-TakeoverDeployment([string]$Packages, [string]$Before, [switch]$RequestReboot) {
    $app = Start-DeploymentDesktop '接管互联' $official $version
    Close-DeploymentDesktop $app
    # VirtualHID can be unplugged when the original host exits. Compare the driver store
    # immediately and the complete live PnP inventory after enumeration at boot.
    Require ((Official-DriverPackages) -ceq $Packages) 'original packages intact after host exit'
    [IO.File]::WriteAllText("$lab\packages.txt",$Packages)
    [IO.File]::WriteAllText("$lab\original.txt",$Before)
    [IO.File]::WriteAllText($phase,"$version-$scenario")
    if ($RequestReboot) {
        $script:startupReboot = $true
        $script:startupRebootMessage = 'reboot before checking original devices and uninstalling'
    }
}

if ($HelpersOnly) { return }
$phaseValue = if (Test-Path -LiteralPath $phase) { (Get-Content -LiteralPath $phase -Raw).Trim() } else { $null }
if ($startupRecovery -and $phaseValue -eq (Get-StartupPhase 'enabled')) {
    & $startupRecoveryPath -Stage LoginEnabled
    Assert-StartupOwnership 'after-login-enabled'
    [IO.File]::WriteAllText($phase,(Get-StartupPhase 'disabled'))
    $script:startupReboot = $true
    $script:startupRebootMessage = 'reboot before checking disabled login startup'
    return
}
if ($startupRecovery -and $phaseValue -eq (Get-StartupPhase 'disabled')) {
    & $startupRecoveryPath -Stage LoginDisabled
    Assert-StartupOwnership 'after-login-disabled'
    Remove-Item -LiteralPath $phase -Force
    if ($scenario -eq 'managed') {
        Complete-ManagedDeployment
        return
    }
    if ($scenario -eq 'takeover') {
        $packages = [IO.File]::ReadAllText("$lab\packages.txt")
        $before = [IO.File]::ReadAllText("$lab\original.txt")
        Complete-TakeoverDeployment $packages $before -RequestReboot
        return
    }
}
if (Test-Path -LiteralPath $phase) {
    Require ((Get-Content -LiteralPath $phase -Raw).Trim() -eq "$version-$scenario") 'runtime removal checkpoint'
    if ($scenario -eq 'takeover') {
        Assert-Installed
        Assert-OfficialRuntime
        Remove-OfficialDesktop ([IO.File]::ReadAllText("$lab\original.txt"))
        if ($startupRecovery) { Complete-StartupOwnership 'after-uninstall' }
        return
    }
    Write-LifecycleSnapshot 'after-uninstall-restart'
    Assert-Removed
    if ($startupRecovery) {
        Assert-StartupOwnership 'after-uninstall-restart'
        Complete-StartupOwnership 'after-uninstall-restart'
    }
    return
}
Assert-Clean
[IO.File]::WriteAllText($sentinel,'preserve')
Require (!(Test-Path $managed) -and !(Test-Path $official)) 'no existing runtime'
Require (!(Get-Service -Name $serviceNames -ErrorAction SilentlyContinue)) 'no previous interconnect services'
Write-LifecycleSnapshot 'baseline'
if ($startupRecovery) { Assert-StartupOwnership 'baseline' }
if ($scenario -eq 'takeover') { Install-Official }
Install-Msi Candidate
Assert-Installed
if ($scenario -eq 'takeover' -or ($scenario -eq 'managed' -and $runtime -eq '6.0.2.47')) {
    Assert-Product Candidate $version
    Assert-Payload
}
Require ((Core @('inspect',$original)).runtime -eq $runtime) "signed source $runtime"
Write-LifecycleSnapshot 'installed'
if ($startupRecovery) { Assert-StartupOwnership 'installed' }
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
    Write-LifecycleSnapshot 'deployed'
    if ($startupRecovery) { Assert-StartupOwnership 'deployed' }
    if ($scenario -eq 'managed' -and $runtime -eq '6.0.2.47') {
        Configure-Deployment '独立部署' $managed
        if ($startupRecovery) {
            & $startupRecoveryPath -Stage Fault
            [IO.File]::WriteAllText($phase,(Get-StartupPhase 'enabled'))
            $script:startupReboot = $true
            $script:startupRebootMessage = 'reboot before checking enabled login startup'
            return
        }
        Complete-ManagedDeployment
        return
    }
    Invoke-ManagedRemoval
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
        if ($startupRecovery) {
            & $startupRecoveryPath -Stage Fault
            [IO.File]::WriteAllText("$lab\packages.txt",$packages)
            [IO.File]::WriteAllText("$lab\original.txt",$before)
            [IO.File]::WriteAllText($phase,(Get-StartupPhase 'enabled'))
            $script:startupReboot = $true
            $script:startupRebootMessage = 'reboot before checking enabled login startup'
            return
        }
        Complete-TakeoverDeployment $packages $before
        return
    }
    Remove-OfficialDesktop $before
}
