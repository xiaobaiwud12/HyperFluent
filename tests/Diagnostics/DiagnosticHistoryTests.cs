using HyperFluent.Desktop;

internal static class DiagnosticHistoryTests
{
    internal static string Drivers(DirectoryInfo directory, string privateText)
    {
        var store = directory.CreateSubdirectory(@"DriverStore\FileRepository");
        void Inf(string driver, int index, string text, System.Text.Encoding encoding)
        {
            string path = store.CreateSubdirectory($"{driver}.inf_amd64_private_{index}").FullName;
            File.WriteAllText(Path.Combine(path, driver + ".inf"), text, encoding);
        }
        Inf("VirtualHID", 1, $"[Version]\r\nDriverVer=12/30/2025,1.2.3.4 ;{privateText}", System.Text.Encoding.Unicode);
        Inf("VirtualHID", 2, "[version]\nDriverVer = 1/2/2024, 4.5.6.7", System.Text.Encoding.ASCII);
        Inf("VirtualAudio", 1, $"[Version]\nDriverVer=11/11/2024,1.2.3.65536\n[Other]\nDriverVer=11/11/2024,1.2.3.5\n{privateText}", System.Text.Encoding.UTF8);
        Inf("VirtualCamera", 1, $"[Version]\nDriverVer=01/02/2025,1.2.3.4{privateText}", System.Text.Encoding.UTF8);
        Inf("VirtualDisplayDriver", 1, new string('x', 17000) + "\n[Version]\nDriverVer=12/31/2023,1.2.3.4", System.Text.Encoding.ASCII);
        Inf("Unknown", 1, "[Version]\nDriverVer=12/31/2024,2.4.3.2", System.Text.Encoding.UTF8);
        var report = DiagnosticSnapshot.DriverVersions(directory.FullName);
        if (report.Split('\n').Length != 4 || !(report.Contains("VirtualHID：1.2.3.4、4.5.6.7") ||
            report.Contains("VirtualHID：4.5.6.7、1.2.3.4")) || report.Contains("private") ||
            !report.Contains("VirtualDisplayDriver：版本未知") || !report.Contains("VirtualAudio：版本未知") ||
            !report.Contains("VirtualCamera：版本未知"))
            throw new InvalidDataException("Staged INF version or privacy boundary");
        return report;
    }

