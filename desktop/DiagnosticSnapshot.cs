// Shared with the standalone .NET Framework tool. Keep this file compatible with Windows csc (C# 5).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace HyperFluent.Desktop
{
    internal static class DiagnosticSnapshot
    {
        private const string Family = "{085C9B66-EB56-48F8-9FE9-097F3A6868E4}";
        private const string Desktop = "HyperFluent.Desktop.exe";
        private static readonly string[] Required = {
            Desktop, "HyperFluent.Desktop.dll", "HyperFluent.Desktop.deps.json", "HyperFluent.Desktop.runtimeconfig.json",
            "hostpolicy.dll", "hostfxr.dll", "coreclr.dll", "System.Private.CoreLib.dll", "System.Windows.Forms.dll",
            "hyperfluent-core.exe"
        };

        [DllImport("msi.dll", CharSet = CharSet.Unicode)]
        private static extern uint MsiEnumRelatedProducts(string upgradeCode, uint reserved, uint index, StringBuilder product);

        [DllImport("msi.dll", CharSet = CharSet.Unicode)]
        private static extern uint MsiGetProductInfo(string product, string property, StringBuilder value, ref uint size);

        internal static string AppVersion(string value)
        {
            var version = value.Split('+')[0];
            return Regex.IsMatch(version, @"\A[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,5}(-rc\.[1-9][0-9]?)?\z") ? version : "未知";
        }

        private static string MsiVersion(string value)
        {
            return Regex.IsMatch(value, @"\A[0-9]{1,3}\.[0-9]{1,3}\.[0-9]{1,5}(\.0)?\z") ? value : "未知";
        }

        private static string Registrations()
        {
            const uint noMoreItems = 259;
            var versions = new List<string>();
            var product = new StringBuilder(39);
            for (uint index = 0; ; index++)
            {
                var result = MsiEnumRelatedProducts(Family, 0, index, product);
                if (result == noMoreItems) break;
                if (result != 0) return "查询失败，代码 " + result;
                var version = new StringBuilder(32);
                uint length = (uint)version.Capacity;
                result = MsiGetProductInfo(product.ToString(), "VersionString", version, ref length);
                versions.Add(result == 0 ? MsiVersion(version.ToString()) : "查询失败，代码 " + result);
            }
            return versions.Count == 0 ? "未找到" : string.Join("、", versions);
        }

        internal static string Files(string folder)
        {
            var missing = Required.Where(name => !File.Exists(Path.Combine(folder, name))).ToArray();
            return missing.Length == 0 ? "均存在" : "未找到 " + string.Join("、", missing);
        }

        // Interpret insertion fields only. Never render messages, exception text, command lines or paths.
        internal static string EventSummary(string provider, int id, string[] fields)
        {
            if (provider == "MsiInstaller" && fields.Length >= 4 && fields[0] == "HyperFluent")
            {
                string stage;
                switch (id)
                {
                    case 1033: stage = "安装"; break;
                    case 1034: stage = "卸载"; break;
                    case 1035: stage = "重新配置"; break;
                    default: return "";
                }
                uint code;
                if (!uint.TryParse(fields[3], out code)) return "";
                return "MSI " + stage + " " + MsiVersion(fields[1]) + " · 结果码 " + code;
            }
            if (provider == ".NET Runtime" && (id == 1023 || id == 1026) && fields.Length > 0 &&
                Regex.IsMatch(fields[0], @"\A(?:Description: A \.NET application failed\.\r?\n)?(?:Application|应用程序)[:：][ \t]*HyperFluent\.Desktop\.exe[ \t]*(?:\r?\n|\z)", RegexOptions.IgnoreCase))
            {
                if (id == 1026) return ".NET 未处理异常 · 事件 1026";
                const string startup = ".NET 启动失败 · 事件 1023";
                return Regex.IsMatch(fields[0], @"(?<![\w.-])hostpolicy\.dll(?![\w.-])", RegexOptions.IgnoreCase)
                    ? startup + " · 涉及 hostpolicy.dll" : startup;
            }
            if (provider == "Application Error" && id == 1000 && fields.Length >= 7 &&
                string.Equals(fields[0], Desktop, StringComparison.OrdinalIgnoreCase))
            {
                const string crash = "桌面应用崩溃 · 事件 1000";
                return Regex.IsMatch(fields[6], @"\A[0-9a-fA-F]{8}\z") ? crash + " · 异常码 0x" + fields[6] : crash;
            }
            return "";
        }

        private static IEnumerable<string> EventLines()
        {
            const string filter = "*[System[(Provider[@Name='MsiInstaller'] and (EventID=1033 or EventID=1034 or EventID=1035))" +
                " or (Provider[@Name='.NET Runtime'] and (EventID=1023 or EventID=1026))" +
                " or (Provider[@Name='Application Error'] and EventID=1000)]]";
            var query = new EventLogQuery("Application", PathType.LogName, filter) { ReverseDirection = true };
            using (var reader = new EventLogReader(query))
            {
                for (int index = 0; index < 128; index++)
                {
                    using (var entry = reader.ReadEvent())
                    {
                        if (entry == null) yield break;
                        var fields = entry.Properties.Select(p => Convert.ToString(p.Value) ?? "").ToArray();
                        string summary = EventSummary(entry.ProviderName ?? "", entry.Id, fields);
                        if (summary.Length > 0)
                            yield return string.Format("- {0:yyyy-MM-dd HH:mm} · {1}", entry.TimeCreated, summary);
                    }
                }
            }
        }

        internal static string RecentEvents(IEnumerable<string> lines)
        {
            try
            {
                string events = string.Join("\n", lines.Take(24));
                return events.Length == 0 ? "- 未找到相关记录" : events;
            }
            catch (EventLogException) { return "- 无法读取应用程序事件"; }
            catch (UnauthorizedAccessException) { return "- 无权读取应用程序事件"; }
        }

        internal static string Collect(string folder)
        {
            return "- MSI 登记版本：" + Registrations() + "\n- 关键随包文件：" + Files(folder) +
                "\n\n#### 近期 HyperFluent 事件（本机时间）\n\n" + RecentEvents(EventLines());
        }

        internal static void Reveal(string path)
        {
            Process.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                "/select,\"" + path + "\"");
        }

        internal static string Export(string directory, string markdown)
        {
            var name = "HyperFluent-Diagnostics-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" +
                Guid.NewGuid().ToString("N").Substring(0, 8) + ".zip";
            var path = Path.Combine(directory, name);
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(archive.CreateEntry("diagnostics.md").Open(), new UTF8Encoding(false)))
                writer.Write(markdown);
            return path;
        }
    }
}
