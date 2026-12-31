using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private readonly CollaborationState collaboration = new();
    private Dictionary<string, string> screens => collaboration.Screens;
    private string? readingDesktop;
    private string? castReadListener;
    private readonly Dictionary<string, Task> cancelledDesktopOpens = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, DeviceOperation> pendingActions => collaboration.Pending;
    private readonly Dictionary<string, int> hotspots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> batteries = new(StringComparer.OrdinalIgnoreCase);
    private JsonElement? lastDevices;
    private JsonElement? lastLiveDevices;
    private JsonElement? pinnedDevices;
    private bool lastCached;
    private bool? signedIn;
    private bool AccountServiceUnavailable => manager.ManagedRuntime &&
        manager.Services["MiService"] is "stopped" or "missing";

    private async Task WatchDeviceAction(string id, string label, string command, int? castMode = null)
    {
        if (command == "desktop.open") cancelledDesktopOpens.Remove(id);
        if (command == "desktop.close" && pendingActions.TryGetValue(id, out var original) && original.Command == "desktop.open")
            cancelledDesktopOpens[id] = original.Deadline;
        var deadline = Task.Delay(TimeSpan.FromSeconds(30));
        pendingActions[id] = new(label, command, deadline, castMode);
        if (command.StartsWith("padshare.coop.", StringComparison.Ordinal)) collaboration.InvalidateCast(id);
        if (lastDevices.HasValue) DisplayDevices(lastDevices.Value, lastCached);
        await deadline;
        if (cancelledDesktopOpens.GetValueOrDefault(id) == deadline) cancelledDesktopOpens.Remove(id);
        if (verification?.Device == id || !collaboration.Finish(id, deadline)) return;
        if (command.StartsWith("padshare.coop.", StringComparison.Ordinal)) ReconcilePadMode(id);
        if (lastDevices.HasValue) DisplayDevices(lastDevices.Value, lastCached);
        Show($"「{label}」在 30 秒内未收到结果，请检查设备和网络连接后刷新。", InfoBarSeverity.Warning);
    }

    private async Task CloseLateDesktop(string id)
    {
        _ = WatchDeviceAction(id, "关闭妙享桌面", "desktop.close");
        var deadline = pendingActions[id].Deadline;
        bool Current() => pendingActions.TryGetValue(id, out var action) && action.Deadline == deadline;
        try
        {
            bool open = await manager.CloseDesktopIfOpenAsync(id, Current);
            if (open || !Current()) return;
            screens.Remove(id);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Thrift.TException
            or UnauthorizedAccessException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidDataException)
        {
            if (!Current()) return;
            Show($"取消后手机仍报告已连接，请手动关闭妙享桌面。{error.Message}", InfoBarSeverity.Warning);
        }
        pendingActions.Remove(id);
        if (lastDevices.HasValue) DisplayDevices(lastDevices.Value, lastCached);
    }

    private async Task ReadDesktopState(string id)
    {
        if (pendingActions.ContainsKey(id)) return;
        readingDesktop = id;
        try
        {
            var result = await manager.InvokeAsync("desktop.isDeviceScreenShare", new { deviceId = id });
            if (readingDesktop != id) return;
            if (result.GetProperty("opened").GetBoolean()) screens[id] = "妙享桌面";
            else screens.Remove(id);
        }
        catch (ManagerRuntime.SettingUnavailable error)
        {
            Show($"无法查询妙享桌面状态。{error.Message}", InfoBarSeverity.Warning);
        }
        finally
        {
            readingDesktop = null;
        }
    }

    private static string PadFailure(bool mouse, string? code) => code switch
    {
        "0" when mouse => "请确认平板已开机并连接网络",
        "1" => mouse ? "平板已连接到其他设备" : "已连接其他显示设备，请断开后重试",
        "2" => mouse ? "其他设备已接入键鼠共享，当前连接已断开" : "检测到其他显示设备接入，请断开后重试",
        "3" => mouse ? "请在显卡设置中关闭硬件加速" : "请在 NVIDIA 控制面板的「管理 3D 设置」中将首选图形处理器改为自动选择或集成图形",
        "4" => "请先在「组件 → 平板键鼠共享驱动」检查小米虚拟总线",
        "5" => mouse ? "当前设备不支持竖屏模式" : "电脑纵向显示时暂不支持与平板互联",
        "6" => mouse ? "文件拖拽失败，请重试" : "无法连接到平板，请确认电脑和平板的蓝牙和 WLAN 是否正常开启并在连接范围内",
        "7" => mouse ? "请确认两端已开启蓝牙和 WLAN" : "对方正忙，请稍后再试",
        "8" when mouse => "连接超时，请检查网络后重试",
        "9" when mouse => "本机驱动注册失败，请重启电脑后重试",
        "10" when mouse => "平板驱动注册失败，请重启平板后重试",
        "11" => mouse ? "连接异常断开，请重新连接" : "连接已断开，请检查两端的蓝牙、Wi-Fi 和连接距离",
        "12" => "请在设备管理器中检查 Intel 显卡驱动是否已启用",
        "13" => "请在设备管理器中检查 AMD 显卡驱动是否已启用",
        "14" => "暂不支持拖拽传输文件夹",
        "15" => mouse ? "请更新平板系统后重试" : "请将平板系统升级至 MIUI 14 或更高版本后重试",
        "16" => mouse ? "请确认两端在同一局域网" : "网络不稳定，请检查网络或断开后重试",
        "17" => mouse ? "没有可传输的文件" : "无法获取该文件",
        "18" => mouse ? "文件传输错误，请重试" : "文件已变更，请检查是否被重命名或删除后重新传输",
        "19" when mouse => "请先断开远程控制",
        _ => "原厂服务未能完成操作"
    };

    private void UpdatePad(string method, JsonElement data)
    {
        var update = collaboration.ApplyPadEvent(method, data, CurrentDevices());
        if (update == null) return;
        string id = update.Key;
        switch (update.Event)
        {
            case "share.startShareMode":
                _ = WatchDeviceAction(id, "与平板共享键鼠", "padshare.share.start");
                return;
            case "coop.startDrop":
                _ = WatchDeviceAction(id, update.Mode == 0 ? "镜像屏幕到平板" : "扩展屏幕到平板", "padshare.coop.dropToPad", update.Mode);
                return;
            case "share.shareModeOn":
                quickTargetsByTool["padShare"] = id;
                break;
            case "share.exceptionToast":
            case "coop.exceptionToast":
                bool mouse = update.Mouse;
                string? reason = update.Reason;
                string title = update.FileError ? "文件传输失败" : mouse ? "键鼠共享" : "平板投屏";
                string detail = PadFailure(mouse, reason) + (reason == null ? "" : $"（{reason}）");
                if (!mouse && reason == "6" && update.Mode == 1)
                    detail += "。" + ExtendHint;
                var key = (id, mouse);
                var failure = ShowToast(padFailures.GetValueOrDefault(key), "warning", title, detail, 5, null);
                padFailures[key] = failure;
                failure.Dismissed = () => padFailures.Remove(key);
                if (update.FileError) return;
                break;
        }
        if (lastDevices.HasValue) DisplayDevices(lastDevices.Value, lastCached);
    }

    private void UpdateCollaboration(string method, JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || EventFlag(data, "subscribed")) return;
        const string edge = "smartshare.padshare.event.mouseTrigger.";
        if (method.StartsWith(edge, StringComparison.Ordinal))
        {
            ReceiveEdgeEvent(method[edge.Length..], data);
            return;
        }
        if (method.StartsWith(CollaborationState.PadPrefix, StringComparison.Ordinal))
        {
            UpdatePad(method, data);
            return;
        }
        var source = new DeviceEntry(data);
        string? id = source.Find("deviceId", "devId", "idhash", "idHash");
        if (id == null) return;
        if ((method == "smartshare.desktop.event.deviceScreenShareOpened"
            || method.StartsWith("smartshare.deviceRing.event.", StringComparison.Ordinal)
            || method == "smartshare.netcollab.event.status")
            && lastDevices is { } devices)
        {
            var device = devices.EnumerateArray().Select(item => new DeviceEntry(item))
                .FirstOrDefault(item => item.Aliases.Contains(id, StringComparer.OrdinalIgnoreCase));
            if (device != null) id = device.Id;
        }
        switch (method)
        {
            case "smartshare.deviceRing.event.updateDeviceRingStatus":
                switch (source.Find("status"))
                {
                    case "1": rings.Remove(id); break;
                    case "2": BeginRing(id, RingState.Starting); break;
                    case "3":
                        if (rings.TryGetValue(id, out var current) && current.State == RingState.Stopping) return;
                        rings[id] = (RingState.Active, null);
                        break;
                    case "4": BeginRing(id, RingState.Stopping); break;
                    default: return;
                }
                break;
            case "smartshare.deviceRing.event.deviceRingError":
                RingFailed(id, source.Find("error", "status"));
                break;
            case "smartshare.deviceInfo.event.phoneBatteryLevelResult":
                if (!data.TryGetProperty("batteryLevel", out var level) || !int.TryParse(level.ToString(), out int percent)
                    || percent is < 0 or > 100) return;
                batteries[source.BatteryId] = percent;
                break;
            case "smartshare.netcollab.event.status":
                if (!data.TryGetProperty("status", out var status) || !int.TryParse(status.ToString(), out int code)) return;
                hotspots[id] = code;
                hotspotChanges.Remove(id);
                if (code == 5) quickTargetsByTool["netCollab"] = id;
                break;
            case "smartshare.desktop.event.deviceScreenShareOpened":
                if (!data.TryGetProperty("state", out var state) || state.ToString() is not ("0" or "1" or "2")) return;
                if (string.Equals(readingDesktop, id, StringComparison.OrdinalIgnoreCase)) readingDesktop = null;
                pendingActions.TryGetValue(id, out var request);
                switch (state.ToString())
                {
                    case "0":
                        screens.Remove(id);
                        if (request.Command == "desktop.open")
                            Show("妙享桌面连接失败，请检查手机上的授权和网络连接。", InfoBarSeverity.Warning);
                        break;
                    case "1":
                        screens[id] = "妙享桌面";
                        if (request.Command == "desktop.close") return;
                        if (request.Command == null && cancelledDesktopOpens.Remove(id, out var cancelled) && !cancelled.IsCompleted)
                        {
                            _ = CloseLateDesktop(id);
                            return;
                        }
                        quickTargetsByTool["smartDesktop"] = id;
                        break;
                    case "2":
                        if (request.Command == null && !screens.ContainsKey(id))
                            _ = WatchDeviceAction(id, "打开妙享桌面", "desktop.open");
                        return;
                }
                if (request.Command is "desktop.open" or "desktop.close") pendingActions.Remove(id);
                break;
            default: return;
        }
        if (lastDevices.HasValue) DisplayDevices(lastDevices.Value, lastCached);
    }

    private void RefreshDevices(object sender, RoutedEventArgs args) => Nav.SelectedItem = DevicesNav;

    private void ApplyAccountDevices(JsonElement? snapshot)
    {
        if (pinnedDevices is { } previous && (snapshot == null || DeviceEntry.AccountId(previous) != DeviceEntry.AccountId(snapshot.Value)))
            quickTargetsByTool.Clear();
        pinnedDevices = snapshot;
        signedIn = snapshot is { } pins && !string.IsNullOrEmpty(DeviceEntry.AccountId(pins));
        if (selectedEarphone != null) RenderEarphoneSettings();
        if (signedIn == false) SetLoginHealth(null);
    }

    private async Task ReadAccountDevices()
    {
        try
        {
            var snapshot = await manager.InvokeAsync("devicepin.getPinnedDevices", new { });
            ThrowIfExiting();
            ApplyAccountDevices(snapshot);
        }
        catch (ManagerRuntime.AccountNotReady)
        {
            ThrowIfExiting();
            if (manager.ManagedRuntime) await manager.RefreshServicesAsync();
            ThrowIfExiting();
            if (AccountServiceUnavailable)
            {
                signedIn = null;
                pinnedDevices = null;
            }
            else ApplyAccountDevices(null);
        }
        catch (ManagerRuntime.SettingUnavailable error)
        {
            ThrowIfExiting();
            signedIn = null;
            pinnedDevices = null;
            Show($"无法读取常用设备 · {error.Message}", InfoBarSeverity.Warning);
        }
    }

    private async Task LoadDevices()
    {
        DeviceCards.Children.Clear();
        DevicesHint.Text = "正在请求设备列表…";
        var data = await manager.InvokeAsync("deviceCenter.getDeviceList", new { });
        var devices = data.GetProperty("devices");
        DisplayDevices(devices, data.GetProperty("devicesAreCached").GetBoolean());
        foreach (var device in devices.EnumerateArray().Select(item => new DeviceEntry(item)))
            if (device.Find("deviceType") == "1" && device.Has("mirror", 3))
                await ReadDesktopState(device.Id);
        await ReadAccountDevices();
        if (lastDevices is { } available) DisplayDevices(available, lastCached);
        if (emptyDeviceList) await ReadRadios();
        await RequestBatteries();
    }

    private async Task RequestBatteries()
    {
        if (!manager.Listening || lastDevices is not { } devices) return;
        if (Devices.Visibility != Visibility.Visible && quickWindow == null &&
            !(AppWindow.IsVisible && Home.Visibility == Visibility.Visible)) return;
        foreach (var device in devices.EnumerateArray().Select(item => new DeviceEntry(item)))
            if (device.Has("batteryLevel"))
                await manager.InvokeAsync("deviceInfo.getDeviceBatteryLevel", new { deviceId = device.BatteryId });
    }

    private void RequestDeviceCatalog()
    {
        refreshDeviceCatalog = true;
        if (!changes.IsEnabled) changes.Start();
    }

    private void DisplayDevices(JsonElement devices, bool cached)
    {
        string? listener = manager.Listening ? manager.ListenerId : null;
        if (listener == null) castReadListener = null;
        bool reconcileCast = !cached && listener != null &&
            (lastLiveDevices is not { } live || !devices.Equals(live) ||
             !string.Equals(listener, castReadListener, StringComparison.Ordinal));
        if (!cached && manager.Listening && !devices.Equals(lastDevices))
            foreach (var item in devices.EnumerateArray()) ReadEarphoneSnapshot(item);
        lastDevices = devices;
        if (!cached)
        {
            lastLiveDevices = devices;
            castReadListener = listener;
        }
        lastCached = cached;
        var merged = DeviceEntry.Merge(devices, pinnedDevices);
        UpdateDeviceSearch(merged.Count == 0);
        if (!cached && hotspotRequest != null) ShowHotspotRequest(merged);
        if (!cached) UpdateTelevisionRequest(merged);
        DeviceCards.Children.Clear();
        foreach (var device in merged) DeviceCards.Children.Add(DeviceCard(device));
        string source = cached ? "设备缓存" : "实时列表";
        string summary = $"{source}  ·  {merged.Count} 台设备";
        DevicesHint.Text = signedIn == null && AccountServiceUnavailable ? $"{summary}。请启用小米账号服务查看常用设备。"
            : signedIn == false ? $"{summary}。请登录小米账号查看常用设备。"
            : summary;
        DevicesAccount.Visibility = signedIn == false || signedIn == null && AccountServiceUnavailable
            ? Visibility.Visible : Visibility.Collapsed;
        HomeDevices.Text = merged.Count == 0 ? DevicesHint.Text : summary;
        HomeCards.Children.Clear();
        if (emptyDeviceList)
        {
            DeviceCards.Children.Add(DeviceSearchCard());
            HomeCards.Children.Add(DeviceSearchCard());
        }
        foreach (var device in merged.Take(2)) HomeCards.Children.Add(DeviceCard(device));
        LayoutHomeCards();
        if (quickWindow != null && quickFiles == null) DisplayQuickDevices(merged, summary);
        if (hotspotDevices is { Visibility: Visibility.Visible } panel && Features.Visibility == Visibility.Visible)
            DisplayHotspots(merged, panel);
        if (Features.Visibility == Visibility.Visible && Nav.SelectedItem is NavigationViewItem { Tag: string page }
            && page is "padMirrorClone" or "padMirrorExtend" or "smartDesktop" or "padShare")
            DisplayFeatureDevices(FeatureDevices, merged, page);
        if (reconcileCast) ReadPadModes(devices, listener!);
    }

    private void ReadPadModes(JsonElement devices, string listener)
    {
        foreach (var device in devices.EnumerateArray().Select(item => new DeviceEntry(item)))
            if (CollaborationAction.Supports(device, "padMirrorClone"))
                _ = ReadPadModeAsync(device, listener);
    }

    private void ReconcilePadMode(string key)
    {
        if (!manager.Listening || manager.ListenerId is not { } listener) return;
        var device = CurrentDevices().FirstOrDefault(item =>
            CollaborationAction.Supports(item, "padMirrorClone") && collaboration.Key(item) == key);
        if (device != null) _ = ReadPadModeAsync(device, listener);
    }

    private async Task ReadPadModeAsync(DeviceEntry device, string listener)
    {
        if (!manager.Listening || !string.Equals(manager.ListenerId, listener, StringComparison.Ordinal)) return;
        string key = collaboration.Key(device);
        if (collaboration.BeginCastRead(key) is not { } read) return;
        bool Current() => !ExitPending && manager.Listening && manager.ListenerId == listener &&
            collaboration.ReadingCast(key, read);
        try
        {
            var result = await manager.InvokeSessionAsync("padshare.coop.getCurMode", new { deviceId = device.Id }, Current);
            if (!Current()) return;
            if (!CollaborationState.TryParsePadMode(result, out int mode))
                throw new InvalidDataException("原版未返回有效的投屏模式。");
            var current = CurrentDevices().FirstOrDefault(item =>
                CollaborationAction.Supports(item, "padMirrorClone") && collaboration.Key(item) == key);
            if (current == null || !collaboration.ApplyCastMode(key, mode, read)) return;
            if (mode != 2) collaboration.Remember(key, current.Aliases);
            if (lastDevices.HasValue) DisplayDevices(lastDevices.Value, lastCached);
        }
        catch (Exception error) when (IsOperationError(error))
        {
            if (Current()) Show($"未能确认平板投屏模式 · {error.Message}", InfoBarSeverity.Warning);
        }
        finally
        {
            collaboration.EndCastRead(key, read);
        }
    }

    private void ArrangeHomeCards(object sender, SizeChangedEventArgs args) => LayoutHomeCards();

    private void LayoutHomeCards()
    {
        bool columns = HomeCards.Children.Count == 2 && HomeCards.ActualWidth >= 640;
        HomeCards.ColumnSpacing = columns ? 8 : 0;
        HomeCards.RowSpacing = !columns && HomeCards.Children.Count == 2 ? 8 : 0;
        for (int index = 0; index < HomeCards.Children.Count; index++)
        {
            var card = (Grid)HomeCards.Children[index];
            Grid.SetColumn(card, columns ? index : 0);
            Grid.SetColumnSpan(card, columns ? 1 : 2);
            Grid.SetRow(card, columns ? 0 : index);
        }
    }

    private void DisplayQuickDevices(List<DeviceEntry> devices, string summary)
    {
        quickDevices.Children.Clear();
        if (quickPage == "home")
        {
            RefreshQuickTiles();
            var all = QuickLink($"我的设备  ·  {devices.Count}", Art.Icon("devices", 20), () => OpenQuickPage("devices"));
            ToolTipService.SetToolTip(all, summary);
            quickDevices.Children.Add(all);
            if (devices.Count == 0 && !cameraBallVisible)
            {
                quickDevices.Children.Add(DeviceSearchCard());
                return;
            }
            var cards = QuickTileGrid(8);
            void AddDevice(string label, string icon, string state, Action open)
            {
                var row = new StackPanel { Spacing = 2 };
                row.Children.Add(Art.Icon(icon, 32));
                row.Children.Add(new TextBlock { Text = label, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
                row.Children.Add(new TextBlock { Text = state, Style = (Style)Root.Resources["Detail"],
                    MaxLines = 1, TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = TextAlignment.Center });
                var card = new Button { Content = row, Style = (Style)Root.Resources["QuickTile"],
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(6, 8, 6, 8) };
                ToolTipService.SetToolTip(card, label + " · " + state);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(card, label);
                card.Click += (_, _) => open();
                Grid.SetColumn(card, cards.ColumnDefinitions.Count);
                cards.ColumnDefinitions.Add(new ColumnDefinition());
                cards.Children.Add(card);
            }
            if (cameraBallVisible)
                AddDevice(localCameraName, "camera", CameraStatus, () => OpenQuickPage("cameraCooperation"));
            foreach (var device in devices.Take(cameraBallVisible ? 1 : 2))
            {
                var label = device.Find("name", "deviceName", "modelName") ?? device.Id;
                var state = device.Offline ? "离线" : device.Kind;
                if (!device.Offline)
                {
                    if (DeviceScreen(device) is { } screen) state = screen;
                    else if (MouseShared(device)) state = "键鼠共享";
                    else if (HotspotCode(device) == 5) state = "热点已连接";
                    if (pendingActions.TryGetValue(collaboration.Key(device), out var action))
                        state = action.Command is "desktop.close" or "padshare.share.exit" or "padshare.coop.castExit" ? "正在断开…" : "正在连接…";
                    if (device.Has("hotspot", 2) && ToolPending(device, "netCollab")) state = HotspotState(device).Detail;
                }
                if (!device.Offline && device.EarphoneId is int local && earphones.TryGetValue(local, out var buds)) state = buds.Status;
                if (!device.Offline && device.Aliases.Any(openCameraDevices.Contains)) state = "摄像头使用中";
                if (!device.Offline && device.Aliases.Any(OnPhone)) state = "通话中";
                if (!device.Offline) state += RingDetail(device.Id);
                if (batteries.TryGetValue(device.BatteryId, out int level)) state += $"  ·  {level}%";
                AddDevice(label, device.Icon, state, () => OpenQuickPage("device", device.Id, "home"));
            }
            quickDevices.Children.Add(cards);
            return;
        }
        if (quickPage == "devices")
        {
            quickDevices.Children.Add(new TextBlock { Text = DevicesHint.Text, Style = (Style)Root.Resources["Detail"] });
            if (devices.Count == 0) quickDevices.Children.Add(DeviceSearchCard());
            foreach (var device in devices)
            {
                var label = device.Find("name", "deviceName", "modelName") ?? device.Id;
                if (device.Offline) label += " · 离线";
                if (batteries.TryGetValue(device.BatteryId, out int level)) label += $" · {level}%";
                quickDevices.Children.Add(QuickLink(label, Art.Icon(device.Icon, 28),
                    () => OpenQuickPage("device", device.Id)));
            }
        }
        else if (quickPage == "device")
        {
            var device = devices.FirstOrDefault(item => item.Aliases.Contains(quickDevice, StringComparer.OrdinalIgnoreCase));
            quickDevices.Children.Add(device == null ? new TextBlock { Text = "设备已离线。" } : DeviceCard(device, "device"));
        }
        else if (quickPage == "netCollab") DisplayHotspots(devices, quickDevices);
        else if (quickPage is "padMirrorClone" or "padMirrorExtend" or "smartDesktop" or "padShare")
            DisplayFeatureDevices(quickDevices, devices, quickPage);
    }

    private void DisplayFeatureDevices(StackPanel panel, List<DeviceEntry> devices, string page)
    {
        panel.Children.Clear();
        if (lastCached)
        {
            panel.Children.Add(new TextBlock { Text = "正在查找附近设备…", Style = (Style)Root.Resources["Detail"] });
            return;
        }
        foreach (var device in devices.Where(item => CollaborationAction.Supports(item, page)))
            panel.Children.Add(DeviceCard(device, page));
        if (panel.Children.Count == 0)
            panel.Children.Add(new TextBlock { Text = "暂无支持此功能的在线设备。", Style = (Style)Root.Resources["Detail"] });
    }

    private const string ExtendHint = "若平板只显示镜像，请在断开前按 Win + P，选择「扩展」。";

    private IEnumerable<DeviceEntry> CurrentDevices(bool liveOnly = false)
    {
        var snapshot = liveOnly ? lastLiveDevices : lastDevices;
        var devices = liveDevices ?? (liveConnections is { } list && lastDevices is { } catalog
            ? DeviceEntry.MatchConnections(list, catalog) : snapshot);
        return devices is { } available ? available.EnumerateArray().Select(item => new DeviceEntry(item)) : [];
    }

    private bool MouseShared(DeviceEntry device) => collaboration.SharedMouse.Contains(collaboration.Key(device));

    private string? DeviceScreen(DeviceEntry device) => device.Find("deviceType") == "2"
        ? screens.GetValueOrDefault(collaboration.Key(device))
        : device.Aliases.Select(alias => screens.GetValueOrDefault(alias)).FirstOrDefault(value => value != null);

    private IEnumerable<CollaborationAction> DeviceActions(DeviceEntry device)
    {
        var pending = pendingActions.GetValueOrDefault(collaboration.Key(device));
        return CollaborationAction.Available(device, DeviceScreen(device), MouseShared(device),
            pending.Command, pending.CastMode);
    }

    private async Task InvokeDeviceCommand(DeviceEntry device, string label, string command, object parameters,
        int? castMode, XamlRoot owner)
    {
        var listener = manager.ListenerId;
        bool quick = quickWindow != null && owner == quickWindow.Content.XamlRoot;
        string id = device.Id;
        string name = device.Find("name", "deviceName", "modelName", "deviceModelName", "model") ?? id;
        bool television = command.StartsWith("miracast.", StringComparison.Ordinal);
        object payload = parameters;
        if (television)
        {
            CastWindow? selected = null;
            if (castMode == 2)
            {
                selected = await SelectCastWindow(id, name, owner);
                if (selected == null) return;
            }
            else if (castMode.HasValue && !await Confirm(label, $"将在「{name}」显示电脑画面。是否继续？", "继续", owner)) return;
            await CheckTelevision(device);
            if (selected != null) payload = selected.Parameters(device);
        }
        if (command is "padshare.coop.dropToPad" or "padshare.share.start")
        {
            var check = await PadConnection.ReadAsync();
            string? warning = check.Warning(command == "padshare.coop.dropToPad");
            if (warning != null && !await Confirm(label, $"目标设备：{name}\n\n{warning}", "仍要尝试", owner)) return;
            if (castMode == 1) Show(ExtendHint);
        }
        else if (command == "deviceRing.startRingingDevice")
        {
            if (!await Confirm(label, $"让「{name}」发出响铃声？可在设备卡上停止响铃。", "开始响铃", owner)) return;
        }
        if (!ModuleAccess.IsEnd(command))
        {
            string tool = command switch
            {
                _ when television => "miracast",
                "deviceRing.startRingingDevice" => "deviceRing",
                _ => DeviceActions(device).FirstOrDefault(action => action.Command == command && action.CastMode == castMode)?.Tool
                    ?? throw new InvalidOperationException("共享状态已变化，请重新选择。")
            };
            await RequireModuleStart(tool);
            if (ExitPending || manager.ListenerId != listener ||
                quick && (dismissInactiveQuick || quickWindow?.Content.XamlRoot != owner)) return;
            if (!television && tool != "deviceRing")
            {
                var current = CurrentDevices().FirstOrDefault(item => item.Id == id);
                if (lastCached || current == null || !DeviceActions(current).Any(action => action.Command == command && action.CastMode == castMode))
                    throw new InvalidOperationException("设备或共享状态已变化，请重新选择。");
            }
        }
        JsonElement result;
        bool track = manager.Listening && (television || command is "padshare.coop.dropToPad" or "padshare.coop.castExit"
            or "padshare.share.start" or "padshare.share.exit" or "desktop.open" or "desktop.close");
        bool pad = track && command.StartsWith("padshare.", StringComparison.Ordinal);
        if (pad)
        {
            id = collaboration.Key(device);
            collaboration.Remember(id, device.Aliases);
            if (command == "padshare.coop.castExit") castMode = pendingActions.GetValueOrDefault(id).CastMode;
        }
        if (track) _ = WatchDeviceAction(id, label, command, castMode);
        var operation = pendingActions.GetValueOrDefault(id);
        bool accepted = false;
        try
        {
            if (command is "deviceRing.startRingingDevice" or "deviceRing.stopRingingDevice")
            {
                await RequestRing(id, command, parameters);
                return;
            }
            var reply = manager.InvokeAsync(command, payload);
            if (pad)
            {
                await operation.WaitForPadReply(reply, error =>
                    lastFailure = (command, DiagnosticReport.Describe(error)));
                accepted = true;
                return;
            }
            result = await reply;
            accepted = true;
        }
        catch (ManagerRuntime.DeviceNotFound)
        {
            await LoadDevices();
            throw;
        }
        finally
        {
            if (track && !accepted && command == "desktop.close") cancelledDesktopOpens.Remove(id);
            if (track && !accepted && pendingActions.TryGetValue(id, out var failed) && failed.Command == command
                && collaboration.Finish(id, pad ? operation.Deadline : failed.Deadline))
            {
                if (pad && command is "padshare.coop.dropToPad" or "padshare.coop.castExit") ReconcilePadMode(id);
                if (television) EndVerification();
                if (lastDevices.HasValue) DisplayDevices(lastDevices.Value, lastCached);
            }
        }
        if (television) await LoadDevices();
        if (track) return;
        if (command == "devicepin.setDevicePinned")
        {
            ApplyAccountDevices(result);
            if (lastDevices.HasValue) DisplayDevices(lastDevices.Value, lastCached);
        }
        Show($"已提交「{label}」请求。");
    }

    private Grid DeviceCard(DeviceEntry device, string? page = null)
    {
        string id = device.Id;
        string? model = device.Find("modelName", "deviceModelName", "model");
        string name = device.Find("name", "deviceName") ?? model ?? id;
        bool pinned = device.PinId != null;
        var menu = new MenuFlyout();
        var actions = new StackPanel { Spacing = 6 };
        void Add(string label, string command, object parameters, int? castMode = null)
        {
            AddAction(label, async (sender, _) => await Execute(() => InvokeDeviceCommand(device, label, command,
                parameters, castMode, ((FrameworkElement)sender).XamlRoot ?? quickWindow?.Content.XamlRoot ?? Root.XamlRoot)));
        }
        void AddAction(string label, RoutedEventHandler invoke)
        {
            if (page == null)
            {
                var entry = new MenuFlyoutItem { Text = label };
                entry.Click += invoke;
                menu.Items.Add(entry);
            }
            else
            {
                var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch };
                button.Click += invoke;
                actions.Children.Add(button);
            }
        }
        void AddPin() => Add(pinned ? "取消置顶" : "置顶", "devicepin.setDevicePinned",
            new { deviceId = device.PinId ?? id, pinned = !pinned });
        Grid DetailCard(string status)
        {
            var card = new Grid { Style = (Style)Root.Resources["Panel"], Padding = new Thickness(14) };
            var body = new StackPanel { Spacing = 8 };
            body.Children.Add(Art.Icon(device.Icon, 56));
            body.Children.Add(new TextBlock { Text = name, TextAlignment = TextAlignment.Center,
                Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"], TextWrapping = TextWrapping.Wrap });
            body.Children.Add(new TextBlock { Text = status, Style = (Style)Root.Resources["Detail"],
                TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 0, 0, 8) });
            body.Children.Add(actions);
            card.Children.Add(body);
            return card;
        }
        var manage = new DropDownButton { Content = "管理", Flyout = menu };
        if (device.Offline)
        {
            AddPin();
            return page == "device" ? DetailCard("离线  ·  已置顶") : Row(name, "离线  ·  已置顶", manage, out _, device.Icon);
        }
        var aliases = device.Aliases.ToArray();
        string? screen = DeviceScreen(device);
        bool mouse = MouseShared(device);
        string? kind = device.Find("deviceType");
        string detail = device.Kind;
        if (device.EarphoneId is int local && earphones.TryGetValue(local, out var buds))
        {
            detail += "  ·  " + buds.Status;
            if (buds.Connected)
            {
                detail += "  ·  " + buds.Battery;
                AddAction("耳机设置", (_, _) => OpenEarphoneSettings(buds));
            }
            else if (buds.State is EarphoneState.Disconnected or EarphoneState.Failed)
                AddAction("连接耳机", (_, _) => ConnectEarphone(buds));
        }
        if (pinned) detail += "  ·  已置顶";
        if (model != null && model != name) detail += "  ·  " + model;
        if (device.Has("batteryLevel") && batteries.TryGetValue(device.BatteryId, out int level))
            detail += $"  ·  电量 {level}%";
        if (screen != null) detail += "  ·  " + screen;
        if (mouse) detail += "  ·  键鼠共享";
        if (aliases.Any(openCameraDevices.Contains)) detail += "  ·  摄像头使用中";
        if (aliases.Any(OnPhone)) detail += "  ·  通话中";
        if (device.TelevisionConnected)
            detail += device.TelevisionMode switch
            {
                0 => "  ·  正在复制屏幕",
                1 => "  ·  正在扩展屏幕",
                2 => "  ·  仅显示窗口",
                _ => "  ·  投屏已连接"
            };
        if (pendingActions.TryGetValue(collaboration.Key(device), out var operation))
        {
            detail += operation.Command switch
            {
                "desktop.open" => "  ·  妙享桌面连接中…",
                "desktop.close" => "  ·  正在关闭妙享桌面…",
                "miracast.start" or "miracast.switchMode" or "miracast.stop" => $"  ·  {operation.Label}，等待电视响应…",
                _ => $"  ·  {operation.Label}，等待平板响应…"
            };
        }
        if (!pendingActions.ContainsKey(id) && kind == "4")
        {
            void Cast(string label, int mode)
            {
                if (!device.TelevisionConnected)
                    Add(label, "miracast.start", new { idhash = id, mode, selectWindow = 0 }, mode);
                else if (device.TelevisionMode != mode)
                    Add(label, "miracast.switchMode", new { mode, selectWindow = 0 }, mode);
            }
            if (device.TelevisionMode != 2)
                Add("仅显示窗口/APP", device.TelevisionConnected ? "miracast.switchMode" : "miracast.start", new { }, 2);
            Cast("扩展屏幕到电视", 1);
            Cast("复制屏幕到电视", 0);
            if (device.TelevisionConnected) Add("结束电视投屏", "miracast.stop", new { });
        }
        else foreach (var action in DeviceActions(device))
        {
            if (page is null or "device" || page == action.Tool || action.Command is "padshare.coop.castExit" or "padshare.share.exit")
                Add(action.Label, action.Command, action.Parameters, action.CastMode);
        }
        if (page != null && page != "device") return Row(name, detail, actions);
        if (rings.TryGetValue(id, out var ring))
        {
            detail += RingDetail(id);
            if (ring.State != RingState.Stopping)
                Add("停止响铃", "deviceRing.stopRingingDevice", new { deviceId = id });
        }
        else if (device.Has("ringDevice", 1))
        {
            Add("响铃查找", "deviceRing.startRingingDevice", new { deviceId = id });
        }
        if (device.Has("hotspot", 2))
        {
            var hotspot = HotspotState(device);
            if (hotspot.Detail.Length > 0) detail += "  ·  " + hotspot.Detail;
            if (hotspot.Command is { } command)
                AddAction(hotspot.Label, async (_, _) => await Execute(() => ChangeHotspot(device, command)));
        }
        if (signedIn == true) AddPin();
        if (page == "device") return DetailCard(detail);
        return Row(name, detail, menu.Items.Count == 0 ? new TextBlock { Text = "暂无操作" } : manage, out _, device.Icon);
    }
}
