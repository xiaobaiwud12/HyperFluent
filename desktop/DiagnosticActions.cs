using System.ComponentModel;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace HyperFluent.Desktop;

// Only the desktop writes, under the same per-user key removed by complete uninstall.
internal static partial class DiagnosticHistory
{
    private static readonly object Gate = new();

    internal static byte[] Append(byte[] previous, DateTime utc, DiagnosticStep step, DiagnosticResult result, int code)
    {
        int keep = Valid(previous, utc) ? Math.Min(previous.Length, Limit - Size) : 0;
        var data = new byte[keep + Size];
        Buffer.BlockCopy(previous, previous.Length - keep, data, 0, keep);
        BitConverter.TryWriteBytes(data.AsSpan(keep), utc.Ticks);
        data[keep + 8] = (byte)step;
        data[keep + 9] = (byte)result;
        if (KnownCode(code)) BitConverter.TryWriteBytes(data.AsSpan(keep + 10), (ushort)code);
        return data;
    }

    internal static void Record(DiagnosticStep step, DiagnosticResult result, int code = 0)
    {
        if (step == 0) return;
        lock (Gate)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(PreferencesPath, writable: true);
                if (key == null) return;
                byte[] previous;
                try { previous = Read(key); }
                catch (InvalidDataException) { previous = []; } // Replace malformed data only on a new operation.
                var data = Append(previous, DateTime.UtcNow, step, result, code);
                key.SetValue(ValueName, data, RegistryValueKind.Binary);
                // Persist the start before the opt-in queries associated with abrupt system restarts.
                if (result == DiagnosticResult.Started && step is DiagnosticStep.Hardware or DiagnosticStep.Disk)
                    key.Flush();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                // A failed diagnostic write must not interrupt the operation being observed.
                System.Diagnostics.Debug.WriteLine("HyperFluent diagnostic history unavailable.");
            }
        }
    }

    internal static void Failure(DiagnosticStep step, Exception error)
    {
        var result = error switch
        {
            TimeoutException => DiagnosticResult.Timeout,
            OperationCanceledException or Win32Exception { NativeErrorCode: 1223 } => DiagnosticResult.Cancelled,
            _ => DiagnosticResult.Failed
        };
        int code = error switch
        {
            RuntimeOperationException operation => operation.ExitCode,
            Win32Exception native => native.NativeErrorCode,
            UnauthorizedAccessException => 5,
            _ => 0
        };
        Record(step, result, code);
    }

    internal static async Task<T> Track<T>(DiagnosticStep step, Func<Task<T>> run, Func<T, DiagnosticResult> outcome)
    {
        Record(step, DiagnosticResult.Started);
        try
        {
            T value = await run();
            var result = outcome(value);
            Record(step, result, result == DiagnosticResult.Restart ? 3010 : 0);
            return value;
        }
        catch (Exception error)
        {
            Failure(step, error);
            throw;
        }
    }

    internal static DiagnosticStep Driver(string group) => group switch
    {
        "pad-drivers" => DiagnosticStep.Bus,
        "cast-drivers" => DiagnosticStep.Cast,
        "camera-drivers" => DiagnosticStep.Camera,
        _ => 0
    };

    internal static DiagnosticResult DriverVerification(string group, string state)
    {
        if (state == "binding-error") return DiagnosticResult.BindingError;
        if (!DriverState.InstallationVerified(group, state)) return DiagnosticResult.Mismatch;
        return state == "installed" ? DiagnosticResult.Verified : DiagnosticResult.Reuse;
    }

    // Invoke-PadTool emits this fixed prefix before the untrusted tool output.
    internal static int DriverError(string? detail)
    {
        if (detail == null) return 0;
        var match = Regex.Match(detail, @"(?:\A|: )Driver operation failed \(([1-9][0-9]{0,4})\)(?= |$)");
        return match.Success && int.TryParse(match.Groups[1].Value, out int code) && KnownCode(code) ? code : 0;
    }

    internal static string Stage(string[] args) => Steps.GetValueOrDefault(Command(args), "运行时操作");

    internal static DiagnosticStep Command(string[] args) => args switch
    {
        ["deploy" or "setup", ..] => DiagnosticStep.Deploy,
        ["repair-manager", _, _] => DiagnosticStep.Repair,
        ["deploy-account", _] => DiagnosticStep.AccountDeploy,
        ["deploy-device", ..] => DiagnosticStep.DeviceDeploy,
        ["services", "start", "MiService"] => DiagnosticStep.AccountStart,
        ["services", "repair-handoff", ..] => DiagnosticStep.RepairHandoff,
        ["services", ..] => DiagnosticStep.ServiceChange,
        ["clients", "register"] => DiagnosticStep.Clients,
        ["lan", "recover", ..] => DiagnosticStep.RecoverLogin,
        ["setup-drivers", ..] => DiagnosticStep.DriverSetup,
        ["uninstall" or "uninstall-full", ..] => DiagnosticStep.RemoveRuntime,
        [var group, ..] => Driver(group),
        _ => 0
    };

    internal static DiagnosticStep Progress(string label) => label switch
    {
        "提取并验证小米账号服务 MiService 及运行库" => DiagnosticStep.AccountDeploy,
        "注册并启动服务 · MiService" => DiagnosticStep.AccountStart,
        "安装驱动 · 虚拟总线和 HID" => DiagnosticStep.Bus,
        "安装驱动 · 虚拟显示和音频" => DiagnosticStep.Cast,
        "安装驱动 · 虚拟摄像头" => DiagnosticStep.Camera,
        _ => 0
    };
}
