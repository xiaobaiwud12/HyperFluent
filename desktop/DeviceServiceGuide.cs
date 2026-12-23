using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private const string DeviceGuideKey = "DeviceServiceGuideHandled";
    private bool checkDeviceUpgrade;
    private bool deviceReviewRequested;
    private Grid? deviceServiceRow;

    private DeviceServiceStatus CurrentDeviceService() =>
        DeviceServiceStatus.Read(manager, XiaomiModes.DetectModel(), ConfiguredMode,
            Registry.GetValue(Preferences, "RuntimeVersion", null) as string);

    private void CompleteDeviceGuide()
    {
        Registry.SetValue(Preferences, DeviceGuideKey, 1);
        checkDeviceUpgrade = false;
        deviceReviewRequested = false;
        DeviceOffer.IsOpen = false;
    }

    private async void ViewDeviceService(object sender, RoutedEventArgs args)
    {
        if (Nav.DisplayMode != NavigationViewDisplayMode.Expanded) Nav.IsPaneOpen = false;
        Nav.SelectedItem = RuntimeNav;
        await Execute(manager.RefreshServicesAsync);
        // Execute rebuilds the service rows before returning.
        if (Runtime.Visibility == Visibility.Visible && deviceServiceRow != null)
            RevealSection(deviceServiceRow);
    }

    private async void ReviewDeviceUpgrade()
    {
        if (quitting || Configuring || !AppWindow.IsVisible || quickWindow != null) return;
        deviceReviewRequested = false;
        if (!manager.Ready) return;
        try
        {
            var device = CurrentDeviceService();
            if (!device.Managed || !device.Supported)
            {
                checkDeviceUpgrade = false;
                return;
            }
            var previous = manager.Services;
            var results = await ManagerRuntime.ReadServicesAsync();
            if (!checkDeviceUpgrade || quitting || Configuring || !AppWindow.IsVisible ||
                !manager.Ready || device.Runtime.Version != ManagerRuntime.Version) return;
            if (Busy.IsActive || quickWindow != null)
            {
                deviceReviewRequested = true;
                return;
            }
            if (previous == manager.Services)
            {
                manager.UpdateServices(results);
                UpdateServiceRows();
            }
            device = CurrentDeviceService();
            if (!device.CanOffer)
            {
                checkDeviceUpgrade = false;
                return;
            }
            CompleteDeviceGuide();
            DeviceOffer.Tag = device;
            DeviceOffer.Message = $"为 {device.Model} 提供性能档位、原厂热键和屏幕提示。跳过后可在「组件 → 系统服务」中启用。";
            DeviceOffer.Visibility = Visibility.Visible;
            DeviceOffer.IsOpen = true;
        }
        catch (Exception error) when (IsOperationError(error))
        {
            if (checkDeviceUpgrade && !quitting && AppWindow.IsVisible && quickWindow == null)
                Show($"无法核对小米设备服务，请在「组件」中刷新。{error.Message}", InfoBarSeverity.Warning);
        }
    }

    private void DeviceOfferClosed(InfoBar sender, InfoBarClosedEventArgs args)
    {
        sender.Visibility = Visibility.Collapsed;
        sender.Tag = null;
    }

    private void SkipDeviceOffer(object sender, RoutedEventArgs args) => DeviceOffer.IsOpen = false;

    private async void AcceptDeviceOffer(object sender, RoutedEventArgs args) =>
        await Execute(() => EnableDeviceService((DeviceServiceStatus)DeviceOffer.Tag));

    private async Task<InstallerPackage?> DeviceInstaller(DeviceServiceStatus expected)
    {
        string? cacheError = null;
        try
        {
            if (InstallerPackage.OwnedCachePath() is { } path)
            {
                var cached = await PrepareInstaller(path, this);
                if (cached == null || cached.SupportsModel(expected.Model!)) return cached;
                cached.Dispose();
                cacheError = $"缓存安装包的支持机型中没有 {expected.Model}。";
            }
        }
        catch (Exception error) when (IsOperationError(error))
        {
            cacheError = $"缓存检查失败。{error.Message}";
        }
        return await ChooseInstaller(this, cacheError);
    }

    private async Task EnableDeviceService(DeviceServiceStatus expected)
    {
        DeviceOffer.IsOpen = false;
        try
        {
            await ConfirmDeviceService(expected);
        }
        catch (Exception error) when (IsOperationError(error))
        {
            throw new InvalidOperationException($"未能启用小米设备服务。{error.Message} 可在「组件 → 系统服务」刷新后重试。", error);
        }
    }

    private async Task ConfirmDeviceService(DeviceServiceStatus expected)
    {
        await manager.RefreshServicesAsync();
        CurrentDeviceService().RequireEnable(expected);
        if (quitting || !AppWindow.IsVisible) return;
        string model = expected.Model!;
        bool import = expected.State == "missing" &&
            !File.Exists(Path.Combine(ManagerRuntime.Managed, "MiService", "MiDeviceService", "MiDeviceService.exe"));
        string source = import ? $"将先验证 {expected.Runtime.Version} 缓存。若不可用，可选择原包或从小米官网下载。" : "";
        if (!await Confirm("启用小米设备服务",
            $"为 {model} 启用性能档位、原厂热键和屏幕提示。{source}\n\n启用需要管理员权限。MiDeviceService 随系统启动，已运行的管家服务需要重启才能识别它。",
            "启用", Root.XamlRoot)) return;
        if (checkDeviceUpgrade) CompleteDeviceGuide();
        using var package = import ? await DeviceInstaller(expected) : null;
        if (import && package == null) return;
        await manager.RefreshServicesAsync();
        CurrentDeviceService().RequireEnable(expected, package);
        if (quitting || !AppWindow.IsVisible) return;
        bool running = manager.Services["XiaomiService"] == "running" || manager.ProcessStatus("XiaomiHost") == "运行中";
        await manager.EnableDeviceServiceAsync(model, package?.FilePath);
        Show(running ? "小米设备服务已启用。请重启电脑，让已运行的管家服务重新连接设备服务。" : "小米设备服务已启用。",
            running ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
    }
}
