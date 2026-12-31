using HyperFluent.Desktop;
using static HyperFluent.Desktop.XiaomiHardware;

namespace HyperFluent.ModesTests;

internal static partial class Program
{
    private static void XiaomiHardwareTests()
    {
        Run("driver conditions differ from the device service list and depend on the original release", () =>
        {
            foreach (var runtime in RuntimeProfile.All)
            {
                bool latest = runtime.Version == "6.0.2.47";
                var models = Enumerable.Range(2400, 33).Select(id => XiaomiHardware.For(runtime.Version, $"TM{id}")).ToArray();
                Require(models.Count(m => m.EcIo) == (latest ? 12 : 11), "EC count");
                Require(models.Count(m => m.P52) == (latest ? 2 : 1), "P52 count");
                Require(models.Count(m => m.IoTService) == (latest ? 8 : 0), "IoT count");
                Require(models[9].EcIo && !models[20].EcIo && models[24].P52, "independent model conditions");
                Require(models[31].P52 == latest && !models[24].IoTApplicable(false) &&
                    models[24].IoTApplicable(true) == latest, "ACPI condition");
                Require(!models[23].IoTApplicable(true) && !XiaomiHardware.For(runtime.Version, null).EcIo, "unrelated");
            }
            Require(Identify([@"Xiaomi\VirtualHID", @"Xiaomi\VHid"]).Kind == DeviceKind.Other, "wrong HID");
            Require(Identify([@"Xiaomi\VirtualControlHID"]).Kind == DeviceKind.VirtualControlHID, "P52");
            Require(Identify([@"ACPI\IOTD0000"]).Kind == DeviceKind.IoTDriver, "ACPI");
            RequireThrows<InvalidDataException>(() => XiaomiHardware.For("unknown", "TM2424"), "unknown release");
            var mixed = XiaomiModes.HardwareModelFrom(["TM2101", "TM2424"]);
            Require(!XiaomiHardware.For("6.0.2.47", mixed).P52, "performance model replaced board identity");
        });
        Run("wireless installer trigger, complete INF match and actual binding are separate", () =>
        {
            var mtk = Identify([@"PCI\VEN_14C3&DEV_7961&SUBSYS_FFFFFFFF"]);
            Require(mtk is { Kind: DeviceKind.MediaTekWlan, ScriptTrigger: true, InfMatch: false }, "unlisted subsystem");
            var other = Identify([@"PCI\VEN_14C3&DEV_7922&SUBSYS_792214C3"]);
            Require(other is { ScriptTrigger: false, InfMatch: true }, "mediaTek INF only");
            var rtl = Identify([@"PCI\VEN_10EC&DEV_B852&SUBSYS_B85210EC&REV_01", @"pci\ven_10ec&dev_b852&subsys_b85210ec"]);
            Require(rtl is { Kind: DeviceKind.RealtekWlan, ScriptTrigger: true, InfMatch: true }, "Realtek trigger");
            Require(Describe(rtl, "RTWLANE601", null, 22, "6001.15.147.500").Contains("已禁用"), "disabled adapter");
            string text = Describe(rtl, "private-service", null, 0, "private-version");
            Require(text.Contains("其他服务") && !text.Contains("private"), "unexpected diagnostic data");
            Require(Identify([@"PCI\VEN_8086&DEV_7961"]).Kind == DeviceKind.Other, "unrelated PCI");
        });
        Run("Bluetooth filters require a matching USB interface independent of radio state", () =>
        {
            var usb = Identify([@"USB\VID_0E8D&PID_7961&MI_00"]);
            Require(usb is { Kind: DeviceKind.MediaTekBluetooth, ScriptTrigger: false }, "mediaTek USB");
            Require(Describe(usb, "BTHUSB", ["mtkbtfilterX64"], 0, null).Contains("已配置"), "lower filter");
            Require(Describe(usb, "BTHUSB", [], 0, null).Contains("未配置"), "absent filter");
            Require(Describe(usb, "BTHUSB", null, null, null).Contains("过滤器未知"), "unknown filter");
            Require(Identify([@"USB\VID_0CB8&PID_C559"]).Kind == DeviceKind.RealtekBluetooth, "Realtek USB");
            Require(Identify([@"USB\VID_0CB8&PID_C549", @"USB\VID_0E8D&PID_7961&MI_01"]).Kind == DeviceKind.Other, "commented or other interface");
            Require(Radio(null) == "未知" && Radio(false) == "关" && Radio(true) == "开", "radio state");
        });
    }
}
