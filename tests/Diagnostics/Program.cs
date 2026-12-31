using System.IO.Compression;
using HyperFluent.Desktop;

var sensitive = new[] { @"C:\Users\private-user\secret", "private@example.test", "10.1.2.3",
    "fe80::a", "serial-xyz", "PRIVATE-PC", "clipboard.example", "TM2420\nprivate", "![a](https://bad.example)" };
DiagnosticReport New(string? mode, string? model) =>
    new("1.2.3-rc.2", true, new Version(10, 0, 26100), false, mode,
        RuntimeProfile.Primary.Version, true, false, false, model);
const string app = "HyperFluent.Desktop.exe";
var events = new[]
{
    DiagnosticSnapshot.EventSummary("MsiInstaller", 1033, ["HyperFluent", "0.6.507", "2052", "0", sensitive[0]]),
    DiagnosticSnapshot.EventSummary("MsiInstaller", 1034, ["HyperFluent", sensitive[1], "2052", "1603"]),
    DiagnosticSnapshot.EventSummary("MsiInstaller", 1035, ["HyperFluent", "0.6.4", "2052", "3010"]),
    DiagnosticSnapshot.EventSummary(".NET Runtime", 1023, [$"Description: A .NET application failed.\r\nApplication: {app}\r\nPath: {sensitive[0]}\r\nMessage: 'hostpolicy.dll' {sensitive[3]}"]),
    DiagnosticSnapshot.EventSummary(".NET Runtime", 1026, [$"Application: {app}\nException: {sensitive[2]}"]),
    DiagnosticSnapshot.EventSummary("Application Error", 1000, [app, "", "", sensitive[3], "", "", "c000027b"])
};
foreach (var (line, expected) in events.Zip(new[] { "安装 0.6.507 · 结果码 0", "卸载 未知 · 结果码 1603",
    "重新配置 0.6.4 · 结果码 3010", "事件 1023 · 涉及 hostpolicy.dll", "事件 1026", "0xc000027b" }))
    if (!line.Contains(expected) || sensitive.Any(line.Contains)) throw new InvalidDataException("Unsafe event summary");
foreach (string unrelated in new[]
{
    DiagnosticSnapshot.EventSummary("MsiInstaller", 1034, []),
    DiagnosticSnapshot.EventSummary("MsiInstaller", 1034, ["HyperFluentTest", "1.2.3", "", "0"]),
    DiagnosticSnapshot.EventSummary("MsiInstaller", 1033, ["HyperFluent", "1.2.3", "", sensitive[0]]),
    DiagnosticSnapshot.EventSummary(".NET Runtime", 1026, [$"Application: Other.exe\nException: {app}"]),
    DiagnosticSnapshot.EventSummary(".NET Runtime", 1023, [$"Application: Other.exe\nException: {app} hostpolicy.dll"]),
    DiagnosticSnapshot.EventSummary(".NET Runtime", 1023, [$"Application: {app}.bak"]),
    DiagnosticSnapshot.EventSummary("Other", 1023, [$"Application: {app}"])
})
    if (unrelated.Length > 0) throw new InvalidDataException("Unrelated or incomplete event accepted");
if (DiagnosticSnapshot.EventSummary(".NET Runtime", 1023, [$"Application: {app}\nMessage: hostpolicy.dll.bak"]) !=
    ".NET 启动失败 · 事件 1023") throw new InvalidDataException("Unrelated filename in runtime summary");
var history = DiagnosticSnapshot.RecentEvents(Enumerable.Repeat(events[0], 13)
    .Append(events[1]).Append(events[3]).Concat(Enumerable.Repeat(events[2], 15)));
if (history.Split('\n').Length != 24 || !history.Contains("1603") || !history.Contains("涉及 hostpolicy.dll") ||
    DiagnosticSnapshot.RecentEvents([]) != "- 未找到相关记录")
    throw new InvalidDataException("Recent failures lost after subsequent successful MSI actions");
if (DiagnosticSnapshot.AppVersion("0.6.5-rc.7+private") != "0.6.5-rc.7" ||
    DiagnosticSnapshot.AppVersion(sensitive[0]) != "未知") throw new InvalidDataException("Unsafe product version");
