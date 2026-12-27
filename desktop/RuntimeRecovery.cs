using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private RuntimeFile? resumeAfterRepair;
    private bool NeedsRecovery => !manager.Ready && RuntimePresent;

    private static void ForgetFingerprint(RuntimeFile target)
    {
        if (Registry.GetValue(Preferences, target.Preference, null) == null) return;
        using var key = Registry.CurrentUser.OpenSubKey(PreferencesPath, writable: true);
        key?.DeleteValue(target.Preference, throwOnMissingValue: false);
    }

    private async void RecoverRuntime(object sender, RoutedEventArgs args) =>
        await Execute(CheckRuntime);

    private async Task CheckRuntime()
    {
        var target = ManagerRuntime.Target;
        while (!ExitPending)
        {
            if (target != ManagerRuntime.Target)
                throw new InvalidOperationException("安装位置已变化，请重新检查。");
            string failure;
            try
            {
                await manager.ConnectAsync();
                break;
            }
            catch (Exception error) when (!manager.Ready && IsOperationError(error))
            {
                failure = error.Message;
            }
            ThrowIfExiting();
            string? digest = null;
            try { digest = await Task.Run(target.ReadDigest); }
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
            var saved = RuntimeFile.Parse(Registry.GetValue(Preferences, target.Preference, null) as string);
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
                        ? $"与上次确认的文件一致（{previous.Time.LocalDateTime:g}）。"
                        : $"文件在确认后再次变化。上次确认（{previous.Time.LocalDateTime:g}）\n{previous.Digest}");
                Note("指纹只能用于比较文件变化，无法证明来源。记录后仍须通过小米签名校验才能连接。");
            }
            else if (digest != null) Note("此 DLL 的内容与原包一致。请核对上述错误后重试。");

            bool record = false, forget = false;
            if (changed && saved?.Digest != digest)
                Option("我修改过此文件，记录当前指纹", () => { record = true; dialog.Hide(); });
            if (saved != null)
                Option("忘记上次确认", () => { forget = true; dialog.Hide(); });
            if (target.Official)
            {
                Note("可在 Windows 的已安装应用中找到小米电脑管家，选择「修改」或「修复」。如无此选项，请使用同版本原厂安装器修复，再回来重新检查。HyperFluent 不会写入原版目录。");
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
            if (record)
            {
                if (await Confirm("记录当前指纹？", $"只在当前用户下保存此文件的 SHA-256 和时间。如有旧记录将替换。此操作不会放行未通过验证的文件。\n\n{digest}", "记录", Root.XamlRoot))
                    await Task.Run(() => target.ConfirmFingerprint(digest!, value => Registry.SetValue(Preferences, target.Preference, value)));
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
        Show("完整运行时校验通过。", InfoBarSeverity.Success);
        if (resumeAfterRepair == target && !Configuring)
        {
            resumeAfterRepair = null;
            await RestoreIndependentShare();
        }
    }
}
