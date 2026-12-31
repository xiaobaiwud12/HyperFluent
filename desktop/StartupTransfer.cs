using System.Text.Json;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Win32;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private sealed record StartupTransfer(string Source, string? AddedTarget);
    private const string TransferKey = "StartupTransfer";
    private static bool HasStartupTransfer => Registry.GetValue(Preferences, TransferKey, null) != null;

    private static StartupTransfer ReadStartupTransfer()
    {
        const string invalid = "无法读取启动项接管记录，未修改启动项。";
        if (Registry.GetValue(Preferences, TransferKey, null) is not string json)
            throw new InvalidDataException(invalid);
        StartupTransfer? transfer;
        try { transfer = JsonSerializer.Deserialize<StartupTransfer>(json); }
        catch (JsonException) { throw new InvalidDataException(invalid); }
        if (transfer is not { Source.Length: > 0 } || !Path.IsPathFullyQualified(transfer.Source))
            throw new InvalidDataException(invalid);
        return transfer with { Source = Path.TrimEndingDirectorySeparator(transfer.Source) };
    }

    private static void SaveStartupTransfer(StartupTransfer transfer) =>
        Registry.SetValue(Preferences, TransferKey, JsonSerializer.Serialize(transfer));

    private static void UpdateStartupTarget(string? previous, bool enabled)
    {
        var transfer = HasStartupTransfer ? ReadStartupTransfer() : null;
        ShellIntegration.SetStartup(previous, enabled);
        if (transfer?.AddedTarget != null && string.Equals(transfer.AddedTarget, previous, StringComparison.OrdinalIgnoreCase))
            SaveStartupTransfer(transfer with { AddedTarget = enabled ? Environment.ProcessPath : null });
    }

    private Grid StartupTransferRow(bool restore)
    {
        var button = new Button { Content = restore ? "恢复启动项" : "接管启动项" };
        button.Click += async (_, _) => await Execute(async () =>
        {
            try
            {
                if (restore) await RestoreStartup();
                else await TakeStartup();
            }
            finally
            {
                if (restore != HasStartupTransfer)
                {
                    if (Configuring) await DrawSetup(setup.Step);
                    else await LoadStartup();
                }
            }
        });
        return Row(restore ? "已记录原版启动项" : "沿用原版开机自启动",
            restore ? "可核对来源并恢复接管前的启动设置；来源已移除时只解除已核实的接管记录。更换运行方式或卸载前建议先处理。"
                : "仅在原版已开启时改由 HyperFluent 随登录启动。确认前不会修改。", button, out _, "connection");
    }

    private async Task TakeStartup()
    {
        if (!manager.OfficialRuntime || manager.UseOfficialHost || HasStartupTransfer)
            throw new InvalidOperationException("运行方式或接管记录已变化，请重新核对。");
        if (!await ReadManagerStartup())
        {
            Show("原版开机自启动已关闭，未修改登录启动项。");
            return;
        }
        var target = ShellIntegration.StartupTarget();
        if (target != null && !string.Equals(target, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"登录启动项已指向 {target}。请先在「设置 → 启动与后台」核对旧目录。");
        string change = target == null ? "新增 HyperFluent 登录启动项。" : "保留已有的 HyperFluent 登录启动项。";
        if (!await Confirm("接管开机自启动", $"关闭小米电脑管家 {ManagerRuntime.Version} 的开机自启动，{change}\n\n不会停止当前互联。可在「设置 → 通用 → 启动与后台」恢复。", "接管")) return;
        if (!await AllowShare()) return;
        if (!manager.OfficialRuntime || HasStartupTransfer || !await ReadManagerStartup() ||
            ShellIntegration.StartupTarget() != target)
            throw new InvalidOperationException("启动设置已变化，请重新核对。");
        var transfer = new StartupTransfer(manager.DirectoryPath, target == null ? Environment.ProcessPath : null);
        SaveStartupTransfer(transfer);
        if (target == null) ShellIntegration.SetStartup(null, true);
        await manager.SetManagerStartupAsync(false);
        if (await ReadManagerStartup() || ShellIntegration.StartupTarget() != (target ?? Environment.ProcessPath))
            throw new InvalidOperationException("接管后读回不一致，已保留记录，请核对并恢复启动项。");
        Show("已改由 HyperFluent 登录后启动互联。", InfoBarSeverity.Success);
    }

    private sealed record StartupRestore(StartupTransfer Transfer, bool Detach, bool Original, string? Remove, string Changes);

    private static StartupTransferSourceState InspectTransferSource(StartupTransfer transfer)
    {
        string version = Path.GetFileName(transfer.Source);
        if (!ManagerRuntime.Versions.Contains(version)) return StartupTransferSourceState.Protected;
        string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "MI", "XiaomiPCManager", version);
        return StartupTransferPolicy.InspectSource(transfer.Source, expected);
    }

    private async Task<StartupRestore> PreviewStartupRestore()
    {
        var transfer = ReadStartupTransfer();
        var source = InspectTransferSource(transfer);
        if (source == StartupTransferSourceState.Protected)
            throw new InvalidOperationException($"无法核实接管来源或来源已被替换，未修改启动项和接管记录。接管来源：{transfer.Source}");
        bool detach = source == StartupTransferSourceState.Removed;
        bool original = false;
        string? remove = null;
        string changes;
        if (detach)
        {
            changes = $"原版来源已移除：{transfer.Source}\n仅解除接管记录，不改动其他安装。";
        }
        else
        {
            await manager.ConnectAsync();
            if (!manager.OfficialRuntime || !string.Equals(manager.DirectoryPath, transfer.Source, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("原版安装与记录不符，未修改启动项。");
            original = await ReadManagerStartup();
            changes = $"原版来源：{transfer.Source}\n" +
                (original ? "原版自启动已开启，保持不变。" : "重新开启小米电脑管家的开机自启动。");
        }
        if (transfer.AddedTarget != null)
        {
            try
            {
                var target = ShellIntegration.StartupTarget();
                if (target != null && StartupTransferPolicy.CanRemoveAddedTarget(transfer.AddedTarget, target))
                {
                    remove = target;
                    changes += $"\n移除接管时新增的登录启动项：{target}";
                }
                else changes += target == null ? "\n新增的登录启动项已移除。" : $"\n启动路径已变化，保留：{target}";
            }
            catch (InvalidOperationException error) { changes += $"\n{error.Message}"; }
        }
        else changes += "\n保留现有的 HyperFluent 登录设置。";
        return new(transfer, detach, original, remove, changes);
    }

    private async Task ApplyStartupRestore(StartupRestore plan)
    {
        if (await PreviewStartupRestore() != plan || ReadStartupTransfer() != plan.Transfer)
            throw new InvalidOperationException("启动项接管状态已变化，未修改。请重新核对。");
        if (!plan.Detach && !plan.Original)
        {
            await manager.SetManagerStartupAsync(true);
            if (!await ReadManagerStartup()) throw new InvalidOperationException("原版开机自启动未恢复，已保留接管记录。");
        }
        if (ReadStartupTransfer() != plan.Transfer)
            throw new InvalidOperationException("启动项接管记录已变化，未移除登录入口。请重新检查。");
        if (plan.Remove != null) ShellIntegration.SetStartup(plan.Remove, false);
        using var preferences = Registry.CurrentUser.OpenSubKey(PreferencesPath, writable: true)!;
        preferences.DeleteValue(TransferKey);
    }

    private async Task RestoreStartup()
    {
        var plan = await PreviewStartupRestore();
        if (!await Confirm(plan.Detach ? "解除启动项接管记录" : "恢复开机自启动",
            plan.Changes + "\n\n确认后清除接管记录。", plan.Detach ? "解除" : "恢复")) return;
        await ApplyStartupRestore(plan);
        Show(plan.Detach ? "已解除失效的启动项接管记录，未确认归属的启动项保持不变。" : "已恢复原版开机自启动。",
            InfoBarSeverity.Success);
    }
}

#region StartupTransferPolicy
internal enum StartupTransferSourceState
{
    Present,
    Removed,
    Protected
}

internal static class StartupTransferPolicy
{
    internal static StartupTransferSourceState InspectSource(string source, string expectedRoot)
    {
        if (!System.IO.Path.IsPathRooted(source) ||
            !string.Equals(source.TrimEnd('\\'), expectedRoot, System.StringComparison.OrdinalIgnoreCase))
            return StartupTransferSourceState.Protected;
        try
        {
            var path = System.IO.Path.GetPathRoot(expectedRoot);
            if (string.IsNullOrEmpty(path)) return StartupTransferSourceState.Protected;
            foreach (var part in expectedRoot.Substring(path.Length).Split('\\'))
            {
                path = System.IO.Path.Combine(path, part);
                var attrs = System.IO.File.GetAttributes(path);
                if ((attrs & (System.IO.FileAttributes.Directory | System.IO.FileAttributes.ReparsePoint)) != System.IO.FileAttributes.Directory)
                    return StartupTransferSourceState.Protected;
            }
            var client = System.IO.File.GetAttributes(System.IO.Path.Combine(path, "XiaomiPCManager.exe"));
            return (client & (System.IO.FileAttributes.Directory | System.IO.FileAttributes.ReparsePoint)) == 0
                ? StartupTransferSourceState.Present : StartupTransferSourceState.Protected;
        }
        catch (System.IO.FileNotFoundException) { return StartupTransferSourceState.Removed; }
        catch (System.IO.DirectoryNotFoundException) { return StartupTransferSourceState.Removed; }
    }

    internal static bool CanRemoveAddedTarget(string addedTarget, string currentTarget)
    {
        return !string.IsNullOrEmpty(addedTarget) &&
            string.Equals(addedTarget, currentTarget, System.StringComparison.OrdinalIgnoreCase);
    }
}
#endregion
