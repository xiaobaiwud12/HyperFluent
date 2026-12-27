// Built with the Windows .NET Framework compiler so a missing app runtime cannot block diagnostics.
using System;
using System.Diagnostics;
using System.IO;
using System.Windows.Forms;
using HyperFluent.Desktop;

internal static class DiagnosticTool
{
    private static int Main(string[] args)
    {
        if (args.Length > 1 || (args.Length == 1 && args[0] != "--installed")) return 2;
        string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "HyperFluent", "App");
        string folder = args.Length == 1 ? installed : Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, ".."));
        string source = string.Equals(installed, folder, StringComparison.OrdinalIgnoreCase) ? "安装目录" : "解压目录";
        string exe = Path.Combine(folder, "HyperFluent.Desktop.exe");
        string version = File.Exists(exe) ? DiagnosticSnapshot.AppVersion(FileVersionInfo.GetVersionInfo(exe).ProductVersion ?? "") : "未找到";
        string report = "### HyperFluent 诊断\n\n- 独立诊断 · " + source + " · 版本：" + version +
            "\n- Windows：" + Environment.OSVersion.Version + "\n" + DiagnosticSnapshot.Collect(folder);
        string path;
        try
        {
            path = DiagnosticSnapshot.Export(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), report);
        }
        catch (UnauthorizedAccessException)
        {
            MessageBox.Show("无法写入桌面目录，请检查写入权限。", "HyperFluent");
            return 1;
        }
        catch (IOException)
        {
            MessageBox.Show("无法保存诊断 ZIP，请检查桌面目录和可用空间。", "HyperFluent");
            return 1;
        }
        DiagnosticSnapshot.Reveal(path);
        return 0;
    }
}
