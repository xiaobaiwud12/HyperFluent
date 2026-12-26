using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private JsonElement computerProcessor;
    private JsonElement computerGraphics;
    private bool computerDetailsConfirmed;

    private void ViewComputer(object sender, RoutedEventArgs args) => OpenSection(ComputerNav, PageSection.Top);

    private bool CanReadComputerDetails => computerDetailsConfirmed && !ExitPending &&
        ComputerPage.Visibility == Visibility.Visible && ComputerDetails.IsExpanded;

    private void CollapseComputerDetails(Expander sender, ExpanderCollapsedEventArgs args) =>
        ComputerDetailsToggle.IsOn = false;

    private async void ToggleComputerDetails(object sender, RoutedEventArgs args)
    {
        if (!ComputerDetailsToggle.IsOn)
        {
            computerDetailsConfirmed = false;
            ComputerFields.Children.Clear();
            return;
        }

        await Execute(async () =>
        {
            if (!await Confirm("读取详细硬件参数？",
                "部分设备在通过小米电脑管家查询硬件参数时出现过蓝屏，可能丢失未保存的数据。如果这台电脑曾因此蓝屏，请保持关闭。\n\n" +
                "确认后将立即查询。展开期间刷新会重新查询，收起或离开此页后自动关闭。",
                "开启并读取", Root.XamlRoot)) return;
            if (ExitPending || !ComputerDetailsToggle.IsOn || !ComputerDetails.IsExpanded) return;
            computerDetailsConfirmed = true;
            await LoadComputerDetails();
        });
        if (!ExitPending && !computerDetailsConfirmed) ComputerDetailsToggle.IsOn = false;
    }

    private async void ExpandComputerShortcuts(Expander sender, ExpanderExpandingEventArgs args) =>
        await Execute(LoadShortcutGuide);

    private async Task LoadShortcutGuide()
    {
        ShortcutGuide.Children.Clear();
        var modules = await ReadModuleChoices();
        foreach (var (key, title) in new[] { ("clipboardSync", "跨设备剪贴板"), ("smartDesktop", "妙享桌面") })
        {
            if (modules.Any(module => module.Key == key && module.Enabled))
                await AddShortcuts(ShortcutGuide, key == "clipboardSync", title);
            else
            {
                var manage = new Button { Content = "管理模块" };
                manage.Click += ManageFeatures;
                ShortcutGuide.Children.Add(Row(title, "当前未启用此模块。", manage));
            }
        }
    }

    private static string Capacity(long bytes) => bytes >= 1L << 40
        ? $"{bytes / (double)(1L << 40):0.##} TB" : $"{bytes / (double)(1L << 30):0.##} GB";

    private async Task LoadComputer()
    {
        ComputerSummary.Children.Clear();
        ComputerFields.Children.Clear();
        ShortcutGuide.Children.Clear();
        ComputerDetails.IsEnabled = false;
        var basic = (await manager.BusinessReplyAsync("get_pc_basic_info", new { }, 15)).GetProperty("data");
        if (ComputerPage.Visibility != Visibility.Visible) return;
        _ = LoadRunningProfile();
        string model = basic.GetProperty("sku_name").GetString()!;
        string custom = basic.GetProperty("custom_name").GetString()!;
        string name = profile?.LoggedIn != true ? model : custom.Length != 0 ? custom :
            profile.Name != null ? $"{profile.Name}的{model}" : model;
        FrameworkElement action = new TextBlock();
        string serial = basic.GetProperty("sn").GetString()!;
        if (serial.Length > 0)
        {
            var copy = new Button { Content = "复制序列号" };
            copy.Click += async (_, _) => await Execute(() =>
            {
                var data = new DataPackage();
                data.SetText(serial);
                if (!Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }))
                    throw new InvalidOperationException("无法写入剪贴板，请稍后重试。");
                Show("序列号已复制。", InfoBarSeverity.Success);
                return Task.CompletedTask;
            });
            action = copy;
        }
        ComputerSummary.Children.Add(Row(name, $"{basic.GetProperty("os")}  ·  {basic.GetProperty("os_internal_version")}", action, out _, "laptop"));
        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        void Card(string icon, string label, string value)
        {
            var card = Row(label, value, new TextBlock(), out var detail, icon);
            detail.IsTextSelectionEnabled = true;
            grid.Children.Add(card);
        }
        var processor = await manager.BusinessAsync("get_cpu_basic_info", new { });
        if (ComputerPage.Visibility != Visibility.Visible) return;
        Card("processor", "处理器", $"{processor.GetProperty("cpu_name")} · {processor.GetProperty("core_count")} 核 {processor.GetProperty("thread_count")} 线程");
        var graphics = await manager.BusinessAsync("get_gpu_basic_info", new { });
        if (ComputerPage.Visibility != Visibility.Visible) return;
        var names = graphics.EnumerateArray().OrderByDescending(item => item.GetProperty("gpu_type").GetInt32())
            .Select(item => item.GetProperty("gpu_name").GetString()).ToArray();
        if (names.Length > 0) Card("graphics", "显卡", string.Join("、", names));
        Card("memory", "内存", Capacity(basic.GetProperty("memory_size").GetInt64()));
        Card("storage", "硬盘总容量", Capacity(basic.GetProperty("harddisk_total_size").GetInt64()));
        if (ConsentGiven)
        {
            var batteries = await manager.BusinessAsync("get_battery_info", new { });
            foreach (var battery in batteries.EnumerateArray())
                Card("powerSaver", "电池", $"满充 {battery.GetProperty("full_charged_capacity").GetDouble() / 1000:0.##} Wh · 已循环 {battery.GetProperty("cycle_count")} 次");
        }
        var display = Row("内置显示器", "正在读取屏幕参数…", new TextBlock(), out var displayText, "display");
        displayText.IsTextSelectionEnabled = true;
        grid.Children.Add(display);
        grid.SizeChanged += (_, args) => ArrangeCards(grid, args.NewSize.Width >= 620 ? 2 : 1);
        ComputerSummary.Children.Add(grid);
        computerProcessor = processor;
        computerGraphics = graphics;
        ComputerDetails.IsEnabled = true;
        _ = LoadPanelInfo(display, displayText);
        if (CanReadComputerDetails) await LoadComputerDetails();
        if (ComputerShortcuts.IsExpanded) await LoadShortcutGuide();
    }

    private async Task LoadPanelInfo(Grid card, TextBlock detail)
    {
        try
        {
            var reply = await manager.BusinessReplyAsync("get_screen_info", new { }, 30);
            if (quitting) return;
            var panel = reply.GetProperty("data").EnumerateArray().FirstOrDefault(item => item.GetProperty("internal").GetBoolean());
            if (panel.ValueKind == JsonValueKind.Undefined) card.Visibility = Visibility.Collapsed;
            else detail.Text = $"{panel.GetProperty("screen_size_inch")} 英寸 · {panel.GetProperty("width")} × {panel.GetProperty("height")}";
        }
        catch (Exception error) when (IsOperationError(error))
        {
            if (!quitting) detail.Text = error is OperationCanceledException ? "屏幕参数读取超时，请刷新重试。" : error.Message;
        }
    }

    private async Task LoadComputerDetails()
    {
        if (!CanReadComputerDetails) return;
        ComputerFields.Children.Clear();
        void Field(string title, string value)
        {
            var row = Row(title, value, new TextBlock(), out var detail);
            detail.IsTextSelectionEnabled = true;
            ComputerFields.Children.Add(row);
        }
        var system = await manager.BusinessAsync("get_operating_system_info", new { });
        if (!CanReadComputerDetails) return;
        Field("操作系统", $"{system.GetProperty("os")} · {system.GetProperty("os_architecture")} · {system.GetProperty("os_version")} · {system.GetProperty("os_internal_version")} · {(system.GetProperty("activated_state").GetBoolean() ? "已激活" : "未激活")}");
        Field("处理器", $"基准频率 {computerProcessor.GetProperty("base_clock_speed").GetDouble() / 1000:0.##} GHz · 三级缓存 {computerProcessor.GetProperty("l3_cache_size").GetDouble() / 1024:0.##} MB");
        foreach (var gpu in computerGraphics.EnumerateArray().OrderByDescending(item => item.GetProperty("gpu_type").GetInt32()))
        {
            string kind = gpu.GetProperty("gpu_type").GetInt32() == 1 ? "独立显卡" : "集成显卡";
            long memoryMb = gpu.GetProperty("memory_capacity_mb").GetInt64();
            Field(kind, $"{gpu.GetProperty("gpu_name")} · {gpu.GetProperty("manufacturer")}" + (memoryMb > 0 ? $" · {memoryMb} MB" : ""));
        }
        var board = await manager.BusinessAsync("get_baseboard_info", new { });
        if (!CanReadComputerDetails) return;
        Field("主板", $"{board.GetProperty("baseboard_product")} · BIOS {board.GetProperty("sm_bios_bios_version")} · {board.GetProperty("release_date")}");
        var memory = await manager.BusinessAsync("get_physical_memory_info", new { });
        if (!CanReadComputerDetails) return;
        foreach (var group in memory.EnumerateArray().GroupBy(item => $"{item.GetProperty("memory_type")} · {Capacity(item.GetProperty("memory_capacity").GetInt64())} · {item.GetProperty("memory_speed")} MT/s"))
            Field("内存", $"{group.Key} × {group.Count()}");
        var disks = await manager.BusinessAsync("get_disk_info_sc", new { });
        if (!CanReadComputerDetails) return;
        foreach (var disk in disks.EnumerateArray())
            Field("硬盘", $"{disk.GetProperty("model")} · {disk.GetProperty("media_type")} · {disk.GetProperty("interface_type")} · {Capacity(disk.GetProperty("capacity").GetInt64())}");
        foreach (var (method, title) in new[] { ("get_network_adapter", "网卡"), ("get_sound_device_info", "音频设备") })
        {
            var devices = await manager.BusinessAsync(method, new { });
            if (!CanReadComputerDetails) return;
            foreach (var device in devices.EnumerateArray())
                Field(title, $"{device.GetProperty("model")} · {device.GetProperty("manufacturer")}");
        }
    }
}
