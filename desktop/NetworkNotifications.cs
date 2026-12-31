using Microsoft.UI.Xaml.Controls;
using System.Text.Json;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private sealed class HotspotRequest(string device, long requestId)
    {
        internal readonly string Device = device;
        internal readonly long RequestId = requestId;
        internal ToastCard? Prompt;
        internal string? Name;
    }

    private HotspotRequest? hotspotRequest;
    private long hotspotRevision;
    private ToastCard? carPrompt;

    private void RestoreHotspotRequest()
    {
        long revision = hotspotRevision;
        bool Current() => manager.Listening && !quitting && revision == hotspotRevision;
        RunNoticeAction("读取热点连接请求失败", Current, async () =>
        {
            var result = await manager.InvokeSessionAsync("netcollab.getPendingConnect", new { }, Current);
            if (Current() && result.GetProperty("pending").GetBoolean()) StartHotspotRequest(result, true);
        });
    }

    private void ClearHotspotRequest()
    {
        hotspotRevision++;
        var previous = hotspotRequest;
        hotspotRequest = null;
        DismissToast(previous?.Prompt);
    }

    private void StartHotspotRequest(JsonElement data, bool recovered)
    {
        var source = new DeviceEntry(data);
        string? device = source.Find("devId");
        long.TryParse(source.Find("requestId"), out long number);
        if (device == null || recovered && number <= 0) return;
        if (hotspotRequest?.Device == device && hotspotRequest.RequestId == number) return;
        ClearHotspotRequest();
        var request = hotspotRequest = new HotspotRequest(device, number);
        if (!lastCached && lastDevices is { } list)
            ShowHotspotRequest(list.EnumerateArray().Select(item => new DeviceEntry(item)));
        if (request.Prompt != null) return;
        bool Current() => manager.Listening && !quitting && hotspotRequest == request;
        RunNoticeAction("获取热点设备失败", Current, async () =>
        {
            var snapshot = await manager.InvokeSessionAsync("deviceCenter.getDeviceList", new { }, Current);
            if (Current() && !snapshot.GetProperty("devicesAreCached").GetBoolean())
                ShowHotspotRequest(snapshot.GetProperty("devices").EnumerateArray().Select(item => new DeviceEntry(item)));
        });
    }

    private void ShowHotspotRequest(IEnumerable<DeviceEntry> devices)
    {
        if (hotspotRequest is not { Prompt: null } request) return;
        var device = devices.FirstOrDefault(item => !item.Offline && item.Aliases.Contains(request.Device, StringComparer.OrdinalIgnoreCase));
        string? type = device?.Find("deviceType");
        if (device == null || type is not ("1" or "3")) return;
        bool phone = type == "1";
        request.Name ??= device.Find("name", "deviceName", "modelName") ?? request.Device;
        var automatic = phone ? new CheckBox { Content = "下次自动连接" } : null;
        if (automatic != null)
            ToolTipService.SetToolTip(automatic, "附近同账号设备需要联网时，自动开启手机热点并连接。可在手机网络协同设置中关闭。");

        void Answer(bool connect)
        {
            bool Current() => manager.Listening && !quitting && hotspotRequest == request;
            if (!Current() || request.Prompt == null) return;
            var parameters = new Dictionary<string, object> { ["devId"] = request.Device };
            if (request.RequestId > 0) parameters["requestId"] = request.RequestId;
            if (connect)
            {
                parameters["mode"] = 2;
                parameters["phoneAutoConn"] = !phone ? 0 : automatic!.IsChecked == true ? 1 : 2;
            }
            AnswerNotice(request.Prompt, connect ? "netcollab.connectWithMode" : "netcollab.setLastNetCollabTime",
                parameters, Current, ClearHotspotRequest, RestoreHotspotRequest);
        }

        request.Prompt = BuildToast(null, phone ? "phone" : "wifi", phone ? "连接手机热点" : "连接汽车热点",
            HotspotQuestion(request.Name, phone), null, null, automatic, ("确认", () => Answer(true)), ("取消", () => Answer(false)));
        request.Prompt.CloseRequested = () => Answer(false);
    }

    private static string HotspotQuestion(string name, bool phone) => phone
        ? $"附近暂无可用网络，是否开启并连接“{name}”的热点？可能产生移动数据费用。"
        : $"检测到“{name}”的热点，是否连接？";

    private void SendHotspotResponse(string command, object parameters)
    {
        long revision = hotspotRevision;
        bool Current() => manager.Listening && !quitting && revision == hotspotRevision;
        RunNoticeAction("热点请求处理失败", Current, async () =>
        {
            noticeResponses++;
            try { await manager.InvokeSessionAsync("netcollab." + command, parameters, Current); }
            finally { noticeResponses--; }
        });
    }

    private void ReceiveNetworkNotice(string method, JsonElement data)
    {
        var source = new DeviceEntry(data);
        switch (method)
        {
            case "smartshare.netcollab.event.initiateConnect":
                StartHotspotRequest(data, false);
                break;
            case "smartshare.netcollab.event.terminateConnect":
                if (source.Find("devId") is { } device && hotspotRequest?.Device != device) return;
                if (long.TryParse(source.Find("requestId"), out long number) && number > 0 &&
                    hotspotRequest is { RequestId: > 0 } current && current.RequestId != number) return;
                bool visible = hotspotRequest?.Prompt is { Enabled: true } prompt && toasts.Take(MaxVisibleToasts).Contains(prompt);
                ClearHotspotRequest();
                if (visible && data.TryGetProperty("setTime", out var setTime) && setTime.ValueKind == JsonValueKind.True)
                    SendHotspotResponse("setLastNetCollabTime", new { });
                break;
            case "smartshare.netcollab.event.deviceRemove":
                if (hotspotRequest != null && source.Find("devId") == hotspotRequest.Device) ClearHotspotRequest();
                break;
            case "smartshare.netcollab.event.deviceUpdate":
                if (hotspotRequest == null || !data.TryGetProperty("device", out var updated) || updated.ValueKind != JsonValueKind.Object) break;
                var entry = new DeviceEntry(updated);
                if (entry.Find("devId") != hotspotRequest.Device) break;
                if (updated.TryGetProperty("devOnline", out var online) && online.ToString() is "False" or "false" or "0")
                    ClearHotspotRequest();
                else if (entry.Find("name") is { } name)
                {
                    hotspotRequest.Name = name;
                    if (hotspotRequest.Prompt is { } shown)
                    {
                        shown.Detail.Text = HotspotQuestion(name, shown.Option != null);
                        ToolTipService.SetToolTip(shown.Detail, shown.Detail.Text);
                        LayoutToasts();
                    }
                }
                break;
            case "smartshare.netcollab.event.status":
                string? state = source.Find("status");
                if (state is "5" or "6" or "8" && (source.Find("devId") == hotspotRequest?.Device ||
                    state == "6" && source.Find("devId") == null))
                    ClearHotspotRequest();
                UpdateCollaboration(method, data);
                break;
            case "smartshare.netcollab.event.toast":
            case "smartshare.netcollab.event.toastWithData":
                ShowNetworkMessage(source);
                break;
        }
    }

    private void ShowNetworkMessage(DeviceEntry source)
    {
        switch (source.Find("toast"))
        {
            case "0" or "4":
                ShowToast(null, "warning", "网络协同", "连接失败", 5, null);
                break;
            case "1":
                ShowToast(null, "wifi", "建议切换到热点模式", "开启后电脑将使用当前连接设备的热点上网，设备互联会更流畅，但会增加手机流量消耗。", 10, null);
                break;
            case "2":
                void Enable()
                {
                    var selected = carPrompt;
                    DismissToast(selected);
                    bool Current() => !quitting && manager.Listening && selected == carPrompt;
                    RunNoticeAction("设置汽车热点失败", Current, async () =>
                    {
                        await manager.InvokeSessionAsync("netcollab.setAutoConnectCar", new { autoConnected = true }, Current);
                        if (!Current()) return;
                        refreshConnectionSettings = true;
                        if (!changes.IsEnabled) changes.Start();
                    });
                }
                carPrompt = ShowToast(carPrompt, "wifi", "下次自动连接", "上车后，若本机无网络，且汽车热点已开启，自动连接同账号汽车热点。",
                    null, null, ("确认", Enable), ("取消", () => DismissToast(carPrompt)));
                break;
            case "3":
                ShowToast(null, "warning", "网络协同", "设备正忙", 5, null);
                break;
            case "5":
                string? name = source.Find("data");
                string detail = name == null ? "已连接" : source.Find("deviceType") == "3" ? $"已自动连接“{name}”的热点。"
                    : $"已自动开启并连接“{name}”的个人热点，可在手机个人热点页面设置单次热点流量限额。";
                ShowToast(null, "success", "网络协同", detail, 5, null);
                break;
        }
    }
}
