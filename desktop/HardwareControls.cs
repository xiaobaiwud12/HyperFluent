using HyperFluent.Hardware;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System.Text.Json;
using Microsoft.Windows.Storage.Pickers;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private IHardwarePlugin[] hardware = [];
    private readonly HardwarePluginCatalog pluginCatalog;
    private readonly StackPanel quickHardware = new() { Spacing = 8 };
    private readonly XiaomiModes xiaomiModes;
    private readonly XiaomiFnKInput fnKInput = new();
    private XiaomiFnKWatcher? fnKWatcher;
    private bool fnKRequested;
    private bool fnKDisabled;
    private bool ListenForFnK => XiaomiFnKInput.ShouldListen(quitting, Configuring, localView, manager.Ready,
        manager.UseOfficialHost, xiaomiModes.Identified);
    private bool HardwareVisible => !Configuring && (AppWindow.IsVisible && HardwareRows.Visibility == Visibility.Visible ||
        quickWindow != null && quickFiles == null && quickPage is "home" or "hardware");

    private void UpdateFnKWatcher()
    {
        bool listen = ListenForFnK;
        if (!listen)
        {
            fnKDisabled = false;
            if (!fnKRequested) return;
        }
        else if (fnKRequested || fnKDisabled) return;
        fnKRequested = listen;
        if (!listen)
        {
            StopFnKWatcher();
            return;
        }
        var queue = DispatcherQueue;
        try
        {
            fnKWatcher = new XiaomiFnKWatcher();
            fnKWatcher.Start((source, kind, timestamp) =>
                queue.TryEnqueue(() => _ = HandleFnKAsync(source, kind, timestamp)));
        }
        catch (Exception error) when (IsOperationError(error))
        {
            fnKDisabled = true;
            fnKRequested = false;
            StopFnKWatcher();
            lastFailure = ("Fn+K 监听", DiagnosticReport.Describe(error));
        }
    }

    private void StopFnKWatcher()
    {
        var previous = fnKWatcher;
        fnKWatcher = null;
        try { previous?.Dispose(); }
        catch (Exception error) when (IsOperationError(error))
        {
            lastFailure = ("停止 Fn+K 监听", DiagnosticReport.Describe(error));
        }
    }

    private async Task HandleFnKAsync(XiaomiFnKWatcher source, XiaomiFnKEventKind kind, long timestamp)
    {
        bool Current() => source == fnKWatcher && ListenForFnK;
        bool CanSwitch() => Current() && !Busy.IsActive && manager.ProcessStatus("XiaomiPCManager") == "未运行" &&
            manager.ProcessStatus("XiaomiPCManager2") == "未运行";
        if (!Current()) return;
        if (kind == XiaomiFnKEventKind.ModeChanged)
        {
            if (sharePower is { OnBattery: true, Preference: false } session)
            {
                session.InvalidateMode();
                if (!HardwareVisible && !fnKInput.Busy) ApplySharePower(session);
            }
            RequestHardwareRefresh();
            return;
        }
        try
        {
            if (await fnKInput.PressAsync(timestamp, xiaomiModes, CanSwitch) is not { } actual || !Current()) return;
            UpdateShareMode(actual);
            RequestHardwareRefresh();
        }
        catch (Exception error) when (IsOperationError(error))
        {
            if (!Current()) return;
            lastFailure = ("Fn+K 性能档位切换", DiagnosticReport.Describe(error));
            Show($"Fn+K 未能切换性能档位：{error.Message}", InfoBarSeverity.Warning);
        }
    }

    private async Task<List<(IHardwarePlugin Plugin, HardwareState? State, string? Error)>> ReadHardware(IHardwarePlugin? changed = null)
    {
        var states = new List<(IHardwarePlugin Plugin, HardwareState? State, string? Error)>();
        foreach (var plugin in hardware)
        {
            if ((Configuring || localView) && plugin is XiaomiModes) continue;
            if (!Configuring && !plugin.ShowInOverview && HardwareRows.Visibility != Visibility.Visible && quickPage == "home" && plugin != changed)
                continue;
            try
            {
                if (await plugin.ReadAsync() is { } state) states.Add((plugin, state, null));
            }
            catch (Exception error) when (error is InvalidOperationException or IOException or InvalidDataException
                or System.ComponentModel.Win32Exception or System.Management.ManagementException or UnauthorizedAccessException
                or Thrift.TException or OperationCanceledException or System.Text.Json.JsonException or KeyNotFoundException
                or FormatException or OverflowException or TimeoutException)
            {
                states.Add((plugin, null, error.Message));
            }
        }
        return states;
    }

    private async Task LoadHardware(IHardwarePlugin? changed = null, int? requested = null)
    {
        var states = await ReadHardware(changed);
        if (states.FirstOrDefault(item => item.Plugin is XiaomiModes).State is { } xiaomi)
            UpdateShareMode(xiaomi.Current);
        void Populate(StackPanel panel, bool overview)
        {
            panel.Children.Clear();
            if (!overview) panel.Children.Add(HardwarePluginManager());
            foreach (var (plugin, state, error) in states)
            {
                if (overview && (!plugin.ShowInOverview || state == null || state.Choices.Count is 0 or > 5)) continue;
                var card = new Grid { Style = (Style)Root.Resources["Panel"], Padding = overview ? new Thickness(9, 4, 9, 9) : new Thickness(12, 8, 12, 12) };
                var body = new StackPanel { Spacing = overview ? 3 : 6 };
                card.Children.Add(body);
                var title = plugin.Name + (state == null ? " · 不可用" : $"  ·  {state.Label}");
                if (overview) body.Children.Add(QuickLink(title, Art.Icon("hardware", 18), () => OpenQuickPage("hardware")));
                else
                {
                    body.Children.Add(new TextBlock { Text = title, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                    body.Children.Add(new TextBlock { Text = plugin.Provider, Style = (Style)Root.Resources["Detail"] });
                }
                if (state != null) body.Children.Add(HardwareSelector(plugin, state));
                else body.Children.Add(new TextBlock { Text = error, TextWrapping = TextWrapping.Wrap });
                panel.Children.Add(card);
            }
            if (panel == quickHardware)
                panel.Visibility = panel.Children.Count == 0 || overview && quickTiles.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        if (HardwareRows.Visibility == Visibility.Visible) Populate(HardwareRows, false);
        if (quickWindow != null && quickFiles == null && quickPage is "home" or "hardware") Populate(quickHardware, quickPage == "home");
        if (changed != null && states.FirstOrDefault(item => item.Plugin == changed).State?.Current != requested)
            Show($"{changed.Name}未切换到所选值，请检查供电和厂商服务。", InfoBarSeverity.Warning);
    }

    private StackPanel HardwarePluginManager()
    {
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = "机型插件", FontSize = 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(new TextBlock
        {
            Text = "可从 GitHub 下载插件 ZIP，或导入本地开发版本。启停和新插件会在下次启动 HyperFluent 后生效。",
            TextWrapping = TextWrapping.Wrap,
            Style = (Style)Root.Resources["Detail"]
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var import = new Button { Content = "导入插件" };
        import.Click += async (_, _) => await ImportHardwarePlugin();
        var folder = new Button { Content = "打开插件目录" };
        folder.Click += (_, _) => OpenHardwarePluginDirectory();
        actions.Children.Add(import);
        actions.Children.Add(folder);
        panel.Children.Add(actions);
        foreach (var record in pluginCatalog.Records)
        {
            var toggle = new ToggleSwitch { Header = $"{record.Manifest.Name} · {record.Manifest.Version}", IsOn = record.Enabled };
            toggle.Toggled += (_, _) =>
            {
                pluginCatalog.SetEnabled(record, toggle.IsOn);
                Show("插件状态将在下次启动时生效。", InfoBarSeverity.Informational);
            };
            var description = record.Error ?? record.Manifest.Description;
            panel.Children.Add(new StackPanel
            {
                Spacing = 2,
                Children = { toggle, new TextBlock { Text = description, TextWrapping = TextWrapping.Wrap, Style = (Style)Root.Resources["Detail"] } }
            });
        }
        return panel;
    }

    private async Task ImportHardwarePlugin()
    {
        var picker = new FileOpenPicker(AppWindow.Id) { FileTypeFilter = { ".zip", ".dll" } };
        var file = await picker.PickSingleFileAsync();
        if (file == null) return;
        try
        {
            pluginCatalog.Import(file.Path);
            Show("插件已导入。重启 HyperFluent 后会加载它。", InfoBarSeverity.Success);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
            or InvalidOperationException or JsonException or BadImageFormatException or ArgumentException or NotSupportedException)
        {
            Show($"插件导入失败：{error.Message}", InfoBarSeverity.Error);
        }
    }

    private static void OpenHardwarePluginDirectory()
    {
        Directory.CreateDirectory(HardwarePluginCatalog.UserDirectory);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = HardwarePluginCatalog.UserDirectory,
            UseShellExecute = true
        });
    }

    private async Task<bool> ConfirmPowerSave(XamlRoot owner)
    {
        int seconds = 9;
        var dialog = new ContentDialog
        {
            XamlRoot = owner, RequestedTheme = Root.RequestedTheme, Title = "是否确认开启省电模式",
            Content = "开启后仅支持连接同一 WLAN 网络下的设备，其他网络的设备将无法被发现和连接。",
            PrimaryButtonText = "确认开启", CloseButtonText = $"取消（{seconds}s）", DefaultButton = ContentDialogButton.Close
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
        {
            if (--seconds == 0) dialog.Hide();
            else dialog.CloseButtonText = $"取消（{seconds}s）";
        };
        dialog.Opened += (_, _) => timer.Start();
        dialog.Closed += (_, _) => timer.Stop();
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private Grid HardwareSelector(IHardwarePlugin plugin, HardwareState state)
    {
        var grid = new Grid { ColumnSpacing = 6 };
        async void Apply(int value) => await Execute(async () =>
        {
            if (plugin is XiaomiModes xiaomi)
            {
                if (fnKInput.Busy) throw new InvalidOperationException("Fn+K 正在切换性能档位，请等待切换完成。");
                if (value == state.Current) return;
                if (await xiaomi.NeedsPowerSaveConfirmationAsync(value) && !await ConfirmPowerSave(grid.XamlRoot)) return;
            }
            try
            {
                await plugin.SetAsync(value);
            }
            finally
            {
                await LoadHardware(plugin, value);
            }
        });
        if (state.Choices.Count > 5)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var slider = new Slider { Maximum = state.Choices.Count - 1, StepFrequency = 1, IsThumbToolTipEnabled = false,
                Value = state.Choices.ToList().FindIndex(option => option.Value == state.Current) };
            AutomationProperties.SetName(slider, plugin.Name);
            var save = new Button { Content = $"应用 {state.Label}", IsEnabled = false, MinWidth = 96 };
            slider.ValueChanged += (_, args) =>
            {
                var choice = state.Choices[(int)args.NewValue];
                save.Content = $"应用 {choice.Label}";
                save.IsEnabled = choice.Value != state.Current;
            };
            save.Click += (_, _) => Apply(state.Choices[(int)slider.Value].Value);
            Grid.SetColumn(save, 1);
            grid.Children.Add(slider);
            grid.Children.Add(save);
        }
        else foreach (var choice in state.Choices)
        {
            var button = new Button { Content = choice.Label, HorizontalAlignment = HorizontalAlignment.Stretch };
            if (choice.Value == state.Current)
                button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            button.Click += (_, _) => Apply(choice.Value);
            Grid.SetColumn(button, grid.ColumnDefinitions.Count);
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.Children.Add(button);
        }
        return grid;
    }
}
