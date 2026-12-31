namespace HyperFluent.Desktop;

internal static class InstallerFeedback
{
    internal const string RestartPrefix = "3010:";

    internal static string Completion(int code) => code switch
    {
        0 => "安装已完成，请重新打开 HyperFluent 核对版本。",
        3010 => "安装已完成，请保存工作并重启电脑后核对版本。",
        1602 or 1223 => "安装已取消，可重新下载并安装。",
        _ => $"安装未完成（代码 {code}），请检查安装器提示后重试。"
    };

    internal static string? Review(string value, string current)
    {
        bool restart = value.StartsWith(RestartPrefix, StringComparison.Ordinal);
        if (!Version.TryParse(restart ? value[RestartPrefix.Length..] : value, out var target)) return null;
        string status = new UpdateRelease(target, "", null).IsNewerThan(current)
            ? $"当前 v{current}，尚未确认升级到 v{target}。请检查安装结果或重新检查更新。"
            : $"升级已生效，当前版本 v{current}。";
        return restart ? status + "上次安装要求重启电脑，如尚未重启，请保存工作后重启。" : status;
    }
}
