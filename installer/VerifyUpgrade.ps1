param(
    [Parameter(Mandatory)][string]$Msi,
    [Parameter(Mandatory)][string]$Version
)

$ErrorActionPreference = 'Stop'
function Read-MsiRows([string]$Query) {
    $view = $database.OpenView($Query)
    try {
        [void]$view.Execute()
        while ($row = $view.Fetch()) { $row }
    }
    finally {
        [void]$view.Close()
        [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($view)
    }
}

$installer = New-Object -ComObject WindowsInstaller.Installer
$database = $installer.OpenDatabase((Get-Item -LiteralPath $Msi).FullName, 0)
try {
    $product = (Read-MsiRows "SELECT Value FROM Property WHERE Property = 'ProductVersion'").StringData(1)
    if ($product -cne $Version) { throw "MSI ProductVersion $product 与文件名 $Version 不一致" }

    $rows = @(Read-MsiRows 'SELECT UpgradeCode, VersionMin, VersionMax, Language, Attributes, Remove, ActionProperty FROM Upgrade')
    if ($rows.Count -ne 2) { throw 'MSI 必须恰有升级和降级检测两条规则' }
    $rules = @{}
    foreach ($row in $rows) {
        if ($row.StringData(1) -ne '{085C9B66-EB56-48F8-9FE9-097F3A6868E4}' -or $row.StringData(4) -ne '2052') {
            throw 'MSI 升级系列或语言与旧版不一致'
        }
        $rules.Add($row.StringData(7), $row)
    }
    if (!$rules['WIX_UPGRADE_DETECTED'] -or !$rules['WIX_DOWNGRADE_DETECTED']) {
        throw 'MSI 缺少 WiX 升级或降级检测属性'
    }
    # MigrateFeatures (1) + VersionMaxInclusive (512). A blank Remove means all features.
    $upgrade = $rules['WIX_UPGRADE_DETECTED']
    if ($upgrade.StringData(2) -or $upgrade.StringData(3) -cne $Version -or $upgrade.IntegerData(5) -ne 513 -or $upgrade.StringData(6)) {
        throw 'MSI 必须完整替换低版本及同版本的相关产品'
    }
    # OnlyDetect (2), with an exclusive lower bound.
    $downgrade = $rules['WIX_DOWNGRADE_DETECTED']
    if ($downgrade.StringData(2) -cne $Version -or $downgrade.StringData(3) -or $downgrade.IntegerData(5) -ne 2 -or
        !(Read-MsiRows "SELECT Description FROM LaunchCondition WHERE Condition = 'NOT WIX_DOWNGRADE_DETECTED'")) {
        throw 'MSI 必须阻止覆盖更高版本'
    }

    foreach ($table in 'InstallUISequence','InstallExecuteSequence') {
        $actions = @{}
        foreach ($row in Read-MsiRows "SELECT Action, Condition, Sequence FROM $table") {
            $actions[$row.StringData(1)] = $row
        }
        if ($actions['FindRelatedProducts'].IntegerData(3) -ge $actions['LaunchConditions'].IntegerData(3)) {
            throw "$table 必须在检查安装条件前检测相关产品"
        }
        if ($table -eq 'InstallExecuteSequence') {
            $remove = $actions['RemoveExistingProducts'].IntegerData(3)
            if ($remove -le $actions['InstallInitialize'].IntegerData(3) -or $remove -ge $actions['ProcessComponents'].IntegerData(3) -or
                $actions['CompleteUninstall'].StringData(2) -cne 'Installed AND &Desktop=2 AND NOT UPGRADINGPRODUCTCODE') {
                throw 'MSI 应在事务内先移除旧产品，升级时跳过完整卸载清理'
            }
        }
    }
    Write-Host "MSI $Version 升级、降级阻断及卸载保护检查通过"
}
finally {
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($database)
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer)
}
