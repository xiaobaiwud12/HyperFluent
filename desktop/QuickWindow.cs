using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices;
using Windows.Graphics;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private Window? quickWindow;
    private bool dismissInactiveQuick;
    private long quickDismissedAt;
    private System.Drawing.Point quickDismissedPoint;
    private System.Drawing.Point? quickAnchor;
    private SendSelection? quickFiles;
    private readonly ContentControl quickSendArea = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly StackPanel quickPicker = new() { Spacing = 4 };
    private QuickSend? quickSend;
    private TextBlock quickHint = new();
    private readonly StackPanel quickTargets = new() { Spacing = 6 };
    private readonly StackPanel quickDevices = new() { Spacing = 6 };
    private readonly StackPanel quickSettings = new() { Spacing = 8 };
    private string quickPage = "home";
    private string? quickDevice;
    private readonly ScrollViewer quickScroll = new();
    private readonly ContentControl quickHeader = new() { HorizontalContentAlignment = HorizontalAlignment.Stretch };
    private readonly InfoBar quickNotice = new();
    private Button? quickServiceWait;
    private readonly StackPanel quickBody = new() { Spacing = 8, Padding = new Thickness(20) };

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, uint attribute, in uint value, uint size);

    private void ApplyQuickFrame(Window window)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
        // The titleless panel keeps the DWM shadow and rounded clip. Avoid a second
        // light outline around the clip before the first non-client repaint.
        const uint borderColor = 34, noBorder = 0xfffffffe, systemDefault = 0xffffffff;
        bool darkPanel = Root.ActualTheme == ElementTheme.Dark && !System.Windows.Forms.SystemInformation.HighContrast
            && window.AppWindow.Presenter is OverlappedPresenter { IsResizable: false, HasTitleBar: false };
        uint color = darkPanel ? noBorder : systemDefault;
        DwmSetWindowAttribute(WinRT.Interop.WindowNative.GetWindowHandle(window), borderColor, in color, sizeof(uint));
    }

    private bool CanDismissQuick => quickWindow != null && quickFiles == null &&
        !(quickWindow == cameraPromptWindow && quickPage == "cameraCooperation") &&
        verification?.Dialog.XamlRoot != quickScroll.XamlRoot;

    private void DismissInactiveQuick()
    {
        if (!dismissInactiveQuick || Busy.IsActive || !CanDismissQuick) return;
        quickWindow!.Close();
    }

    private void ActivateQuickWindow()
    {
        if (quickWindow is not { } window) return;
        dismissInactiveQuick = false;
        quickDismissedAt = 0;
        var presenter = (OverlappedPresenter)window.AppWindow.Presenter;
        if (presenter.State == OverlappedPresenterState.Minimized) presenter.Restore();
        var handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
        window.Activate();
        SetWindowPos(handle, WindowTop, 0, 0, 0, 0,
            SetWindowPosNoMove | SetWindowPosNoSize | SetWindowPosShowWindow);
        BringWindowToTop(handle);
        if (!SetForegroundWindow(handle))
        {
            SetWindowPos(handle, WindowTopmost, 0, 0, 0, 0,
                SetWindowPosNoMove | SetWindowPosNoSize | SetWindowPosShowWindow);
            SetWindowPos(handle, WindowNotTopmost, 0, 0, 0, 0,
                SetWindowPosNoMove | SetWindowPosNoSize | SetWindowPosShowWindow);
            BringWindowToTop(handle);
            SetForegroundWindow(handle);
        }
        presenter.IsAlwaysOnTop = false;
    }

    private void QuickKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs args)
    {
        if (quickPage == "home" && quickFiles == null && !Busy.IsActive && quickTiles.ContainsKey("share")
            && args.Key == Windows.System.VirtualKey.V && Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(
                Windows.System.VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
        {
            args.Handled = true;
            PasteFileSelection(quickWindow);
            return;
        }
        if (args.Key != Windows.System.VirtualKey.Escape || Busy.IsActive || !CanDismissQuick ||
            VisualTreeHelper.GetOpenPopupsForXamlRoot(quickScroll.XamlRoot).Count != 0) return;
        args.Handled = true;
        quickWindow!.Close();
    }

    private async void ShowQuickWindow(SendSelection? selection, string page = "home", System.Drawing.Point? anchor = null)
    {
        if (Busy.IsActive)
        {
            ActivateQuickWindow();
            return;
        }
        dismissInactiveQuick = false;
        quickFiles?.CancelScan();
        quickFiles = selection;
        quickTiles.Clear();
        quickSend = null;
        if (quickHeader.Content != null)
        {
            Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(quickWindow!.AppWindow.Id)
                .ClearRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption);
            quickHeader.Content = null;
        }
        quickSendArea.Content = null;
        quickPicker.Children.Clear();
        quickBody.Children.Clear();
        quickTargets.Children.Clear();
        if (quickWindow == null)
        {
            var window = new Window();
            App.SetWindowIcon(window);
            quickWindow = window;
            quickScroll.Content = quickBody;
            var host = new Grid { RequestedTheme = Root.RequestedTheme };
            host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            host.RowDefinitions.Add(new RowDefinition());
            host.Children.Add(quickHeader);
            Grid.SetRow(quickScroll, 1);
            host.Children.Add(quickScroll);
            window.Content = host;
            window.SystemBackdrop = new MicaBackdrop();
            host.KeyDown += QuickKeyDown;
            window.Activated += (_, args) =>
            {
                if (window != quickWindow) return;
                dismissInactiveQuick = args.WindowActivationState == WindowActivationState.Deactivated && CanDismissQuick;
                if (dismissInactiveQuick)
                {
                    quickDismissedAt = Environment.TickCount64;
                    quickDismissedPoint = System.Windows.Forms.Cursor.Position;
                    DispatcherQueue.TryEnqueue(DismissInactiveQuick);
                }
            };
            window.Closed += (_, _) =>
            {
                quickServiceWait = null;
                dismissInactiveQuick = false;
                host.KeyDown -= QuickKeyDown;
                if (window == cameraPromptWindow) cameraPromptWindow = null;
                selectedEarphone = null;
                window.Content = null;
                host.Children.Clear();
                quickHeader.Content = null;
                quickScroll.Content = null;
                quickWindow = null;
                quickTiles.Clear();
                quickFiles?.CancelScan();
                quickFiles = null;
                quickSend = null;
                quickSendArea.Content = null;
                quickPicker.Children.Clear();
                quickTargets.Children.Clear();
                quickDevices.Children.Clear();
                quickSettings.Children.Clear();
                quickHardware.Children.Clear();
                quickBody.Children.Clear();
                CloseIfIdle();
                if (deviceReviewRequested && !Busy.IsActive) ReviewDeviceUpgrade();
            };
            ((OverlappedPresenter)window.AppWindow.Presenter).IsMaximizable = false;
        }
        var current = quickWindow;
        var presenter = (OverlappedPresenter)current.AppWindow.Presenter;
        bool panel = selection == null && page == "home";
        presenter.IsResizable = !panel;
        presenter.SetBorderAndTitleBar(true, selection == null && !panel);
        quickAnchor = anchor;
        var point = anchor ?? System.Windows.Forms.Cursor.Position;
        var display = DisplayArea.GetFromPoint(new PointInt32(point.X, point.Y), DisplayAreaFallback.Nearest);
        var monitor = display.OuterBounds;
        current.AppWindow.Move(new PointInt32(monitor.X, monitor.Y));
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(current)) / 96.0;
        int Pixels(int dips) => (int)Math.Round(dips * scale, MidpointRounding.AwayFromZero);
        int margin = selection == null ? Pixels(20) : 16;
        var size = selection == null ? new SizeInt32(Pixels(328), Pixels(568))
            : Compact.WindowSize(current, Pixels(344), Pixels(252));
        var bounds = TrayPanelPlacement.Bounds(monitor, display.WorkArea, anchor, size.Width, size.Height, margin);
        presenter.PreferredMinimumWidth = bounds.Width;
        current.AppWindow.MoveAndResize(bounds);
        current.Title = selection == null ? "HyperFluent · 控制中心" : "小米互传 · 选择接收设备";
        current.AppWindow.TitleBar.PreferredTheme = AppWindow.TitleBar.PreferredTheme;
        ((Grid)current.Content).RequestedTheme = Root.RequestedTheme;
        ApplyQuickFrame(current);
        quickBody.Padding = selection == null ? new Thickness(12) : new Thickness(12, 6, 12, 10);
        quickBody.Spacing = selection == null ? 8 : 6;
        quickScroll.ChangeView(null, 0, null, true);
        if (panel)
        {
            var loading = Execute(() => LoadQuickPage(page));
            // Bound the wait for the first layout if hardware or device discovery is slow.
            if (!loading.IsCompleted && !current.AppWindow.IsVisible)
                await Task.WhenAny(loading, Task.Delay(250));
            if (current == quickWindow && !ExitPending && quickFiles == null && !current.AppWindow.IsVisible)
            {
                if (loading.IsCompleted || quickDevices.Children.Count != 0) FitQuickHome(current);
                ActivateQuickWindow();
            }
            await loading;
            return;
        }
        if (selection == null)
        {
            ActivateQuickWindow();
            OpenQuickPage(page);
            return;
        }
        var tasks = Compact.Tool("\uE8A5", "查看全部任务");
        tasks.Click += (_, _) => { if (!Busy.IsActive) OpenReceivedTasks(); };
        var header = Compact.Header(current, "share", "小米互传", tasks);
        header.Margin = new Thickness(14, 8, 12, 0);
        quickHeader.Content = header;
        quickBody.Children.Add(quickNotice);
        var icon = new ContentControl { VerticalAlignment = VerticalAlignment.Center };
        var detail = new TextBlock { Style = (Style)Root.Resources["Detail"] };
        string title = selection.Paths.Length == 1 ? selection.Names : $"{selection.Paths.Length} 项 · {selection.Names}";
        var heading = Compact.Summary(icon, title, detail);
        heading.Style = (Style)Root.Resources["CompactPanel"];
        quickBody.Children.Add(heading);
        quickHint = new TextBlock { Text = "正在获取附近设备…", VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        var nearby = new Grid { Margin = new Thickness(6, 0, 0, 0), ColumnSpacing = 4 };
        nearby.ColumnDefinitions.Add(new ColumnDefinition());
        nearby.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        nearby.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        nearby.Children.Add(quickHint);
        var view = Compact.Tool("\uE8A7", "在小米互传中查看");
        view.Click += (_, _) =>
        {
            var files = quickFiles!;
            quickFiles = null;
            Reopen([]);
            SetSelection(files.Paths.Length == 0 ? null : files);
        };
        Grid.SetColumn(view, 1);
        nearby.Children.Add(view);
        var refresh = Compact.Tool("\uE72C", "刷新附近设备");
        refresh.Click += async (_, _) => await Execute(() => LoadTargets());
        Grid.SetColumn(refresh, 2);
        nearby.Children.Add(refresh);
        quickPicker.Children.Add(nearby);
        quickPicker.Children.Add(quickTargets);
        quickSendArea.Content = quickPicker;
        quickBody.Children.Add(quickSendArea);
        ActivateQuickWindow();
        await Execute(async () =>
        {
            if (!manager.Ready) await manager.ConnectAsync();
            UpdateFnKWatcher();
            if (current != quickWindow) return;
            if (selection.Png == null) CheckFiles(selection.Paths);
            selection.ShowSummary(icon, detail, 36);
            await LoadTargets();
        });
    }

    private Button QuickReceiver(string icon, string name)
    {
        string kind = icon switch { "laptop" => "电脑", "phone" => "手机", "tablet" => "平板", _ => "设备" };
        var label = new TextBlock { Text = name, TextAlignment = TextAlignment.Center,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var caption = new TextBlock { Text = kind, TextAlignment = TextAlignment.Center, FontSize = 12, Opacity = 0.7 };
        var button = new Button
        {
            Style = (Style)Root.Resources["QuickTile"], HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(5, 9, 5, 8),
            Content = new StackPanel { Spacing = 3, Children = { Art.Icon(icon, 30), label, caption } }
        };
        ToolTipService.SetToolTip(button, name);
        return button;
    }

    private Button QuickLink(string text, string glyph, Action action) =>
        QuickLink(text, new FontIcon { Glyph = glyph, FontSize = 16 }, action);

    private Button QuickLink(string text, FrameworkElement icon, Action action, bool tile = false)
    {
        var content = new StackPanel { Spacing = tile ? 5 : 7, Orientation = tile ? Orientation.Vertical : Orientation.Horizontal };
        content.Children.Add(icon);
        content.Children.Add(new TextBlock { Text = text, FontSize = tile ? 12 : 14,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center });
        var button = new Button { Content = content, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = tile ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
            Padding = tile ? new Thickness(2, 7, 2, 7) : new Thickness(5, 4, 5, 4) };
        button.Style = tile ? (Style)Root.Resources["QuickTile"] : (Style)Application.Current.Resources["SubtleButtonStyle"];
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => action();
        return button;
    }

    private async void OpenQuickPage(string page, string? device = null, string deviceParent = "devices") =>
        await Execute(() => LoadQuickPage(page, device, deviceParent));

    private void FitQuickHome(Window window)
    {
        var app = window.AppWindow;
        var display = DisplayArea.GetFromWindowId(app.Id, DisplayAreaFallback.Nearest);
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window)) / 96.0;
        int margin = (int)Math.Round(20 * scale, MidpointRounding.AwayFromZero);
        quickBody.Measure(new Windows.Foundation.Size(app.ClientSize.Width / scale, double.PositiveInfinity));
        int height = (int)Math.Ceiling(quickBody.DesiredSize.Height * scale) + app.Size.Height - app.ClientSize.Height;
        app.MoveAndResize(TrayPanelPlacement.Bounds(display.OuterBounds, display.WorkArea, quickAnchor,
            app.Size.Width, Math.Min(height, (int)Math.Round(568 * scale)), margin));
    }

    private async Task LoadQuickPage(string page, string? device = null, string deviceParent = "devices")
    {
        var window = quickWindow!;
        quickServiceWait = null;
        bool opening = page == "home" && !window.AppWindow.IsVisible;
        quickPage = page;
        quickTiles.Clear();
        if (page != "earphone") selectedEarphone = null;
        quickDevice = device;
        quickBody.Children.Clear();
        quickDevices.Children.Clear();
        quickSettings.Children.Clear();
        quickHardware.Children.Clear();
        quickHardware.Visibility = Visibility.Collapsed;
        quickDevices.Visibility = Visibility.Visible;
        quickScroll.ChangeView(null, 0, null, true);
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var title = page switch
        {
            "home" => "HyperFluent", "hardware" => "性能与硬件", "devices" => "我的设备",
            "device" => "设备详情", "share" => "小米互传",
            "netCollab" => "热点共享",
            "earphone" => "耳机设置",
            _ => FeaturesNav.MenuItems.OfType<NavigationViewItem>().First(item => (string)item.Tag == page).Content.ToString()!
        };
        var avatar = page == "home" ? new ContentControl { Content = AccountAvatar(22) } : null;
        var left = avatar != null ? QuickLink("账号设置", avatar, () => { Reopen([]); ViewAccount(this, new RoutedEventArgs()); })
            : QuickLink(title, "\uE72B", () => OpenQuickPage(page == "device" ? deviceParent : "home"));
        left.HorizontalAlignment = HorizontalAlignment.Left;
        header.Children.Add(left);
        if (page != "home")
        {
            var refresh = QuickLink("刷新", "\uE72C", () => OpenQuickPage(page, device, deviceParent));
            Grid.SetColumn(refresh, 1);
            header.Children.Add(refresh);
        }
        quickBody.Children.Add(header);
        quickBody.Children.Add(quickNotice);
        if (page is "home" or "devices")
        {
            quickPowerTip ??= QuickLink("互联节能 · 设置", Art.Icon("powerSaver", 20), () => OpenQuickPage("connection"));
            UpdatePowerTip();
            quickBody.Children.Add(quickPowerTip);
        }
        if (page == "earphone")
        {
            quickBody.Children.Add(quickSettings);
            await LoadEarphoneSettings();
            return;
        }
        if (page is "home" or "hardware")
        {
            quickBody.Children.Add(quickHardware);
            if (page == "home")
            {
                quickBody.Children.Add(quickDevices);
                quickBody.Children.Add(QuickTools(header));
            }
            await LoadHardware();
            if (page == "hardware" || quickWindow != window) return;
        }
        if (!manager.Ready) await manager.ConnectAsync();
        if (quickWindow != window) return;
        if (manager.ManagedRuntime && ManagerRuntime.Interconnect.Any(name => manager.Services[name] != "running"))
        {
            if (loginWait.IsEnabled)
            {
                quickServiceWait = QuickLink("正在等待互联服务 · 查看状态", "\uE713", ViewComponents);
                quickBody.Children.Add(quickServiceWait);
            }
            else quickBody.Children.Add(QuickLink("启用互联服务", "\uE713", ViewComponents));
            return;
        }
        if (page is "home" or "devices" or "device")
        {
            if (page != "home") quickBody.Children.Add(quickDevices);
            else if (!window.AppWindow.IsVisible && lastDevices is { } devices)
            {
                DisplayQuickDevices(DeviceEntry.Merge(devices, pinnedDevices), DevicesHint.Text);
                FitQuickHome(window);
                ActivateQuickWindow();
            }
            await LoadDevices();
            if (avatar != null && quickWindow == window)
            {
                if (profile == null) _ = LoadRunningProfile(avatar);
                if (!opening) FitQuickHome(window);
            }
            return;
        }
        quickBody.Children.Add(quickSettings);
        if (IsDevicePicker(page)) quickBody.Children.Add(quickDevices);
        await LoadQuickSettings(page);
    }

    private void RefreshWaitingQuickPage()
    {
        if (loginWait.IsEnabled || quickServiceWait is not { } wait) return;
        // The login timer and manual repair both finish on the UI thread inside Execute.
        DispatcherQueue.TryEnqueue(() =>
        {
            if (quickServiceWait != wait || Busy.IsActive || ExitPending || quickWindow == null ||
                quickFiles != null || dismissInactiveQuick || !quickBody.Children.Contains(wait)) return;
            quickServiceWait = null;
            if (ServicesReady && manager.Listening) OpenQuickPage(quickPage, quickDevice);
            else quickBody.Children[quickBody.Children.IndexOf(wait)] =
                QuickLink("互联未就绪 · 检查组件", "\uE713", ViewComponents);
        });
    }

    private static bool IsDevicePicker(string page) =>
        page is "smartDesktop" or "padMirrorClone" or "padMirrorExtend" or "padShare" or "netCollab";

    private async Task LoadQuickSettings(string page)
    {
        if (IsDevicePicker(page))
        {
            var window = quickWindow;
            var catalog = await manager.InvokeAsync("featureSettings.getAll", new { });
            if (window != quickWindow || page != quickPage) return;
            var modules = catalog.GetProperty("features").EnumerateArray()
                .ToDictionary(item => item.GetProperty("key").GetString()!);
            bool Enabled(string key) => modules.TryGetValue(key, out var item) && item.GetProperty("enabled").GetBoolean();
            quickSettings.Children.Clear();
            quickDevices.Children.Clear();
            bool enabled = ModuleAccess.CanStart(page, Enabled);
            quickDevices.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            if (!enabled)
            {
                AddQuickEndActions(page);
                string missing = Enabled("connection") ? page : "connection";
                if (!modules.TryGetValue(missing, out var module))
                {
                    quickSettings.Children.Add(new TextBlock { Text = "当前宿主未提供此功能。", Style = (Style)Root.Resources["Detail"] });
                    return;
                }
                quickSettings.Children.Add(ModuleRow(missing, module, refresh: async () =>
                {
                    await LoadQuickSettings(page);
                    await RefreshSettingPages(missing == "netCollab" ? "connection" : missing, quickSettings.XamlRoot);
                }));
                return;
            }
            quickSettings.Children.Add(new TextBlock { Text = "选择设备", Style = (Style)Root.Resources["Detail"] });
            await LoadDevices();
        }
        else if (page == "share")
        {
            quickSettings.Children.Clear();
            await QuickShare();
        }
        else await LoadInterconnectSettings(page, quickSettings);
    }

    private void AddQuickEndActions(string page)
    {
        if (lastCached) return;
        foreach (var device in CurrentDevices().Where(item => ToolActive(item, page) || ToolPending(item, page)))
        {
            string name = device.Find("name", "deviceName", "modelName") ?? device.Id;
            if (page == "netCollab")
            {
                var hotspot = HotspotState(device);
                if (hotspot.Command is { } command && ModuleAccess.IsEnd(command))
                    quickSettings.Children.Add(QuickLink($"{hotspot.Label} · {name}", "\uE711",
                        () => _ = Execute(async () =>
                        {
                            var current = CurrentDevices().FirstOrDefault(item => item.Id == device.Id);
                            if (lastCached || current == null || HotspotState(current).Command != command)
                                throw new InvalidOperationException("热点状态已变化，请重新选择。");
                            await ChangeHotspot(current, command);
                        })));
                continue;
            }
            foreach (var end in DeviceActions(device).Where(action => action.Tool == page && ModuleAccess.IsEnd(action.Command)))
            {
                quickSettings.Children.Add(QuickLink($"{end.Label} · {name}", "\uE711", () => _ = Execute(async () =>
                {
                    var current = CurrentDevices().FirstOrDefault(item => item.Id == device.Id);
                    if (lastCached || current == null || !DeviceActions(current).Any(item => item.Tool == page && item.Command == end.Command))
                        throw new InvalidOperationException("连接状态已变化，请重新选择。");
                    await InvokeDeviceCommand(current, end.Label, end.Command, end.Parameters, end.CastMode, quickScroll.XamlRoot);
                })));
            }
        }
    }

    private async Task PickQuickFiles()
    {
        var window = quickWindow!;
        var picker = new Microsoft.Windows.Storage.Pickers.FileOpenPicker(window.AppWindow.Id);
        var picked = await picker.PickMultipleFilesAsync();
        if (picked.Count > 0 && quickWindow == window) pendingFiles = new SendSelection(picked.Select(file => file.Path).ToArray());
    }

    private async Task QuickShare()
    {
        var module = (await manager.InvokeAsync("featureSettings.getFeature", new { feature = "miDrop" })).GetProperty("feature");
        var options = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var rows = new StackPanel { Spacing = 8 };
        options.Content = rows;
        async Task Populate()
        {
            rows.Children.Clear();
            if (!options.IsEnabled) return;
            await LoadReceiver();
            var scope = new ComboBox { Header = "允许谁发现本机并发来文件", HorizontalAlignment = HorizontalAlignment.Stretch,
                ItemsSource = new[] { "关闭接收", "仅同账号设备", "所有人" }, SelectedIndex = currentScope };
            scope.SelectionChanged += SaveDiscovery;
            rows.Children.Add(scope);
            var menu = new MenuFlyout();
            var paste = new MenuFlyoutItem { Text = "粘贴文件或图片", Icon = new SymbolIcon(Symbol.Paste), KeyboardAcceleratorTextOverride = "Ctrl+V" };
            paste.Click += (_, _) => PasteFileSelection(quickWindow);
            menu.Items.Add(paste);
            var send = new SplitButton { Content = "选择文件发送", Flyout = menu, HorizontalAlignment = HorizontalAlignment.Stretch };
            var shortcut = new Microsoft.UI.Xaml.Input.KeyboardAccelerator { Key = Windows.System.VirtualKey.V,
                Modifiers = Windows.System.VirtualKeyModifiers.Control };
            shortcut.Invoked += (_, args) =>
            {
                args.Handled = true;
                PasteFileSelection(quickWindow);
            };
            send.KeyboardAccelerators.Add(shortcut);
            send.Click += async (_, _) => await Execute(PickQuickFiles);
            rows.Children.Add(send);
            rows.Children.Add(QuickLink("打开接收目录", Art.Icon("receive", 22), () => OpenFolder(this, new RoutedEventArgs())));
            rows.Children.Add(QuickLink("传输任务与更多设置", Art.Icon("tasks", 22), ViewTasks));
        }
        quickSettings.Children.Add(ModuleRow("miDrop", module, enabled =>
        {
            options.IsEnabled = enabled;
            if (Share.Visibility == Visibility.Visible) loadPending = true;
        }, Populate));
        quickSettings.Children.Add(options);
        options.IsEnabled = module.GetProperty("enabled").GetBoolean();
        await Populate();
    }
}
