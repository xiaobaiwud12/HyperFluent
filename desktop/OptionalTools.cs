using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using System.Text.Json;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private readonly List<OptionalTool> optionalTools = [];
    private bool closingTools;

    private Grid ComponentStatusRow(string title, string icon, Func<Task<string>> read, out Action refresh)
    {
        var button = Compact.Tool("\uE72C", $"刷新{title}状态");
        var row = Row(title, "正在检查…", button, out var detail, icon);
        async void Refresh()
        {
            if (closingTools || quitting || !button.IsEnabled) return;
            button.IsEnabled = false;
            detail.Text = "正在检查…";
            string status;
            try
            {
                status = await read();
            }
            catch (Exception error) when (IsOperationError(error))
            {
                status = $"查询失败，{error.Message}";
            }
            if (closingTools || quitting) return;
            detail.Text = status;
            button.IsEnabled = true;
        }
        refresh = Refresh;
        button.Click += (_, _) => Refresh();
        return row;
    }

    private Task StopToolDownloads()
    {
        closingTools = true;
        updateDownload?.Cancel();
        return Task.WhenAll(optionalTools.Select(tool => tool.StopWatchingAsync()).Append(updateTask));
    }

    private sealed class OptionalTool
    {
        private enum State { Installed, Downloading, Downloaded, NotInstalled, Installing }
        private readonly MainWindow owner;
        private readonly string key;
        private readonly string title;
        private readonly Button action = new() { MinWidth = 84 };
        private readonly TextBlock description;
        private readonly Action? refreshService;
        private State? state;
        private bool busy;
        private bool Replacement => key == "replacement_assistant";
        private CancellationTokenSource? watching;
        private Task operation = Task.CompletedTask;
        internal bool Downloading => watching != null;
        private bool Closing => owner.closingTools || owner.quitting;

        internal OptionalTool(MainWindow owner, string key, string title, string icon)
        {
            this.owner = owner;
            this.key = key;
            this.title = title;
            string label = key == "remote_control" ? "远程控制工具" : title;
            owner.ComputerTools.Children.Add(owner.Row(label, "正在检查…", action, out description, icon));
            if (key == "remote_control")
                owner.ComputerTools.Children.Add(owner.ComponentStatusRow("本机被控服务", icon,
                    () => Task.Run(OptionalServiceStatus.RemoteDesktop), out refreshService));
            SetAction("检查中", false);
            action.Click += (_, _) =>
            {
                if (watching != null)
                {
                    SetAction("取消中", false);
                    watching.Cancel();
                }
                else operation = RunAsync(true);
            };
        }

        private void SetAction(string label, bool enabled)
        {
            action.Content = label;
            action.IsEnabled = enabled;
            AutomationProperties.SetName(action, label + title);
        }

        private void Display(State current)
        {
            state = current;
            var (detail, label) = current switch
            {
                State.Installed => ("已安装", "打开"),
                State.Downloading => ("正在下载", Replacement ? "取消下载" : "刷新"),
                State.Downloaded => ("已下载，等待安装", "安装"),
                State.NotInstalled => ("未安装", "下载"),
                State.Installing => ("正在安装", "刷新"),
                _ => throw new InvalidDataException($"无法识别安装状态 {(int)current}。")
            };
            description.Text = detail;
            SetAction(label, true);
        }

        private async Task<State> ReadAsync() =>
            (State)(await owner.manager.BusinessAsync($"get_{key}_state", new { })).GetProperty("state").GetInt32();

        internal Task RefreshAsync()
        {
            refreshService?.Invoke();
            return RunAsync(false);
        }

        private async Task RunAsync(bool clicked)
        {
            if (busy || Closing) return;
            busy = true;
            action.IsEnabled = false;
            try
            {
                var current = await ReadAsync();
                if (Closing) return;
                if (!clicked || current != state)
                {
                    Display(current);
                    return;
                }
                switch (current)
                {
                    case State.Installed:
                        await OpenAsync();
                        break;
                    case State.Downloading when Replacement:
                        await CancelAsync();
                        break;
                    case State.NotInstalled:
                    case State.Downloaded:
                        bool download = current == State.NotInstalled;
                        string verb = download ? "下载并安装" : "安装";
                        if (!await owner.Confirm(verb + title, $"将通过小米电脑管家{verb}「{title}」，可能需要管理员权限。",
                            verb, owner.Root.XamlRoot) || Closing) return;
                        var latest = await ReadAsync();
                        if (Closing) return;
                        if (latest != current)
                        {
                            Display(latest);
                            return;
                        }
                        if (download && !await DownloadAsync())
                        {
                            if (!Closing) await CancelAsync();
                            return;
                        }
                        if (!Closing) await InstallAsync();
                        break;
                    default:
                        Display(current);
                        break;
                }
            }
            catch (Exception error) when (IsToolError(error))
            {
                if (!Closing) Failed(error);
            }
            finally
            {
                busy = false;
                if (!Closing) action.IsEnabled = true;
            }
        }

        private static bool IsToolError(Exception error) => error is IOException or InvalidOperationException
            or System.ComponentModel.Win32Exception or Thrift.TException or TimeoutException or OperationCanceledException
            or JsonException or InvalidDataException or KeyNotFoundException or FormatException or OverflowException
            or UnauthorizedAccessException or System.Runtime.InteropServices.COMException;

        private void Failed(Exception error)
        {
            state = null;
            description.Text = error is OperationCanceledException or TimeoutException
                ? "等待原厂响应超时，请刷新状态。" : error.Message;
            SetAction("刷新", true);
        }

        private async Task OpenAsync()
        {
            var data = await owner.manager.BusinessAsync("open_" + key, new { });
            if (Closing) return;
            int result = data.GetProperty("state").GetInt32();
            if (result == (Replacement ? 0 : 1))
            {
                Display(State.Installed);
                return;
            }
            var current = await ReadAsync();
            if (Closing) return;
            Display(current);
            description.Text = (Replacement, result) switch
            {
                (false, -1) or (true, 1) => "未找到已安装的应用。",
                (false, -2) or (true, 2) => "应用未能启动，请重试。",
                (true, 3) => "已启动，请在换机助手中更新。",
                _ => $"原厂返回未知启动状态 {result}。"
            };
        }

        private async Task<bool> DownloadAsync()
        {
            using var source = new CancellationTokenSource();
            watching = source;
            state = State.Downloading;
            description.Text = "正在下载…";
            SetAction(Replacement ? "取消下载" : "下载中", Replacement);
            var progress = new Progress<int>(value =>
            {
                if (!Closing && watching == source && !source.IsCancellationRequested) description.Text = $"正在下载 {value}%";
            });
            try
            {
                await owner.manager.DownloadToolAsync(key, progress, source.Token);
                return !source.IsCancellationRequested;
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested)
            {
                return false;
            }
            finally
            {
                watching = null;
            }
        }

        internal Task StopWatchingAsync()
        {
            if (watching == null) return Task.CompletedTask;
            watching.Cancel();
            return operation;
        }

        private async Task CancelAsync()
        {
            await owner.manager.BusinessReplyAsync("cancel_download_" + key, new { });
            if (Closing) return;
            var current = await ReadAsync();
            if (Closing) return;
            Display(current);
        }

        private async Task InstallAsync()
        {
            state = State.Installing;
            SetAction("安装中", false);
            description.Text = "正在安装…";
            string? failure = null;
            try
            {
                await owner.manager.BusinessReplyAsync("install_" + key, new { }, 13 * 60);
            }
            catch (Exception error) when (IsToolError(error))
            {
                failure = error is OperationCanceledException or TimeoutException ? "等待安装响应超时。" : error.Message;
            }
            if (Closing) return;
            var current = await ReadAsync();
            for (int retry = 0; !Closing && !Replacement && retry < 4 && current == State.Installing; retry++)
            {
                await Task.Delay(1000);
                if (Closing) return;
                current = await ReadAsync();
            }
            if (Closing) return;
            Display(current);
            if (current is State.NotInstalled or State.Downloaded)
                description.Text = failure ?? "安装未完成，请重试。";
        }
    }
}
