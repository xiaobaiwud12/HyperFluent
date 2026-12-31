namespace HyperFluent.Desktop;

internal static class DriverState
{
    internal static bool CanInstall(string state) =>
        state is "missing" or "external-no-bus" or "external-no-hid" or "external-hid" or "external-camera" or "external-cast";

    internal static bool BusReady(string state) => state is "installed" or "external-ready" or "external-hid";

    internal static bool Unmanaged(string state) =>
        CanInstall(state) || state is "external" or "external-ready" or "pending";

    // Only after a successful install command: identical staged packages stay external.
    internal static bool InstallationVerified(string group, string state) =>
        state == "installed" || group == "camera-drivers" && state == "external-camera" ||
        group == "cast-drivers" && state == "external-cast" ||
        group == "pad-drivers" && state == "external-hid";

    internal static string? Description(string group, string state) => state switch
    {
        "external-ready" when group == "pad-drivers" => "外部虚拟总线绑定正常，活动 HID 已绑定，可直接复用",
        "external-hid" => "外部虚拟总线绑定正常，已有 HID 包，未检测到活动 HID。可核对原包，仅补装缺少的版本",
        "binding-error" => "托管驱动的活动设备状态异常或绑定与记录不符。请在设备管理器核对，已暂停自动管理",
        "external-ready" when group == "camera-drivers" => "外部虚拟摄像头已绑定，可直接复用",
        "external-no-bus" => "已有外部驱动包，缺少虚拟总线设备。可保留已有包并补装总线和所需 HID",
        "external-no-hid" => "外部虚拟总线绑定正常，缺少 HID 驱动包。可单独补装 HID",
        "external-camera" => "已有外部摄像头包，未检测到活动设备。可核对原包，仅补装缺少的版本",
        "external-cast" => "已有外部显示或音频驱动包。可核对原包，分别补装缺少的版本",
        "external" => "外部设备、服务或驱动包的状态无法确认，已跳过。请在设备管理器核对",
        _ => null
    };
}
