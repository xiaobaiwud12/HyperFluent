using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private sealed class ClipboardTransfer(int type, string device, string icon)
    {
        internal int Type => type;
        internal string Device => device;
        internal string Icon => icon;
        internal TransferProgress? Progress;
        internal bool ShowBytes;
        internal bool Cancelling;
        internal ToastCard? Toast;
    }

    private readonly List<ClipboardTransfer> clipboardTransfers = [];
    private ToastCard? copiedMessage;
    private ToastCard? browsingMessage;

    private void CloseClipboardMessages()
    {
        DismissToast(copiedMessage);
        DismissToast(browsingMessage);
    }

    private void ShowClipboardMessage(string message, bool pad, bool browsing)
    {
        string title = browsing ? (pad ? "平板正在浏览" : "手机正在浏览") : "已复制到剪贴板";
        var previous = browsing ? browsingMessage : copiedMessage;
        ToastCard? notice = null;
        bool Current() => manager.Listening && (browsing ? browsingMessage : copiedMessage) == notice;
        void Respond()
        {
            if (!Current() || !notice!.Enabled) return;
            notice.Enabled = false;
            RunNoticeAction(title, Current, async () =>
            {
                try
                {
                    if (browsing) await manager.InvokeSessionAsync("relayBox.openSmartClipBoard", new { url = message }, Current);
                    else await manager.InvokeSessionAsync("relayBox.disableClipBoardMsg", new { }, Current);
                    DismissToast(notice);
                }
                finally
                {
                    if (Current()) notice.Enabled = true;
                }
            });
        }

        bool web = Uri.TryCreate(message, UriKind.Absolute, out var link) && link.Scheme is "https" or "http";
        notice = ShowToast(previous, pad ? "tablet" : "phone", title, message, 10, null,
            browsing && !web ? [] : [(browsing ? "打开" : "不再提示", Respond)]);
        if (browsing) browsingMessage = notice;
        else copiedMessage = notice;
        notice.Dismissed = () =>
        {
            if (browsing) browsingMessage = null;
            else copiedMessage = null;
        };
    }

    private void ReceiveClipboardTransfer(ListenerQueue queue, string method, JsonElement data)
    {
        const string prefix = "smartshare.relayBox.event.clipboardSync.";
        void Dispatch(Action action) => queue.TryEnqueue(() =>
        {
            if (!quitting && manager.Listening) action();
        });
        switch (method)
        {
            case prefix + "switchChanged":
                if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("enabled", out var enabled) ||
                    enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) break;
                Dispatch(() =>
                {
                    if (!ClipboardNav.Equals(Nav.SelectedItem) && !(quickWindow != null && quickFiles == null && quickPage == "clipboardSync")) return;
                    refreshClipboardSwitch = true;
                    if (!changes.IsEnabled) changes.Start();
                });
                break;
            case prefix + "popUpDialog":
                int type = data.GetProperty("type").GetInt32();
                if (type == 2)
                {
                    Dispatch(() =>
                    {
                        EndClipboardTransfer(clipboardTransfers.FirstOrDefault());
                        ClipboardWarning("剪贴板同步发生冲突，请重新复制后再粘贴。");
                    });
                }
                else if (type is 0 or 1 or 3)
                {
                    string device = data.GetProperty("deviceName").GetString()!;
                    string icon = data.TryGetProperty("source", out var source)
                        ? source.ToString() switch { "0" => "laptop", "2" => "tablet", _ => "phone" }
                        : "clipboardSync";
                    Dispatch(() => BeginClipboardTransfer(new ClipboardTransfer(type, device, icon)));
                }
                break;
            case prefix + "transferProgress":
                long total = data.GetProperty("totalLength").GetInt64();
                long received = data.GetProperty("transferredLength").GetInt64();
                bool show = EventFlag(data, "textShow");
                if (total <= 0) break;
                Dispatch(() =>
                {
                    if (clipboardTransfers.LastOrDefault() is not { Type: 1 } current) return;
                    current.Progress = new TransferProgress(Math.Clamp(received, 0, total), total);
                    current.ShowBytes = show;
                    UpdateClipboardProgress(current);
                });
                break;
            case prefix + "closeDialog":
                int closed = data.GetProperty("type").GetInt32();
                Dispatch(() => EndClipboardTransfer(clipboardTransfers.FirstOrDefault(item => item.Type == closed)));
                break;
            case prefix + "requestResult":
                string? warning = data.GetProperty("errorType").GetInt32() switch
                {
                    1 => "剪贴板接收失败，请在原设备重新复制。",
                    2 => "剪贴板接收超时，请检查两台设备的连接。",
                    4 => "剪贴板中的源文件已不存在，请在原设备重新复制。",
                    5 => "请打开原设备的 Wi-Fi 后重新复制。",
                    6 => "原设备的剪贴板服务正忙，请稍后再试。",
                    _ => null
                };
                if (warning != null) Dispatch(() => ClipboardWarning(warning));
                break;
        }
    }

    private void ClipboardWarning(string message)
    {
        ShowToast(null, "clipboardSync", "跨设备剪贴板", message, 5, ViewClipboardSettings);
    }

    private void ViewClipboardSettings()
    {
        ShowMainWindow(false, closeQuick: quickFiles == null);
        OpenTool(ClipboardNav, PageSection.Settings);
    }

    private void ClearClipboardTransfers()
    {
        CloseClipboardMessages();
        foreach (var item in clipboardTransfers) DismissToast(item.Toast);
        clipboardTransfers.Clear();
    }

    private void EndClipboardTransfer(ClipboardTransfer? item)
    {
        if (item == null) return;
        clipboardTransfers.Remove(item);
        DismissToast(item.Toast);
    }

    private static void UpdateClipboardProgress(ClipboardTransfer item)
    {
        if (item.Toast is not { } toast || item.Progress is not { } progress) return;
        toast.Progress.IsIndeterminate = false;
        toast.Progress.Value = progress.Fraction;
        if (!item.ShowBytes)
        {
            toast.Detail.Text = $"来自 {item.Device}";
            return;
        }
        toast.Detail.Text = $"{TransferAmounts(progress.Current, progress.Total)}  ·  {item.Device}";
    }

    private static string TransferAmounts(double current, double total)
    {
        var (unit, divisor) = total switch
        {
            < 1024 => ("B", 1d), < 1 << 20 => ("KB", 1024d), < 1 << 30 => ("MB", 1048576d), _ => ("GB", 1073741824d)
        };
        return FormattableString.Invariant($"{current / divisor:0.0}{unit} / {total / divisor:0.0}{unit}");
    }

    private async void BeginClipboardTransfer(ClipboardTransfer item)
    {
        DismissToast(clipboardTransfers.LastOrDefault()?.Toast);
        clipboardTransfers.Add(item);
        await Task.Delay(500);
        if (clipboardTransfers.LastOrDefault() != item || !manager.Listening) return;
        item.Toast = ShowToast(null, item.Icon, "正在接收剪贴板内容", $"来自 {item.Device}", 0,
            ViewClipboardSettings, ("取消接收", () => CancelClipboardTransfer(item)));
        item.Toast.Dismissed = () => item.Toast = null;
        if (item.Type != 1)
        {
            item.Toast.Progress.Visibility = Visibility.Collapsed;
            LayoutToasts();
        }
        UpdateClipboardProgress(item);
    }

    private async void CancelClipboardTransfer(ClipboardTransfer item)
    {
        bool Current() => clipboardTransfers.LastOrDefault() == item;
        if (!Current() || item.Cancelling) return;
        item.Cancelling = true;
        var cancel = (Button)item.Toast!.Actions.Children[0];
        cancel.IsEnabled = false;
        cancel.Content = "正在取消…";
        try
        {
            await manager.InvokeClipboardAsync("cancelPaste", new { }, Current);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Thrift.TException
            or UnauthorizedAccessException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidDataException)
        {
            if (!Current()) return;
            item.Cancelling = false;
            cancel.IsEnabled = true;
            cancel.Content = "取消接收";
            ClipboardWarning($"取消接收失败。{error.Message}");
        }
    }
}
