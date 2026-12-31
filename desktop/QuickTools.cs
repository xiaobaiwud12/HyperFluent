using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;
using System.Diagnostics;
using Windows.ApplicationModel.DataTransfer;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private sealed record QuickTool(string Key, string Label, string? Program = null);

    private static readonly QuickTool[] quickCatalog =
    [
        new("share", "小米互传"),
        new("smartDesktop", "妙享桌面"),
        new("padShare", "键鼠共享"),
        new("clipboardSync", "剪贴板"),
        new("padMirrorClone", "屏幕镜像"),
        new("padMirrorExtend", "屏幕扩展"),
        new("handoff", "应用接力"),
        new("connection", "设备互联"),
        new("netCollab", "热点共享"),
        new("cameraCooperation", "摄像协同"),
        new("calculator", "计算器", "calc.exe"),
        new("notepad", "记事本", "notepad.exe"),
        new("capture", "截图", "snippingtool.exe"),
        new("taskManager", "任务管理器", "taskmgr.exe")
    ];

    private readonly Dictionary<string, string> quickTargetsByTool = [];
    private readonly Dictionary<string, (Button Button, FrameworkElement Indicator)> quickTiles = [];

    private bool ToolActive(DeviceEntry device, string tool) => tool switch
    {
        "smartDesktop" => DeviceScreen(device) == "妙享桌面",
        "padMirrorClone" => DeviceScreen(device) == "屏幕镜像",
        "padMirrorExtend" => DeviceScreen(device) == "屏幕扩展",
        "padShare" => MouseShared(device),
        "netCollab" => HotspotCode(device) is 5 or 8,
        _ => false
    };

    private bool ToolPending(DeviceEntry device, string tool)
    {
        var action = pendingActions.GetValueOrDefault(collaboration.Key(device));
        return tool switch
        {
            "smartDesktop" => action.Command is "desktop.open" or "desktop.close",
            "padShare" => action.Command is "padshare.share.start" or "padshare.share.exit",
            "padMirrorClone" or "padMirrorExtend" => action.Command == "padshare.coop.dropToPad"
                && action.CastMode == (tool == "padMirrorExtend" ? 1 : 0)
                || action.Command == "padshare.coop.castExit" && ToolActive(device, tool),
            "netCollab" => hotspotChanges.ContainsKey(device.Id) || HotspotCode(device) is 0 or 2 or 3 or 4 or 7,
            _ => false
        };
    }

    private void RefreshQuickTiles()
    {
        if (quickTiles.Count == 0) return;
        // A cached catalog says nothing about whether a live session has ended.
        var devices = CurrentDevices(liveOnly: true).ToArray();
        foreach (var (key, (button, indicator)) in quickTiles)
        {
            bool active = key switch
            {
                "cameraCooperation" => cameraConnected || openCameraDevices.Count > 0,
                "share" => taskDetails.Count != 0,
                _ => devices.Any(device => ToolActive(device, key))
            };
            bool pending = key switch
            {
                "cameraCooperation" => selectedCamera != null && !cameraConnected,
                "share" => creatingSend != null,
                _ => devices.Any(device => ToolPending(device, key))
            };
            var style = (Style)Root.Resources[active ? "QuickTileActive" : "QuickTile"];
            if (button.Style != style) button.Style = style;
            indicator.Visibility = active || pending ? Visibility.Visible : Visibility.Collapsed;
            indicator.Opacity = pending ? 0.5 : 1;
            string state = pending ? "处理中" : active ? "已开启" : "";
            AutomationProperties.SetItemStatus(button, state);
            ToolTipService.SetToolTip(button, pending ? "正在处理…" : key == "netCollab" && !active
                ? "连接手机热点，可能产生移动数据费用" : active ? "已开启" : null);
        }
    }

    private async Task RunQuickAction(string tool)
    {
        var window = quickWindow;
        var modules = await ReadModuleChoices();
        if (window != quickWindow || dismissInactiveQuick) return;
        bool Enabled(string key) => modules.Any(module => module.Key == key && module.Enabled);
        if (tool == "share")
        {
            if (ModuleAccess.CanStart(tool, Enabled)) await PickQuickFiles();
            else await LoadQuickPage("share");
            return;
        }
        bool canStart = ModuleAccess.CanStart(tool, Enabled);
        if (!canStart && !lastCached && IsDevicePicker(tool) &&
            CurrentDevices().Any(item => ToolActive(item, tool) || ToolPending(item, tool)))
        {
            await LoadQuickPage(tool);
            return;
        }
        if (!Enabled("connection"))
        {
            await LoadQuickPage("connection");
            return;
        }
        if (tool == "connection")
        {
            await LoadQuickPage("devices");
            return;
        }
        if (!canStart || lastCached || lastDevices == null)
        {
            await LoadQuickPage(tool);
            return;
        }
        var device = CollaborationAction.Target(CurrentDevices(), tool,
            item => ToolActive(item, tool) || ToolPending(item, tool), quickTargetsByTool.GetValueOrDefault(tool));
        if (device != null)
        {
            if (tool == "netCollab")
            {
                var state = HotspotState(device);
                if (state.Command is { } command)
                {
                    if (!ModuleAccess.IsEnd(command)) await RequireModuleStart(tool);
                    if (window == quickWindow && !dismissInactiveQuick) await ChangeHotspot(device, command);
                }
                else Show(state.Detail);
                return;
            }
            if (DeviceActions(device).FirstOrDefault(action => action.Tool == tool) is { } selected)
            {
                if (!ModuleAccess.IsEnd(selected.Command)) await RequireModuleStart(tool);
                if (window == quickWindow && !dismissInactiveQuick)
                    await InvokeDeviceCommand(device, selected.Label, selected.Command, selected.Parameters, selected.CastMode, quickScroll.XamlRoot);
                return;
            }
            if (ToolPending(device, tool))
            {
                Show("正在等待设备响应。");
                return;
            }
        }
        await LoadQuickPage(tool);
    }

    private async void RunQuickTool(QuickTool tool)
    {
        if (tool.Program != null)
        {
            var window = quickWindow;
            await Execute(() =>
            {
                string path = Path.Combine(Environment.SystemDirectory, tool.Program);
                if (tool.Key == "capture" && !File.Exists(path))
                    path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                        "Microsoft", "WindowsApps", tool.Program);
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
                return Task.CompletedTask;
            });
            if (window == quickWindow && !quickNotice.IsOpen) window?.Close();
        }
        else if (tool.Key == "clipboardSync")
        {
            var window = quickWindow;
            await OpenEnabledClipboard();
            if (clipboard != null && window == quickWindow) window?.Close();
        }
        else if (tool.Key == "handoff") OpenQuickToolSettings(tool.Key);
        else if (tool.Key == "cameraCooperation") OpenQuickPage(tool.Key);
        else await Execute(() => RunQuickAction(tool.Key));
    }

    private void OpenQuickToolSettings(string key)
    {
        Reopen([], refreshHome: false);
        if (key == "share") OpenReceiverSettings();
        else if (key == "handoff") OpenTool(ConnectionNav, PageSection.Handoff);
        else if (key == "netCollab") OpenTool(ConnectionNav, PageSection.Hotspot);
        else OpenTool(FeaturesNav.MenuItems.OfType<NavigationViewItem>()
            .First(item => (string)item.Tag == key), PageSection.Settings);
    }

    private Grid QuickTileGrid(double columnSpacing, double rowSpacing = 0)
    {
        var grid = new Grid { ColumnSpacing = columnSpacing, RowSpacing = rowSpacing };
        // The native button template looks up the brush before its first hover.
        grid.Resources["ButtonBackgroundPointerOver"] = Root.Resources["QuickTileHoverFill"];
        grid.Resources["ButtonBorderBrushPointerOver"] = Root.Resources["QuickTileHoverBorder"];
        return grid;
    }

    private StackPanel QuickTools(Grid header)
    {
        const int minimum = 8;
        var saved = Registry.GetValue(Preferences, "QuickTools", null) as string[];
        var catalog = quickCatalog.ToDictionary(tool => tool.Key);
        var selected = saved != null && saved.Length >= minimum && saved.All(catalog.ContainsKey) &&
            saved.Distinct().Count() == saved.Length
            ? saved.Select(key => catalog[key]).ToList() : quickCatalog.Take(minimum).ToList();
        var panel = new StackPanel { Spacing = 8 };
        var edit = new Button
        {
            Content = new FontIcon { Glyph = "\uE70F", FontSize = 16 },
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Width = 32, Height = 32, Padding = new Thickness(0)
        };
        AutomationProperties.SetName(edit, "编辑");
        ToolTipService.SetToolTip(edit, "编辑快捷功能");
        edit.Click += (_, _) => BeginEdit();
        Grid.SetColumn(edit, 1);
        header.Children.Add(edit);
        panel.Children.Add(new TextBlock { Text = "快捷功能", Margin = new Thickness(6, 6, 0, 2),
            Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
        panel.Children.Add(Tiles(selected, false));
        RefreshQuickTiles();
        return panel;

        void BeginEdit()
        {
            if (quickServiceWait != null)
            {
                quickBody.Children.Remove(quickServiceWait);
                quickServiceWait = null;
            }
            quickTiles.Clear();
            quickHardware.Visibility = quickDevices.Visibility = Visibility.Collapsed;
            panel.Children.Clear();
            header.Children.Clear();
            var cancel = QuickLink("取消", "\uE711", () => OpenQuickPage("home"));
            cancel.HorizontalAlignment = HorizontalAlignment.Left;
            var save = QuickLink("完成", "\uE73E", async () =>
            {
                await Execute(() =>
                {
                    Registry.SetValue(Preferences, "QuickTools", selected.Select(tool => tool.Key).ToArray());
                    return Task.CompletedTask;
                });
                if (!quickNotice.IsOpen) OpenQuickPage("home");
            });
            Grid.SetColumn(save, 1);
            header.Children.Add(cancel);
            header.Children.Add(save);
            panel.Children.Add(new TextBlock { Text = "拖动排序，点击调整位置或移除。至少保留 8 项。",
                Style = (Style)Root.Resources["Detail"] });
            panel.Children.Add(Tiles(selected, true));
            if (selected.Count == quickCatalog.Length) return;
            panel.Children.Add(new TextBlock { Text = "点击添加", Style = (Style)Root.Resources["Section"] });
            panel.Children.Add(Tiles(quickCatalog.Except(selected), true));
        }

        void Move(QuickTool tool, int index)
        {
            selected.Remove(tool);
            selected.Insert(index, tool);
            BeginEdit();
        }

        Grid Tiles(IEnumerable<QuickTool> tools, bool editing)
        {
            var grid = QuickTileGrid(6, 6);
            for (int column = 0; column < 4; column++) grid.ColumnDefinitions.Add(new ColumnDefinition());
            foreach (var tool in tools)
            {
                int index = selected.IndexOf(tool);
                var button = QuickLink(tool.Label, Art.Icon(tool.Key, 25), () =>
                {
                    if (!editing) RunQuickTool(tool);
                    else if (index < 0)
                    {
                        selected.Add(tool);
                        BeginEdit();
                    }
                }, true);
                var menu = new MenuFlyout();
                void ActionItem(string title, Action action)
                {
                    var item = new MenuFlyoutItem { Text = title };
                    item.Click += (_, _) => action();
                    menu.Items.Add(item);
                }
                if (!editing && tool.Program == null)
                {
                    var indicator = new Border { Style = (Style)Root.Resources["QuickIndicator"] };
                    var content = (StackPanel)button.Content;
                    button.Content = null;
                    button.Content = new Grid { Children = { content, indicator } };
                    quickTiles[tool.Key] = (button, indicator);
                    if (tool.Key == "share")
                    {
                        ActionItem("粘贴文件或图片", () => PasteFileSelection(quickWindow));
                        ActionItem("接收与传输", () => OpenQuickPage("share"));
                    }
                    ActionItem("设置", () => OpenQuickToolSettings(tool.Key));
                    button.ContextFlyout = menu;
                }
                if (editing && index >= 0)
                {
                    if (index > 0) ActionItem("前移", () => Move(tool, index - 1));
                    if (index < selected.Count - 1) ActionItem("后移", () => Move(tool, index + 1));
                    if (selected.Count > minimum) ActionItem("移除", () => { selected.Remove(tool); BeginEdit(); });
                    button.Flyout = menu;
                    button.CanDrag = button.AllowDrop = true;
                    button.DragStarting += (_, args) =>
                    {
                        args.Data.RequestedOperation = DataPackageOperation.Move;
                        args.Data.Properties["HyperFluent.QuickTool"] = tool.Key;
                    };
                    button.DragOver += (_, args) =>
                    {
                        if (args.DataView.Properties.ContainsKey("HyperFluent.QuickTool"))
                            args.AcceptedOperation = DataPackageOperation.Move;
                    };
                    button.Drop += (_, args) =>
                    {
                        if (args.DataView.Properties.TryGetValue("HyperFluent.QuickTool", out var value) &&
                            value is string key && selected.Find(item => item.Key == key) is { } source && source != tool)
                            Move(source, index);
                    };
                }
                int position = grid.Children.Count;
                if (position % 4 == 0) grid.RowDefinitions.Add(new RowDefinition());
                Grid.SetRow(button, position / 4);
                Grid.SetColumn(button, position % 4);
                grid.Children.Add(button);
            }
            return grid;
        }
    }
}
