using System.Text;
using System.Text.RegularExpressions;

namespace HyperFluent.Desktop;

internal sealed class DiagnosticReport
{
    private readonly StringBuilder text = new("### HyperFluent 诊断\n\n");
    private bool pending;
    private bool incomplete;

    internal DiagnosticReport(string app, bool installed, Version windows, bool elevated, string? mode,
        string runtime, bool managed, bool official, bool listening, string? model)
    {
        string deployment = mode is "独立部署" or "接管互联" or "与原版共存" or "仅本地功能" ? mode : "未配置或未知";
        string machine = model != null && Regex.IsMatch(model, @"\ATM[0-9]{4}\z") ? model : "未识别小米机型";
        string origin = (managed, official) switch
        {
            (true, true) => "同时发现托管目录和原版",
            (true, false) => "托管目录",
            (false, true) => "原版",
            _ => "未检测到安装"
        };
        text.AppendLine($"- 版本：{DiagnosticSnapshot.AppVersion(app)} · {(installed ? "MSI" : "ZIP / 非安装目录")}")
            .AppendLine($"- Windows：{windows} · {(elevated ? "管理员" : "普通权限")}")
            .AppendLine($"- 运行方式：{deployment} · 互联事件监听：{(listening ? "HyperFluent" : deployment == "与原版共存" ? "由原版管家负责" : "否")}")
            .AppendLine($"- 目标运行时：{RuntimeProfile.For(runtime).Version} · {origin}")
            .AppendLine($"- 机型：{machine}");
    }

    internal void Window(bool dark, double scale, bool profileRead, bool profileFailed)
    {
        string account = profileFailed ? "查询失败" : profileRead ? "已读取" : "未读取";
        text.AppendLine($"- 窗口：{(dark ? "深色" : "浅色")} · 缩放 {scale * 100:0}%")
            .AppendLine($"- 小米账号状态查询：{account}");
    }

    internal void ManagerFile(RuntimeFile target)
    {
        string state;
        try
        {
            string digest = target.ReadDigest();
            state = digest == RuntimeFile.Missing ? "缺失" : target.Changed(digest) ? "与同版原包不同" : "与同版原包一致";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { state = "无法读取"; }
        text.AppendLine($"- {target.Source} XiaomiPCManager.dll：{state}");
    }

    internal void Plugin(bool bundled, string version, bool enabled, bool failed, int index)
    {
        string display = Regex.IsMatch(version, @"\A[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,4}\z") ? version : "未知版本";
        text.AppendLine($"- {(bundled ? "随附" : "本地")}插件 {index}：{display} · {(failed ? "加载失败" : enabled ? "已加载" : "已禁用")}");
    }

    internal void Service(string name, string state)
    {
        if (name is not ("XiaomiService" or "MAFSvr" or "micont_service" or "DistributedService" or
            "handoff_service" or "dist_service" or "MiService" or "MiDeviceService" or "MiPlayCastService")) return;
        string status = state switch
        {
            "missing" => "未注册",
            "external" => "外部（非托管）",
            "running" or "stopped" or "starting" or "stopping" or "paused" => $"托管 · {state}",
            _ => "未知"
        };
        text.AppendLine($"- 服务 {name}：{status}");
    }

    internal void Driver(string group, string state)
    {
        string title = group switch
        {
            "pad-drivers" => "总线与 HID",
            "cast-drivers" => "显示与音频",
            "camera-drivers" => "摄像头",
            _ => throw new ArgumentOutOfRangeException(nameof(group))
        };
        string status = DriverState.Description(group, state) ?? state switch
        {
            "installed" when group == "pad-drivers" => "托管 · 总线已绑定，HID 已入库",
            "installed" => "托管 · 驱动包已入库",
            "partial" => "托管 · 部分安装",
            "missing" => "未安装",
            "in-use" => "托管 · 设备使用中",
            "changed" => "与托管记录不符",
            "pending" => "待重启",
            _ => "未知"
        };
        pending |= state == "pending";
        incomplete |= status == "未知";
        text.AppendLine($"- 驱动 {title}：{status}");
    }

    internal static string Describe(Exception error)
    {
        if (error is RuntimeOperationException operation) return $"{operation.Stage} · 退出码 {operation.ExitCode}";
        string reason = error switch
        {
            UnauthorizedAccessException => "权限不足",
            OperationCanceledException => "取消或超时",
            TimeoutException => "超时",
            InvalidDataException => "数据无效",
            IOException => "读写失败",
            HttpRequestException => "网络请求失败",
            _ => "操作失败"
        };
        return $"{reason} (0x{error.HResult:X8})";
    }

    internal void Error(string stage, string description) => text.AppendLine($"- {stage}：{description}");

    internal string Markdown() => text.ToString() +
        $"- 互联驱动待重启：{(pending ? "是" : incomplete ? "未能完整检查" : "未检测到")}";
}
