using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private sealed record SetupDriver(string Group, string Name, string Icon, string Detail);
    private static readonly SetupDriver BusDriver = new("pad-drivers", "虚拟总线和 HID", "padShare",
        "键鼠共享使用此驱动组。投屏和摄像头协同也需要其中的虚拟总线。");
    private static readonly SetupDriver CastDriver = new("cast-drivers", "虚拟显示和音频", "padMirrorExtend",
        "供屏幕镜像和扩展使用。仅加入驱动仓库，不切换显示器或音频设备。");
    private static readonly SetupDriver CameraDriver = new("camera-drivers", "虚拟摄像头", "camera",
        "供摄像头协同使用。仅加入驱动仓库，不开启摄像头。");
    private readonly List<(SetupDriver Driver, CheckBox Option, string State)> driverOptions = [];

    private static IEnumerable<SetupDriver> RequiredDrivers(Func<string, bool> selected)
    {
        bool cast = selected("padMirrorClone") || selected("padMirrorExtend");
        bool camera = selected("cameraCooperation");
        if (cast || camera || selected("padShare")) yield return BusDriver;
        if (cast) yield return CastDriver;
        if (camera) yield return CameraDriver;
    }

    private static string DriverSummary(Func<string, bool?> planned)
    {
        var required = RequiredDrivers(key => planned(key) == true).ToArray();
        var optional = RequiredDrivers(key => planned(key) == null).Except(required).ToArray();
        if (required.Length + optional.Length == 0) return "所选功能无需额外的互联驱动。";
        string summary = required.Length == 0 ? "" : $"所需驱动：{string.Join("、", required.Select(driver => driver.Name))}。";
        if (optional.Length > 0) summary += $"沿用原开关的功能可能需要：{string.Join("、", optional.Select(driver => driver.Name))}。";
        return summary;
    }

    private bool DriverHostBusy => manager.ProcessStatus(@"MiSmartShare\MiSmartShareHost") != "未运行" ||
        manager.ProcessStatus("XiaomiPCManager") != "未运行";

    private async Task ShowDriverRestartNotice()
    {
        await new ContentDialog
        {
            XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
            Title = "需要重启电脑",
            Content = "Windows 需要重启才能完成驱动更改。请保存工作并重启电脑，再使用相关功能或重新安装驱动。",
            CloseButtonText = "知道了"
        }.ShowAsync();
    }

    private static string SetupDriverStatus(string group, string state) =>
        DriverState.Description(group, state) ?? state switch
        {
            "installed" => group == BusDriver.Group ? "总线正常，HID 已入库" : "已入库",
            "missing" => "未安装",
            "in-use" => "设备使用中",
            "partial" => "不完整，请在组件页处理",
            "pending" => "Windows 正在处理驱动更改，请重启后复核",
            "changed" => "与安装记录不符，请核对设备管理器",
            _ => throw new InvalidDataException("无法识别互联驱动状态。")
        };

    private Task<bool> ConfirmSetupDriverRestart(SetupDriverResult result)
    {
        var lines = result.Groups.Select(group => $"{group.Name} · " +
            (group.Outcome == SetupDriverOutcome.RestartRequired
                ? "待重启复核" : SetupDriverStatus(group.Group, group.State)));
        string scope = result.BatchRestart ? "安装器仅报告整批需要重启，请复核以上各组。" : "请复核标为待重启的驱动。";
        return Confirm("驱动更改需要重启", string.Join("\n", lines) +
            $"\n\n{scope}重启前相关功能可能暂时不可用。重启后可在「组件」中重新检查。",
            "稍后重启并继续");
    }

    private async Task AddDriverPlan(bool canInstall)
    {
        var drivers = RequiredDrivers(key => setup.Planned(key) != false).ToArray();
        var defaults = RequiredDrivers(key => setup.Planned(key) == true).ToArray();
        if (drivers.Length == 0) return;
        string summary = DriverSummary(setup.Planned);
        if (OfficialSetup)
        {
            SetupCards.Children.Add(Row("复用原版驱动", summary + "请在原版管家中核对，HyperFluent 不更改原版安装。",
                new TextBlock(), out _, "drivers"));
            return;
        }
        var check = new Button { Content = canInstall ? "重新检查" : "检查状态" };
        var rows = new StackPanel { Spacing = 6 };
        SetupCards.Children.Add(Row(canInstall ? "可选驱动" : "驱动依赖", summary + (canInstall
            ? "按所选功能预选安装或补装，可取消勾选。保留外部驱动包，安装需要管理员权限，可能需要重启。"
            : "如需补装，请在「组件」中停止独立互联后选择原包。"), check, out _, "drivers"));
        SetupCards.Children.Add(rows);
        check.Click += async (_, _) => await Execute(CheckDrivers);
        if (canInstall || setup.PendingDriverGroups.Length > 0) await CheckDrivers();

        async Task CheckDrivers()
        {
            SetupStatus.Text = "正在检查互联驱动和设备占用情况…";
            driverOptions.Clear();
            rows.Children.Clear();
            var states = await Task.WhenAll(drivers.Select(driver => ManagerRuntime.PadDriverStatusAsync(driver.Group)));
            bool offer = canInstall && !DriverHostBusy;
            CheckBox? bus = null;
            for (int index = 0; index < drivers.Length; index++)
            {
                var driver = drivers[index];
                string state = states[index];
                string status = SetupDriverStatus(driver.Group, state);
                FrameworkElement action = new TextBlock();
                if (offer && DriverState.CanInstall(state))
                {
                    string label = state == "missing" ? "安装" : "核对并补装";
                    var option = new CheckBox { Content = label, MinWidth = 0 };
                    AutomationProperties.SetName(option, label + driver.Name);
                    if (driver == BusDriver) bus = option;
                    else if (!DriverState.BusReady(states[0]))
                    {
                        option.IsEnabled = bus?.IsChecked == true;
                        if (bus != null)
                        {
                            status += "，需同时勾选虚拟总线";
                            bus.Checked += (_, _) => option.IsEnabled = true;
                            bus.Unchecked += (_, _) => { option.IsChecked = false; option.IsEnabled = false; };
                        }
                        else status += "，请先核对虚拟总线";
                    }
                    option.IsChecked = option.IsEnabled && defaults.Contains(driver) &&
                        (state != "external-hid" || setup.Planned("padShare") == true);
                    driverOptions.Add((driver, option, state));
                    action = option;
                }
                if (state == "binding-error")
                    DiagnosticHistory.Record(DiagnosticHistory.Driver(driver.Group), DiagnosticResult.BindingError);
                rows.Children.Add(Row(driver.Name, $"{status}。{driver.Detail}", action, out _, driver.Icon));
            }
            var review = drivers.Where(driver => setup.PendingDriverGroups.Contains(driver.Group)).Select(driver => driver.Name);
            string names = string.Join("、", review);
            if (names.Length > 0)
                rows.Children.Add(new TextBlock { Style = (Style)Root.Resources["Detail"], TextWrapping = TextWrapping.Wrap,
                    Text = $"上次更改提示需重启。请在重启后复核{names}，缺少的驱动可在「组件」中补装。" });
            if (canInstall && !offer)
                rows.Children.Add(new TextBlock { Style = (Style)Root.Resources["Detail"],
                    Text = "管家或互联宿主尚未退出，当前仅检查。可在完成配置后从「组件」补装。" });
            check.Content = "重新检查";
        }
    }
}
