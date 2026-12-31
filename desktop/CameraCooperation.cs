using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System.Text.Json;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private sealed record CameraUpdate(CameraSource[]? Cameras, string? DeviceId, string? CameraId, string? Facing,
        bool IsCombined, JsonElement Open, string? DeviceName, string? AppName, int ExceptionId)
    {
        internal bool IsOpen => bool.TryParse(Open.ToString(), out var open) && open ||
            int.TryParse(Open.ToString(), out var number) && number != 0;

        internal static CameraUpdate Read(JsonElement parameters)
        {
            if (parameters.TryGetProperty("eventData", out var data) && data.TryGetProperty("payload", out var payload))
                parameters = payload;
            return parameters.Deserialize<CameraUpdate>(JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("摄像头协同事件缺少参数。");
        }
    }

    private readonly Dictionary<string, CameraSource> cameras = [];
    private readonly HashSet<string> openCameraDevices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<(int Code, string Name), long> cameraErrorTimes = [];
    private readonly StackPanel cameraRows = new() { Spacing = 8 };
    private readonly StackPanel quickCameraRows = new() { Spacing = 6 };
    private int cameraRevision;
    private string? selectedCamera;
    private bool cameraConnected;
    private bool cameraConnectPending;
    private bool cameraConnectFailed;
    private bool CameraBusy => selectedCamera != null || openCameraDevices.Count != 0;
    private bool cameraBallVisible;
    private string localCameraName = "摄像头";
    private string CameraStatus => selectedCamera == null ? "摄像头协同" : cameraConnected ? "已连接" : "连接中…";
    private ToastCard? cameraError;
    private ToastCard? cameraPrompt;
    private Window? cameraPromptWindow;

    private async Task LoadCameras(StackPanel rows)
    {
        if (!manager.Listening)
        {
            rows.Children.Add(new TextBlock { Text = "互联由原版管家管理，请在原版控制中心选择摄像头。", TextWrapping = TextWrapping.Wrap });
            return;
        }
        int revision = cameraRevision;
        var result = await manager.InvokeSessionAsync("cameraCooperation.getCameraList", new { }, () => manager.Listening);
        if (!manager.Listening) return;
        if (revision == cameraRevision)
        {
            var sources = result.GetProperty("cameras").Deserialize<CameraSource[]>(JsonSerializerOptions.Web)
                ?? throw new InvalidDataException("未收到摄像头列表。");
            cameras.Clear();
            AddCameras(sources);
        }
        rows.Children.Add(rows == quickSettings ? quickCameraRows : cameraRows);
        DrawCameras();
    }

    private void AddCameras(CameraSource[] sources)
    {
        foreach (var source in sources)
            if (!string.IsNullOrWhiteSpace(source.CameraId)) cameras[source.CameraId] = source;
    }

    private void DrawCameras()
    {
        if (selectedCamera != null && !cameras.ContainsKey(selectedCamera)) selectedCamera = null;
        if (selectedCamera == null) cameraConnected = false;
        void Draw(StackPanel rows, StackPanel panel)
        {
            panel.Children.Clear();
            if (!rows.Children.Contains(panel)) return;
            if (cameras.Count == 0)
            {
                panel.Children.Add(new TextBlock { Text = "暂无可用的协同摄像头。请检查两端的蓝牙和 Wi-Fi，在支持的视频应用中使用虚拟摄像头后刷新。",
                    Style = (Style)Root.Resources["Detail"] });
                return;
            }
            foreach (var source in cameras.Values)
            {
                bool active = selectedCamera == source.CameraId;
                string action = active ? cameraConnected ? "断开" : "取消" : "连接";
                var button = new Button { Content = action };
                AutomationProperties.SetName(button, action + " " + source.Label);
                button.Click += async (_, _) => await Execute(() => ChangeCamera(source, active));
                panel.Children.Add(Row(source.Label, active ? CameraStatus : "可用", button, out _,
                    source.CameraType == 1 ? "homeCamera" : "phone"));
            }
        }
        Draw(SettingRows, cameraRows);
        Draw(quickSettings, quickCameraRows);
        if (quickWindow != null && quickFiles == null && quickPage == "home" && lastDevices is { } devices)
            DisplayQuickDevices(DeviceEntry.Merge(devices, pinnedDevices), DevicesHint.Text);
    }

    private async Task ChangeCamera(CameraSource source, bool disconnect)
    {
        string? listener = manager.ListenerId;
        bool Current() => !ExitPending && manager.Listening && manager.ListenerId == listener;
        bool Available() => Current() && cameras.GetValueOrDefault(source.CameraId) == source;
        if (!Available() || disconnect != (selectedCamera == source.CameraId)) return;
        if (selectedCamera is { } previous)
        {
            var current = cameras[previous];
            await manager.InvokeSessionAsync("cameraCooperation.selectCombinedCamera", new
            {
                cameraId = current.Device, facing = current.Side, isSelected = false, isReset = !disconnect
            }, () => selectedCamera == previous && Available());
            if (!Current()) return;
            if (selectedCamera == previous) selectedCamera = null;
            DrawCameras();
        }
        if (disconnect || !Available()) return;
        if (manager.ManagedRuntime)
        {
            await manager.RefreshServicesAsync();
            if (!Available()) return;
            if (manager.Services["MiPlayCastService"] is "missing" or "stopped")
                await manager.ManageAsync("start", "MiPlayCastService");
            if (!Available()) return;
        }
        selectedCamera = source.CameraId;
        cameraConnectPending = true;
        cameraConnectFailed = false;
        DrawCameras();
        bool accepted = false;
        try
        {
            await manager.InvokeSessionAsync("cameraCooperation.selectCombinedCamera", new
            {
                cameraId = source.Device, facing = source.Side, isSelected = true, isReset = false
            }, () => selectedCamera == source.CameraId && Available());
            accepted = true;
        }
        finally
        {
            if (Current())
            {
                cameraConnectPending = false;
                if ((!accepted || cameraConnectFailed) && !cameraConnected && selectedCamera == source.CameraId)
                    selectedCamera = null;
                cameraConnectFailed = false;
                DrawCameras();
            }
        }
    }

    private void ReceiveCameraEvent(string method, CameraUpdate update)
    {
        switch (method)
        {
            case "showCameraBall":
                cameraBallVisible = update.IsOpen;
                break;
            case "openClose" when !string.IsNullOrWhiteSpace(update.DeviceId):
                if (update.IsOpen) openCameraDevices.Add(update.DeviceId);
                else openCameraDevices.Remove(update.DeviceId);
                if (lastDevices.HasValue) DisplayDevices(lastDevices.Value, lastCached);
                return;
            case "addLocalCamera":
                if (!string.IsNullOrWhiteSpace(update.DeviceName)) localCameraName = update.DeviceName;
                cameraBallVisible = true;
                break;
            case "addDistributedCamera" when update.Cameras != null:
                cameraRevision++;
                AddCameras(update.Cameras);
                break;
            case "removeDistributedCamera" when update.DeviceId != null:
                cameraRevision++;
                foreach (var source in cameras.Values.Where(item => item.CameraId == update.DeviceId || item.Device == update.DeviceId).ToArray())
                    cameras.Remove(source.CameraId);
                break;
            case "clearDistributedCamera":
                cameraRevision++;
                cameras.Clear();
                break;
            case "updateCameraBallState" when selectedCamera != null && !string.IsNullOrWhiteSpace(update.DeviceId):
                var current = cameras[selectedCamera];
                var reported = new CameraSource(update.DeviceId, null, update.Facing);
                if (current.Device != reported.Device || current.Side != reported.Side) return;
                cameraConnected = update.IsCombined;
                if (!cameraConnected) selectedCamera = null;
                break;
            case "resetSelectItem" when selectedCamera != null &&
                string.Equals(update.CameraId, selectedCamera, StringComparison.Ordinal):
                selectedCamera = null;
                cameraConnected = false;
                break;
            case "showCombinedPrompt":
                if (quickWindow == null && !Busy.IsActive && !Configuring)
                {
                    ShowQuickWindow(null, "cameraCooperation");
                    cameraPromptWindow = quickWindow;
                }
                else if (quickPage != "cameraCooperation" || quickFiles != null || quickWindow == null)
                    cameraPrompt = ShowToast(cameraPrompt, "camera", "摄像头协同", $"{update.AppName} 请求选择摄像头。", null, () =>
                    {
                        Reopen([]);
                        Nav.SelectedItem = CameraNav;
                    });
                return;
            case "closeCombinedPrompt":
                cameraRevision++;
                cameras.Clear();
                CloseCameraPrompt();
                break;
            case "exception":
                ShowCameraError(update.ExceptionId, update.DeviceName);
                if (CameraExceptionMatchesPending(update))
                {
                    if (cameraConnectPending) cameraConnectFailed = true;
                    else
                    {
                        selectedCamera = null;
                        cameraConnected = false;
                        DrawCameras();
                    }
                }
                return;
            case "closeExceptionPrompt":
                DismissToast(cameraError);
                return;
            default: return;
        }
        DrawCameras();
    }

    private void CloseCameraPrompt()
    {
        DismissToast(cameraPrompt);
        if (cameraPromptWindow == quickWindow && quickFiles == null && quickPage == "cameraCooperation")
            cameraPromptWindow?.Close();
        cameraPromptWindow = null;
    }

    private void ResetCameras()
    {
        cameraRevision++;
        cameras.Clear();
        openCameraDevices.Clear();
        cameraErrorTimes.Clear();
        selectedCamera = null;
        cameraConnected = cameraBallVisible = false;
        cameraConnectPending = cameraConnectFailed = false;
        localCameraName = "摄像头";
        cameraRows.Children.Clear();
        quickCameraRows.Children.Clear();
        DismissToast(cameraError);
        CloseCameraPrompt();
    }

    private bool CameraExceptionMatchesPending(CameraUpdate update)
    {
        if (selectedCamera == null || cameraConnected || !cameras.TryGetValue(selectedCamera, out var source)) return false;
        return source.MatchesError(update.ExceptionId, update.DeviceName, cameras.Values);
    }

    private void ShowCameraError(int code, string? name)
    {
        long now = Environment.TickCount64;
        foreach (var expired in cameraErrorTimes.Where(item => now - item.Value >= 5000).ToArray())
            cameraErrorTimes.Remove(expired.Key);
        if (!cameraErrorTimes.TryAdd((code, name?.Trim() ?? ""), now)) return;
        string detail = code switch
        {
            1 => "摄像头正被占用，请先关闭其他使用摄像头的应用。",
            2 => "本机摄像头初始化失败。",
            3 => "本机摄像头已禁用，请在设备管理器中检查。",
            4 => $"请在{name}上允许使用摄像头。",
            6 or 9 or 12 or 14 => "请检查两端的蓝牙和 Wi-Fi。",
            7 or 8 => $"{name}未允许使用摄像头。",
            10 => "对端正在使用热点，请关闭后重试。",
            15 => "当前应用不支持摄像头协同。",
            16 => "米家设备已离线。",
            17 => "米家设备正在休眠。",
            18 => "米家服务暂不可用。",
            19 => "米家设备需要更新。",
            20 => "米家设备正在通话。",
            21 => "对端已关闭摄像头。",
            _ => $"无法使用协同摄像头，请稍后重试。（{code}）"
        };
        cameraError = ShowToast(cameraError, "camera", code == 14 ? "摄像头连接已断开" : "摄像头协同", detail, null, null,
            (code == 21 ? "知道了" : "确定", async () =>
            {
                DismissToast(cameraError);
                if (code == 3) await Execute(() =>
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "devmgmt.msc"))
                        { UseShellExecute = true })?.Dispose();
                    return Task.CompletedTask;
                });
            }));
    }
}