foreach (string secret in sensitive)
{
    var report = New(secret, secret);
    report.Service(secret, secret);
    report.Service("MiService", secret);
    report.Driver("camera-drivers", secret);
    report.Plugin(false, secret, false, true, 1);
    report.Error("操作", DiagnosticReport.Describe(new IOException(secret)));
    foreach (var (error, reason) in new (Exception, string)[]
    {
        (new UnauthorizedAccessException(secret), "权限不足"), (new TimeoutException(secret), "超时"),
        (new OperationCanceledException(secret), "取消或超时"), (new InvalidDataException(secret), "数据无效"),
        (new HttpRequestException(secret), "网络请求失败"), (new InvalidOperationException(secret), "操作失败")
    })
    {
        string described = DiagnosticReport.Describe(error);
        if (!described.StartsWith($"{reason} (0x", StringComparison.Ordinal) || described.Contains(secret))
            throw new InvalidDataException("Unsafe or incomplete error description");
        report.Error("异常", described);
    }
    var launch = new RuntimeOperationException(["deploy-account", secret], 1, secret);
    if (!launch.Message.Contains(secret)) throw new InvalidOperationException("Missing local failure detail");
    report.Error("账号", DiagnosticReport.Describe(launch));
    if (!report.Markdown().Contains("提取并验证小米账号组件 · 退出码 1")) throw new InvalidOperationException("Missing account stage");
    foreach (var expected in new[] { "1.2.3-rc.2", RuntimeProfile.Primary.Version, "未配置或未知", "未识别小米机型", "未知版本", "未能完整检查" })
        if (!report.Markdown().Contains(expected)) throw new InvalidDataException($"Missing {expected}");
    if (report.Markdown().Contains(secret))
        throw new InvalidDataException("Unsafe diagnostic output");
}
var known = New("独立部署", "TM2420");
known.Window(true, 1.25, false, true);
if (!known.Markdown().Contains("深色 · 缩放 125%") || !known.Markdown().Contains("账号状态查询：查询失败"))
    throw new InvalidDataException("Missing display or account stage");
known.Error("登录", DiagnosticReport.Describe(new RuntimeOperationException(["services", "start", "MiService"], 1, "private")));
if (!known.Markdown().Contains("登记并启动小米账号服务 · 退出码 1") || known.Markdown().Contains("private"))
    throw new InvalidOperationException("Account service status");
known.Service("MiService", "external");
known.Service("MAFSvr", "running");
known.Driver("pad-drivers", "pending");
known.Plugin(true, "0.1.0", true, false, 1);
known.Error("选择文件", DiagnosticReport.Describe(new UnauthorizedAccessException("private")));
foreach (var expected in new[] { "独立部署", "TM2420", "外部", "托管 · running", "待重启：是", "0.1.0", "权限不足", "0x80070005" })
    if (!known.Markdown().Contains(expected)) throw new InvalidDataException($"Missing {expected}");
known.Plugin(false, "0.1.0", false, true, 2);
if (!known.Markdown().Contains("随附插件 1：0.1.0 · 已加载") || !known.Markdown().Contains("本地插件 2：0.1.0 · 加载失败"))
    throw new InvalidDataException("Plugin list order or status missing");
foreach (var (group, state, hint, install, ready) in new[]
{
    ("pad-drivers", "external-no-bus", "缺少虚拟总线设备", true, false),
    ("pad-drivers", "external-no-hid", "缺少 HID", true, false),
    ("pad-drivers", "external-hid", "未检测到活动 HID", true, true),
    ("pad-drivers", "external-ready", "外部虚拟总线绑定正常", false, true),
    ("camera-drivers", "external-camera", "已有外部摄像头包", true, false),
    ("cast-drivers", "external-cast", "已有外部显示或音频驱动包", true, false),
    ("camera-drivers", "external-ready", "外部虚拟摄像头已绑定", false, false),
    ("pad-drivers", "external", "状态无法确认", false, false),
    ("pad-drivers", "pending", "待重启", false, false)
})
{
    var report = New("独立部署", null);
    report.Driver(group, state);
    if (!report.Markdown().Contains(hint) || !DriverState.Unmanaged(state)
        || DriverState.CanInstall(state) != install || (group == "pad-drivers" && DriverState.BusReady(state) != ready))
        throw new InvalidOperationException($"Driver decision: {group}, {state}");
}
if (!DriverState.InstallationVerified("camera-drivers", "external-camera") ||
    !DriverState.InstallationVerified("cast-drivers", "external-cast") ||
    DriverState.InstallationVerified("camera-drivers", "external-cast") ||
    !DriverState.InstallationVerified("pad-drivers", "external-hid") ||
    DriverState.InstallationVerified("camera-drivers", "external-hid") ||
    DriverState.CanInstall("binding-error") || DriverState.BusReady("binding-error") ||
    DriverState.Unmanaged("binding-error") || DriverState.InstallationVerified("pad-drivers", "binding-error") ||
    DriverState.InstallationVerified("pad-drivers", "external-no-bus") ||
    DriverState.Unmanaged("installed") || DriverState.Unmanaged("partial") || DriverState.Unmanaged("changed"))
    throw new InvalidOperationException("Driver verification or removal guard");