    internal static string Operations(string directory, string privateText)
    {
        var utc = new DateTime(2026, 12, 27, 8, 0, 0, DateTimeKind.Utc);
        byte[] history = [];
        void Write(DiagnosticStep step, DiagnosticResult result, int code = 0)
        {
            history = DiagnosticHistory.Append(history, utc, step, result, code);
            utc = utc.AddSeconds(1);
        }
        Write(DiagnosticStep.BackgroundLaunch, DiagnosticResult.Started);
        Write(DiagnosticStep.ServiceWait, DiagnosticResult.Timeout);
        Write(DiagnosticStep.RedirectMain, DiagnosticResult.Started);
        Write(DiagnosticStep.BackgroundWindow, DiagnosticResult.Completed);
        Write(DiagnosticStep.HostRetry, DiagnosticResult.Started);
        Write(DiagnosticStep.RegisterExtension, DiagnosticResult.Completed);
        Write(DiagnosticStep.AutoHandoff, DiagnosticResult.Completed);
        Write(DiagnosticHistory.Command(["services", "repair-handoff", "--confirmed-manager", privateText, "22016"]), DiagnosticResult.Completed);
        Write(DiagnosticHistory.Command(["deploy-account", privateText]), DiagnosticResult.Completed);
        Write(DiagnosticHistory.Progress("注册并启动服务 · MiService"), DiagnosticResult.Started);
        Write(DiagnosticHistory.Command(["services", "start", "MiService"]), DiagnosticResult.Failed, 5);
        Write(DiagnosticStep.LoginCheck, DiagnosticResult.Stalled);
        Write(DiagnosticStep.ManagerDll, DiagnosticResult.Changed);
        Write(DiagnosticHistory.Command(["repair-manager", privateText, privateText]), DiagnosticResult.Failed, 1);
        Write(DiagnosticStep.Verify, DiagnosticResult.Completed);
        Write(DiagnosticStep.Camera, DiagnosticHistory.DriverVerification("camera-drivers", "external-camera"));
        Write(DiagnosticStep.Bus, DiagnosticHistory.DriverVerification("pad-drivers", "binding-error"));
        Write(DiagnosticStep.Cast, DiagnosticResult.Failed, 123456789);
        Write(DiagnosticStep.Hardware, DiagnosticResult.Started);
        Write(DiagnosticStep.Disk, DiagnosticResult.Started);
        string file = Path.Combine(directory, "history.bin");
        File.WriteAllBytes(file, history);
        string report = DiagnosticHistory.Describe(File.ReadAllBytes(file), utc);
        foreach (string expected in new[] { "后台登录启动 · 开始", "等待互联服务 · 超时", "收到二次启动主窗口请求 · 开始",
            "后台实例显示主窗口 · 完成", "重试启动互联宿主 · 开始", "注册互传右键菜单 · 完成", "修复应用接力 · 完成", "自动恢复应用接力 · 完成",
            "提取并验证小米账号组件 · 完成", "登记并启动小米账号服务 · 失败 · 代码 5",
            "互联登录自检 · 初始化异常信号", "XiaomiPCManager.dll 比对 · 与原包不同", "还原小米电脑管家 DLL · 失败 · 代码 1",
            "完整运行时校验 · 完成", "摄像头驱动 · 复用已有驱动", "总线和 HID 驱动 · 活动设备或绑定异常", "硬件详细参数查询 · 开始" })
            if (!report.Contains(expected)) throw new InvalidDataException("Missing recorded operation: " + expected);
        if (!report.EndsWith("硬盘详情查询 · 开始", StringComparison.Ordinal) || report.Contains("123456789") ||
            report.Contains(privateText) || report.Contains("硬盘详情查询 · 完成") ||
            DiagnosticHistory.Command([privateText]) != 0 || DiagnosticHistory.Progress("安装驱动 · " + privateText) != 0 ||
            DiagnosticHistory.DriverError("Driver operation failed (5) " + privateText) != 5 ||
            DiagnosticHistory.DriverError("Driver operation failed (55) " + privateText) != 0 ||
            DiagnosticHistory.DriverError("Driver operation failed (5_id)") != 0 ||
            DiagnosticHistory.DriverVerification("pad-drivers", "external-no-hid") != DiagnosticResult.Mismatch ||
            DiagnosticHistory.DriverVerification("cast-drivers", "installed") != DiagnosticResult.Verified)
            throw new InvalidDataException("Spurious result or untrusted operation field");

        foreach (var corrupt in new[] { history[..^1], new byte[396], new byte[12], DiagnosticHistory.Append([], utc.AddDays(1),
                     DiagnosticStep.Hardware, DiagnosticResult.Started, 0) })
            if (!DiagnosticHistory.Describe(corrupt, utc).Contains("格式无效")) throw new InvalidDataException("Invalid cache or time");
        foreach (int index in new[] { 8, 9, 10 })
        {
            byte[] corrupt = [.. history];
            corrupt[index] = 255;
            if (!DiagnosticHistory.Describe(corrupt, utc).Contains("格式无效")) throw new InvalidDataException("Invalid operation or code");
            byte[] fresh = DiagnosticHistory.Append(corrupt, utc, DiagnosticStep.Hardware, DiagnosticResult.Completed, 0);
            if (fresh.Length != 12) throw new InvalidDataException("Invalid cache retained");
        }
        for (int i = 0; i < 32; ++i) Write(DiagnosticStep.Disk, DiagnosticResult.Completed);
        string latest = DiagnosticHistory.Describe(history, utc);
        if (history.Length != 384 || latest.Split('\n').Length != 32 || latest.Contains("开始") || !latest.Contains("硬盘详情查询 · 完成"))
            throw new InvalidDataException("Bounded operation history");
        Console.WriteLine("PASS diagnostic operations: disk round trip, incomplete operation, stage codes, corrupt cache, 32-record limit");
        return report;
    }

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

