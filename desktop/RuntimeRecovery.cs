using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private RuntimeFile? resumeAfterRepair;
    private bool NeedsRecovery => !manager.Ready && RuntimePresent;
    private const string AllowManagerLabel = "确认修改并继续运行";
    private const string ManagerWarning = "此 DLL 未通过小米签名校验，加载时可能执行第三方代码。请确认修改来源可信。" +
        "只为当前用户记住此版本和位置的文件，内容变化后需重新确认。";
    private string RuntimeCheckResult => manager.UsesModifiedManager
        ? "已放行你确认的 XiaomiPCManager.dll，其他必需组件校验通过。"
        : "完整运行时校验通过。";

    private static void ForgetFingerprint(RuntimeFile target)
    {
        if (Registry.GetValue(Preferences, target.Preference, null) == null) return;
        using var key = Registry.CurrentUser.OpenSubKey(PreferencesPath, writable: true);
        key?.DeleteValue(target.Preference, throwOnMissingValue: false);
    }

    private async void RecoverRuntime(object sender, RoutedEventArgs args) =>
        await Execute(CheckRuntime);

    private async Task ApproveManager(RuntimeFile.ConfirmationRequired change)
    {
        ThrowIfExiting();
        var target = change.Target;
        if (target != ManagerRuntime.Target)
            throw new InvalidOperationException("安装位置已变化，请重新检查。");
        await Task.Run(() => target.Approve(change.Digest, value => Registry.SetValue(Preferences, target.Preference, value)));
    }

    private async Task ConnectWithConfirmation()
    {
        try { await manager.ConnectAsync(); }
        catch (RuntimeFile.ConfirmationRequired change)
        {
            var target = change.Target;
            if (!await Confirm("是否使用修改过的 XiaomiPCManager.dll？",
                $"{target.Source} · {target.Profile.Version}\n{target.FilePath}\n\n{ManagerWarning}\n\nSHA-256\n{change.Digest}",
                AllowManagerLabel, Root.XamlRoot)) throw;
            await ApproveManager(change);
            await manager.ConnectAsync();
        }
    }

    private async Task CheckRuntime()
    {
        var target = ManagerRuntime.Target;
        while (!ExitPending)
        {
            if (target != ManagerRuntime.Target)
                throw new InvalidOperationException("安装位置已变化，请重新检查。");
            string failure;
            RuntimeFile.ConfirmationRequired? change;
            try
            {
                await manager.ConnectAsync();
                break;
            }
            catch (Exception error) when (!manager.Ready && IsOperationError(error))
            {
                failure = error.Message;
                change = error as RuntimeFile.ConfirmationRequired;
            }
            ThrowIfExiting();
            string? digest = null;
            try { digest = change?.Digest ?? await Task.Run(target.ReadDigest); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                failure += $"\n无法读取文件 · {error.Message}";
            }

            var body = new StackPanel { Spacing = 10 };
            void Note(string text) => body.Children.Add(new TextBlock
            {
                Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true
            });
            void Option(string title, Action run)
            {
                var button = new Button { Content = title };
                button.Click += (_, _) => run();
                body.Children.Add(button);
            }
            Note($"{target.Source} · {target.Profile.Version}\n{target.FilePath}");
            Note(failure);
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot, RequestedTheme = Root.RequestedTheme,
                Title = "运行时校验未通过", Content = new ScrollViewer { Content = body, MaxHeight = 420 },
                SecondaryButtonText = "重新检查", CloseButtonText = "暂不处理",
                DefaultButton = ContentDialogButton.Close
            };
            var saved = RuntimeFile.Parse(target.Saved);
            bool changed = digest != null && target.Changed(digest);
            DiagnosticHistory.Record(DiagnosticStep.ManagerDll, digest switch
            {
                null => DiagnosticResult.Unreadable,
                RuntimeFile.Missing => DiagnosticResult.Missing,
                _ => changed ? DiagnosticResult.Changed : DiagnosticResult.Same
            });
            if (digest == RuntimeFile.Missing) Note("未找到 XiaomiPCManager.dll。");
            else if (changed)
            {
                Note($"文件与同版本原包不同。当前 SHA-256\n{digest}");
                if (saved is { } previous)
                    Note(previous.Digest == digest
                        ? $"与上次记录的文件一致（{previous.Time.LocalDateTime:g}）。"
                        : $"文件已再次变化。上次记录（{previous.Time.LocalDateTime:g}）\n{previous.Digest}");
                if (change != null) Note(ManagerWarning);
            }
            else if (digest != null) Note("此 DLL 的内容与原包一致。请核对上述错误后重试。");

            bool allow = false, forget = false;
            if (change != null)
                Option(AllowManagerLabel, () => { allow = true; dialog.Hide(); });
            if (saved != null)
                Option(saved.Value.Allowed ? "撤销上次放行" : "忘记上次记录", () => { forget = true; dialog.Hide(); });
            if (target.Official)
            {
                if (!Configuring && ConfiguredMode == TakeoverMode && changed)
                    Note("若由 MIPCPlus 修改，请先退出原版管家，在「设置 → MIPCPlus 外部补丁 → 功能解锁」中检查与还原。");
                Note("此处不会覆盖原版管家目录。原版安装不一定提供 Windows「修复」选项；也可使用原工具还原后重新检查。");
                dialog.PrimaryButtonText = "打开已安装的应用";
            }
            else if (changed || digest == RuntimeFile.Missing)
            {
                Note("可从同版本的小米原始安装包恢复这个文件，保留其他文件和备份。");
                dialog.PrimaryButtonText = "选择原包修复";
            }
            var result = await dialog.ShowAsync();
            ThrowIfExiting();
            if (target != ManagerRuntime.Target)
                throw new InvalidOperationException("安装位置已变化，请重新检查。");
            if (allow && change != null)
            {
                await ApproveManager(change);
                continue;
            }
            if (forget)
            {
                ForgetFingerprint(target);
                continue;
            }
            if (result == ContentDialogResult.Secondary) continue;
            if (result != ContentDialogResult.Primary) return;
            if (target.Official)
            {
                if (!await Windows.System.Launcher.LaunchUriAsync(new Uri("ms-settings:appsfeatures")))
                    throw new InvalidOperationException("请手动打开 Windows 设置 → 应用 → 已安装的应用。");
                return;
            }
            using var package = await ChooseInstaller(this);
            if (package == null) return;
            if (!await Confirm("还原 XiaomiPCManager.dll？",
                $"{package.Publisher} · {package.Version}\n{package.FilePath}\n\n将请求管理员权限，仅写入以下文件。现有修改会被替换，其他文件和 .orig.bak 备份保留。\n{target.FilePath}\n\n还原后将重新验证完整运行时。",
                "还原并验证", Root.XamlRoot)) return;
            if (digest == null || !changed && digest != RuntimeFile.Missing)
                throw new InvalidOperationException("未能确认文件缺失或内容有变化，请重新检查。");
            if (ManagerRuntime.Target != target || manager.OwnsHost ||
                manager.ProcessStatus("XiaomiPCManager") != "未运行" ||
                manager.ProcessStatus(@"MiSmartShare\MiSmartShareHost") != "未运行")
                throw new InvalidOperationException("请核对安装位置，退出管家并停止互联后重试。");
            await manager.RepairManagerAsync(package.FilePath, digest);
        }
        ThrowIfExiting();
        LoadMipcPlusSettings();
        Show(RuntimeCheckResult, InfoBarSeverity.Success);
        if (resumeAfterRepair == target && !Configuring)
        {
            resumeAfterRepair = null;
            await RestoreIndependentShare();
        }
        else if (manager.UsesModifiedManager && !Configuring && !localView && !manager.OwnsHost &&
            (!manager.ManagedRuntime || ServicesReady))
            await StartLoginShare();
    }
}
