namespace HyperFluent.Desktop;

internal static class DriverState
{
    internal static bool CanInstall(string state) =>
        state is "missing" or "external-no-bus" or "external-no-hid" or "external-camera";

    internal static bool BusReady(string state) => state is "installed" or "external-ready";

    internal static bool Unmanaged(string state) =>
        state is "missing" or "external" or "external-ready" or "external-no-bus" or "external-no-hid" or "external-camera" or "pending";

    // Only after a successful install command: an identical staged camera stays external.
    internal static bool InstallationVerified(string group, string state) =>
        state == "installed" || group == "camera-drivers" && state == "external-camera";

    internal static string? ExternalDescription(string group, string state) => state switch
    {
        "external-ready" when group == "pad-drivers" => "外部虚拟总线绑定正常，HID 已入库，可直接复用",
        "external-ready" when group == "camera-drivers" => "外部虚拟摄像头已绑定，可直接复用",
        "external-no-bus" => "已有外部驱动包，缺少虚拟总线设备。可保留已有包并补装总线和所需 HID",
        "external-no-hid" => "外部虚拟总线绑定正常，缺少 HID 驱动包。可单独补装 HID",
        "external-camera" => "已有外部摄像头包，未检测到活动设备。可核对原包，仅补装缺少的版本",
        "external" => "外部设备、服务或驱动包的状态无法确认，已跳过。请在设备管理器核对",
        _ => null
    };
}