    internal static void CastBindings()
    {
        string[] valid =
        [
            "schema=1",
            "display.state=in-use",
            "display.parent=managed",
            "display.inf=managed",
            "display.repository=managed",
            "display.service=WUDFRd",
            "display.problem=0",
            "display.protected=yes",
            "audio.state=not-enumerated",
            "audio.parent=none",
            "audio.inf=none",
            "audio.repository=external",
            "audio.service=none",
            "audio.problem=none",
            "audio.protected=no"
        ];
        string source = string.Join("\n", valid);
        string report = DiagnosticSnapshot.CastBindings(source);
        foreach (string expected in new[] { "显示：使用中（绑定正常，占用保护）", "总线父项：托管虚拟总线",
            "服务：WUDFRd（显示框架）", "问题码：0", "占用保护：是", "音频：未枚举（外部包）", "占用保护：否" })
            if (!report.Contains(expected)) throw new InvalidDataException("Missing cast binding detail: " + expected);
        string boundary = DiagnosticSnapshot.CastBindings(source.Replace("display.problem=0", "display.problem=4294967295"));
        if (!boundary.Contains("问题码：4294967295")) throw new InvalidDataException("Problem code boundary lost");
        string unknown = string.Join("\n", new[]
        {
            "schema=1",
            "display.state=unknown",
            "display.parent=unknown",
            "display.inf=unknown",
            "display.repository=unknown",
            "display.service=unknown",
            "display.problem=unknown",
            "display.protected=unknown",
            "audio.state=not-enumerated",
            "audio.parent=none",
            "audio.inf=none",
            "audio.repository=none",
            "audio.service=none",
            "audio.problem=none",
            "audio.protected=no"
        });
        string unknownReport = DiagnosticSnapshot.CastBindings(unknown);
        if (!unknownReport.Contains("无法确认") || !unknownReport.Contains("未枚举（未入库）") ||
            !unknownReport.Contains("占用保护：未知"))
            throw new InvalidDataException("Unknown binding state was treated as healthy");
        foreach (string secret in new[] { @"C:\private\device", "device-id-private", "secret@example.test", "fe80::a" })
        {
            string invalid = DiagnosticSnapshot.CastBindings(source.Replace("display.parent=managed", "display.parent=" + secret));
            if (!invalid.Contains("无法检查") || invalid.Contains(secret))
                throw new InvalidDataException("Untrusted binding token leaked");
        }
        foreach (string invalid in new[]
        {
            source.Replace("audio.service=none", "audio.service=WUDFRd"),
            source.Replace("display.problem=0", "display.problem=021"),
            source.Replace("display.problem=0", "display.problem=4294967296"),
            source.Replace("display.state=in-use", "display.state=not-enumerated"),
            source.Replace("display.protected=yes", "display.protected=no"),
            source + "\ndisplay.extra=managed",
            source.Replace("audio.problem=none\n", "")
        })
        {
            string invalidReport = DiagnosticSnapshot.CastBindings(invalid);
            if (!invalidReport.Contains("无法检查") || invalidReport.Contains("private"))
                throw new InvalidDataException("Invalid binding payload accepted");
        }
        var directory = Directory.CreateTempSubdirectory("hf-cast-");
        try
        {
            string unavailable = DiagnosticSnapshot.CastBindingOutput(directory.FullName, "");
            if (!unavailable.Contains("缺少核心程序") || unavailable.Contains(directory.FullName))
                throw new InvalidDataException("Missing diagnostic core not reported safely");
        }
        finally { directory.Delete(true); }
        Console.WriteLine("PASS cast bindings: WUDFRd, ownership, problem code, occupancy guard, redaction and invalid payloads");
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
