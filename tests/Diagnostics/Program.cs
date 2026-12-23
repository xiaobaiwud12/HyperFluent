using HyperFluent.Desktop;

var sensitive = new[] { @"C:\Users\private-user\secret", "private@example.test", "10.1.2.3",
    "fe80::a", "serial-xyz", "PRIVATE-PC", "clipboard.example", "TM2420\nprivate", "![a](https://bad.example)" };
DiagnosticReport New(string? mode, string? model) =>
    new(new Version(1, 2, 3), true, new Version(10, 0, 26100), false, mode,
        RuntimeProfile.Primary.Version, true, false, false, model);
foreach (string secret in sensitive)
{
    var report = New(secret, secret);
    report.Service(secret, secret);
    report.Service("MiService", secret);
    report.Driver("camera-drivers", secret);
    report.Plugin(false, secret, false, true);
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
    foreach (var expected in new[] { RuntimeProfile.Primary.Version, "未配置或未知", "未识别小米机型", "未知版本", "未能完整检查" })
        if (!report.Markdown().Contains(expected)) throw new InvalidDataException($"Missing {expected}");
    if (report.Markdown().Contains(secret))
        throw new InvalidDataException("Unsafe diagnostic output");
}
var known = New("独立部署", "TM2420");
known.Error("登录", DiagnosticReport.Describe(new RuntimeOperationException(["services", "start", "MiService"], 1, "private")));
if (!known.Markdown().Contains("登记并启动小米账号服务 · 退出码 1") || known.Markdown().Contains("private"))
    throw new InvalidOperationException("Account service status");
known.Service("MiService", "external");
known.Service("MAFSvr", "running");
known.Driver("pad-drivers", "pending");
known.Plugin(true, "0.1.0", true, false);
known.Error("选择文件", DiagnosticReport.Describe(new UnauthorizedAccessException("private")));
foreach (var expected in new[] { "独立部署", "TM2420", "外部", "托管 · running", "待重启：是", "0.1.0", "权限不足", "0x80070005" })
    if (!known.Markdown().Contains(expected)) throw new InvalidDataException($"Missing {expected}");
Console.WriteLine($"PASS diagnostics: {sensitive.Length} private inputs, ownership, restart and error details");
