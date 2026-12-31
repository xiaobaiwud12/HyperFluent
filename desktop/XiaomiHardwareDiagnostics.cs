using System.Management;
using Microsoft.Win32;
using static HyperFluent.Desktop.XiaomiHardware;

namespace HyperFluent.Desktop;

internal static class XiaomiHardwareDiagnostics
{
    internal static string Read(string version, bool? wifi, bool? bluetooth)
    {
        var hardware = XiaomiHardware.For(version, XiaomiModes.DetectHardwareModel());
        var lines = new List<string>
        {
            $"原包 {version} 机型条件 · XiaomiEcIo {Yes(hardware.EcIo)} · P52 {Yes(hardware.P52)} · XiaomiIoTSvc {Yes(hardware.IoTService)}",
            $"最近无线开关 · Wi-Fi {Radio(wifi)} · 蓝牙 {Radio(bluetooth)}"
        };
        using var query = new ManagementObjectSearcher(
            "SELECT DeviceID, HardwareID, Service, ConfigManagerErrorCode FROM Win32_PnPEntity WHERE Present = TRUE");
        using var devices = query.Get();
        bool acpi = false;
        bool p52 = false;
        bool wlan = false;
        bool usb = false;
        foreach (ManagementObject device in devices)
        {
            using (device)
            {
                if (device["HardwareID"] is not string[] ids) continue;
                var match = Identify(ids);
                if (match.Kind == DeviceKind.Other) continue;
                acpi |= match.Kind == DeviceKind.IoTDriver;
                p52 |= match.Kind == DeviceKind.VirtualControlHID;
                wlan |= match.Kind is DeviceKind.MediaTekWlan or DeviceKind.RealtekWlan;
                usb |= match.Kind is DeviceKind.MediaTekBluetooth or DeviceKind.RealtekBluetooth;
                using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\" + device["DeviceID"]);
                string[]? filters = key?.GetValue("LowerFilters", Array.Empty<string>()) as string[];
                using var driver = key?.GetValue("Driver") is string driverKey
                    ? Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\" + driverKey) : null;
                lines.Add(Describe(match, device["Service"] as string, filters,
                    device["ConfigManagerErrorCode"] as uint?, driver?.GetValue("DriverVersion") as string));
            }
        }
        if (!wlan) lines.Add("未枚举到上述原包的 PCI 触发或 INF 匹配项");
        if (!usb) lines.Add("未枚举到上述蓝牙过滤器匹配的 USB 接口");
        if (!p52) lines.Add("未枚举到 VirtualControlHID");
        lines.Add($"ACPI IOTD0000 {Yes(acpi)} · IoT 机型和模块同时满足 {Yes(hardware.IoTApplicable(acpi))}");
        lines.Add($"XiaomiEcIo {Service("Win32_SystemDriver", "XiaomiEcIo")} · XiaomiIoTSvc {Service("Win32_Service", "XiaomiIoTSvc")}");
        return string.Join(Environment.NewLine, lines);
    }

    private static string Service(string table, string name)
    {
        using var query = new ManagementObjectSearcher($"SELECT State FROM {table} WHERE Name='{name}'");
        using var services = query.Get();
        foreach (ManagementObject service in services)
        {
            using (service)
                return service["State"] switch { "Running" => "运行中", "Stopped" => "已停止", _ => "状态待核对" };
        }
        return "未发现";
    }
}
