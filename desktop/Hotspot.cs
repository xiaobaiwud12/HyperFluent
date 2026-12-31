using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private readonly Dictionary<string, (Task Deadline, bool Connecting)> hotspotChanges = new(StringComparer.OrdinalIgnoreCase);
    private StackPanel? hotspotDevices;

    private void StopOpeningHotspots()
    {
        foreach (var id in hotspotChanges.Where(item => item.Value.Connecting).Select(item => item.Key).ToArray())
            hotspotChanges.Remove(id);
        foreach (var id in hotspots.Where(item => item.Value is 0 or 2 or 3 or 4).Select(item => item.Key).ToArray())
            hotspots.Remove(id);
    }

    private int HotspotCode(DeviceEntry device) => device.Aliases.Select(alias => hotspots.GetValueOrDefault(alias, -1))
        .FirstOrDefault(code => code != -1, -1);

    private (string Detail, string Label, string ShortLabel, string? Command) HotspotState(DeviceEntry device)
    {
        if (hotspotChanges.ContainsKey(device.Id)) return ("等待热点响应…", "", "", null);
        return HotspotCode(device) switch
        {
            -1 or 1 => ("", "连接手机网络", "连接", "netcollab.connect"),
            0 => ("正在自动连接热点", "断开手机网络", "断开", "netcollab.disconnect"),
            2 or 3 or 4 => ("热点连接中", "取消连接", "取消", "netcollab.disconnect"),
            5 => ("热点已连接", "断开手机网络", "断开", "netcollab.disconnect"),
            6 => ("热点连接失败", "连接手机网络", "连接", "netcollab.connect"),
            7 => ("正在断开热点", "", "", null),
            8 => ("热点断开失败", "断开手机网络", "断开", "netcollab.disconnect"),
            _ => ("热点状态未知", "", "", null)
        };
    }

    private static string HotspotName(DeviceEntry device) =>
        device.Find("name", "deviceName", "modelName", "deviceModelName", "model") ?? device.Id;

    private async Task ChangeHotspot(DeviceEntry device, string command, XamlRoot? owner = null)
    {
        bool connect = command == "netcollab.connect";
        if (connect)
        {
            var listener = manager.ListenerId;
            await RequireModuleStart("netCollab");
            if (ExitPending || manager.ListenerId != listener ||
                owner != null && (dismissInactiveQuick || quickWindow?.Content.XamlRoot != owner)) return;
        }
        var action = HotspotState(device);
        if (action.Command != command || lastCached ||
            !CurrentDevices().Any(item => item.Id == device.Id && item.Has("hotspot", 2)))
            throw new InvalidOperationException("设备或热点状态已变化，请重新选择。");

        string id = device.Id;
        object payload = connect ? new { devId = id, phoneAutoConn = 0 } : new { devId = id };
        if (manager.Listening) _ = WaitForHotspot(id, action.Label, connect);
        bool submitted = false;
        try
        {
            await manager.InvokeAsync(command, payload);
            submitted = true;
            if (!manager.Listening) Show($"已提交「{action.Label}」请求。");
        }
        catch (ManagerRuntime.DeviceNotFound)
        {
            await LoadDevices();
            throw;
        }
        finally
        {
            if (!submitted && hotspotChanges.Remove(id) && lastDevices.HasValue)
                DisplayDevices(lastDevices.Value, lastCached);
        }
    }

    private async Task WaitForHotspot(string id, string label, bool connect)
    {
        var deadline = Task.Delay(TimeSpan.FromSeconds(30));
        hotspotChanges[id] = (deadline, connect);
        DisplayDevices(lastDevices!.Value, lastCached);
        await deadline;
        if (hotspotChanges.GetValueOrDefault(id).Deadline != deadline) return;
        hotspotChanges.Remove(id);
        if (lastDevices.HasValue) DisplayDevices(lastDevices.Value, lastCached);
        Show($"「{label}」在 30 秒内未收到结果，请检查手机网络后刷新。", InfoBarSeverity.Warning);
    }

    private void DisplayHotspots(List<DeviceEntry> devices, StackPanel panel)
    {
        panel.Children.Clear();
        if (lastCached)
        {
            panel.Children.Add(new TextBlock { Text = "正在查找附近可共享热点的手机…", Style = (Style)Root.Resources["Detail"] });
            return;
        }
        foreach (var device in devices.Where(item => !item.Offline && item.Has("hotspot", 2)))
        {
            var state = HotspotState(device);
            string name = HotspotName(device);
            var actions = new StackPanel();
            if (state.Command is { } command)
            {
                var button = new Button { Content = state.ShortLabel };
                AutomationProperties.SetName(button, $"{state.Label} · {name}");
                button.Click += async (_, _) => await Execute(() => ChangeHotspot(device, command));
                actions.Children.Add(button);
            }
            panel.Children.Add(Row(name, state.Detail.Length == 0 ? "可连接" : state.Detail, actions, out _, device.Icon, 32));
        }
        if (panel.Children.Count == 0)
            panel.Children.Add(new TextBlock { Text = "暂无支持热点共享的在线手机。", Style = (Style)Root.Resources["Detail"] });
    }
}
