using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using System.Xml.Linq;
using Windows.ApplicationModel;
using Windows.Management.Deployment;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private static readonly string ExtensionFolder = Path.Combine(AppContext.BaseDirectory, "MiDropExt");
    private static readonly string ExtensionManifest = Path.Combine(ExtensionFolder, "AppxManifest.xml");
    private const string ExtensionName = "HyperFluent.MiDropExt";
    private const string ExtensionPublisher = "CN=HyperFluent";
    private static readonly Version DesktopVersion = typeof(MainWindow).Assembly.GetName().Version!;

    private void RefreshSendTo()
    {
        const string title = "保留「发送到」子菜单入口";
        if (ShellIntegration.OtherSendTarget() is { } previous)
        {
            var migrate = new Button { Content = "更新发送到" };
            migrate.Click += async (_, _) => await Execute(() =>
            {
                ShellIntegration.UpdateSendTo(previous);
                RefreshSendTo();
                Show("「发送到」已指向当前版本。", InfoBarSeverity.Success);
                return Task.CompletedTask;
            });
            SendToRow.Content = Row(title, $"当前指向其他目录：{previous}", migrate, out _, "sendTo", 26);
            return;
        }
        SendToRow.Content = SwitchRow(title, "在传统的「发送到」子菜单中显示小米互传。",
            ShellIntegration.SendToEnabled, value => { ShellIntegration.SendToEnabled = value; return Task.FromResult(ShellIntegration.SendToEnabled); }, "sendTo");
    }

    private static Package? FindExtension() => new PackageManager()
        .FindPackagesForUser("", ExtensionName, ExtensionPublisher).SingleOrDefault();

    private static bool OwnsExtension(Package package) => package.IsDevelopmentMode &&
        string.Equals(package.InstalledPath, ExtensionFolder, StringComparison.OrdinalIgnoreCase);

    private static void CheckExtensionManifest()
    {
        foreach (var file in new[] { "MiDropShare.exe", "mipcplus_midrop.dll", "Logo.png", "MiDrop.ico" })
            if (!File.Exists(Path.Combine(ExtensionFolder, file)))
                throw new InvalidDataException($"右键扩展缺少 {file}，请修复安装或重新解压完整发布包。");
        XNamespace manifest = "http://schemas.microsoft.com/appx/manifest/foundation/windows10";
        var identity = XDocument.Load(ExtensionManifest).Element(manifest + "Package")?.Element(manifest + "Identity");
        if (identity == null || (string?)identity.Attribute("Name") != ExtensionName || (string?)identity.Attribute("Publisher") != ExtensionPublisher ||
            (string?)identity.Attribute("Version") != DesktopVersion.ToString() || (string?)identity.Attribute("ProcessorArchitecture") != "x64")
            throw new InvalidDataException("右键扩展清单与当前版本不符，请修复安装或重新解压完整发布包。");
    }

    private async Task MigrateExtension(Package previous, string otherExtensions)
    {
        if (!manager.Ready || !ExtensionAllowed) throw new InvalidOperationException("请先核对运行时与 Windows 开发人员模式。");
        CheckExtensionManifest();
        var current = FindExtension();
        if (current == null || !current.IsDevelopmentMode || OwnsExtension(current) || ExtensionVersion(current) != DesktopVersion ||
            current.Id.FullName != previous.Id.FullName || current.InstalledPath != previous.InstalledPath || OtherShareExtensions() != otherExtensions)
            throw new InvalidOperationException("互传扩展注册已变化，请刷新设置后再试。");
        await new PackageManager().RemovePackageAsync(current.Id.FullName);
        if (FindExtension() != null) throw new InvalidOperationException("检测到已注册的右键菜单，未继续迁移。请刷新设置。");
        try { await SetExtension(true, null, otherExtensions); }
        catch (Exception error) when (IsOperationError(error))
        {
            throw new InvalidOperationException($"旧注册已移除，新注册未确认。请在设置中检查并重新启用右键菜单。{error.Message}", error);
        }
    }

    private async Task<bool> SetExtension(bool enable, Package? previous, string otherExtensions)
    {
        var packages = new PackageManager();
        var installed = FindExtension();
        if (previous != null && (installed == null || installed.Id.FullName != previous.Id.FullName ||
            installed.InstalledPath != previous.InstalledPath))
            throw new InvalidOperationException("右键菜单注册已变化，请重新打开设置。");
        if ((!enable || previous == null) && installed != null && !OwnsExtension(installed))
            throw new InvalidOperationException("另一个版本已注册右键菜单，请先在该版本中关闭。");
        if (enable && (installed == null || previous != null))
        {
            if (!manager.Ready) throw new InvalidOperationException("请先导入并连接小米电脑管家运行时。");
            if (previous == null && OtherShareExtensions() != otherExtensions)
                throw new InvalidOperationException("其他互传扩展已变化，请刷新设置后再试。");
            CheckExtensionManifest();
            await packages.RegisterPackageAsync(new Uri(ExtensionManifest), null, DeploymentOptions.DevelopmentMode);
        }
        else if (!enable && installed != null)
            await packages.RemovePackageAsync(installed.Id.FullName);
        var current = FindExtension();
        if (enable && (current == null || !OwnsExtension(current) || ExtensionVersion(current) != DesktopVersion || !current.Status.VerifyIsOK()))
            throw new InvalidOperationException("右键菜单的注册目录、版本或状态与预期不符，请刷新设置。");
        if (!enable && current != null) throw new InvalidOperationException("右键菜单仍在注册，请刷新设置。");
        Registry.SetValue(Preferences, "MiDropExt", enable ? 1 : 0);
        return enable;
    }

    private static Version ExtensionVersion(Package package)
    {
        var version = package.Id.Version;
        return new Version(version.Major, version.Minor, version.Build, version.Revision);
    }

    private static string OtherShareExtensions()
    {
        var packages = new PackageManager();
        var matches = new List<string>();
        foreach (var (title, name, publisher) in new[] {
            ("MIPCPlus", "Higanoneko.MIPCPlus.MiDropExt", "CN=Higanoneko"),
            ("MiPCM（旧版）", "Higanoneko.MiPCM.MiDropExt", "CN=Higanoneko"),
            ("独立互传扩展", "5f71dad9-3e77-4ada-9fad-12c2e761288f", "CN=cnbluefire") })
        {
            foreach (var package in packages.FindPackagesForUser("", name, publisher))
                matches.Add($"{title} {ExtensionVersion(package)}");
        }
        return string.Join("、", matches);
    }

    private static bool UpgradeInPlace(Package package) => OwnsExtension(package) && ExtensionVersion(package) < DesktopVersion &&
        !ExtensionDisabled && ExtensionAllowed;

    private static string? ShareExtensionSummary(bool planning = false)
    {
        var installed = FindExtension();
        string other = OtherShareExtensions();
        if (installed == null && other.Length == 0) return null;
        string own = installed == null ? "" : $"HyperFluent {ExtensionVersion(installed)}";
        string names = string.Join("、", new[] { own, other }.Where(name => name.Length > 0));
        if (planning && installed != null && UpgradeInPlace(installed))
            return $"已注册 {names}。将更新当前目录的 HyperFluent 扩展至 {DesktopVersion}，其他入口不变。";
        return $"已注册 {names}。保留现有入口。";
    }

    private static bool ExtensionAvailable => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000) && File.Exists(ExtensionManifest);
    private static bool ExtensionDisabled => Registry.GetValue(Preferences, "MiDropExt", null) is 0;
    private static bool ExtensionAllowed => Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock",
        "AllowDevelopmentWithoutDevLicense", null) is 1;

    private string ShareExtensionPlan()
    {
        if (setup.Mode == CoexistMode) return "共存模式保留原版入口，不自动注册右键扩展。";
        if (!ExtensionAvailable) return "当前环境不提供右键扩展，可在设置中启用「发送到」入口。";
        if (ShareExtensionSummary(planning: true) is { } summary) return summary;
        if (ExtensionDisabled) return "右键扩展已手动关闭，不自动启用。";
        if (!ExtensionAllowed) return "未启用 Windows 开发人员模式，不注册右键扩展。可在设置中启用「发送到」。";
        return "核对模块后将注册右键「使用小米互传发送」和系统分享入口。此入口与互传模块开关分开管理。";
    }

    private bool updatingExtension;

    private async Task UpdateExtensionOnLaunch(bool startup)
    {
        updatingExtension = true;
        ExtensionRow.IsEnabled = false;
        try
        {
            await RegisterDefaultExtension(startup);
            if (!ExitPending && Settings.Visibility == Visibility.Visible) RefreshExtension();
        }
        catch (Exception error) when (IsOperationError(error))
        {
            if (ExitPending) return;
            if (startup) ShowToast(null, "warning", "互传右键菜单未更新", "点击查看 Windows 集成设置。", 6, () =>
            {
                Reopen([], false);
                OpenSection((NavigationViewItem)Nav.SettingsItem, PageSection.Integration);
            });
            else if (!Notice.IsOpen || Notice.Severity != InfoBarSeverity.Error)
                Show($"互传右键菜单未更新 · {error.Message}", InfoBarSeverity.Warning);
        }
        finally
        {
            updatingExtension = false;
            if (!windowClosed)
            {
                ExtensionRow.IsEnabled = true;
                if (maintenanceRequested) ResumeMaintenance();
            }
        }
    }

    private async Task RegisterDefaultExtension(bool startup = false)
    {
        if (!ExtensionAvailable || ExtensionDisabled || !ExtensionAllowed || manager.UseOfficialHost) return;
        var installed = FindExtension();
        if (installed != null && !UpgradeInPlace(installed)) return;
        if (installed == null && (startup || OtherShareExtensions().Length != 0)) return;
        await DiagnosticHistory.Track(DiagnosticStep.RegisterExtension,
            () => SetExtension(true, installed, ""), _ => DiagnosticResult.Completed);
    }

    private void RefreshExtension()
    {
        if (!ExtensionAvailable) return;
        var installed = FindExtension();
        bool allowed = ExtensionAllowed;
        bool enabled = installed != null && OwnsExtension(installed);
        const string title = "使用小米互传发送";
        string other = OtherShareExtensions();
        string warning = other.Length == 0 ? "" : $"已注册 {other}，同时启用可能显示多个互传入口。";
        if (installed != null && (!enabled || ExtensionVersion(installed) != DesktopVersion || !installed.Status.VerifyIsOK()))
        {
            var oldVersion = ExtensionVersion(installed);
            if (!allowed || !installed.IsDevelopmentMode || oldVersion > DesktopVersion)
            {
                ExtensionRow.Content = Row(title, $"已注册 {oldVersion}，请在对应版本中管理。", new TextBlock { Text = "已注册" }, out _, "contextMenu", 26);
                return;
            }
            bool migrate = oldVersion == DesktopVersion && !enabled;
            bool repair = oldVersion == DesktopVersion && enabled;
            var upgrade = new Button { Content = migrate ? "迁移右键菜单" : repair ? "修复右键菜单" : "升级右键菜单" };
            upgrade.Click += async (_, _) => await Execute(async () =>
            {
                string previousPath = Path.GetFullPath(Path.Combine(installed.InstalledPath, "..", "HyperFluent.Desktop.exe"));
                if (migrate && !await Confirm("迁移右键菜单", $"从 {installed.InstalledPath} 迁移至 {ExtensionFolder}。同版本迁移需先移除旧注册，可能重置菜单排序。若注册失败，需重新启用。指向原目录的标准「发送到」快捷方式也会更新。", "迁移", Root.XamlRoot)) return;
                try
                {
                    if (migrate) await MigrateExtension(installed, other);
                    else await SetExtension(true, installed, other);
                }
                finally { RefreshExtension(); }
                if (string.Equals(ShellIntegration.OtherSendTarget(), previousPath, StringComparison.OrdinalIgnoreCase))
                    ShellIntegration.UpdateSendTo(previousPath);
                RefreshSendTo();
                Show("右键菜单已更新。", InfoBarSeverity.Success);
            });
            string detail = migrate ? $"同版本已在其他目录注册：{installed.InstalledPath}。" :
                repair ? "注册状态异常，重新注册当前目录的互传扩展。" :
                $"从 {oldVersion} 升级到 {DesktopVersion}。" + (enabled ? "保留当前目录。" : "同步更新旧版的「发送到」入口。");
            ExtensionRow.Content = Row(title, detail + warning, upgrade, out _, "contextMenu", 26);
            return;
        }
        ExtensionRow.Content = allowed || enabled
            ? SwitchRow(title, warning + "此开关只管理 HyperFluent 的右键菜单和系统分享入口。", enabled,
                value => SetExtension(value, null, other), "contextMenu")
            : Row(title, warning + "当前预览版的 MiDropExt 需要 Windows 开发人员模式。", new TextBlock { Text = "未注册" }, out _, "contextMenu", 26);
    }
}
