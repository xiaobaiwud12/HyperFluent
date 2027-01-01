// Shared with the read-only .NET Framework tool (C# 5).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace HyperFluent.Desktop
{
    // Persisted byte values. Append new entries without renumbering.
    internal enum DiagnosticStep : byte
    {
        Deploy = 1, Verify, ManagerDll, Repair, AccountDeploy, AccountStart, Clients, Consent,
        Login, LoginCheck, RecoverLogin, DriverSetup, Bus, Cast, Camera, Hardware, Disk,
        ServiceChange, RemoveRuntime, HostStart, DeviceDeploy, HostExit, DriverTool,
        BackgroundLaunch, MainLaunch, QuickLaunch, RedirectMain, BackgroundWindow, ServiceWait, HostRetry, RepairHandoff,
        RegisterExtension, AutoHandoff
    }

    internal enum DiagnosticResult : byte
    {
        Started = 1, Completed, Failed, Cancelled, Timeout, Restart, Same, Changed, Missing, Unreadable,
        Confirmed, NotConfirmed, Ready, SignedOut, Stalled, Unknown, Install, Supplement, Reuse, Skip,
        Remove, BindingError, Verified, Mismatch, NotReady
    }

    internal static partial class DiagnosticHistory
    {
        internal const string PreferencesPath = @"Software\HyperFluent";
        private const string ValueName = "DiagnosticHistoryV1";
        // UTC ticks, step, result and a restricted status code. No text fields.
        private const int Size = 12;
        private const int Limit = 32 * Size;
        private static readonly Dictionary<DiagnosticStep, string> Steps = new Dictionary<DiagnosticStep, string>
        {
            { DiagnosticStep.Deploy, "部署运行时" }, { DiagnosticStep.Verify, "完整运行时校验" },
            { DiagnosticStep.ManagerDll, "XiaomiPCManager.dll 比对" }, { DiagnosticStep.Repair, "还原小米电脑管家 DLL" },
            { DiagnosticStep.AccountDeploy, "提取并验证小米账号组件" }, { DiagnosticStep.AccountStart, "登记并启动小米账号服务" },
            { DiagnosticStep.Clients, "登记小米组件安装信息" }, { DiagnosticStep.Consent, "本版本互联授权确认" },
            { DiagnosticStep.Login, "请求小米登录" }, { DiagnosticStep.LoginCheck, "互联登录自检" },
            { DiagnosticStep.RecoverLogin, "恢复互联登录" }, { DiagnosticStep.DriverSetup, "批量部署驱动" },
            { DiagnosticStep.Bus, "总线和 HID 驱动" }, { DiagnosticStep.Cast, "显示和音频驱动" },
            { DiagnosticStep.Camera, "摄像头驱动" }, { DiagnosticStep.Hardware, "硬件详细参数查询" },
            { DiagnosticStep.Disk, "硬盘详情查询" }, { DiagnosticStep.ServiceChange, "运行时服务变更" },
            { DiagnosticStep.RemoveRuntime, "移除运行时" }, { DiagnosticStep.HostStart, "启动互联宿主" },
            { DiagnosticStep.DeviceDeploy, "部署设备服务" }, { DiagnosticStep.HostExit, "互联宿主退出" },
            { DiagnosticStep.DriverTool, "驱动工具" },
            { DiagnosticStep.BackgroundLaunch, "后台登录启动" }, { DiagnosticStep.MainLaunch, "普通启动" },
            { DiagnosticStep.QuickLaunch, "快捷入口启动" }, { DiagnosticStep.RedirectMain, "收到二次启动主窗口请求" },
            { DiagnosticStep.BackgroundWindow, "后台实例显示主窗口" }, { DiagnosticStep.ServiceWait, "等待互联服务" },
            { DiagnosticStep.HostRetry, "重试启动互联宿主" }, { DiagnosticStep.RepairHandoff, "修复应用接力" },
            { DiagnosticStep.RegisterExtension, "注册互传右键菜单" },
            { DiagnosticStep.AutoHandoff, "自动恢复应用接力" }
        };
        private static readonly Dictionary<DiagnosticResult, string> Results = new Dictionary<DiagnosticResult, string>
        {
            { DiagnosticResult.Started, "开始" }, { DiagnosticResult.Completed, "完成" },
            { DiagnosticResult.Failed, "失败" }, { DiagnosticResult.Cancelled, "取消" },
            { DiagnosticResult.Timeout, "超时" }, { DiagnosticResult.Restart, "需要重启" },
            { DiagnosticResult.Same, "与原包一致" }, { DiagnosticResult.Changed, "与原包不同" },
            { DiagnosticResult.Missing, "缺失" }, { DiagnosticResult.Unreadable, "无法读取" },
            { DiagnosticResult.Confirmed, "已确认" }, { DiagnosticResult.NotConfirmed, "未确认" },
            { DiagnosticResult.Ready, "收到登录信号" }, { DiagnosticResult.SignedOut, "收到退出信号" },
            { DiagnosticResult.Stalled, "初始化异常信号" }, { DiagnosticResult.Unknown, "未确认状态" },
            { DiagnosticResult.Install, "请求安装" }, { DiagnosticResult.Supplement, "请求核对并补装" },
            { DiagnosticResult.Reuse, "复用已有驱动" }, { DiagnosticResult.Skip, "跳过安装" },
            { DiagnosticResult.Remove, "请求移除" }, { DiagnosticResult.BindingError, "活动设备或绑定异常" },
            { DiagnosticResult.Verified, "安装核验通过" }, { DiagnosticResult.Mismatch, "核验未通过" },
            { DiagnosticResult.NotReady, "账号未就绪" }
        };

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
        private static extern int RegQueryValueEx(SafeRegistryHandle key, string name, IntPtr reserved,
            out int type, [Out] byte[] value, ref int length);

        private static byte[] Read(RegistryKey key)
        {
            // Bound the read itself even if another program replaced the value.
            byte[] data = new byte[Limit];
            int type, length = data.Length;
            int status = RegQueryValueEx(key.Handle, ValueName, IntPtr.Zero, out type, data, ref length);
            if (status == 2) return new byte[0];
            if (status != 0 && status != 234) throw new IOException("Cannot read diagnostic history");
            if (status == 234 || type != (int)RegistryValueKind.Binary || length % Size != 0)
                throw new InvalidDataException("Invalid diagnostic history");
            Array.Resize(ref data, length);
            return data;
        }

        private static bool KnownCode(int code)
        {
            switch (code)
            {
                case 0: case 1: case 2: case 3: case 5: case 21: case 32: case 87: case 1223: case 1603: case 3010:
                    return true;
                default: return false;
            }
        }

        private static bool Valid(byte[] data, DateTime utcNow)
        {
            if (data.Length > Limit || data.Length % Size != 0) return false;
            for (int offset = 0; offset < data.Length; offset += Size)
            {
                long ticks = BitConverter.ToInt64(data, offset);
                var step = (DiagnosticStep)data[offset + 8];
                var result = (DiagnosticResult)data[offset + 9];
                int code = BitConverter.ToUInt16(data, offset + 10);
                if (ticks < new DateTime(2000, 1, 1).Ticks || ticks > utcNow.Ticks ||
                    !Steps.ContainsKey(step) || !Results.ContainsKey(result) || !KnownCode(code)) return false;
                if (code != 0 && result != DiagnosticResult.Failed && result != DiagnosticResult.Cancelled &&
                    result != DiagnosticResult.Restart) return false;
            }
            return true;
        }

        internal static string Describe(byte[] data, DateTime utcNow)
        {
            if (!Valid(data, utcNow)) return "- 操作记录格式无效";
            var lines = new List<string>();
            for (int offset = 0; offset < data.Length; offset += Size)
            {
                var time = new DateTime(BitConverter.ToInt64(data, offset), DateTimeKind.Utc).ToLocalTime();
                var step = (DiagnosticStep)data[offset + 8];
                var result = (DiagnosticResult)data[offset + 9];
                int code = BitConverter.ToUInt16(data, offset + 10);
                lines.Add("- " + time.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " · " +
                    Steps[step] + " · " + Results[result] + (code == 0 ? "" : " · 代码 " + code));
            }
            return lines.Count == 0 ? "- 暂无操作记录" : string.Join("\n", lines);
        }

        internal static string Recent()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(PreferencesPath))
                    return key == null ? "- 暂无操作记录" : Describe(Read(key), DateTime.UtcNow);
            }
            catch (InvalidDataException) { return "- 操作记录格式无效"; }
            catch (IOException) { return "- 无法读取操作记录"; }
            catch (UnauthorizedAccessException) { return "- 无权读取操作记录"; }
            catch (System.Security.SecurityException) { return "- 无权读取操作记录"; }
        }
    }
}
