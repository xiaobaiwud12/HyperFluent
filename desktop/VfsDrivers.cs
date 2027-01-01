namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private const string VfsGroup = "vfs-drivers";
    private string? vfsState;

    private void RequireVfsIdle()
    {
        if (FileAccessPending || fileSessions.Count != 0 || manager.ProcessStatus(FileClient.Name) != "未运行")
            throw new InvalidOperationException("请先处理文件访问请求，结束跨设备文件访问并关闭手机文件窗口。");
        if (manager.ProcessStatus(@"MiSmartShare\MiSmartShareHost") != "未运行" ||
            manager.ProcessStatus("XiaomiPCManager") != "未运行")
            throw new InvalidOperationException("请先停止独立互联并退出原版管家，再更改手机文件访问驱动。");
    }

    private async Task UpdateVfsDrivers(bool removePartial = false)
    {
        if (!CanManageVfs) return;
        string? previous = vfsState;
        string current = await ManagerRuntime.PadDriverStatusAsync(VfsGroup);
        DisplayVfsState(current);
        if (previous != current || current is not ("missing" or "installed" or "partial")) return;

        RequireVfsIdle();
        bool install = current == "missing" || current == "partial" && !removePartial;
        if (install)
        {
            bool repair = current == "partial";
            string title = repair ? "启用手机文件访问驱动" : "安装手机文件访问驱动";
            string detail = repair
                ? "将使用当前版本的原始管家安装包核对已登记的驱动，以管理员权限尝试启动。"
                : "将从当前版本的原始管家安装包提取文件系统驱动，以管理员权限安装。";
            if (!await Confirm(title, detail + "访问文件时仍需在手机端授权，操作后可能需要重启电脑。", "选择原包")) return;
        }
        else if (!await Confirm("移除手机文件访问驱动",
            "将以管理员权限注销 HyperFluent 登记的手机文件访问驱动，保留系统中的驱动文件。注销后电脑将无法通过此驱动访问手机文件，可能需要重启电脑。",
            "移除")) return;

        using var package = install ? await ChooseInstaller() : null;
        if (install && package == null) return;
        if (!CanManageVfs) return;
        string verified = await ManagerRuntime.PadDriverStatusAsync(VfsGroup);
        if (verified != current)
        {
            DisplayVfsState(verified);
            throw new InvalidOperationException("手机文件访问驱动状态已变化，请重新核对。");
        }
        RequireVfsIdle();
        DisplayVfsState(null);
        bool restart = await ManagerRuntime.SetPadDriversAsync(VfsGroup, package?.FilePath);
        if (restart)
        {
            DisplayVfsState("pending");
            await ShowDriverRestartNotice();
            return;
        }
        string result = await ManagerRuntime.PadDriverStatusAsync(VfsGroup);
        DisplayVfsState(result);
        if (result == "pending") await ShowDriverRestartNotice();
        else if (result != (install ? "installed" : "missing"))
            throw new InvalidOperationException("未能确认手机文件访问驱动更改完成，请核对当前状态。");
    }
}
