$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$root = $env:HF_MANAGED_ROOT
$action = $env:HF_CLIENT_ACTION
if ($action -eq 'vfs-model') {
    $board = @(Get-CimInstance Win32_BaseBoard -Property Product)
    if ($board.Count -eq 1) { $board[0].Product }
    return
}
function Get-DeviceTask($Folder) {
    try { return $Folder.GetTask('XiaomiPCHostTask') }
    catch {
        if ($_.Exception.GetBaseException().HResult -ne -2147024894) { throw }
    }
}

function Remove-DeviceTask($Folder, [string]$Root, [bool]$Apply) {
    $task = Get-DeviceTask $Folder
    if (!$task) { return }
    $before = $task.Xml
    [xml]$definition = $before
    $actions = @($definition.Task.Actions.ChildNodes)
    $target = "$Root\XiaomiPcHost.exe"
    $ours = @($actions | Where-Object {
        $_.LocalName -ceq 'Exec' -and ([string]$_.Command).Trim('"').StartsWith($Root + '\', [StringComparison]::OrdinalIgnoreCase)
    })
    if (!$ours.Count) { return }
    # RunHostOnLogon.cmd creates exactly one elevated logon action in the root folder.
    $triggers = @($definition.Task.Triggers.ChildNodes)
    $principal = $definition.Task.Principals.Principal
    $settings = $definition.Task.Settings
    if ($task.Path -ine '\XiaomiPCHostTask' -or $definition.Task.RegistrationInfo.URI -ine '\XiaomiPCHostTask' -or
        $definition.Task.NamespaceURI -cne 'http://schemas.microsoft.com/windows/2004/02/mit/task' -or
        $actions.Count -ne 1 -or $actions[0].Command -notin $target,('"' + $target + '"') -or
        $actions[0].Arguments -cne '--startup' -or $actions[0].WorkingDirectory -or
        $definition.Task.Actions.Context -cne 'Author' -or $principal.id -cne 'Author' -or
        $principal.RunLevel -cne 'HighestAvailable' -or $triggers.Count -ne 1 -or
        $triggers[0].LocalName -cne 'LogonTrigger' -or $triggers[0].UserId -or
        $triggers[0].Enabled -eq 'false' -or $triggers[0].Delay -or $triggers[0].Repetition -or
        $triggers[0].StartBoundary -or $triggers[0].EndBoundary -or
        $settings.Hidden -eq 'true' -or $settings.Enabled -eq 'false' -or
        $settings.ExecutionTimeLimit -cne 'PT0S' -or $settings.MultipleInstancesPolicy -cne 'IgnoreNew') {
        throw 'XiaomiPCHostTask definition changed. Check the managed startup task before uninstalling.'
    }
    if (!$Apply) { return }
    if ((Get-DeviceTask $Folder).Xml -cne $before) { throw 'XiaomiPCHostTask changed during removal.' }
    $Folder.DeleteTask('XiaomiPCHostTask', 0)
    if (Get-DeviceTask $Folder) { throw 'XiaomiPCHostTask still exists.' }
}

if ($action -in 'check-device-task','remove-device-task') {
    $scheduler = New-Object -ComObject Schedule.Service
    $scheduler.Connect()
    $folder = $scheduler.GetFolder('\')
    Remove-DeviceTask $folder $root ($action -eq 'remove-device-task')
    return
}
$clients = 'HKLM:\SOFTWARE\Timi Personal Computing\Update\Clients'
if ($action -in 'netfilter-scope','vfs-scope') {
    # The driver is machine-wide. A second client, package or consumer rules out exclusive use.
    if ((Test-Path -LiteralPath "$env:ProgramFiles\MI\XiaomiPCManager") -or
        ($action -eq 'netfilter-scope' -and (Get-ChildItem -LiteralPath "$env:SystemRoot\System32\DriverStore\FileRepository" -Filter 'netfilter2.inf_*'))) {
        return
    }
    foreach ($base in $clients, $clients.Replace('SOFTWARE\', 'SOFTWARE\WOW6432Node\')) {
        if (!(Test-Path -LiteralPath $base)) { continue }
        foreach ($entry in Get-ChildItem -LiteralPath $base) {
            if ($entry.PSChildName -ne 'XiaomiPCManager' -and $entry.GetValue('AppId') -ne '35') { continue }
            if ($base -ne $clients -or $entry.PSChildName -ne 'XiaomiPCManager' -or
                $entry.GetValue('HyperFluentManaged') -ne '1' -or $entry.GetValue('AppId') -ne '35' -or
                $entry.GetValue('InstallPath') -ne $root -or $entry.GetValue('Version') -ne $env:HF_RUNTIME_VERSION) { return }
        }
    }
    foreach ($process in Get-Process -Name XiaomiPcHost,XiaomiPCManager -ErrorAction SilentlyContinue) {
        if ($process.Path -ne "$root\$($process.ProcessName).exe") { return }
    }
    'exclusive'
    return
}
$products = @(
    @{ Name = 'XiaomiPCManager'; AppId = '35'; Version = $env:HF_RUNTIME_VERSION; InstallPath = $root }
    if ($env:HF_ACCOUNT_VERSION) {
        @{ Name = 'MiService'; AppId = '2'; Version = $env:HF_ACCOUNT_VERSION; InstallPath = "$root\MiService" }
    }
)
$pending = foreach ($product in $products) {
    $name = $product.Name
    $key = Join-Path $clients $name
    if (Test-Path -LiteralPath $key) {
        $existing = Get-Item -LiteralPath $key
        if ($existing.GetValue('HyperFluentManaged') -ne '1') {
            if ($action -in 'remove','check-remove') { continue }
            throw "$name 已有其他安装记录。"
        }
        if ($existing.SubKeyCount -or $existing.ValueCount -ne 5) { throw "$name 安装记录已变更。" }
        foreach ($field in $product.Keys) {
            if ($existing.GetValue($field) -ne $product[$field]) { throw "$name 安装记录不匹配。" }
        }
        if ($action -eq 'remove') { $product }
        continue
    }
    if ($action -in 'remove','check-remove') { continue }
    foreach ($view in 'Registry64','Registry32') {
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', $view)
        $entries = $base.OpenSubKey('SOFTWARE\Timi Personal Computing\Update\Clients')
        if ($entries) {
            foreach ($entry in $entries.GetSubKeyNames()) {
                $record = $entries.OpenSubKey($entry)
                if ($record.GetValue('AppId') -eq $product.AppId) { throw "$name 已由其他程序登记。" }
                $record.Dispose()
            }
            $entries.Dispose()
        }
        $base.Dispose()
    }
    $product
}
if ($action -eq 'status') {
    if ($pending) { 'missing' } else { 'registered' }
    return
}
foreach ($product in $pending) {
    $key = Join-Path $clients $product.Name
    if ($action -eq 'remove') {
        Remove-Item -LiteralPath $key
    } elseif ($action -eq 'register') {
        if (!(Test-Path -LiteralPath $clients)) { New-Item -Path $clients -Force | Out-Null }
        New-Item -Path $key | Out-Null
        try {
            foreach ($field in $product.Keys) {
                New-ItemProperty -LiteralPath $key -Name $field -Value $product[$field] -PropertyType String | Out-Null
            }
            New-ItemProperty -LiteralPath $key -Name HyperFluentManaged -Value '1' -PropertyType String | Out-Null
        } catch {
            Remove-Item -LiteralPath $key
            throw
        }
    }
}
if ($action -eq 'register') { 'registered' }
if ($action -eq 'remove') { 'missing' }
