param(
    [Parameter(Mandatory)][string]$Msi,
    [Parameter(Mandatory)][string]$Version
)

$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/../eng/PackageVersion.ps1"
$expected = Get-MsiVersion $Version
$historical = $expected -ceq $Version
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
    if ($product -cne $expected) { throw "MSI ProductVersion $product 与 $Version 的排序号 $expected 不一致" }
    $blocked = @{}
    if (!$historical) {
        if ((Read-MsiRows "SELECT Value FROM Property WHERE Property = 'ARPCOMMENTS'").StringData(1) -cne "HyperFluent $Version") {
            throw "MSI 与应用版本 $Version 不一致"
        }
        $blocked['HF_SAME_VERSION'] = $product
        if ($Version.Split('-')[0] -ceq '0.6.5') { $blocked['HF_LEGACY_065'] = '0.6.5' }
    }

    $rows = @(Read-MsiRows 'SELECT UpgradeCode, VersionMin, VersionMax, Language, Attributes, Remove, ActionProperty FROM Upgrade')
    if ($rows.Count -ne 2 + $blocked.Count) { throw 'MSI 升级和冲突检测规则数量不符' }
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
    # The archived 0.6.4 recovery diagnostic relies on its inclusive upper bound.
    $migrate = if ($historical) { 1 -bor 512 } else { 1 }
    $upgrade = $rules['WIX_UPGRADE_DETECTED']
    if ($upgrade.StringData(2) -or $upgrade.StringData(3) -cne $product -or $upgrade.IntegerData(5) -ne $migrate -or $upgrade.StringData(6)) {
        throw 'MSI 完整升级的版本范围错误'
    }
    $detectOnly = 2
    foreach ($property in $blocked.Keys) {
        $row = $rules[$property]
        if (!$row -or $row.StringData(2) -cne $blocked[$property] -or $row.StringData(3) -cne $blocked[$property] -or
            $row.IntegerData(5) -ne ($detectOnly -bor 256 -bor 512) -or
            !(Read-MsiRows "SELECT Description FROM LaunchCondition WHERE Condition = 'NOT $property'")) {
            throw "MSI 必须拒绝覆盖冲突版本 $($blocked[$property])"
        }
    }
    $downgrade = $rules['WIX_DOWNGRADE_DETECTED']
    if ($downgrade.StringData(2) -cne $product -or $downgrade.StringData(3) -or $downgrade.IntegerData(5) -ne $detectOnly -or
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
            if ($actions['LaunchConditions'].IntegerData(3) -ge $actions['PrepareInstall'].IntegerData(3) -or
                $remove -le $actions['InstallInitialize'].IntegerData(3) -or $remove -ge $actions['ProcessComponents'].IntegerData(3) -or
                $actions['CompleteUninstall'].StringData(2) -cne 'Installed AND &Desktop=2 AND NOT UPGRADINGPRODUCTCODE') {
                throw 'MSI 应在事务内先移除旧产品，升级时跳过完整卸载清理'
            }
        }
    }
    Write-Host "MSI $Version ($product) 升级、冲突阻断及卸载保护检查通过"
}
finally {
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($database)
    [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($installer)
}
            if ([version]($Version -split '-')[0] -ge [version]'0.6.7' -and
                ($actions['SupplementOsd'].StringData(2) -cne 'WIX_UPGRADE_DETECTED AND NOT REMOVE' -or
                $actions['SupplementOsd'].IntegerData(3) -le $actions['InstallFiles'].IntegerData(3) -or
                $actions['SupplementOsd'].IntegerData(3) -ge $actions['InstallFinalize'].IntegerData(3))) {
                throw '升级时须在安装文件后补齐 OSD 资源'
            }
