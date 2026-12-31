using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Security.Principal;
using Windows.ApplicationModel.DataTransfer;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private (string Stage, string Error)? lastFailure;

    private async Task<string> DiagnosticMarkdown()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var report = new DiagnosticReport(UpdateRelease.CurrentVersion, InstalledApp, Environment.OSVersion.Version,
            new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator), ConfiguredMode, ManagerRuntime.Version,
            Directory.Exists(ManagerRuntime.Managed), ManagerRuntime.HasOfficialClient, manager.Listening, XiaomiModes.DetectHardwareModel());
        report.Window(Root.ActualTheme == ElementTheme.Dark, Root.XamlRoot.RasterizationScale, profile != null, profileError != null);
        if (RuntimePresent)
        {
            var target = ManagerRuntime.Target;
            await Task.Run(() => report.ManagerFile(target));
        }
        int index = 0;
        foreach (var item in pluginCatalog.Records)
            report.Plugin(item.Bundled, item.Manifest.Version, item.Enabled, item.Error != null, ++index);
        if (lastFailure is { } failure) report.Error($"本次运行最近错误 · {failure.Stage}", failure.Error);
        try
        {
            var services = await ManagerRuntime.ReadServicesAsync();
            foreach (var service in services.EnumerateArray())
                report.Service(service.GetProperty("name").GetString()!, service.GetProperty("state").GetString()!);
        }
        catch (Exception error) when (IsOperationError(error)) { report.Error("服务检查", DiagnosticReport.Describe(error)); }
        foreach (var driver in new[] { BusDriver, CastDriver, CameraDriver })
        {
            string state;
            try { state = await ManagerRuntime.PadDriverStatusAsync(driver.Group); }
            catch (Exception error) when (IsOperationError(error))
            {
                report.Error($"驱动检查 · {driver.Name}", DiagnosticReport.Describe(error));
                state = "unknown";
            }
            report.Driver(driver.Group, state);
        }
        string hardware = "";
        try
        {
            string details = await ReadHardwareDiagnosticsAsync();
            hardware = "\n#### 原厂硬件条件与设备绑定\n\n- " + details.ReplaceLineEndings("\n- ") + "\n";
        }
        catch (Exception error) when (IsOperationError(error) || error is System.Security.SecurityException)
        {
            report.Error("硬件与无线设备检查", DiagnosticReport.Describe(error));
        }
        string runtime = ManagerRuntime.Version;
        string snapshot = await Task.Run(() => DiagnosticSnapshot.Collect(AppContext.BaseDirectory, runtime));
        return report.Markdown() + hardware + "\n" + snapshot;
    }

    private async void ExportDiagnostics(object sender, RoutedEventArgs args) => await Execute(async () =>
    {
        string markdown = await DiagnosticMarkdown();
        if (ExitPending) return;
        string path = DiagnosticSnapshot.Export(DownloadsFolder(), markdown);
        Show("诊断 ZIP 已保存到下载文件夹，可手动附到 GitHub 问题中。", InfoBarSeverity.Success);
        DiagnosticSnapshot.Reveal(path);
    });

    private async void PreviewDiagnostics(object sender, RoutedEventArgs args) => await Execute(async () =>
    {
        string markdown = await DiagnosticMarkdown();
        if (ExitPending) return;
        var preview = new TextBox
        {
            AcceptsReturn = true, Text = markdown, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 340,
            Header = "请核对后手动提交。不会自动上传，也不包含原始日志。"
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(preview, "DiagnosticPreview");
        if (!await Confirm("诊断与反馈", preview, "复制 Markdown", Root.XamlRoot)) return;
        var data = new DataPackage();
        data.SetText(markdown);
        if (!Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }))
            throw new InvalidOperationException("无法写入剪贴板，请稍后重试。");
        Show("已复制诊断报告。请在 GitHub 反馈中粘贴并补充复现步骤。", InfoBarSeverity.Success);
    });
}