var coexist = new DiagnosticReport("1.2.3", true, new Version(10, 0, 26100), false, "与原版共存",
    RuntimeProfile.Primary.Version, false, true, false, null).Markdown();
if (!coexist.Contains("与原版共存 · 互联事件监听：由原版管家负责") || !coexist.Contains(" · 原版") || coexist.Contains("托管目录"))
    throw new InvalidDataException("Coexistence must not imply a managed installation or listener");
var directory = Directory.CreateTempSubdirectory("hf-fingerprint-");
try
{
    foreach (string name in new[] { app, "HyperFluent.Desktop.dll", "HyperFluent.Desktop.deps.json",
        "HyperFluent.Desktop.runtimeconfig.json", "hostfxr.dll", "coreclr.dll", "System.Private.CoreLib.dll",
        "System.Windows.Forms.dll", "hyperfluent-core.exe" })
        File.WriteAllText(Path.Combine(directory.FullName, name), sensitive[0]);
    string missing = DiagnosticSnapshot.Files(directory.FullName);
    if (missing != "未找到 hostpolicy.dll") throw new InvalidDataException("Missing self-contained runtime not identified");
    File.WriteAllText(Path.Combine(directory.FullName, "hostpolicy.dll"), sensitive[0]);
    if (DiagnosticSnapshot.Files(directory.FullName) != "均存在") throw new InvalidDataException("Unexpected missing dependency");
    var day = new DateTime(2026, 12, 27);
    string ManagerLogs() => DiagnosticSnapshot.ManagerLogs(directory.FullName, day);
    if (ManagerLogs() != "- 未匹配到警告或错误记录") throw new InvalidDataException("Expected no vendor logs");
    string privateText = "user_id=12345678 device_id=private-device " + string.Join(" ", sensitive);
    string hostLogs = directory.CreateSubdirectory(@"MI\PCManager\logs\mi_smart_share_host").FullName;
    string shareLogs = directory.CreateSubdirectory(@"MI\AIot\Log").FullName;
    string accountLogs = directory.CreateSubdirectory(@"MI\MiService").FullName;
    string host = $"[2026-12-27 12:34:56.123] [mi_smart_share_host] [pid 123 tid 456] [warning] {privateText}\n";
    File.WriteAllText(Path.Combine(hostLogs, "log_2026-12-27"), host);
    File.WriteAllText(Path.Combine(hostLogs, "log_2026-12-26"), host);
    string share = Path.Combine(shareLogs, "smart_share_log.txt");
    const string errorHeader = "2026-12-27 12:30:55,678 ERROR ";
    File.WriteAllText(share, errorHeader + "old\n" + new string('x', 128 * 1024) + "\n" +
        $"2026-12-27 12:50:00,123 INFO {errorHeader}{privateText}\n2026-13-27 12:50:00,123 ERROR invalid\n" +
        $"2026-12-27 12:38:00.123 WARNING {privateText}\r\n{errorHeader}{privateText}\r\n");
    File.WriteAllText(Path.Combine(shareLogs, "unrelated.txt"), errorHeader + privateText);
    File.WriteAllText(Path.Combine(accountLogs, "miservice.log"), $"12/27/26 12:40:00.123 - [2,345] - WARN {privateText}\n");
    using (File.Open(share, FileMode.Open, FileAccess.Read, FileShare.None))
        if (!ManagerLogs().Contains("互联：读取失败")) throw new InvalidDataException("Locked vendor log");
    string summary = ManagerLogs();
    if (summary != "- 互联宿主：警告 1 · 错误 0 · 最近 2026-12-27 12:34\n" +
        "- 互联：警告 1 · 错误 1 · 最近 2026-12-27 12:38\n" +
        "- 账号服务：警告 1 · 错误 0 · 最近 2026-12-27 12:40")
        throw new InvalidDataException("Expected only vendor counts and validated header times");
    DiagnosticHistoryTests.Vendor(share, ManagerLogs, privateText);
    DiagnosticHistoryTests.SystemEvents();
    string operations = DiagnosticHistoryTests.Operations(directory.FullName, privateText);
    string packages = DiagnosticHistoryTests.Drivers(directory, privateText);
    DiagnosticHistoryTests.CastBindings();
    File.WriteAllText(Path.Combine(directory.FullName, "diagnostics.md"), sensitive[0]);
    string markdown = string.Join("\n", known.Markdown(), missing, operations, packages, string.Join("\n", events), ManagerLogs());
    string path = DiagnosticSnapshot.Export(directory.FullName, markdown);
    using (var zip = ZipFile.OpenRead(path))
    {
        var entry = zip.Entries.Single();
        using var reader = new StreamReader(entry.Open());
        if (entry.FullName != "diagnostics.md" || reader.ReadToEnd() != markdown || sensitive.Any(markdown.Contains))
            throw new InvalidDataException("ZIP must contain exactly the generated, sanitized Markdown");
    }
    Console.WriteLine("PASS diagnostics: scoped events, vendor log summaries, offline dependencies, single Markdown ZIP");

    var file = new RuntimeFile(RuntimeProfile.Primary, directory.FullName, false);
    known.ManagerFile(file);
    if (!known.Markdown().Contains("XiaomiPCManager.dll：缺失")) throw new InvalidDataException("Missing DLL");
    if (file.ReadDigest() != RuntimeFile.Missing || file.Changed(RuntimeFile.Missing) ||
        file.Changed(file.Profile.ManagerSha256) || RuntimeFile.Parse("malformed") != null)
        throw new InvalidOperationException("An unavailable or original DLL must not be classified as modified");
    if (file.Preference == (file with { Official = true }).Preference ||
        file.Preference == (file with { Root = Path.Combine(directory.FullName, "other") }).Preference ||
        file.Preference == (file with { Profile = file.Profile with { Version = "0.0.0.1" } }).Preference)
        throw new InvalidOperationException("Fingerprint scope collision");
    File.WriteAllText(file.FilePath, "abc");
    string digest = file.ReadDigest();
    known.ManagerFile(file);
    known.ManagerFile(file with { Profile = file.Profile with { ManagerSha256 = digest } });
    if (!known.Markdown().Contains("与同版原包不同") || !known.Markdown().Contains("与同版原包一致") ||
        known.Markdown().Contains(digest) || known.Markdown().Contains(directory.FullName))
        throw new InvalidDataException("Unsafe DLL summary");
    if (!file.Changed(digest)) throw new InvalidOperationException("Changed DLL not detected");
    string? saved = null;
    void RequiresConfirmation(string? value)
    {
        try
        {
            file.RequireApproval("signature failure", value);
            throw new InvalidOperationException("Unexpected permission to use a modified DLL");
        }
        catch (RuntimeFile.ConfirmationRequired change) when (change.Target == file && change.Digest == file.ReadDigest()) { }
    }
    string legacy = $"{digest}|{DateTimeOffset.UtcNow:O}";
    if (RuntimeFile.Parse(legacy) is not { Allowed: false }) throw new InvalidOperationException("Lost 0.6.5 record");
    RequiresConfirmation(null);
    RequiresConfirmation(legacy);
    RequiresConfirmation(legacy + "|unknown");
    file.Approve(digest, value => saved = value);
    if (file.RequireApproval("signature failure", saved) != digest) throw new InvalidOperationException("Approval round trip");
    var original = file with { Profile = file.Profile with { ManagerSha256 = digest } };
    try
    {
        original.RequireApproval("signature failure", saved);
        throw new InvalidOperationException("A certificate error for an original DLL cannot be approved");
    }
    catch (InvalidOperationException error) when (error.GetType() == typeof(InvalidOperationException) && error.Message == "signature failure") { }
    File.WriteAllText(file.FilePath, "different");
    RequiresConfirmation(saved);
    try
    {
        file.Approve(digest, _ => throw new InvalidOperationException("Replaced stale fingerprint"));
        throw new InvalidOperationException("Changed DLL accepted");
    }
    catch (IOException) { }
    var failed = new RuntimeOperationException(["repair-manager", directory.FullName, digest], 1, digest);
    if (DiagnosticReport.Describe(failed) != "还原小米电脑管家 DLL · 退出码 1")
        throw new InvalidOperationException("Repair diagnostics must not expose the path or fingerprint");
}
finally { directory.Delete(true); }
Console.WriteLine($"PASS diagnostics: {sensitive.Length} private inputs, ownership, restart, file fingerprints and error details");
