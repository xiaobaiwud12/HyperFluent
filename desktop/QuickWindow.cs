using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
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
    private readonly StackPanel quickPicker = new() { Spacing = 10 };
    private QuickSend? quickSend;
    private readonly TextBlock quickHint = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel quickTargets = new() { Spacing = 6 };
    private readonly StackPanel quickDevices = new() { Spacing = 6 };
    private readonly StackPanel quickSettings = new() { Spacing = 8 };
    private string quickPage = "home";
    private string? quickDevice;
    private readonly ScrollViewer quickScroll = new();
    private readonly InfoBar quickNotice = new();
    private readonly StackPanel quickBody = new() { Spacing = 8, Padding = new Thickness(20) };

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
        quickSendArea.Content = null;
        quickPicker.Children.Clear();
        quickBody.Children.Clear();
        quickTargets.Children.Clear();
        if (quickWindow == null)
        {
            var window = new Window { SystemBackdrop = new MicaBackdrop() };
            App.SetWindowIcon(window);
            quickWindow = window;
            quickScroll.Content = quickBody;
            window.Content = quickScroll;
            quickScroll.KeyDown += QuickKeyDown;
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
                dismissInactiveQuick = false;
                quickScroll.KeyDown -= QuickKeyDown;
                if (window == cameraPromptWindow) cameraPromptWindow = null;
                selectedEarphone = null;
                window.Content = null;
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
            };
            ((OverlappedPresenter)window.AppWindow.Presenter).IsMaximizable = false;
        }
        var current = quickWindow;
        var presenter = (OverlappedPresenter)current.AppWindow.Presenter;
        bool panel = selection == null && page == "home";
        presenter.IsResizable = !panel;
        presenter.SetBorderAndTitleBar(true, !panel);
        quickAnchor = anchor;
        var point = anchor ?? System.Windows.Forms.Cursor.Position;
        var display = DisplayArea.GetFromPoint(new PointInt32(point.X, point.Y), DisplayAreaFallback.Nearest);
        var monitor = display.OuterBounds;
        current.AppWindow.Move(new PointInt32(monitor.X, monitor.Y));
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(current)) / 96.0;
        int Pixels(int dips) => (int)Math.Round(dips * scale, MidpointRounding.AwayFromZero);
        int margin = selection == null ? Pixels(20) : 16;
        var bounds = TrayPanelPlacement.Bounds(monitor, display.WorkArea, anchor,
            Pixels(selection == null ? 328 : 450), Pixels(selection == null ? 568 : 460), margin);
        presenter.PreferredMinimumWidth = bounds.Width;
        current.AppWindow.MoveAndResize(bounds);
        current.Title = selection == null ? "HyperFluent · 控制中心" : "小米互传 · 选择接收设备";
        current.AppWindow.TitleBar.PreferredTheme = AppWindow.TitleBar.PreferredTheme;
        quickScroll.RequestedTheme = Root.RequestedTheme;
        quickBody.Padding = new Thickness(selection == null ? 12 : 20);
        quickScroll.ChangeView(null, 0, null, true);
        if (selection == null)
        {
            ActivateQuickWindow();
            OpenQuickPage(page);
            return;
        }
        quickBody.Children.Add(quickNotice);
        var heading = new Grid { ColumnSpacing = 12 };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new ColumnDefinition());
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new ContentControl { VerticalAlignment = VerticalAlignment.Center };
        var detail = new TextBlock { Style = (Style)Root.Resources["Detail"] };
        var summary = new StackPanel { Spacing = 3 };
        summary.Children.Add(new TextBlock { Text = $"发送 {selection.Paths.Length} 项",
            FontSize = 23, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        summary.Children.Add(detail);
        Grid.SetColumn(summary, 1);
        heading.Children.Add(icon);
        heading.Children.Add(summary);
        quickBody.Children.Add(heading);
        quickBody.Children.Add(new TextBlock { Text = selection.Names,
            TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis });
        quickHint.Text = "正在获取附近设备…";
        quickPicker.Children.Add(quickHint);
        quickPicker.Children.Add(quickTargets);
        quickSendArea.Content = quickPicker;
        quickBody.Children.Add(quickSendArea);
        var view = new Button { Content = "在小米互传中查看", HorizontalAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(12, 9, 12, 9) };
        view.Click += (_, _) => { quickFiles = null; Reopen([]); SetSelection(selection.Paths.Length == 0 ? null : selection); };
        quickPicker.Children.Add(view);
        ActivateQuickWindow();
        await Execute(async () =>
        {
            if (!manager.Ready) await manager.ConnectAsync();
            UpdateFnKWatcher();
            if (current != quickWindow) return;
            if (selection.Png == null) CheckFiles(selection.Paths);
            selection.ShowSummary(icon, detail);
            await LoadTargets();
            if (current == quickWindow && !manager.Listening)
            {
                var refresh = new Button { Content = new FontIcon { Glyph = "\uE72C", FontSize = 15 }, HorizontalAlignment = HorizontalAlignment.Right };
                AutomationProperties.SetName(refresh, "刷新附近设备");
                refresh.Click += async (_, _) => await Execute(() => LoadTargets());
                quickPicker.Children.Insert(0, refresh);
            }
        });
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
            quickBody.Children.Add(QuickLink("启用互联服务", "\uE713", () =>
            {
                Reopen([]);
                Nav.SelectedItem = RuntimeNav;
            }));
            return;
        }
        if (page is "home" or "devices" or "device")
        {
            if (page != "home") quickBody.Children.Add(quickDevices);
            await LoadDevices();
            if (avatar != null && quickWindow == window)
            {
                if (profile == null) _ = LoadRunningProfile(avatar);
                FitQuickHome(window);
            }
            return;
        }
        quickBody.Children.Add(quickSettings);
        if (IsDevicePicker(page)) quickBody.Children.Add(quickDevices);
        await LoadQuickSettings(page);
    }

    private static bool IsDevicePicker(string page) =>
        page is "smartDesktop" or "padMirrorClone" or "padMirrorExtend" or "padShare" or "netCollab";

    private async Task LoadQuickSettings(string page)
    {
        if (IsDevicePicker(page))
        {
            var window = quickWindow;
            var module = (await manager.InvokeAsync("featureSettings.getFeature", new { feature = page })).GetProperty("feature");
            if (window != quickWindow) return;
            quickSettings.Children.Clear();
            quickDevices.Children.Clear();
            bool enabled = module.GetProperty("enabled").GetBoolean();
            quickDevices.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            if (!enabled)
            {
                quickSettings.Children.Add(ModuleRow(page, module, refresh: async () =>
                {
                    await LoadQuickSettings(page);
                    await RefreshSettingPages(page == "netCollab" ? "connection" : page, quickSettings.XamlRoot);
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
