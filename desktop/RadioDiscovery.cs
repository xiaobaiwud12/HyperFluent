using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Text.Json;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private bool? bluetoothOn, wifiOn;
    internal Task<string> ReadHardwareDiagnosticsAsync()
    {
        string version = ManagerRuntime.Version;
        bool? wifi = wifiOn, bluetooth = bluetoothOn;
        return Task.Run(() => XiaomiHardwareDiagnostics.Read(version, wifi, bluetooth));
    }

    private string? radioIssue;
    private int radioRevision;
    private bool radioChanged;
    private readonly DispatcherTimer deviceSearch = new() { Interval = TimeSpan.FromMinutes(1) };
    private bool emptyDeviceList, searchElapsed;
    private bool RadiosReady => bluetoothOn == true && wifiOn == true;
    private bool RadioOff => bluetoothOn == false || wifiOn == false;
    private string RadioHint => (bluetoothOn, wifiOn) switch
    {
        (false, false) => "蓝牙和 Wi-Fi 未开启",
        (false, _) => "蓝牙未开启",
        (_, false) => "Wi-Fi 未开启",
        _ => radioIssue ?? "正在检查蓝牙和 Wi-Fi…"
    };

    private void ResetRadios()
    {
        radioRevision++;
        radioIssue = null;
        bluetoothOn = wifiOn = null;
        radioChanged = false;
        UpdateDeviceSearch(false);
    }

    private static bool? RadioValue(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number when value.TryGetInt32(out int number) => number != 0,
        _ => null
    };

    private async Task ReadRadios()
    {
        int revision = radioRevision;
        async Task<bool> Read(int type)
        {
            var result = manager.Listening
                ? await manager.InvokeSessionAsync("hwRadio.getState", new { type }, () => !quitting)
                : await manager.InvokeAsync("hwRadio.getState", new { type });
            return RadioValue(result.GetProperty("state")) ?? throw new InvalidDataException("无线模块状态无效。");
        }
        try
        {
            var states = await Task.WhenAll(Read(1), Read(0));
            if (revision != radioRevision || quitting) return;
            radioIssue = null;
            (wifiOn, bluetoothOn) = (states[0], states[1]);
        }
        catch (Exception error) when (IsOperationError(error))
        {
            if (revision != radioRevision || quitting) return;
            bluetoothOn = wifiOn = null;
            radioIssue = error is OperationCanceledException ? "检查蓝牙和 Wi-Fi 超时。" : $"无线状态读取失败：{error.Message}";
        }
        if (emptyDeviceList && lastDevices is { } devices) DisplayDevices(devices, lastCached);
    }

    private void ReceiveRadioEvent(string method, JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.Object && EventFlag(data, "subscribed")) return;
        string? type = data.ValueKind == JsonValueKind.Object ? new DeviceEntry(data).Find("type") : null;
        if (method == "smartshare.hwRadio.event.repairFailed")
        {
            string name = type switch { "0" => "蓝牙", "1" => "Wi-Fi", _ => "蓝牙或 Wi-Fi" };
            Show($"未能开启{name}，请检查系统设置。", InfoBarSeverity.Warning);
            radioRevision++;
            bluetoothOn = wifiOn = null;
        }
        else
        {
            bool combined = method == "smartshare.midrop.event.hwRadioStateChanged";
            if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(combined ? "on" : "state", out var value)
                || RadioValue(value) is not bool enabled) return;
            bool wasReady = RadiosReady;
            if (combined) bluetoothOn = wifiOn = enabled ? true : null;
            else if (type == "0") bluetoothOn = enabled;
            else if (type == "1") wifiOn = enabled;
            else return;
            radioRevision++;
            radioIssue = null;
            if (bluetoothOn == false) StopOpeningHotspots();
            if (!RadiosReady)
            {
                DeviceList.Children.Clear();
                quickTargets.Children.Clear();
                if (Share.Visibility == Visibility.Visible && Receiver.IsEnabled) DeviceHint.Text = RadioHint;
                if (quickFiles != null) quickHint.Text = RadioHint;
            }
            if (lastDevices is { } devices)
            {
                if (RadiosReady && !wasReady) RequestDeviceCatalog();
                else if (emptyDeviceList || bluetoothOn == false) DisplayDevices(devices, lastCached);
            }
        }
        radioChanged = refreshTargets = true;
        if (!changes.IsEnabled) changes.Start();
    }

    private Button RadioAction()
    {
        bool repair = RadioOff;
        var enable = new Button { Content = repair ? "立即开启" : "重新检查" };
        if (repair) ToolTipService.SetToolTip(enable, "使用小米互联开启蓝牙和 Wi-Fi");
        enable.Click += async (_, _) =>
        {
            if (enable.IsLoaded && !RadiosReady) await Execute(() => RepairRadios(repair));
        };
        return enable;
    }

    private async Task RepairRadios(bool repair)
    {
        bool listening = manager.Listening;
        bool Current() => !quitting && (!listening || manager.Listening);
        await ReadRadios();
        if (repair && RadioOff && Current())
        {
            try
            {
                if (listening) await manager.InvokeSessionAsync("hwRadio.repair", new { }, Current);
                else await manager.InvokeAsync("hwRadio.repair", new { });
            }
            catch (Exception error) when (IsOperationError(error))
            {
                if (!Current()) return;
                Show(error is OperationCanceledException ? "开启无线模块超时，正在重新检查。" : $"开启无线模块失败：{error.Message}", InfoBarSeverity.Warning);
            }
            if (!Current()) return;
            await ReadRadios();
        }
        if (!Current()) return;
        if (quickFiles != null || Share.Visibility == Visibility.Visible) await LoadTargets(readRadios: false);
        if (RadiosReady && emptyDeviceList && manager.Listening) RequestDeviceCatalog();
    }

    private void UpdateDeviceSearch(bool empty)
    {
        emptyDeviceList = empty;
        if (!empty || !RadiosReady)
        {
            deviceSearch.Stop();
            searchElapsed = false;
        }
        else if (!deviceSearch.IsEnabled && !searchElapsed) deviceSearch.Start();
    }

    private void DeviceSearchElapsed(object? sender, object args)
    {
        deviceSearch.Stop();
        if (!emptyDeviceList || !RadiosReady || lastDevices is not { } devices) return;
        searchElapsed = true;
        DisplayDevices(devices, lastCached);
    }

    private Grid DeviceSearchCard()
    {
        var card = new Grid { Style = (Style)Root.Resources["Panel"], ColumnSpacing = 12 };
        card.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        card.ColumnDefinitions.Add(new ColumnDefinition());
        var icon = Art.Icon(RadioOff ? "connection" : radioIssue != null ? "warning" : "shareSearch", 32);
        icon.VerticalAlignment = VerticalAlignment.Top;
        card.Children.Add(icon);
        var body = new StackPanel { Spacing = 6 };
        Grid.SetColumn(body, 1);
        card.Children.Add(body);
        string title = !RadiosReady ? RadioHint : searchElapsed ? "暂无设备" : "设备查找中";
        body.Children.Add(new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
        if (RadioOff)
        {
            body.Children.Add(new TextBlock { Text = "开启后可发现附近设备，解锁设备控制与协同功能。", Style = (Style)Root.Resources["Detail"] });
            body.Children.Add(RadioAction());
        }
        else if (radioIssue != null) body.Children.Add(RadioAction());
        else if (RadiosReady)
        {
            body.Children.Add(new TextBlock { Text = searchElapsed ? "附近暂无可使用设备。" : "正在搜索支持的相关设备。", Style = (Style)Root.Resources["Detail"] });
            var help = new HyperlinkButton { Content = searchElapsed ? "查看帮助" : "找不到设备？",
                NavigateUri = new Uri("https://pc.mi.com/pc-manager-help") };
            body.Children.Add(help);
        }
        return card;
    }
}
