using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private const string LoginHint = "检查小米账号与互联服务的登录状态。";
    private string? loginHealth;
    private readonly HashSet<TextBlock> loginDetails = [];

    private void SetLoginHealth(string? message)
    {
        loginHealth = message;
        foreach (var detail in loginDetails) detail.Text = message ?? LoginHint;
    }

    private void ThrowIfExiting()
    {
        if (ExitPending) throw new OperationCanceledException("正在退出 HyperFluent。");
    }

    private async Task StartLoginShare(bool retryHost = false)
    {
        if (retryHost)
        {
            await ShareHostStartup.StartOnLoginAsync(manager.StartShareAsync, async () =>
            {
                await Task.Delay(loginWait.Interval);
                ThrowIfExiting();
                await manager.ConnectAsync();
                ThrowIfExiting();
                DiagnosticHistory.Record(DiagnosticStep.HostRetry, DiagnosticResult.Started);
            });
        }
        else await manager.StartShareAsync();
        if (ExitPending || !manager.Listening || !manager.ManagedRuntime || AccountServiceUnavailable) return;
        if (await CheckLogin() is not null)
            ShowToast(null, "account", "互联账号初始化异常", "点击打开组件，检查是否需要恢复。", 6, ViewComponents);
    }

    private async Task<uint?> CheckLogin()
    {
        var result = await DiagnosticHistory.Track(DiagnosticStep.LoginCheck, CheckLoginCore, item => item.Outcome);
        return result.Pid;
    }

    private async Task<(uint? Pid, DiagnosticResult Outcome)> CheckLoginCore()
    {
        SetLoginHealth(null);
        await manager.RefreshServicesAsync();
        ThrowIfExiting();
        if (ManagerRuntime.Interconnect.Any(name => manager.Services[name] != "running"))
            throw new InvalidOperationException("请先在「组件」启用互联服务。");
        if (AccountServiceUnavailable)
            throw new InvalidOperationException("请先启用小米账号服务。仅使用互传可跳过登录自检。");
        await ReadAccountDevices();
        if (signedIn != true)
        {
            SetLoginHealth(signedIn == false ? "小米账号未就绪，请在设置中确认登录。" : "无法确认账号状态。");
            return (null, signedIn == false ? DiagnosticResult.NotReady : DiagnosticResult.Unknown);
        }
        var result = await Task.Run(ContinuityLogin.Check);
        ThrowIfExiting();
        SetLoginHealth(result.Signal switch
        {
            LoginSignal.Ready => "互联服务已收到登录信号。",
            LoginSignal.SignedOut => "互联服务收到退出信号，请确认账号状态。",
            LoginSignal.Stalled => "互联服务初始化异常。",
            _ => "当前服务日志没有明确的登录结果。"
        });
        return (result.Signal == LoginSignal.Stalled ? result.Pid : null, result.Signal switch
        {
            LoginSignal.Ready => DiagnosticResult.Ready,
            LoginSignal.SignedOut => DiagnosticResult.SignedOut,
            LoginSignal.Stalled => DiagnosticResult.Stalled,
            _ => DiagnosticResult.Unknown
        });
    }

    private Grid LoginCheckRow()
    {
        var action = new Button { Content = "检查" };
        AutomationProperties.SetName(action, "检查互联登录状态");
        var row = Row("互联登录自检", loginHealth ?? LoginHint, action, out var detail);
        detail.Loaded += (_, _) =>
        {
            detail.Text = loginHealth ?? LoginHint;
            loginDetails.Add(detail);
        };
        detail.Unloaded += (_, _) => loginDetails.Remove(detail);
        action.Click += async (_, _) => await Execute(async () =>
        {
            try
            {
                uint? pid = await CheckLogin();
                if (!pid.HasValue) return;
                if (manager.MipcLanRecord != null) throw new InvalidOperationException(ManagerRuntime.MipcLanHint);
                if (!manager.Listening)
                    throw new InvalidOperationException("请先退出原版管家并启动独立互联，再检查恢复。");
                if (!await Confirm("恢复互联登录", "将重新检查异常，确认后重启四项托管互联服务及独立宿主。现有连接可能中断，需要管理员权限。不会退出小米账号。",
                    "检查并恢复", action.XamlRoot)) return;
                await Task.Delay(TimeSpan.FromSeconds(2));
                if (await CheckLogin() != pid || !manager.Listening)
                {
                    Show("服务或登录状态已变化，未重启服务。");
                    return;
                }
                if (manager.MipcLanRecord != null) throw new InvalidOperationException(ManagerRuntime.MipcLanHint);
                await RequireIdleShare();
                await manager.StopShareAsync();
                try
                {
                    await manager.RecoverLoginAsync(pid.Value);
                }
                finally
                {
                    if (ManagerRuntime.Interconnect.All(name => manager.Services[name] == "running"))
                    {
                        await manager.StartShareAsync();
                        if (Features.Visibility == Microsoft.UI.Xaml.Visibility.Visible) loadPending = true;
                        if (quickWindow != null && quickFiles == null && quickPage == "connection")
                            await LoadInterconnectSettings("connection", quickSettings);
                    }
                }
                await CheckLogin();
                Show($"互联服务已重启。{loginHealth}");
            }
            finally
            {
                if (!quitting && loginHealth == null) SetLoginHealth("检查未完成，请核对服务状态。");
            }
        });
        return row;
    }
}
