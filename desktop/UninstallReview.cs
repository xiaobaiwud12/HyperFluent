using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Win32;
using System.Diagnostics;
using System.Security.Principal;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    internal async void ExitForMaintenance()
    {
        if (quitting) return;
        if (Busy.IsActive || closingTools || updatingExtension)
        {
            maintenanceRequested = true;
            return;
        }
        try
        {
            if (manager.Listening) await RequireIdleShare();
            if (manager.OwnsHost) await manager.StopShareAsync();
            await ExitFromTray();
        }
        catch (Exception error) when (IsOperationError(error))
        {
            quitting = false;
            Activate();
            Show(error.Message, InfoBarSeverity.Error);
        }
    }

    private static async Task CloseInstalledApp()
    {
        var primary = AppInstance.FindOrRegisterForKey("HyperFluent.Desktop");
        if (primary.IsCurrent) return;
        using var app = Process.GetProcessById((int)primary.ProcessId);
        if (!string.Equals(app.MainModule!.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请先从托盘退出正在运行的 HyperFluent。");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await primary.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs()).AsTask(timeout.Token);
        await app.WaitForExitAsync(timeout.Token);
    }

    private async Task RemoveIntegration(StartupRestore? restore)
    {
        if (HasStartupTransfer != (restore != null))
            throw new InvalidOperationException("启动项记录已变化，请重新检查。");
        if (restore != null) await ApplyStartupRestore(restore);
        else if (ShellIntegration.StartupTarget() is { } target &&
            string.Equals(target, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            ShellIntegration.SetStartup(target, false);
        if (FindExtension() is { } extension && OwnsExtension(extension))
            await SetExtension(false, extension, "");
        if (ShellIntegration.CurrentSendShortcut() == true)
        {
            ShellIntegration.SendToEnabled = false;
            if (ShellIntegration.CurrentSendShortcut() != null) throw new IOException("发送到快捷方式仍然存在。");
        }
    }

    private async Task SignOutManagedAccount()
    {
        async Task<XiaomiProfile> Query() => XiaomiProfile.Parse(await manager.BusinessAsync("get_login_info", new { }));
        var current = await Query();
        if (!current.LoggedIn) return;
        if (current.Id == null || (await Query()).Id != current.Id)
            throw new InvalidOperationException("小米账号状态发生变化，未退出。请核对后重试。");
        await manager.RequestLogoutAsync();
        if ((await Query()).LoggedIn)
            throw new InvalidOperationException("未能确认小米账号已退出，请在设置中退出后重试。");
    }

    internal async Task<int> CompleteUninstall(bool silent)
    {
        Title = "卸载 HyperFluent";
        var status = new TextBlock { Text = "正在识别原版管家、接管记录和托管运行时…", TextWrapping = TextWrapping.Wrap };
        var progress = new ProgressBar { IsIndeterminate = true };
        var panel = new StackPanel { Spacing = 16, MaxWidth = 430, Margin = new Thickness(28),
            VerticalAlignment = VerticalAlignment.Center, Children = { status, progress } };
        Grid.SetRow(panel, 1);
        Root.Children.Add(panel);
        bool applying = false;
        AppWindow.Closing += (_, args) =>
        {
            args.Cancel = true;
            if (!applying)
            {
                Environment.ExitCode = 1602;
                Application.Current.Exit();
            }
        };
        if (!silent)
        {
            double scale = GetDpiForWindow(handle) / 96d;
            var bounds = AppWindow.Size;
            var origin = AppWindow.Position;
            int width = (int)(560 * scale);
            int height = (int)(430 * scale);
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(origin.X + (bounds.Width - width) / 2,
                origin.Y + (bounds.Height - height) / 2, width, height));
            var loaded = new TaskCompletionSource();
            panel.Loaded += (_, _) => loaded.TrySetResult();
            Activate();
            await loaded.Task;
        }
        async Task Notice(string title, string detail)
        {
            if (silent) return;
            progress.IsIndeterminate = false;
            await new ContentDialog { XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
                Title = title, Content = detail, CloseButtonText = "知道了" }.ShowAsync();
        }
        try
        {
            if (silent && !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                return 1603;
            static bool Interrupted(string version) => File.Exists(
                Path.Combine(Path.GetDirectoryName(ManagerRuntime.ManagedPath(version))!, ".removing-" + version));
            var managed = ManagerRuntime.Versions.Where(version => Directory.Exists(ManagerRuntime.ManagedPath(version)) ||
                Interrupted(version)).ToArray();
            StartupRestore? restore = null;
            if (HasStartupTransfer)
            {
                manager.SelectVersion(Path.GetFileName(ReadStartupTransfer().Source));
                restore = await PreviewStartupRestore();
            }
            bool official = restore is { Detach: false } || ConfiguredMode is TakeoverMode or CoexistMode;
            if (!official && managed.Length > 1)
                throw new InvalidOperationException("检测到多个托管运行时，请在组件页核对后再卸载。");
            bool removeRuntime = !official && managed.Length == 1;
            if (managed.Any(Interrupted) && !removeRuntime)
                throw new InvalidOperationException("存在未完成的运行时卸载，请先核对运行方式和原安装目录。");
            if (removeRuntime) manager.SelectVersion(managed[0]);
            progress.IsIndeterminate = false;
            status.Text = "请确认卸载范围。";
            string scope = removeRuntime
                ? $"将退出托管的小米账号，可能影响本机同账号应用。清理本次部署的授权、缓存、日志和设置，移除小米 {ManagerRuntime.Version} 托管服务、驱动、直连规则和运行时。可能需要重启。"
                : "保留原版管家及其服务和驱动。";
            bool resume = removeRuntime && Interrupted(ManagerRuntime.Version);
            if (resume) scope = "将核对上次卸载记录及同版本原包，继续移除托管组件并保留修改过的文件。";
            if (restore != null) scope += "\n" + restore.Changes;
            if (!removeRuntime && managed.Length != 0) scope += "\n当前使用原版，保留另存的托管运行时。";
            if (!removeRuntime) scope += "保留原版账号及其数据。";
            if (removeRuntime && !silent) scope += RuntimeBackupNotice(ManagerRuntime.Managed);
            if (!silent && !await Confirm("卸载 HyperFluent？", scope +
                "\n\n移除 HyperFluent 设置、系统入口和可核实的下载缓存。保留接收文件、自备安装包和无法确认归属的数据。", "完整卸载"))
                return 1602;

            applying = true;
            int stage = 0;
            int count = resume ? 8 : removeRuntime ? 9 : 4;
            progress.Maximum = count;
            void Step(string label)
            {
                progress.Value = stage++;
                status.Text = $"{stage}/{count} · {label}";
            }
            Step("等待 HyperFluent 退出并释放互联宿主");
            await CloseInstalledApp();
            bool restart = false;
            if (removeRuntime)
            {
                Step($"核对小米 {ManagerRuntime.Version} 原始安装包");
                bool cached = File.Exists(InstallerPackage.CachePath);
                if (!cached && silent) return 1603;
                using var source = cached ? await InstallerPackage.OpenAsync(InstallerPackage.CachePath,
                    new Progress<(string Label, int? Percent)>(step =>
                    {
                        if (stage == 2) status.Text = $"{stage}/{count} · {step.Label}";
                    }), CancellationToken.None)
                    : await ChooseInstaller();
                if (source == null) return 1602;
                Step("核对托管目录、原包、组件和驱动归属");
                if (Directory.Exists(ManagerRuntime.Managed))
                {
                    await manager.PrepareManagedRemovalAsync();
                    if (manager.UsesModifiedManager)
                        throw new InvalidOperationException("完整卸载需要小米签名原件，请先从「检查与修复」还原 XiaomiPCManager.dll。");
                }
                var preview = await ManagerRuntime.PreviewRemovalAsync(source.FilePath);
                if (resume != preview.GetProperty("resuming").GetBoolean())
                    throw new InvalidOperationException("卸载记录已变化，请重新确认。");
                var installed = DateTime.FromFileTimeUtc(preview.GetProperty("installed").GetInt64());
                bool ownsAccount = preview.GetProperty("ownedAccount").GetBoolean();
                if (!resume)
                {
                    Step("核对 MiService 归属并退出托管的小米账号");
                    if (manager.Services["MiService"] is not ("running" or "stopped" or "missing" or "external"))
                        throw new InvalidOperationException("账号服务正在切换状态，请稍后重试。");
                    ownsAccount = manager.Services["MiService"] is "running" or "stopped";
                    if (ownsAccount)
                    {
                        if (!await ManagerRuntime.ClientsRegisteredAsync())
                            throw new InvalidOperationException("无法确认小米账号服务的安装登记，请先在设置中补全账号组件。");
                        if (manager.Services["MiService"] == "stopped") await manager.ManageAsync("start", "MiService");
                        await SignOutManagedAccount();
                    }
                }
                Step("启动托管运行时清理程序");
                manager.ReportStep = (current, total, label) =>
                {
                    progress.Value = stage - 1 + (current - 1d) / total;
                    status.Text = $"{stage}/{count} · 运行时清理 {current}/{total} · {label}";
                };
                restart = await manager.RemoveManagedAsync(source.FilePath);
                manager.ReportStep = null;
                Step("清理本次部署的互联缓存和授权");
                ManagedUserData.Remove(installed, ManagerRuntime.Version, ownsAccount);
            }
            Step("恢复开机启动设置，移除互传右键扩展和「发送到」快捷方式");
            await RemoveIntegration(restore);
            Step("核对并删除由 HyperFluent 下载的安装包");
            foreach (string version in ManagerRuntime.Versions)
            {
                bool pending = restart && version == ManagerRuntime.Version;
                if ((pending || !Directory.Exists(ManagerRuntime.ManagedPath(version))) && File.Exists(InstallerCache.Location(version))
                    && InstallerCache.OwnedDownload(version) is { } identity)
                    InstallerCache.RemoveDownload(version, identity, pending);
            }
            Step("移除当前用户的 HyperFluent 注册表设置");
            Registry.CurrentUser.DeleteSubKeyTree(PreferencesPath, throwOnMissingSubKey: false);
            progress.Value = count;
            status.Text = "清理完成，交由 Windows Installer 移除应用本体。";
            if (restart) await Notice("卸载后请重启电脑", "Windows 将在重启后清理受保护的服务、驱动或被占用的日志和程序文件。请先重启，再安装小米电脑管家或重新部署互联。");
            return restart ? 3010 : 0;
        }
        catch (Exception error) when (IsOperationError(error))
        {
            await Notice("卸载未完成", status.Text + "\n" + (error is OperationCanceledException
                ? "操作超时，请检查小米账号状态和互联任务后重试。" : error.Message) + "\n应用本体将保留，已完成的清理不会撤销。");
            return 1603;
        }
    }
}
