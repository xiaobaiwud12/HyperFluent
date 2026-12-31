// Shared with the standalone .NET Framework tool. Keep this file compatible with Windows csc (C# 5).
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Win32;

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

        // The same five package names as Get-PadPackages. Read staged INF metadata only,
        // without enumerating devices or implying that any particular version is bound.
        internal static string DriverVersions(string system)
        {
            string store = Path.Combine(system, "DriverStore");
            string repository = Path.Combine(store, "FileRepository");
            var lines = new List<string>();
            try
            {
                if (IsLink(store) || IsLink(repository)) return "- 已跳过重定向的驱动仓库";
                foreach (string driver in new[] { "XiaomiBusEnumerator", "VirtualHID", "VirtualDisplayDriver", "VirtualAudio", "VirtualCamera" })
                {
                    var versions = new List<string>();
                    foreach (string folder in Directory.EnumerateDirectories(repository, driver + ".inf_*").Take(8))
                    {
                        string path = Path.Combine(folder, driver + ".inf");
                        try
                        {
                            versions.Add(IsLink(folder) || IsLink(path) ? "跳过链接" : InfVersion(path));
                        }
                        catch (IOException) { versions.Add("读取失败"); }
                        catch (UnauthorizedAccessException) { versions.Add("无权读取"); }
                    }
                    if (versions.Count > 0) lines.Add("- " + driver + "：" + string.Join("、", versions.Distinct()));
                }
            }
            catch (IOException) { lines.Add("- 驱动仓库读取失败"); }
            catch (UnauthorizedAccessException) { lines.Add("- 无权读取驱动仓库"); }
            return lines.Count == 0 ? "- 未找到匹配的驱动包" : string.Join("\n", lines);
        }

        private static bool IsLink(string path)
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }

        private static string InfVersion(string path)
        {
            const int limit = 16 * 1024;
            byte[] data;
            using (var file = File.OpenRead(path))
            using (var reader = new BinaryReader(file))
                data = reader.ReadBytes(limit + 1);
            using (var reader = new StreamReader(new MemoryStream(data), Encoding.UTF8, true))
            {
                bool versionSection = false;
                while (true)
                {
                    var line = reader.ReadLine();
                    if (line == null || data.Length > limit && reader.EndOfStream) break;
                    line = line.Split(';')[0].Trim();
                    if (line.StartsWith("[", StringComparison.Ordinal))
                        versionSection = string.Equals(line, "[Version]", StringComparison.OrdinalIgnoreCase);
                    if (!versionSection || !line.StartsWith("DriverVer", StringComparison.OrdinalIgnoreCase)) continue;
                    var field = Regex.Match(line, @"\ADriverVer\s*=\s*[0-9]{1,2}/[0-9]{1,2}/[0-9]{4}\s*,\s*([0-9]{1,5}(?:\.[0-9]{1,5}){3})\z",
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    if (!field.Success) continue;
                    var version = new Version(field.Groups[1].Value);
                    if (version.Major <= 65535 && version.Minor <= 65535 && version.Build <= 65535 && version.Revision <= 65535)
                        return version.ToString(4);
                }
            }
            return "版本未知";
        }

        internal static string CastBindingOutput(string folder, string runtime)
        {
            string executable = Path.Combine(folder, "hyperfluent-core.exe");
            if (!File.Exists(executable)) return CastBindingFailure("缺少核心程序");
            if (runtime.Length == 0)
            {
                try
                {
                    var pinned = Registry.GetValue(@"HKEY_CURRENT_USER\Software\HyperFluent", "RuntimeVersion", null);
                    if (pinned != null) runtime = string.Format(CultureInfo.InvariantCulture, "{0}", pinned);
                }
                catch (SecurityException) { return CastBindingFailure("无法读取运行时配置"); }
                catch (UnauthorizedAccessException) { return CastBindingFailure("无法读取运行时配置"); }
                catch (IOException) { return CastBindingFailure("无法读取运行时配置"); }
            }
            if (runtime.Length > 0 && !Regex.IsMatch(runtime, @"\A[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,4}\z"))
                return CastBindingFailure("运行时配置无效");
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder,
                RedirectStandardOutput = true, RedirectStandardError = true,
                Arguments = (runtime.Length == 0 ? "" : "--runtime " + runtime + " ") + "cast-drivers diagnose"
            };
            try
            {
                using (var process = Process.Start(start))
                {
                    if (process == null) return CastBindingFailure("无法启动核心程序");
                    Task<string> output = process.StandardOutput.ReadToEndAsync();
                    Task<string> error = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(30000))
                    {
                        process.Kill();
                        process.WaitForExit(5000);
                        return CastBindingFailure("等待超时");
                    }
                    Task.WaitAll(output, error);
                    if (process.ExitCode != 0)
                        return CastBindingFailure("核心退出码 " + process.ExitCode.ToString(CultureInfo.InvariantCulture));
                    return CastBindings(output.Result);
                }
            }
            catch (Win32Exception) { return CastBindingFailure("无法启动核心程序"); }
            catch (InvalidOperationException) { return CastBindingFailure("无法启动核心程序"); }
            catch (IOException) { return CastBindingFailure("读取结果失败"); }
            catch (UnauthorizedAccessException) { return CastBindingFailure("无权运行核心程序"); }
            catch (AggregateException) { return CastBindingFailure("读取结果失败"); }
        }

        internal static string CastBindings(string output)
        {
            if (string.IsNullOrEmpty(output)) return CastBindingFailure("返回内容为空");
            string normalized = output.Replace("\r\n", "\n").TrimEnd('\n');
            string[] lines = normalized.Split('\n');
            if (lines.Length != 15 || lines[0] != "schema=1") return CastBindingFailure("返回内容无效");
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int index = 1; index < lines.Length; index++)
            {
                int split = lines[index].IndexOf('=');
                if (split <= 0 || split == lines[index].Length - 1) return CastBindingFailure("返回内容无效");
                string key = lines[index].Substring(0, split);
                string value = lines[index].Substring(split + 1);
                if (fields.ContainsKey(key)) return CastBindingFailure("返回内容无效");
                fields[key] = value;
            }
            if (fields.Count != 14) return CastBindingFailure("返回内容无效");
            string displayState, displayParent, displayInf, displayRepository, displayService, displayProblem, displayProtected;
            string audioState, audioParent, audioInf, audioRepository, audioService, audioProblem, audioProtected;
            if (!ReadCastComponent(fields, "display", out displayState, out displayParent, out displayInf,
                    out displayRepository, out displayService, out displayProblem, out displayProtected) ||
                !ReadCastComponent(fields, "audio", out audioState, out audioParent, out audioInf,
                    out audioRepository, out audioService, out audioProblem, out audioProtected))
                return CastBindingFailure("返回内容无效");
            var text = new StringBuilder();
            text.AppendLine("#### 活动显示与音频绑定（只读）").AppendLine();
            text.AppendLine(CastComponentLine("显示", displayState, displayParent, displayInf, displayRepository,
                displayService, displayProblem, displayProtected));
            text.AppendLine(CastComponentLine("音频", audioState, audioParent, audioInf, audioRepository,
                audioService, audioProblem, audioProtected));
            text.Append("- 未枚举仅表示当前没有活动端点，不代表驱动未入库或连接失败。");
            return text.ToString();
        }

        private static bool ReadCastComponent(Dictionary<string, string> fields, string prefix,
            out string state, out string parent, out string inf, out string repository,
            out string service, out string problem, out string guard)
        {
            state = ""; parent = ""; inf = ""; repository = ""; service = ""; problem = ""; guard = "";
            string[] names = { "state", "parent", "inf", "repository", "service", "problem", "protected" };
            for (int index = 0; index < names.Length; index++)
                if (!fields.ContainsKey(prefix + "." + names[index])) return false;
            state = fields[prefix + ".state"];
            parent = fields[prefix + ".parent"];
            inf = fields[prefix + ".inf"];
            repository = fields[prefix + ".repository"];
            service = fields[prefix + ".service"];
            problem = fields[prefix + ".problem"];
            guard = fields[prefix + ".protected"];
            if (!CastToken(state, "not-enumerated", "in-use", "external", "error", "unknown") ||
                !CastToken(parent, "managed", "external", "other", "none", "unknown", "mixed") ||
                !CastToken(inf, "managed", "external", "mismatch", "none", "unknown", "mixed") ||
                !CastToken(repository, "managed", "external", "mismatch", "none", "unknown") ||
                !CastProblem(problem) || !CastToken(guard, "yes", "no", "unknown")) return false;
            string[] services = prefix == "display"
                ? new[] { "VirtualDisplayDriver", "WUDFRd", "other", "none", "unknown", "mixed" }
                : new[] { "VirtualAudio", "other", "none", "unknown", "mixed" };
            if (!CastToken(service, services)) return false;
            if (state == "not-enumerated" &&
                (guard != "no" || parent != "none" || inf != "none" || service != "none" || problem != "none")) return false;
            if ((state == "in-use" || state == "external" || state == "error") && guard != "yes") return false;
            if (state == "unknown" && guard != "yes" && guard != "unknown") return false;
            return true;
        }

        private static bool CastToken(string value, params string[] allowed)
        {
            return Array.IndexOf(allowed, value) >= 0;
        }

        private static bool CastProblem(string value)
        {
            if (CastToken(value, "none", "unknown", "mixed")) return true;
            uint code;
            return uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out code) &&
                code.ToString(CultureInfo.InvariantCulture) == value;
        }

        private static string CastComponentLine(string title, string state, string parent, string inf,
            string repository, string service, string problem, string guard)
        {
            string stateLabel;
            switch (state)
            {
                case "not-enumerated":
                    stateLabel = repository == "managed" ? "未枚举（已入库）" :
                        repository == "external" ? "未枚举（外部包）" :
                        repository == "mismatch" ? "未枚举（与托管记录不符）" :
                        repository == "unknown" ? "未枚举（仓库未知）" : "未枚举（未入库）";
                    break;
                case "in-use": stateLabel = "使用中（绑定正常，占用保护）"; break;
                case "external": stateLabel = "外部活动端点（保留原归属）"; break;
                case "error": stateLabel = "异常（占用保护）"; break;
                default: stateLabel = "无法确认"; break;
            }
            string parentLabel = parent == "managed" ? "托管虚拟总线" :
                parent == "external" ? "外部/复用虚拟总线" :
                parent == "other" ? "其他父项" : parent == "mixed" ? "多个父项不一致" :
                parent == "none" ? "无" : "未知";
            string infLabel = inf == "managed" ? "匹配托管包" :
                inf == "external" ? "匹配外部包" :
                inf == "mismatch" ? "与仓库不符" : inf == "mixed" ? "多个端点不一致" :
                inf == "none" ? "无" : "未知";
            string repositoryLabel = repository == "managed" ? "托管" :
                repository == "external" ? "外部" :
                repository == "mismatch" ? "与托管记录不符" : repository == "none" ? "未入库" : "未知";
            string serviceLabel = service == "VirtualDisplayDriver" ? "VirtualDisplayDriver" :
                service == "WUDFRd" ? "WUDFRd（显示框架）" :
                service == "VirtualAudio" ? "VirtualAudio" :
                service == "other" ? "其他服务" : service == "mixed" ? "多个端点不一致" :
                service == "none" ? "无" : "未知";
            string problemLabel = problem == "none" ? "无" :
                problem == "unknown" ? "未知" : problem == "mixed" ? "不一致" : problem;
            string guardLabel = guard == "yes" ? "是" : guard == "no" ? "否" : "未知";
            return "- " + title + "：" + stateLabel + " · 总线父项：" + parentLabel + " · INF：" + infLabel +
                " · 仓库：" + repositoryLabel + " · 服务：" + serviceLabel + " · 问题码：" + problemLabel +
                " · 占用保护：" + guardLabel;
        }

        private static string CastBindingFailure(string reason)
        {
            return "#### 活动显示与音频绑定（只读）\n\n- 无法检查（" + reason + "）。";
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
                ushort code;
                if (fields[3].Length > 5 || !ushort.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out code)) return "";
                return "MSI " + stage + " " + MsiVersion(fields[1]) + " · 结果码 " + code;
            }
            if (provider == ".NET Runtime" && (id == 1023 || id == 1026) && fields.Length > 0 &&
                Regex.IsMatch(fields[0], @"\A(?:Description: A \.NET application failed\.\r?\n)?(?:Application|应用程序)[:：][ \t]*HyperFluent\.Desktop\.exe[ \t]*(?:\r?\n|\z)", RegexOptions.IgnoreCase))
            {
                if (id == 1026) return ".NET 未处理异常 · 事件 1026";
                var involved = Required.Skip(1).Where(name => Regex.IsMatch(fields[0],
                    @"(?<![\w.-])" + Regex.Escape(name) + @"(?![\w.-])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
                string names = string.Join("、", involved);
                return ".NET 启动失败 · 事件 1023" + (names.Length == 0 ? "" : " · 涉及 " + names);
            }
            if (provider == "Application Error" && id == 1000 && fields.Length >= 7 &&
                string.Equals(fields[0], Desktop, StringComparison.OrdinalIgnoreCase))
            {
                string crash = "桌面应用崩溃 · 事件 1000";
                string module = Required.Concat(new[] { "Microsoft.UI.Xaml.dll", "CoreMessagingXP.dll", "KERNELBASE.dll" })
                    .FirstOrDefault(name => string.Equals(name, fields[3], StringComparison.OrdinalIgnoreCase)) ?? "";
                if (module.Length > 0) crash += " · 模块 " + module;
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
                            yield return string.Format(CultureInfo.InvariantCulture, "- {0:yyyy-MM-dd HH:mm:ss} · {1}", entry.TimeCreated, summary);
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

        // Severity is not a result. In particular a drop request can be logged at ERROR.
        private static string VendorEvent(string message)
        {
            const string end = @"(?=$|[\s,;)\]}])";
            var action = Regex.Match(message, @"\b(HandleDropToPadRequest|OnDisplayChangeFromWM)\b");
            if (action.Success)
            {
                bool request = action.Value == "HandleDropToPadRequest";
                string field = request ? @"\bproject status\s*=" : @"\btar_project_status\s*:";
                var mode = Regex.Match(message.Substring(action.Index + action.Length), field + @"\s*([01])" + end);
                if (mode.Success) return (request ? "投屏请求" : "显示变更目标") + (mode.Groups[1].Value == "1" ? " · 扩展" : " · 镜像");
            }
            if (message.Contains("SetDisplayConfig"))
            {
                var failure = Regex.Match(message, @"\bEnsureDisplaySetting\.(Extend|Clone|Mirror)\.SetDisplayConfig failed:\s*(?:([1-9][0-9]{0,4})" + end + ")?");
                if (failure.Success)
                {
                    string stage = (failure.Groups[1].Value == "Extend" ? "扩展" : "镜像") + " · SetDisplayConfig 失败";
                    ushort code;
                    return ushort.TryParse(failure.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out code)
                        ? stage + " · 代码 " + code : stage;
                }
            }
            if (Regex.IsMatch(message, @"\btransion coop_waiting_coop_exiting\b")) return "协同从等待转为退出中 · coop_waiting_coop_exiting";
            if (Regex.IsMatch(message, @"\btransion coop_waiting_coop_working\b")) return "协同从等待转为工作中 · coop_waiting_coop_working";
            if (Regex.IsMatch(message, @"\bon time out, business type\s*=\s*1" + end)) return "协同超时 · 业务类型 1";
            if (Regex.IsMatch(message, @"\bcooperation_working\b")) return "协同工作态标记 · cooperation_working";
            if (Regex.IsMatch(message, @"\bMiAccountBase::OnAccountLogout\b")) return "账号服务 · 收到退出信号";
            if (Regex.IsMatch(message, @"\bMiAccountBase::OnAccountLogin\b")) return "账号服务 · 收到登录信号";
            if (message.Contains("RefreshAccountRegion") && message.Contains("get account region timeout")) return "账号初始化 · 获取区域超时";
            if (message.Contains("UserInfo::GetRegionCode") && message.Contains("can not get user token")) return "账号初始化 · 未取得用户令牌";
            return "";
        }

        internal static string ManagerLogs(string programData, DateTime day)
        {
            const string stamp = @"(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d[.,]\d{3})";
            const string manager = @"^\[" + stamp + @"\] \[[a-z_]+\] \[pid \d+ tid \d+\] \[(debug|info|warning|error|critical)\] ";
            const string share = "^" + stamp + @" (DEBUG|INFO|WARNING|ERROR|FATAL) ";
            const string account = @"^(\d\d/\d\d/\d\d \d\d:\d\d:\d\d\.\d{3}) - \[\d+,\d+\] - (DEBUG|INFO|WARN|ERROR|FATAL) ";
            var lines = new List<string>();
            var events = new List<KeyValuePair<DateTime, string>>();
            string date = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            AddLog(lines, events, programData, "管家服务", @"PCManager\logs\service\log_" + date, manager);
            AddLog(lines, events, programData, "管家业务", @"PCManager\logs\business\log_" + date, manager);
            AddLog(lines, events, programData, "互联宿主", @"PCManager\logs\mi_smart_share_host\log_" + date, manager);
            AddLog(lines, events, programData, "服务适配", @"PCManager\logs\svrc_adapter\svrc_adapter_log_" + date, manager);
            AddLog(lines, events, programData, "应用操作", @"PCManager\logs\app_side_action\app_side_action_log_" + date, manager);
            AddLog(lines, events, programData, "互联", @"AIot\Log\smart_share_log.txt", share);
            AddLog(lines, events, programData, "互联设备", @"AIot\Log\smart_share_device_log.txt", share);
            AddLog(lines, events, programData, "接续", @"AIot\Log\MiSmartShareHandoff.txt", share);
            AddLog(lines, events, programData, "互联登录", @"AIot\Log\misso_log.txt", share);
            AddLog(lines, events, programData, "设备服务", @"MiDeviceService\log\MiDeviceService_log.txt", share);
            AddLog(lines, events, programData, "账号服务", @"MiService\miservice.log", account);
            if (lines.Count == 0) lines.Add("- 未匹配到警告或错误记录");
            if (events.Count > 0)
            {
                lines.Add("\n#### 原厂关键事件（按日志时间，最近 24 条）\n");
                lines.AddRange(events.OrderBy(item => item.Key).Skip(Math.Max(0, events.Count - 24))
                    .Select(item => "- " + item.Key.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " · " + item.Value));
            }
            return string.Join("\n", lines);
        }

        private static void AddLog(List<string> lines, List<KeyValuePair<DateTime, string>> events,
            string programData, string label, string relative, string header)
        {
            const int limit = 128 * 1024;
            string tail;
            try
            {
                string path = programData;
                foreach (string part in (@"MI\" + relative).Split('\\'))
                {
                    path = Path.Combine(path, part);
                    if (IsLink(path))
                    {
                        lines.Add("- " + label + "：已跳过链接");
                        return;
                    }
                }
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new BinaryReader(stream))
                {
                    // Read one preceding byte to distinguish a complete header from a cut-off message.
                    long start = Math.Max(0, stream.Length - limit - 1);
                    stream.Position = start;
                    tail = Encoding.ASCII.GetString(reader.ReadBytes(limit + 1));
                    if (start > 0 || tail.Length > limit)
                    {
                        int newline = tail.IndexOf('\n');
                        if (newline < 0) return;
                        tail = tail.Substring(newline + 1);
                    }
                }
            }
            catch (FileNotFoundException) { return; }
            catch (DirectoryNotFoundException) { return; }
            catch (UnauthorizedAccessException) { lines.Add("- " + label + "：无权读取"); return; }
            catch (IOException) { lines.Add("- " + label + "：读取失败"); return; }

            int warnings = 0, errors = 0;
            DateTime latest = DateTime.MinValue;
            foreach (Match match in Regex.Matches(tail, header, RegexOptions.Multiline))
            {
                DateTime time;
                string stamp = match.Groups[1].Value;
                string format = stamp[2] == '/' ? "MM/dd/yy HH:mm:ss.fff" : "yyyy-MM-dd HH:mm:ss.fff";
                if (!DateTime.TryParseExact(stamp.Replace(',', '.'), format, CultureInfo.InvariantCulture, DateTimeStyles.None, out time)) continue;
                int start = match.Index + match.Length;
                int end = tail.IndexOf('\n', start);
                string message = tail.Substring(start, (end < 0 ? tail.Length : end) - start);
                string detail = VendorEvent(message);
                if (detail.Length != 0) events.Add(new KeyValuePair<DateTime, string>(time, label + " · " + detail));
                switch (match.Groups[2].Value.ToUpperInvariant())
                {
                    case "WARN": case "WARNING": warnings++; break;
                    case "ERROR": case "FATAL": case "CRITICAL": errors++; break;
                    default: continue;
                }
                if (time > latest) latest = time;
            }
            if (warnings + errors > 0)
                lines.Add("- " + label + "：警告 " + warnings + " · 错误 " + errors +
                    " · 最近 " + latest.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        }

        internal static string Collect(string folder)
        {
            return Collect(folder, "");
        }

        internal static string Collect(string folder, string runtime)
        {
            return "- MSI 登记版本：" + Registrations() + "\n- 关键随包文件：" + Files(folder) +
                "\n\n#### 驱动仓库中的包版本（每种最多 8 个，绑定状态另查）\n\n" + DriverVersions(Environment.SystemDirectory) +
                "\n\n" + CastBindingOutput(folder, runtime) +
                "\n\n#### 近期关键操作（当前用户，本机时间，最多 32 条）\n\n" + DiagnosticHistory.Recent() +
                "\n\n#### 近期 HyperFluent 事件（本机时间）\n\n" + RecentEvents(EventLines()) +
                "\n\n#### 原厂日志摘要（按日滚动的日志只查今天，每份末尾 128 KiB）\n\n" +
                ManagerLogs(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), DateTime.Today);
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
