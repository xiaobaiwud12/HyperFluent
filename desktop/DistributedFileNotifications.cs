using Microsoft.UI.Xaml.Controls;
using System.Text.Json;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private sealed class FileRequest(int type, string device)
    {
        internal readonly int Type = type;
        internal readonly string Device = device;
        internal volatile bool Closed;
    }

    private enum FileResponse { GotIt = 1, Close = 2, Timeout = 3 }
    private const int VerifyPin = 6;
    private volatile FileRequest? fileRequest;
    private volatile FileRequest? trustRequest;
    private ToastCard? fileNotice;
    private ToastCard? trustNotice;
    private ToastCard? conflictNotice;
    private readonly FileServiceSessions fileSessions = new();
    private bool FileAccessPending => fileRequest is { Type: 1, Closed: false } || trustRequest is { Type: VerifyPin, Closed: false };

    private void ClearFileNotices()
    {
        fileSessions.Clear();
        fileRequest = trustRequest = null;
        DismissToast(fileNotice);
        DismissToast(trustNotice);
        DismissToast(conflictNotice);
    }

    private void ReceiveFileNotice(ListenerQueue queue, string method, JsonElement data)
    {
        var source = new DeviceEntry(data);
        int Number(string field) => int.TryParse(source.Find(field), out int value) ? value :
            throw new InvalidDataException($"跨设备文件通知缺少有效的 {field}。");
        void Dispatch(Action action) => queue.TryEnqueue(() =>
        {
            if (manager.Listening && !quitting) action();
        });

        switch (method)
        {
            case "server.openClose":
                if (EventFlag(data, "subscribed")) return;
                var change = FileServiceSessions.Read(data);
                Dispatch(() => fileSessions.Update(change));
                break;
            case "distFile.showToast":
                int id = Number("id");
                string title = source.Find("title") ?? string.Empty;
                string content = source.Find("content") ?? string.Empty;
                if (title.Length == 0 && content.Length == 0) throw new InvalidDataException("跨设备文件通知内容为空。");
                string device = source.Find("deviceId", "devId", "idhash", "idHash") ?? string.Empty;
                if (fileRequest is { Closed: false } previous && previous.Type == id && previous.Device == device) return;
                var request = new FileRequest(id, device);
                fileRequest = request;
                Dispatch(() =>
                {
                    if (fileRequest == request) ShowFileRequest(request, source.Icon, title, content);
                });
                break;
            case "distFile.showP2PConflictToast":
                string business = Number("type") switch
                {
                    1 => "小米互传", 3 => "跨设备相机", 8 => "网络共享", 9 => "跨设备剪贴板",
                    10 => "跨设备速绘", _ => "其他互联功能"
                };
                string message = $"{source.Find("deviceName")}正在使用{business}，需先断开后再试";
                Dispatch(() =>
                {
                    if (conflictNotice != null) return;
                    conflictNotice = ShowToast(null, "warning", "设备正忙", message, 5, null);
                    conflictNotice.PauseOnHover = false;
                    conflictNotice.Dismissed = () => conflictNotice = null;
                });
                break;
            case "miTrust.showPermissionAuthenticationToast":
                int type = Number("type");
                string name = source.Find("deviceName") ?? string.Empty;
                if (type is < 0 or 11 or > 12) return;
                if (trustRequest is { Closed: false } last && last.Type == type && last.Device == name) return;
                var trust = new FileRequest(type, name);
                trustRequest = trust;
                Dispatch(() =>
                {
                    if (trustRequest == trust) ShowTrustRequest(trust);
                });
                break;
            case "miTrust.closePermissionAuthenticationToast":
                trustRequest = null;
                Dispatch(() => { if (trustRequest == null) DismissToast(trustNotice); });
                break;
        }
    }

    private int noticeResponses;

    private async void AnswerNotice(ToastCard toast, string command, object parameters, Func<bool> current,
        Action complete, Action? recover = null, bool expired = false)
    {
        if (!current() || !toast.Enabled) return;
        var response = new NoticeResponse(toast.Remaining, Environment.TickCount64);
        toast.Enabled = toast.Close.IsEnabled = false;
        if (toast.Option != null) toast.Option.IsEnabled = false;
        toast.Remaining = 0;
        noticeResponses++;
        try
        {
            await manager.InvokeSessionAsync(command, parameters, current, response.BeforeWrite);
            if (current()) complete();
        }
        catch (Exception error) when (IsOperationError(error))
        {
            if (!current()) return;
            string message;
            if (!expired && response.CanResume(Environment.TickCount64, out int remaining))
            {
                toast.Remaining = remaining;
                toast.Enabled = toast.Close.IsEnabled = true;
                if (toast.Option != null) toast.Option.IsEnabled = true;
                message = "应答未发送，可重新选择。";
            }
            else
            {
                complete();
                recover?.Invoke();
                message = expired ? "请求已过期，请重新发起。" : "应答结果未确认，请核对对端状态。";
            }
            Show(message + error.Message, InfoBarSeverity.Warning);
            if (!AppWindow.IsVisible) ShowToast(null, "warning", message, error.Message, 8, null);
        }
        finally
        {
            noticeResponses--;
        }
    }

    private void ShowFileRequest(FileRequest request, string icon, string title, string content)
    {
        bool Current() => !quitting && manager.Listening && fileRequest == request;
        void Respond(FileResponse response)
        {
            if (!Current() || request.Closed || fileNotice is not { } toast) return;
            AnswerNotice(toast, "distributedFile.distFile.toastResponse",
                new { id = request.Type, @event = (int)response, deviceId = request.Device },
                Current, () => DismissToast(toast), expired: response == FileResponse.Timeout);
        }

        bool confirm = request.Type == 1;
        fileNotice = ShowToast(fileNotice, icon, title, content, confirm ? 30 : 5, null,
            (confirm ? "确认" : "知道了", () => Respond(FileResponse.GotIt)));
        fileNotice.PauseOnHover = false;
        fileNotice.CloseRequested = () => Respond(FileResponse.Close);
        fileNotice.TimedOut = () => Respond(FileResponse.Timeout);
        fileNotice.Dismissed = () =>
        {
            request.Closed = true;
            fileNotice = null;
        };
    }

    private static (string Title, string Content, int? Seconds) TrustPresentation(FileRequest request)
    {
        string name = request.Device;
        return request.Type switch
        {
            0 => ("前往手机进行授权", $"打开\"{name}\"允许此电脑访问手机文件", null),
            1 or 7 => (request.Type == 1 ? "手机拒绝本机访问文件" : "前往手机开启互联权限",
                $"请打开\"{name}\"的设置 > 隐私与安全 > 互联权限，授权文件权限后使用", request.Type == 1 ? 5 : null),
            2 => ("手机授权已超时/取消", "请重新尝试连接，并在手机上进行授权", null),
            3 => ("身份认证授权失败", "请重新尝试连接，并且根据提示输入正确的锁屏密码", 5),
            4 or 5 => ("跨设备访问文件", "为保证手机文件安全，建议手机设置锁屏密码，电脑设置PIN或指纹", 5),
            VerifyPin => ("启用跨设备身份认证", $"输入电脑密码或指纹以信任\"{name}\"", 60),
            8 => ("重新启用跨设备身份认证", $"距离上次访问已超过7天，请打开\"{name}\"输入锁屏密码以信任此电脑", null),
            9 => ("重新启用跨设备身份认证", $"手机状态发生变化，请打开\"{name}\"输入锁屏密码以信任此电脑", null),
            10 => ("前往手机认证", $"请打开\"{name}\"输入正确锁屏密码", null),
            12 => ("建议前往手机进行AI搜索服务授权", $"若想体验\"小米澎湃AI搜索\"，请打开\"{name}\"的全局搜索-搜索设置-设置项，同意\"AI搜索\"权限", null),
            _ => throw new InvalidDataException("未知的跨设备身份认证提示。")
        };
    }

    private void ShowTrustRequest(FileRequest request)
    {
        var (title, content, seconds) = TrustPresentation(request);
        bool Current() => !quitting && manager.Listening && trustRequest == request;
        void Verify(bool start)
        {
            if (!Current() || request.Closed || trustNotice is not { } toast) return;
            string command = start ? "startAccessAuthentication" : "cancelAuthentication";
            AnswerNotice(toast, "distributedFile.miTrust." + command, new { }, Current, () => DismissToast(toast));
        }

        if (request.Type == VerifyPin)
        {
            trustNotice = ShowToast(trustNotice, "remoteFileManagement", title, content, seconds, null,
                ("去验证", () => Verify(true)), ("取消", () => Verify(false)));
            trustNotice.CloseRequested = () => Verify(false);
        }
        else
        {
            trustNotice = ShowToast(trustNotice, "remoteFileManagement", title, content, seconds, null,
                ("知道了", () => DismissToast(trustNotice)));
        }
        trustNotice.PauseOnHover = false;
        trustNotice.Dismissed = () =>
        {
            request.Closed = true;
            trustNotice = null;
        };
    }
}
