using HyperFluent.Desktop;

internal static class DiagnosticHistoryTests
{
    internal static void SystemEvents()
    {
        string crash = DiagnosticSnapshot.EventSummary("Application Error", 1000,
            ["HyperFluent.Desktop.exe", "", "", "CoreMessagingXP.dll", "", "", "c000027b"]);
        string startup = DiagnosticSnapshot.EventSummary(".NET Runtime", 1023,
            ["Application: HyperFluent.Desktop.exe\nC:\\private\\hostfxr.dll and coreclr.dll.old"]);
        if (!crash.Contains("模块 CoreMessagingXP.dll") || !crash.Contains("0xc000027b") ||
            startup != ".NET 启动失败 · 事件 1023 · 涉及 hostfxr.dll" ||
            DiagnosticSnapshot.EventSummary("MsiInstaller", 1033, ["HyperFluent", "0.6.509", "", "123456789"]).Length != 0)
            throw new InvalidDataException("Component or MSI result filtering");
    }

    internal static void Vendor(string path, Func<string> report, string privateText)
    {
        const string failure = "EnsureDisplaySetting.Extend.SetDisplayConfig failed:";
        const string timeout = "on time out, business type = 1";
        string Line(string time, string level, string message) =>
            $"2026-12-27 12:35:{time} {level} 123 [component] {message} {privateText}\n";
        foreach (var (message, expected) in new[] {
            (failure + "21", "扩展 · SetDisplayConfig 失败 · 代码 21"),
            (failure + "87", "扩展 · SetDisplayConfig 失败 · 代码 87"), (timeout, "协同超时 · 业务类型 1") })
        {
            File.WriteAllText(path, Line("01,000", "ERROR", message));
            if (!report().EndsWith("- 2026-12-27 12:35:01 · 互联 · " + expected, StringComparison.Ordinal))
                throw new InvalidDataException("Different outcomes with identical time and severity");
        }
        foreach (string value in new[] { "1", "211", "65535" })
        {
            File.WriteAllText(path, Line("01,000", "INFO", failure + value + ","));
            if (!report().EndsWith("SetDisplayConfig 失败 · 代码 " + value, StringComparison.Ordinal))
                throw new InvalidDataException("Valid Win32 code truncated or lost");
        }
        foreach (string value in new[] { "0", "021", "-21", "+21", "65536", "123456789", "21x", "21.87", "21_1", "21/path" })
        {
            File.WriteAllText(path, Line("01,000", "INFO", failure + value));
            if (!report().EndsWith("SetDisplayConfig 失败", StringComparison.Ordinal))
                throw new InvalidDataException("Untrusted suffix or out-of-range code");
        }
        File.WriteAllText(path, Line("02,000", "INFO", "HandleDropToPadRequest project status = 10") +
            Line("02,100", "DEBUG", "transion coop_waiting_coop_working_private") +
            Line("02,200", "INFO", "unrelated failed:211") + Line("02,300", "INFO", timeout + "2") +
            Line("02,400", "INFO", "MiAccountBase::OnAccountLoginFail") +
            Line("02,500", "ERROR", "unknown"));
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(path)!, "smart_share_log_1.txt"), Line("02,000", "DEBUG", "cooperation_working"));
        if (report().Contains("原厂关键事件") || !report().Contains("互联：警告 0 · 错误 1"))
            throw new InvalidDataException("Nonmatching input or archived file produced a timeline");

        File.WriteAllText(path, string.Concat(Enumerable.Range(0, 30).Reverse()
            .Select(i => Line($"{i:00},000", "DEBUG", "cooperation_working"))));
        string[] capped = report().Split('\n').Where(line => line.Contains("cooperation_working")).ToArray();
        if (capped.Length != 24 || !capped[0].Contains("12:35:06") || !capped[^1].Contains("12:35:29"))
            throw new InvalidDataException("Timeline ordering or limit");

        File.WriteAllText(path,
            Line("08,200", "DEBUG", "transion coop_waiting_coop_working") +
            Line("01,100", "ERROR", "HandleDropToPadRequest ... project status = 1") +
            Line("02,100", "INFO", "OnDisplayChangeFromWM ... tar_project_status:1") +
            Line("08,100", "INFO", failure + "21") + Line("09,000", "DEBUG", "cooperation_working") +
            Line("10,100", "INFO", timeout) + Line("10,100", "DEBUG", "transion coop_waiting_coop_exiting") +
            Line("11,000", "INFO", "HandleDropToPadRequest project status = 0") +
            Line("12,000", "INFO", "OnDisplayChangeFromWM tar_project_status:0") +
            Line("13,000", "INFO", "RefreshAccountRegion get account region timeout") +
            Line("14,000", "INFO", "MiAccountBase::OnAccountLogin"));
        string result = report();
        string[] expectedLines = [
            "01 · 互联 · 投屏请求 · 扩展", "02 · 互联 · 显示变更目标 · 扩展", "08 · 互联 · 扩展 · SetDisplayConfig 失败 · 代码 21",
            "08 · 互联 · 协同从等待转为工作中 · coop_waiting_coop_working", "09 · 互联 · 协同工作态标记 · cooperation_working",
            "10 · 互联 · 协同超时 · 业务类型 1", "10 · 互联 · 协同从等待转为退出中 · coop_waiting_coop_exiting",
            "11 · 互联 · 投屏请求 · 镜像", "12 · 互联 · 显示变更目标 · 镜像", "13 · 互联 · 账号初始化 · 获取区域超时",
            "14 · 互联 · 账号服务 · 收到登录信号"];
        if (!result.Split('\n').Where(line => line.StartsWith("- 2026-")).SequenceEqual(
            expectedLines.Select(line => "- 2026-12-27 12:35:" + line)) || !result.Contains("互联：警告 0 · 错误 1"))
            throw new InvalidDataException("Vendor phase replay, order, severity or redaction");
        Console.WriteLine("PASS vendor timeline: request, target, 21/87, timeout, DEBUG transitions, redaction, ordering and limit");
    }
}
