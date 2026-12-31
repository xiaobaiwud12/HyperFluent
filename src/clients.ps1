$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
$root = $env:HF_MANAGED_ROOT
$action = $env:HF_CLIENT_ACTION
$clients = 'HKLM:\SOFTWARE\Timi Personal Computing\Update\Clients'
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
