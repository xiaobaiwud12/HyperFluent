namespace HyperFluent.Desktop;

internal sealed record XiaomiHardware(bool EcIo, bool P52, bool IoTService)
{
    internal static XiaomiHardware For(string version, string? model)
    {
        bool primary = version == "6.0.2.47";
        if (!primary && version != "6.0.0.39")
            throw new InvalidDataException("原包硬件条件尚未核实。");
        bool newerModels = model is "TM2424" or "TM2425" or "TM2426" or "TM2427" or "TM2428" or "TM2429" or "TM2430" ||
            primary && model == "TM2431";
        return new(EcIo: newerModels || model is "TM2409" or "TM2411" or "TM2422" or "TM2423",
            P52: model == "TM2424" || primary && model == "TM2431", IoTService: primary && newerModels);
    }

    internal enum DeviceKind
    {
        Other, VirtualControlHID, IoTDriver, MediaTekWlan, RealtekWlan, MediaTekBluetooth, RealtekBluetooth
    }

    internal readonly record struct Match(DeviceKind Kind, bool ScriptTrigger, bool InfMatch);

    internal bool IoTApplicable(bool acpiPresent) => IoTService && acpiPresent;

    internal static string Describe(Match match, string? service, string[]? filters, uint? problem, string? version)
    {
        var (name, expected) = match.Kind switch
        {
            DeviceKind.MediaTekWlan => ("MediaTek WLAN", "mtkwlex"),
            DeviceKind.RealtekWlan => ("Realtek WLAN", "rtwlane601"),
            DeviceKind.MediaTekBluetooth => ("MediaTek 蓝牙", "MTKBTFilterx64"),
            DeviceKind.RealtekBluetooth => ("Realtek 蓝牙", "RtkBtFilter"),
            DeviceKind.IoTDriver => ("ACPI IoT", "IoTDriver"),
            DeviceKind.VirtualControlHID => ("P52", "VirtualControlHID"),
            _ => throw new ArgumentOutOfRangeException(nameof(match))
        };
        bool bluetooth = match.Kind is DeviceKind.MediaTekBluetooth or DeviceKind.RealtekBluetooth;
        string binding = bluetooth ? filters switch
        {
            null => "过滤器未知",
            _ when filters.Contains(expected, StringComparer.OrdinalIgnoreCase) => $"已配置 {expected}",
            _ => $"未配置 {expected}"
        } : string.Equals(service, expected, StringComparison.OrdinalIgnoreCase) ? $"绑定 {expected}" :
            string.IsNullOrEmpty(service) ? "未发现绑定服务" : "绑定其他服务";
        string hardware = match.Kind is DeviceKind.MediaTekWlan or DeviceKind.RealtekWlan
            ? $"PCI 触发{Yes(match.ScriptTrigger)}，INF 匹配{Yes(match.InfMatch)}"
            : bluetooth ? "USB 匹配" : "已枚举";
        string pnp = problem switch { null => "未知", 0 => "正常", 22 => "已禁用", _ => $"问题码 {problem}" };
        string driver = Version.TryParse(version, out var parsed) ? parsed.ToString() : "未知";
        return $"{name} · {hardware} · {binding} · 设备驱动 {driver} · PnP {pnp}";
    }

    internal static string Yes(bool value) => value ? "是" : "否";

    internal static string Radio(bool? enabled) => enabled switch { true => "开", false => "关", null => "未知" };

    internal static Match Identify(IEnumerable<string> hardwareIds)
    {
        Match match = default;
        foreach (var raw in hardwareIds)
        {
            string id = raw.ToUpperInvariant();
            DeviceKind kind = id switch
            {
                @"XIAOMI\VIRTUALCONTROLHID" => DeviceKind.VirtualControlHID,
                @"ACPI\IOTD0000" => DeviceKind.IoTDriver,
                @"USB\VID_0489&PID_E0CD&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_0489&PID_E0D7&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_0489&PID_E0D8&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_0489&PID_E0D9&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_0489&PID_E0E5&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_0489&PID_E0F4&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_04CA&PID_3812&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_0E8D&PID_0608&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_0E8D&PID_0616&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_0E8D&PID_7902&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_0E8D&PID_7922&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_0E8D&PID_7961&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_0E8D&PID_A608&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_13D3&PID_3564&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_13D3&PID_3576&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_13D3&PID_3585&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_13D3&PID_3598&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_35F5&PID_7922&MI_00" => DeviceKind.MediaTekBluetooth,
                @"USB\VID_0CB8&PID_C558" => DeviceKind.RealtekBluetooth,
                @"USB\VID_0CB8&PID_C559" => DeviceKind.RealtekBluetooth,
                _ => DeviceKind.Other
            };
            if (kind != DeviceKind.Other) return new(kind, false, true);
            if (!id.StartsWith(@"PCI\VEN_", StringComparison.Ordinal)) continue;
            var parts = id.Split('&', 3);
            if (parts.Length < 2) continue;
            string pci = parts[0] + "&" + parts[1];
            bool trigger = pci is @"PCI\VEN_0B48&DEV_7922" or @"PCI\VEN_14C3&DEV_7961" or @"PCI\VEN_10EC&DEV_B852";
            string? subsystem = parts.Length == 3 && parts[2].StartsWith("SUBSYS_", StringComparison.Ordinal)
                ? parts[2]["SUBSYS_".Length..] : null;
            bool inf = pci switch
            {
                @"PCI\VEN_0B48&DEV_7922" => subsystem is "79220B48",
                @"PCI\VEN_14C3&DEV_0608" => subsystem is "060814C3" or "E0C517AA" or "E0D0105B",
                @"PCI\VEN_14C3&DEV_0616" => subsystem is "061614C3" or "E0C617AA" or "E0C717AA" or "E0CB105B" or "E0CD105B" or
                    "E0CF105B" or "E0D1105B",
                @"PCI\VEN_14C3&DEV_7902" => subsystem is "55201A3B" or "55211A3B" or "790214C3" or "E0DD17AA",
                @"PCI\VEN_14C3&DEV_7920" => subsystem is "792014C3",
                @"PCI\VEN_14C3&DEV_7922" => subsystem is "380411AD" or "51411A3B" or "53001A3B" or "53011A3B" or "59111A3B" or
                    "59131A3B" or "792214C3",
                @"PCI\VEN_14C3&DEV_7961" => subsystem is "380211AD" or "381217AA" or "46801A3B" or "46811A3B" or "46821A3B" or
                    "796114C3" or "E0B7105B" or "E0BC17AA",
                @"PCI\VEN_10EC&DEV_B852" => subsystem is "00AB1E26" or "24781057" or "485317AA" or "54701A3B" or "54711A3B" or
                    "54721A3B" or "54731A3B" or "54801A3B" or "88E3103C" or "B05210EC" or
                    "B15210EC" or "B25210EC" or "B81111AD" or "B85210EC" or "B88510EC" or
                    "B88610EC" or "B88710EC" or "C8261D3E" or "E111105B",
                @"PCI\VEN_10EC&DEV_B85B" => subsystem is "88E6103C" or "B88110EC",
                _ => false
            };
            if (!trigger && !inf) continue;
            kind = pci.StartsWith(@"PCI\VEN_10EC", StringComparison.Ordinal) ? DeviceKind.RealtekWlan : DeviceKind.MediaTekWlan;
            match = new(kind, trigger, inf);
            if (inf) break;
        }
        return match;
    }
}
