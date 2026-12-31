using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using System.Text.Json;
using Microsoft.UI.Input;
using Microsoft.Win32;
using Windows.System;
using Windows.UI.Core;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private void CheckModuleDisable(string feature)
    {
        if (feature is "smartDesktop" or "connection" && (screens.ContainsValue("妙享桌面") ||
            pendingActions.Values.Any(action => action.Command is "desktop.open" or "desktop.close")))
            throw new InvalidOperationException("请先关闭妙享桌面或结束连接请求，再关闭相关功能。");
        if (EarphoneBusy && feature is "earphoneQuickConnect" or "connection")
            throw new InvalidOperationException("请先完成耳机操作，再关闭相关功能。");
        if (phoneCalls.Count != 0 && feature is "telephoneCooperation" or "connection")
            throw new InvalidOperationException("请先结束通话，再关闭相关功能。");
        if (FileAccessPending && feature is "remoteFileManagement" or "connection")
            throw new InvalidOperationException("请先处理跨设备文件访问请求，再关闭相关功能。");
        if (fileSessions.Count != 0 && feature is "remoteFileManagement" or "connection")
            throw new InvalidOperationException("请先在手机或平板上结束对这台电脑的文件访问。");
        if (padDrag != null && feature is "padShare" or "padMirrorClone" or "padMirrorExtend" or "connection")
            throw new InvalidOperationException("请先结束平板拖拽传输，再关闭相关功能。");
        if (touchPrompt != null && feature is "nfcShareOpenDesktop" or "connection")
            throw new InvalidOperationException("请先处理碰一碰收件请求，再关闭相关功能。");
        if (feature == "miDrop" && manager.Listening && (creatingSend != null || requests.Count > 0 || taskDetails.Count > 0))
            throw new InvalidOperationException("请先处理待接收请求，等待传输结束后再关闭小米互传。");
        if (feature == "cameraCooperation" && CameraBusy)
            throw new InvalidOperationException("请先结束摄像头协同，关闭使用摄像头的应用。");
        if (feature == "clipboardSync" && (manager.ClipboardBusy || clipboardTransfers.Count != 0))
            throw new InvalidOperationException("剪贴板正在传输或处理请求，请完成后再关闭跨设备剪贴板。");
    }

    private async Task SetModule(string feature, bool enabled)
    {
        if (!enabled) CheckModuleDisable(feature);
        bool telephone = feature == "telephoneCooperation";
        if (telephone && !enabled) await manager.UninitializeTelephoneAsync();
        try
        {
            await manager.InvokeAsync("featureSettings.setFeature", new { feature, enabled });
            if (feature == "earphoneQuickConnect" && !enabled) ClearEarphones();
            if (!enabled && feature is "audioShare" or "connection") DismissToast(audioNotice);
            if (feature == "smartDesktop" && !enabled) ClearDesktopNotices();
        }
        finally
        {
            if (telephone)
            {
                await manager.InitializeTelephoneAsync();
                if (!manager.TelephoneReady) ClearPhoneCalls();
            }
        }
    }

    private Grid ModuleRow(string key, JsonElement feature, Action<bool>? changed = null, Func<Task>? refresh = null)
    {
        bool initial = feature.GetProperty("enabled").GetBoolean();
        string detail = feature.GetProperty("description").GetString()!;
        if (key == "powerSavingMode") detail = PowerDetail();
        if (key == "telephoneCooperation" && initial && manager.Listening)
            detail = manager.TelephoneReady ? "手机来电时，可在电脑上接听、拒接、静音或挂断。" : "电话协同已开启，但未能初始化。";
        return SwitchRow(feature.GetProperty("name").GetString()!, detail,
            initial, async enabled =>
            {
                await SetModule(key, enabled);
                var updated = await manager.InvokeAsync("featureSettings.getFeature", new { feature = key });
                bool actual = updated.GetProperty("feature").GetProperty("enabled").GetBoolean();
                if (key == "powerSavingMode") SetSharePreference(actual);
                changed?.Invoke(actual);
                if (refresh != null) await refresh();
                if (AppWindow.IsVisible && Home.Visibility == Visibility.Visible && manager.Listening)
                    await ReadFeatures(overview: true);
                else if (Settings.Visibility == Visibility.Visible && FeatureManagement.IsExpanded)
                    await ReadFeatures();
                else HomeFeatures.Text = "";
                return actual;
            }, Art.ModuleIcon(key));
    }

    private async Task<Grid> AddSetting(StackPanel panel, string title, Func<Task<Grid>> create)
    {
        Grid row;
        try
        {
            row = await create();
        }
        catch (ManagerRuntime.SettingUnavailable error)
        {
            row = Row(title, error.Message, new TextBlock { Text = "不可用" });
        }
        panel.Children.Add(row);
        return row;
    }

    private Task<Grid> AddToggle(StackPanel panel, string page, string title, string detail, string read, string write, string field,
        Action<bool>? changed = null, bool inverted = false) => AddSetting(panel, title, async () =>
    {
        async Task<bool> Read() => (await manager.InvokeAsync(read, new { })).GetProperty(field).GetBoolean() ^ inverted;
        bool initial = await Read();
        changed?.Invoke(initial);
        return SwitchRow(title, detail, initial, async requested =>
        {
            if (!requested && write == "appSetting.setRemoteFileManagement") CheckModuleDisable("remoteFileManagement");
            await manager.InvokeAsync(write, new Dictionary<string, bool> { [field] = requested ^ inverted });
            bool actual = await Read();
            changed?.Invoke(actual);
            await RefreshSettingPages(page, panel.XamlRoot);
            return actual;
        });
    });

    private Task AddClipboardSwitch(StackPanel panel) => AddToggle(panel, "clipboardSync", "剪贴板同步", "在互联设备之间同步复制的内容。",
        "relayBox.clipboardSync.getSwitch", "relayBox.clipboardSync.setSwitch", "enabled");

    private Task<Grid> AddHandoffSwitch(StackPanel panel) => AddToggle(panel, "connection", "应用接力", "在手机上使用支持接力的应用时，点击电脑任务栏中的应用图标继续使用。",
        "handoff.getSwitch", "handoff.setSwitch", "on");

    private Grid LanRepairRow()
    {
        if (manager.MipcLanRecord is { } path)
            return Row("局域网启动顺序", $"{ManagerRuntime.MipcLanHint}{Environment.NewLine}{path}", new TextBlock(), out _, "warning");
        bool apply = manager.LanServices.Count == 0;
        var action = new Button { Content = apply ? "修复" : "还原" };
        AutomationProperties.SetName(action, apply ? "修复局域网启动顺序" : "还原局域网启动顺序");
        action.Click += async (_, _) => await Execute(async () =>
        {
            var report = await ManagerRuntime.LanStatusAsync();
            string state = report.GetProperty("state").GetString()!;
            if (state == "external")
            {
                await manager.RefreshServicesAsync();
                throw new InvalidOperationException(ManagerRuntime.MipcLanHint);
            }
            if (state == "configured")
            {
                Show("服务已经按顺序延迟启动，无需修复。");
                return;
            }
            if (state == "unavailable")
                throw new InvalidOperationException("请先在「组件」中启用互联服务，已禁用的服务将保持原状。");
            if (apply ? state != "ready" : state is not ("applied" or "partial"))
            {
                await manager.RefreshServicesAsync();
                throw new InvalidOperationException("局域网启动配置已变化，请刷新页面。");
            }
            int count = report.GetProperty("services").GetArrayLength();
            string account = report.GetProperty("account").GetBoolean() ? "互联服务将等待小米账号服务启动。" : "";
            string detail = apply
                ? $"将 {count} 项互联服务改为延迟自动启动。{account}接力和分布式服务将等待互联服务启动。"
                : $"将 {count} 项服务的启动类型、延迟标记和依赖关系还原到修复前。";
            if (!await Confirm((string)action.Content + "局域网启动顺序",
                detail + "\n\n需要管理员权限。不重启正在运行的服务，下次系统启动时生效。", (string)action.Content)) return;
            await manager.SetLanRepairAsync(apply);
            if (Nav.SelectedItem is NavigationViewItem { Tag: "connection" }) loadPending = true;
            if (quickWindow != null && quickFiles == null && quickPage == "connection")
                await LoadInterconnectSettings("connection", quickSettings);
            Show(apply ? "已核对启动顺序。下次系统启动时生效。" : "已还原局域网启动配置。", InfoBarSeverity.Success);
        });
        return Row("局域网启动顺序", apply ? "开机后同网设备无法互联时，可调整服务启动顺序。"
            : "已保存修复前的配置。更改受管服务的启动方式或移除它们前，请先还原。", action);
    }

    private Button DriverCheck(string title, Button action)
    {
        var check = new Button { Content = title };
        check.Click += async (_, _) =>
        {
            Reopen([]);
            Nav.SelectedItem = RuntimeNav;
            await Execute(() => UpdatePadDrivers(action, null));
            if (Runtime.Visibility == Visibility.Visible) action.StartBringIntoView();
        };
        return check;
    }

    private async Task LoadInterconnectSettings(string page, StackPanel? destination = null, PageSection section = PageSection.Top)
    {
        var rows = destination ?? SettingRows;
        rows.Children.Clear();
        if (rows == SettingRows)
        {
            hotspotDevices = null;
            FeatureDevices.Children.Clear();
            if (page is "smartDesktop" or "padMirrorClone" or "padMirrorExtend" or "padShare") await LoadDevices();
        }
        var options = new StackPanel { Spacing = 8 };
        if (page == "clipboardSync")
        {
            rows.Children.Add(options);
            await AddClipboardSwitch(options);
            options.Children.Add(SwitchRow("显示剪贴板托盘图标", "点击 HyperFluent 的剪贴板图标查看记录，右键打开设置。", ShowClipboardTray, async enabled =>
            {
                Registry.SetValue(Preferences, "ClipboardTray", enabled ? 1 : 0);
                await RefreshSettingPages("clipboardSync", rows.XamlRoot);
                return ShowClipboardTray;
            }, "clipboardSync"));
            if (OfficialClipboardTray) options.Children.Add(OfficialClipboardTrayRow());
            var open = new Button { Content = "查看剪贴板" };
            open.Click += async (_, _) => await OpenEnabledClipboard();
            options.Children.Add(Row("剪贴板记录", "选择记录复制到本机。在其他应用按快捷键可直接粘贴。", open));
            var region = new Button { Content = "核对" };
            region.Click += async (_, _) => await Execute(async () =>
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = region.XamlRoot, RequestedTheme = Root.RequestedTheme,
                    Title = "互联地区", Content = InterconnectRegion.Read(),
                    PrimaryButtonText = "Windows 地区设置", CloseButtonText = "关闭"
                };
                if (await dialog.ShowAsync() == ContentDialogResult.Primary &&
                    !await Launcher.LaunchUriAsync(new Uri("ms-settings:regionlanguage")))
                    throw new InvalidOperationException("无法打开 Windows 地区设置。");
            });
            options.Children.Add(Row("互联地区", "核对 Windows、当前用户和系统服务的地区配置。", region));
            await AddShortcuts(options, true);
            return;
        }
        var catalog = await manager.InvokeAsync("featureSettings.getAll", new { });
        var modules = catalog.GetProperty("features").EnumerateArray()
            .ToDictionary(item => item.GetProperty("key").GetString()!);
        if (page == "cameraCooperation")
        {
            if (!modules.TryGetValue(page, out var module))
                throw new ManagerRuntime.SettingUnavailable("当前小米互联版本未提供摄像头协同。");
            rows.Children.Add(ModuleRow(page, module, refresh: () => RefreshSettingPages(page)));
            if (module.GetProperty("enabled").GetBoolean()) await LoadCameras(rows);
            if (manager.ManagedRuntime)
                rows.Children.Add(DriverCheck("检查摄像头驱动", CameraDriversAction));
            return;
        }
        var container = new ContentControl { Content = options, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        void DisplayOptions(bool enabled) => container.IsEnabled = enabled;
        DisplayOptions(modules[page].GetProperty("enabled").GetBoolean());
        Task RefreshOtherWindow() => RefreshSettingPages(page, rows.XamlRoot);
        rows.Children.Add(ModuleRow(page, modules[page], DisplayOptions, RefreshOtherWindow));
        rows.Children.Add(container);
        if (page is "padMirrorClone" or "padMirrorExtend" or "padShare")
        {
            bool cast = page != "padShare";
            var state = await PadConnection.ReadAsync();
            string? warning = state.Warning(cast);
            if (manager.ManagedRuntime)
            {
                bool checkCast = cast && (state.MonitorCount == null || state.Issue == null);
                var check = DriverCheck(checkCast ? "检查投屏驱动" : cast ? "检查总线驱动" : "检查键鼠驱动",
                    checkCast ? CastDriversAction : PadDriversAction);
                rows.Children.Add(Row("连接条件", warning ?? (cast ? "未发现多屏冲突，已检测到小米虚拟总线。" : "已检测到小米虚拟总线。"), check));
            }
            else if (warning != null)
                rows.Children.Add(new TextBlock { Text = warning, Style = (Style)Root.Resources["Detail"] });
        }

        void Section(string title) => options.Children.Add(new TextBlock { Text = title, Style = (Style)Root.Resources["Section"] });

        void Module(string key)
        {
            if (modules.TryGetValue(key, out var feature))
                options.Children.Add(ModuleRow(key, feature, refresh: RefreshOtherWindow));
        }

        Task Choice(string title, string detail, object[] items, Func<Task<int>> read, Func<int, Task> write, StackPanel? parent = null)
            => AddSetting(parent ?? options, title, async () =>
        {
            int current = await read();
            var choice = new ComboBox { MinWidth = 110 };
            foreach (var item in items) choice.Items.Add(item);
            choice.SelectedIndex = current;
            AutomationProperties.SetName(choice, title);
            choice.SelectionChanged += async (_, _) =>
            {
                int requested = choice.SelectedIndex;
                if (requested == current) return;
                await Execute(async () =>
                {
                    await write(requested);
                    current = await read();
                    await RefreshOtherWindow();
                    if (current != requested) Show($"{title}未生效，已显示当前设置。", InfoBarSeverity.Warning);
                });
                choice.SelectedIndex = current;
            };
            return Row(title, detail, choice);
        });

        switch (page)
        {
            case "connection":
                Section("互联方式");
                await AddToggle(options, page, "优先局域网互联", "设备处于同一网络时优先使用局域网。",
                    "desktop.getCanSupportWlan", "desktop.setCanSupportWlan", "support");
                if (manager.ManagedRuntime)
                {
                    options.Children.Add(LanRepairRow());
                    options.Children.Add(LoginCheckRow());
                }
                Section("更多功能");
                Module("powerSavingMode");
                var handoff = await AddHandoffSwitch(options);
                Module("lowPowerNotification");
                Module("earphoneQuickConnect");
                if (modules.ContainsKey("audioShare"))
                {
                    Module("audioShare");
                    var checkAudio = new Button { Content = "检查" };
                    checkAudio.Click += async (_, _) => await Execute(() => CheckAudioNetwork(checkAudio));
                    options.Children.Add(Row("音频流转网络", "音乐接力后立即断开时，检查双网卡优先顺序，或为手机临时优先使用 Wi-Fi。", checkAudio));
                }
                if (modules.TryGetValue("telephoneCooperation", out var telephone))
                    options.Children.Add(ModuleRow("telephoneCooperation", telephone, refresh: () => RefreshSettingPages(page)));
                await AddToggle(options, page, "自动连接汽车网络", "允许电脑自动连接汽车提供的网络。",
                    "netcollab.getAutoConnectCar", "netcollab.setAutoConnectCar", "autoConnected");
                await AddToggle(options, page, "跨设备通知", "在这台电脑上接收来自手机的通知。",
                    "appSetting.getShowNotification", "appSetting.setShowNotification", "show");
                await AddToggle(options, page, "文件服务", "允许手机和平板管理这台电脑上的文件。",
                    "appSetting.getRemoteFileManagement", "appSetting.setRemoteFileManagement", "enabled");
                var activity = new TextBlock();
                void UpdateActivity()
                {
                    activity.Visibility = fileSessions.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
                    activity.Text = $"文件服务已连接 {fileSessions.Count} 台设备";
                }
                activity.Loaded += (_, _) =>
                {
                    fileSessions.Changed += UpdateActivity;
                    UpdateActivity();
                };
                activity.Unloaded += (_, _) => fileSessions.Changed -= UpdateActivity;
                options.Children.Add(activity);
                var refreshFiles = Compact.Tool("\uE72C", "刷新手机文件访问状态");
                options.Children.Add(Row("访问手机文件", manager.FileClientStatus(), refreshFiles, out var clientStatus, "remoteFileManagement"));
                refreshFiles.Click += (_, _) => clientStatus.Text = manager.FileClientStatus();
                if (rows == SettingRows && modules.TryGetValue("netCollab", out var network))
                {
                    Section("热点共享");
                    var phones = new StackPanel { Spacing = 6 };
                    hotspotDevices = phones;
                    void ShowPhones(bool enabled) => phones.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
                    ShowPhones(network.GetProperty("enabled").GetBoolean());
                    var hotspot = ModuleRow("netCollab", network, ShowPhones, async () =>
                    {
                        if (quickWindow != null && quickFiles == null && quickPage == "netCollab") await LoadQuickSettings("netCollab");
                        else if (phones.Visibility == Visibility.Visible) await LoadDevices();
                    });
                    options.Children.Add(hotspot);
                    options.Children.Add(phones);
                    if (phones.Visibility == Visibility.Visible)
                    {
                        if (lastDevices == null || lastCached) await LoadDevices();
                        else DisplayHotspots(DeviceEntry.Merge(lastDevices.Value, pinnedDevices), phones);
                    }
                    if (section == PageSection.Hotspot) RevealSection(hotspot);
                }
                if (section == PageSection.Handoff) RevealSection(handoff);
                break;
            case "smartDesktop":
                await AddToggle(options, page, "任务栏入口", "在任务栏显示妙享桌面。",
                    "desktop.getTaskbarSwitch", "desktop.setTaskbarSwitch", "on");
                await AddToggle(options, page, "自动隐藏标题栏和虚拟导航键", "在妙享桌面中自动收起窗口控件。",
                    "desktop.getTitleState", "desktop.setTitleState", "show", inverted: true);
                Module("nfcShareOpenDesktop");
                await AddShortcuts(options, false);
                break;
            case "padMirrorClone":
            case "padMirrorExtend":
                int projectStatus = page == "padMirrorClone" ? 0 : 1;
                await Choice("控制栏位置", "在平板上显示控制栏的位置。", ["隐藏", "左侧", "右侧"],
                    async () => (await manager.InvokeAsync("padshare.coop.getDockerStatus", new { projectStatus })).GetProperty("dockerStatus").GetInt32(),
                    dockerStatus => manager.InvokeAsync("padshare.coop.setDockerStatus", new { projectStatus, dockerStatus }));
                if (projectStatus == 0)
                    await Choice("屏幕比例", "镜像画面使用的屏幕比例。", ["平板", "电脑"],
                        async () => (await manager.InvokeAsync("padshare.coop.getPadResolution", new { })).GetProperty("followPc").GetBoolean() ? 1 : 0,
                        value => manager.InvokeAsync("padshare.coop.setPadResolution", new { followPc = value == 1 }));
                else
                {
                    var arrange = new Button { Content = "更改" };
                    AutomationProperties.SetName(arrange, "更改屏幕排列");
                    arrange.Click += async (_, _) => await Execute(async () =>
                    {
                        var result = await manager.InvokeAsync("system.openDisplaySettings", new { });
                        if (!result.GetProperty("opened").GetBoolean())
                            Show("未能打开 Windows 显示设置。", InfoBarSeverity.Warning);
                    });
                    options.Children.Add(Row("屏幕排列", "在 Windows 显示设置中调整本机屏幕与扩展屏的相对位置。", arrange));
                }
                await Choice("音频输出设备", "选择播放声音的设备。", ["平板", "电脑"],
                    async () => (await manager.InvokeAsync("padshare.coop.getAudioSource", new { projectStatus })).GetProperty("usePcAudio").GetBoolean() ? 1 : 0,
                    value => manager.InvokeAsync("padshare.coop.setAudioSource", new { projectStatus, usePcAudio = value == 1 }));
                break;
            case "padShare":
                var layout = new ContentControl { IsEnabled = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };
                await AddToggle(options, page, "屏幕边缘快捷连接", "将鼠标移到指定边缘，连接附近的平板。",
                    "padshare.mouseTrigger.getSettings", "padshare.mouseTrigger.setSettings", "on",
                    enabled => layout.IsEnabled = enabled);
                var positions = new StackPanel();
                layout.Content = positions;
                options.Children.Add(layout);
                await Choice("跨屏布局", "平板相对于电脑屏幕的位置。",
                    [PositionItem("左侧", "padLeft"), PositionItem("上方", "padTop"), PositionItem("右侧", "padRight"), PositionItem("下方", "padBottom")],
                    async () => (await manager.InvokeAsync("padshare.share.getMonitorPosition", new { })).GetProperty("position").GetInt32(),
                    position => manager.InvokeAsync("padshare.share.setMonitorPosition", new { position }), positions);
                break;
        }
    }

    private async Task CheckAudioNetwork(Button source)
    {
        var report = await Task.Run(AudioNetwork.Read);
        if (!source.IsLoaded) return;
        var dialog = new ContentDialog
        {
            XamlRoot = source.XamlRoot, RequestedTheme = Root.RequestedTheme,
            Title = "音频流转网络", Content = report.Detail + "\n\n若音乐接力后立即断开，请尝试只保留与手机同网的连接，再重新接力。",
            PrimaryButtonText = "网络设置", CloseButtonText = "关闭"
        };
        var phone = new TextBox { Header = "手机 Wi-Fi 的 IPv4 地址", MaxLength = 15 };
        if (report.Candidates.Count > 0)
        {
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
            dialog.Content = new StackPanel { Spacing = 12, Children =
            {
                new TextBlock { Text = report.Detail, TextWrapping = TextWrapping.Wrap },
                phone,
                error,
                new TextBlock { Text = "接力后立即断开？可让本机所有应用发往该地址的流量临时走 Wi-Fi，10 分钟后自动失效。需管理员权限，不修改默认路由。", TextWrapping = TextWrapping.Wrap }
            } };
            dialog.PrimaryButtonText = "临时优先 Wi-Fi";
            dialog.SecondaryButtonText = "网络设置";
            dialog.IsPrimaryButtonEnabled = false;
            phone.TextChanged += (_, _) =>
            {
                error.Visibility = Visibility.Collapsed;
                dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(phone.Text);
            };
            dialog.PrimaryButtonClick += (_, args) =>
            {
                try { AudioNetwork.Target(report, phone.Text.Trim()); }
                catch (InvalidOperationException invalid)
                {
                    args.Cancel = true;
                    error.Text = invalid.Message;
                    error.Visibility = Visibility.Visible;
                }
            };
        }
        var choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.None) return;
        if (choice == ContentDialogResult.Primary && report.Candidates.Count > 0)
        {
            string address = phone.Text.Trim();
            await AudioNetwork.PreferWifi(report, address);
            Show($"已确认发往 {address} 的路由优先使用 Wi-Fi，有效期 10 分钟。请在手机重新选择电脑试播。", InfoBarSeverity.Success);
            return;
        }
        if (!await Launcher.LaunchUriAsync(new Uri("ms-settings:network-status")))
            throw new InvalidOperationException("无法打开 Windows 网络设置。");
    }

    private bool OfficialClipboardTray => manager.UseOfficialHost || !manager.Listening && manager.ProcessStatus("XiaomiPCManager") == "运行中";

    private Grid OfficialClipboardTrayRow()
    {
        var settings = new Button { Content = "原版设置" };
        settings.Click += async (_, _) => await Execute(async () =>
        {
            if (manager.OwnsHost || !OfficialClipboardTray) throw new InvalidOperationException("互联运行方式已变化，请刷新后再试。");
            (await manager.OpenAsync("--intent=19")).Dispose();
        });
        return Row("原版剪贴板图标", "小米电脑管家的托盘图标由原版单独管理。", settings, out _, "clipboardSync", 26);
    }

    private static ComboBoxItem PositionItem(string label, string icon)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        content.Children.Add(Art.Icon(icon, 28));
        content.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        var item = new ComboBoxItem { Content = content };
        AutomationProperties.SetName(item, label);
        return item;
    }

    private async Task AddShortcuts(StackPanel options, bool clipboard, string title = "快捷键")
    {
        options.Children.Add(new TextBlock { Text = title, Style = (Style)Root.Resources["Section"] });
        if (clipboard)
            await AddSetting(options, "打开剪贴板", () => ShortcutRow("打开剪贴板", 10));
        else
        {
            await AddSetting(options, "返回上一级", () => ShortcutRow("返回上一级", 1));
            await AddSetting(options, "返回桌面", () => ShortcutRow("返回桌面", 2));
            await AddSetting(options, "最近任务", () => ShortcutRow("最近任务", 3));
        }
        var reset = new Button { Content = "恢复默认快捷键" };
        AutomationProperties.SetName(reset, clipboard ? "恢复剪贴板默认快捷键" : "恢复妙享桌面默认快捷键");
        reset.Click += async (_, _) => await Execute(async () =>
        {
            if (!await Confirm("恢复默认快捷键", $"恢复{(clipboard ? "剪贴板" : "妙享桌面")}的全部快捷键？", "恢复", reset.XamlRoot)) return;
            await manager.InvokeAsync(clipboard ? "desktop.resetClipboardShortcuts" : "desktop.resetShortcuts", new { });
            await RefreshSettingPages(clipboard ? "clipboardSync" : "smartDesktop");
        });
        options.Children.Add(reset);
    }

    private async Task RefreshSettingPages(string page, XamlRoot? updated = null)
    {
        if (ComputerShortcuts.IsExpanded && Root.XamlRoot != updated && page is "clipboardSync" or "smartDesktop")
            await LoadShortcutGuide();
        if (Nav.SelectedItem is NavigationViewItem item && item.Tag as string == page && Root.XamlRoot != updated)
            await LoadInterconnectSettings(page);
        if (quickWindow != null && quickFiles == null && quickPage == page && quickSettings.XamlRoot != updated)
            await LoadQuickSettings(page);
    }

    private static readonly Dictionary<string, string> MouseShortcuts = new()
    {
        ["MMouseButtonDown"] = "鼠标中键",
        ["RMouseButtonDown"] = "鼠标右键",
        ["XMouseButtonDown"] = "鼠标侧键 1（后退）",
        ["XMouseButtonDown2"] = "鼠标侧键 2（前进）"
    };

    private static DropDownButton MouseShortcutPicker(Action<string> select)
    {
        var menu = new MenuFlyout();
        foreach (var (key, label) in MouseShortcuts)
        {
            var item = new MenuFlyoutItem { Text = label };
            item.Click += (_, _) => select(key);
            menu.Items.Add(item);
        }
        return new DropDownButton { Content = "选择鼠标按键", Flyout = menu };
    }

    private async Task<Grid> ShortcutRow(string title, int state)
    {
        string api = state == 10 ? "relayBox.clipboardSync" : "desktop";
        static string Label(string key) => key.Length == 0 ? "未设置" : MouseShortcuts.GetValueOrDefault(key, key);
        async Task<string> Read()
        {
            var result = await manager.InvokeAsync($"{api}.getShortcutKey", new { state });
            if (result.GetProperty("state").GetInt32() != state)
                throw new InvalidDataException("返回的快捷键与请求不匹配。");
            string shortcut = string.Join("+", new[] { result.GetProperty("firstKey").GetString(), result.GetProperty("secondKey").GetString() }
                .Where(value => !string.IsNullOrEmpty(value)));
            return shortcut == "--" ? "" : shortcut;
        }
        string current = await Read();
        var edit = new Button { Content = Label(current), MinWidth = 110 };
        AutomationProperties.SetName(edit, $"修改{title}快捷键");
        edit.Click += async (_, _) => await Execute(async () =>
        {
            var entry = new TextBox { Header = "按下 Ctrl、Alt 或 Shift 加字母、数字或 F1–F12", Text = Label(current),
                IsReadOnly = true, PlaceholderText = "等待按键…" };
            var dialog = new ContentDialog { XamlRoot = edit.XamlRoot, RequestedTheme = Root.RequestedTheme, Title = title,
                PrimaryButtonText = "保存", IsPrimaryButtonEnabled = false, CloseButtonText = "取消" };
            dialog.Opened += (_, _) => entry.Focus(FocusState.Programmatic);
            string firstKey = "", secondKey = "";
            entry.Description = "按退格键清除。";
            if (state == 10) dialog.Content = entry;
            else
            {
                void SelectMouse(string mouseKey)
                {
                    firstKey = mouseKey;
                    secondKey = "";
                    entry.Text = Label(mouseKey);
                    dialog.IsPrimaryButtonEnabled = current != mouseKey;
                }
                dialog.Content = new StackPanel { Spacing = 12, Children = { entry, MouseShortcutPicker(SelectMouse) } };
                entry.Description = "也可在框内按鼠标中键、右键或侧键。按退格键清除。";
                entry.ContextRequested += (_, args) => args.Handled = true;
                entry.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) =>
                {
                    var properties = args.GetCurrentPoint(entry).Properties;
                    string mouseKey = properties switch
                    {
                        { IsMiddleButtonPressed: true } => "MMouseButtonDown",
                        { IsRightButtonPressed: true } => "RMouseButtonDown",
                        { IsXButton1Pressed: true } => "XMouseButtonDown",
                        { IsXButton2Pressed: true } => "XMouseButtonDown2",
                        _ => ""
                    };
                    if (mouseKey.Length == 0) return;
                    args.Handled = true;
                    SelectMouse(mouseKey);
                }), true);
            }
            entry.PreviewKeyDown += (_, key) =>
            {
                if (key.Key is VirtualKey.Tab or VirtualKey.Escape or VirtualKey.Enter) return;
                key.Handled = true;
                if (key.Key == VirtualKey.Back)
                {
                    firstKey = secondKey = "";
                    entry.Text = Label("");
                    dialog.IsPrimaryButtonEnabled = current.Length != 0;
                    return;
                }
                static bool Down(VirtualKey modifier) =>
                    InputKeyboardSource.GetKeyStateForCurrentThread(modifier).HasFlag(CoreVirtualKeyStates.Down);
                var modifiers = new[] { VirtualKey.Control, VirtualKey.Menu, VirtualKey.Shift }.Where(Down).ToArray();
                dialog.IsPrimaryButtonEnabled = false;
                if (modifiers.Length != 1 || Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows))
                {
                    entry.Text = "";
                    return;
                }
                firstKey = modifiers[0] switch { VirtualKey.Control => "Ctrl", VirtualKey.Menu => "Alt", _ => "Shift" };
                secondKey = key.Key switch
                {
                    >= VirtualKey.A and <= VirtualKey.Z or >= VirtualKey.Number0 and <= VirtualKey.Number9 => ((char)key.Key).ToString(),
                    >= VirtualKey.F1 and <= VirtualKey.F12 => key.Key.ToString(),
                    _ => ""
                };
                entry.Text = $"{firstKey}+{secondKey}";
                dialog.IsPrimaryButtonEnabled = secondKey.Length != 0 && entry.Text != current;
            };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            string requested = secondKey.Length == 0 ? firstKey : $"{firstKey}+{secondKey}";
            if (requested.Length != 0)
            {
                var check = await manager.InvokeAsync($"{api}.checkShortcut", new { state, firstKey, secondKey, thirdKey = "" });
                if (!check.GetProperty("available").GetBoolean() && !await Confirm("快捷键冲突",
                    $"{Label(requested)} 已被占用，继续设置可能会影响其他功能。", "仍要设置", edit.XamlRoot)) return;
            }
            await manager.InvokeAsync($"{api}.updateShortcutKey", new { state, firstKey, secondKey });
            current = await Read();
            edit.Content = Label(current);
            await RefreshSettingPages(state == 10 ? "clipboardSync" : "smartDesktop", edit.XamlRoot);
            if (current != requested) Show("快捷键未生效，已显示当前设置。", InfoBarSeverity.Warning);
        });
        return Row(title, "点击组合键修改", edit);
    }
}
