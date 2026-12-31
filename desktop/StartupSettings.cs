using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private async void ExpandStartup(Expander sender, ExpanderExpandingEventArgs args) =>
        await Execute(() => LoadStartup((StackPanel)sender.Content));

    private Grid StartupRow(StackPanel rows)
    {
        const string title = "登录后启动互联";
        string? target;
        try { target = ShellIntegration.StartupTarget(); }
        catch (InvalidOperationException error)
        {
            return Row(title, error.Message, new TextBlock { Text = "未接管" }, out _, "warning");
        }
        if (target != null && !string.Equals(target, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
        {
            var migrate = new Button { Content = "更新启动项" };
            migrate.Click += async (_, _) => await Execute(async () =>
            {
                if (!await AllowShare()) return;
                UpdateStartupTarget(target, true);
                await LoadStartup(rows);
                Show("登录启动项已指向当前版本。", InfoBarSeverity.Success);
            });
            return Row(title, $"当前指向其他目录：{target}", migrate, out _, "runtime");
        }
        return SwitchRow(title, manager.ManagedRuntime
            ? "登录 Windows 后在后台启动 HyperFluent。请同时确保互联服务随系统启动，最长等待 3 分钟。"
            : "登录 Windows 后在后台启动 HyperFluent。",
            target != null, async value =>
            {
                if (value && !await AllowShare()) return false;
                UpdateStartupTarget(target, value);
                target = value ? Environment.ProcessPath : null;
                return value;
            }, "connection");
    }

    private void AddServiceStartup(StackPanel rows)
    {
        var host = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        rows.Children.Add(host);
        Render();

        void Render()
        {
            var targets = ManagerRuntime.Interconnect.Except(manager.LanServices).ToArray();
            string title = manager.LanServices.Count == 0 ? "随系统启动互联服务" : "随系统启动管家服务和设备框架";
            if (!targets.All(manager.StartupModes.ContainsKey))
            {
                host.Content = Row(title, "部分服务未注册或属于其他安装，请在「组件」中检查。", new TextBlock(), out _, "warning");
                return;
            }
            var modes = targets.ToDictionary(name => name, name => manager.StartupModes[name]);
            int automatic = modes.Values.Count(mode => mode == 2);
            string scope = manager.LanServices.Count == 0 ? "" : "不更改局域网修复管理的服务。";
            host.Content = SwitchRow(title, $"已设为自动：{automatic} / {targets.Length} 项。{scope}关闭改为手动，不停止当前服务。更改需要管理员权限。",
                automatic == targets.Length, async enabled =>
                {
                    try
                    {
                        await manager.RefreshServicesAsync();
                        if (!targets.SequenceEqual(ManagerRuntime.Interconnect.Except(manager.LanServices)) ||
                            modes.Any(pair => !manager.StartupModes.TryGetValue(pair.Key, out int mode) || mode != pair.Value))
                            throw new InvalidOperationException("服务启动设置已变化，未修改。请核对后重试。");
                        await manager.ManageAsync(enabled ? "automatic" : "manual", targets);
                        return enabled;
                    }
                    finally { Render(); }
                }, "services");
        }
    }

    private Task LoadStartup() => LoadStartup(StartupRows);

    private static string RuntimeSourceSummary()
    {
        string root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "MI", "XiaomiPCManager");
        var official = ManagerRuntime.Versions.Select(version => Path.Combine(root, version))
            .Where(path => File.Exists(Path.Combine(path, "XiaomiPCManager.exe"))).ToArray();
        var managed = ManagerRuntime.Versions.Select(ManagerRuntime.ManagedPath).Where(Directory.Exists).ToArray();
        var lines = new List<string>();
        bool transferred = HasStartupTransfer;
        if (transferred)
        {
            try
            {
                var transfer = ReadStartupTransfer();
                lines.Add($"接管时的原版目录：{transfer.Source}");
                lines.Add(transfer.AddedTarget == null ? "当前未记录新增的登录入口。" : $"接管记录中的登录入口：{transfer.AddedTarget}");
                if (!official.Contains(transfer.Source, StringComparer.OrdinalIgnoreCase))
                    lines.Add("当前未检测到匹配的原版入口。请在恢复前核对安装位置和访问权限。");
            }
            catch (Exception error) when (error is InvalidDataException or System.Text.Json.JsonException)
            {
                lines.Add("无法读取接管记录。恢复启动项或卸载前请核对原版安装位置和登录设置。");
            }
        }
        if (transferred || official.Length > 0 && managed.Length > 0)
        {
            foreach (string path in official) lines.Add($"检测到原版入口：{path}");
            foreach (string path in managed) lines.Add($"检测到托管目录：{path}");
            if (official.Length > 0 && managed.Length > 0)
                lines.Add("检测到原版管家和托管目录。卸载前请在确认页核对原版保留项及托管服务、驱动的清理范围。");
        }
        return string.Join("\n", lines);
    }

    private static void AddRuntimeSources(StackPanel rows)
    {
        string summary = RuntimeSourceSummary();
        if (summary.Length > 0)
            rows.Children.Add(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
    }

    private Grid KeepRunningRow() => SwitchRow("关闭窗口后保持互联", "关闭主窗口时将独立互联收起到托盘，可从托盘菜单退出。",
        background || Configuring && DefaultToTray, value =>
        {
            Registry.SetValue(Preferences, "KeepRunning", value ? 1 : 0);
            background = value;
            return Task.FromResult(background);
        }, "devices");

    private async Task LoadStartup(StackPanel rows)
    {
        rows.Children.Clear();
        AddRuntimeSources(rows);
        if (!Configuring && localView)
        {
            if (HasStartupTransfer) rows.Children.Add(StartupTransferRow(true));
            else StartupSettings.Visibility = Visibility.Collapsed;
            return;
        }
        rows.Children.Add(StartupRow(rows));
        rows.Children.Add(KeepRunningRow());
        if (manager.ManagedRuntime)
        {
            await manager.RefreshServicesAsync();
            AddServiceStartup(rows);
        }
        if (Configuring) return;
        rows.Children.Add(SwitchRow("退出前确认", "从托盘菜单退出 HyperFluent 时显示确认窗口。",
            ConfirmTrayExit, value =>
            {
                Registry.SetValue(Preferences, "ConfirmTrayExit", value ? 1 : 0);
                return Task.FromResult(ConfirmTrayExit);
            }, "exit"));
        rows.Children.Add(SwitchRow("双击托盘图标打开主窗口", "单击 HyperFluent 图标可打开或收起控制中心。",
            DoubleClickOpensWindow, enabled =>
            {
                Registry.SetValue(Preferences, "TrayDoubleClick", enabled ? 1 : 0);
                return Task.FromResult(DoubleClickOpensWindow);
            }, "controlCenter"));
        if (HasStartupTransfer)
        {
            rows.Children.Add(StartupTransferRow(true));
            return;
        }
        if (!manager.Ready) return;
        var original = await ReadManagerStartup();
        if (original && manager.OfficialRuntime && Registry.GetValue(Preferences, "SetupMode", null) as string == TakeoverMode)
            rows.Children.Add(StartupTransferRow(false));
        rows.Children.Add(SwitchRow("小米电脑管家开机自启动", "更改原版管家设置，不影响上方的 HyperFluent 启动项。独立互联时建议保持关闭。",
            original, async value =>
            {
                if (await ReadManagerStartup() != original)
                    throw new InvalidOperationException("原版启动设置已变化，请刷新后再试。");
                await manager.SetManagerStartupAsync(value);
                original = await ReadManagerStartup();
                return original;
            }, "runtime"));
    }

    private async Task<bool> ReadManagerStartup() =>
        (await manager.BusinessAsync("get_auto_start_enabled", new { })).GetProperty("on_off").GetInt32() switch
        {
            1 => true,
            0 => false,
            _ => throw new InvalidDataException("小米电脑管家返回了未知的启动状态。")
        };
}
