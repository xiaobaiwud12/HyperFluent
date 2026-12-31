using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using System.Text.Json;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private ToastCard? handoffWarning;
    private ToastCard? audioNotice;
    private ToastCard? touchPrompt;
    private string? touchDevice;
    private long touchRevision;
    private ToastCard? padDrag;
    private long dragRevision;
    private readonly Dictionary<(string Device, bool Mouse), ToastCard> padFailures = [];

    private void ClearContinuityNotices()
    {
        Interlocked.Increment(ref touchRevision);
        Interlocked.Increment(ref dragRevision);
        DismissToast(handoffWarning);
        DismissToast(audioNotice);
        DismissToast(touchPrompt);
        DismissToast(padDrag);
        foreach (var failure in padFailures.Values.ToArray()) DismissToast(failure);
    }

    private void ReceiveContinuityNotice(ListenerQueue queue, string method, JsonElement data)
    {
        void Dispatch(Action action) => queue.TryEnqueue(() =>
        {
            if (!quitting && manager.Listening) action();
        });

        const string drag = "smartshare.padshare.event.dragdrop.";
        switch (method)
        {
            case "smartshare.handoff.event.preemtFailed":
                Dispatch(() =>
                {
                    handoffWarning = ShowToast(handoffWarning, "handoff", "应用接力", "设备正忙，请稍后再试。", 5,
                        null, ("知道了", () => DismissToast(handoffWarning)));
                    handoffWarning.Dismissed = () => handoffWarning = null;
                });
                break;
            case "smartshare.audioShare.event.showAudioMsg":
                string? name = data.ValueKind == JsonValueKind.Object ? new DeviceEntry(data).Find("deviceName", "name") : null;
                Dispatch(() =>
                {
                    audioNotice = ShowToast(audioNotice, "audioShare", "手机音乐接力播放", $"来自{name ?? "手机"}", 3, null);
                    audioNotice.Dismissed = () => audioNotice = null;
                });
                break;
            case "smartshare.audioShare.event.closeAudioMsg":
                Dispatch(() => DismissToast(audioNotice));
                break;
            case "smartshare.nfcShare.event.arrived":
                long request = Interlocked.Increment(ref touchRevision);
                var source = new DeviceEntry(data);
                if (data.ValueKind != JsonValueKind.Object || source.Find("deviceId", "devId", "idhash", "idHash") is not { } device ||
                    !int.TryParse(source.Find("count"), out int count) || count < 1)
                {
                    Dispatch(() => DismissToast(touchPrompt));
                    throw new InvalidDataException("碰一碰收件请求缺少有效的设备标识或文件数量。");
                }
                string sender = source.Find("deviceName") ?? "手机";
                Dispatch(() => ShowTouchRequest(request, device, sender, count));
                break;
            case "smartshare.nfcShare.event.failed":
            case "smartshare.nfcShare.event.succeeded":
                bool success = method == "smartshare.nfcShare.event.succeeded";
                string? resultDevice = new DeviceEntry(data).Find("deviceId", "devId", "idhash", "idHash");
                Dispatch(() =>
                {
                    if (resultDevice == null || string.Equals(resultDevice, touchDevice, StringComparison.OrdinalIgnoreCase))
                        DismissToast(touchPrompt);
                    ShowToast(null, success ? "success" : "warning", "碰一碰", success ? "已接收文件" : "传输失败", 5, null);
                });
                break;
            case drag + "showProgressPage":
                long revision = Interlocked.Increment(ref dragRevision);
                Dispatch(() => ShowPadDrag(revision));
                break;
            case drag + "updateProgress":
                if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("totalLen", out var length) ||
                    !data.TryGetProperty("transferredLen", out var sent) || !ulong.TryParse(length.ToString(), out ulong total) ||
                    !ulong.TryParse(sent.ToString(), out ulong current) || total == 0) return;
                Dispatch(() =>
                {
                    if (padDrag == null) return;
                    padDrag.Progress.Value = Math.Min(1, (double)current / total);
                    padDrag.Detail.Text = TransferAmounts(current, total);
                    ToolTipService.SetToolTip(padDrag.Detail, padDrag.Detail.Text);
                });
                break;
            case drag + "closeProgressPage":
                Interlocked.Increment(ref dragRevision);
                Dispatch(() => DismissToast(padDrag));
                break;
        }
    }

    private void ShowTouchRequest(long revision, string device, string sender, int count)
    {
        bool Current() => manager.Listening && !quitting && touchPrompt != null && revision == Volatile.Read(ref touchRevision);
        void Answer(bool accept)
        {
            if (!Current() || !touchPrompt!.Enabled) return;
            touchPrompt.Enabled = false;
            RunNoticeAction("碰一碰收件操作失败", Current, async () =>
            {
                try
                {
                    string command = accept ? "nfcShare.receiveTouchFiles" : "nfcShare.rejectTouchFiles";
                    await manager.InvokeSessionAsync(command, new { }, Current);
                    if (Current()) DismissToast(touchPrompt);
                }
                finally
                {
                    if (Current()) touchPrompt!.Enabled = true;
                }
            });
        }

        touchDevice = device;
        touchPrompt = ShowToast(touchPrompt, "nfcShareOpenDesktop", "碰一碰", $"{sender} 发送 {count} 个文件给你", 30,
            null, ("接受", () => Answer(true)), ("忽略", () => Answer(false)));
        touchPrompt.Dismissed = () =>
        {
            touchPrompt = null;
            touchDevice = null;
        };
    }

    private void ShowPadDrag(long revision)
    {
        bool Current() => !quitting && manager.Listening && padDrag != null && revision == Volatile.Read(ref dragRevision);
        void Cancel()
        {
            if (!Current() || !padDrag!.Enabled) return;
            var button = (Button)padDrag.Actions.Children[0];
            button.IsEnabled = false;
            button.Content = "正在取消…";
            RunNoticeAction("取消平板拖拽传输失败", Current, async () =>
            {
                bool submitted = false;
                try
                {
                    bool v10 = await IsActive("V10");
                    bool v20 = await IsActive("V20");
                    if (!v10 && !v20) throw new InvalidOperationException("没有正在进行的拖拽传输。");
                    if (v10) await manager.InvokeSessionAsync("padshare.dragdrop.cancelV10", new { }, Current);
                    if (v20) await manager.InvokeSessionAsync("padshare.dragdrop.cancelV20", new { }, Current);
                    submitted = true;
                }
                finally
                {
                    if (!submitted && Current())
                    {
                        button.IsEnabled = true;
                        button.Content = "取消传输";
                    }
                }
            });
        }

        async Task<bool> IsActive(string version)
        {
            var result = await manager.InvokeSessionAsync("padshare.dragdrop.isUsing" + version, new { }, Current);
            string value = result.GetProperty("using").ToString();
            if (bool.TryParse(value, out bool active)) return active;
            if (int.TryParse(value, out int number)) return number != 0;
            throw new InvalidDataException("无法识别平板拖拽协议状态。");
        }

        padDrag = ShowToast(padDrag, "tablet", "正在传输…", "0MB / 0MB", 0, null, ("取消传输", Cancel));
        padDrag.Progress.IsIndeterminate = false;
        padDrag.CloseRequested = Cancel;
        padDrag.Dismissed = () => padDrag = null;
    }
}
