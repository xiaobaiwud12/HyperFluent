using HyperFluent.Hardware;

namespace HyperFluent.ThinkBook;

internal static class ItsProtocol
{
    internal const string Dispatcher = "LenovoProcessManagement";
    internal const string Legacy = "LITSSVC";

    internal static string SelectService(int? version, bool legacyAvailable) =>
        version >= 8192 ? Dispatcher : legacyAvailable ? Legacy :
            throw new InvalidOperationException("未检测到兼容的联想电源管理组件。");

    internal static string SettingKey(int capability) =>
        (capability & 0x10) != 0 ? "ITS_CurrentSettingV" : "ITS_CurrentSetting";

    internal static HardwareState State(string service, int? current, int? automatic, bool pluggedIn)
    {
        int mode = (service, automatic, current) switch
        {
            (Dispatcher, _, 0 or 1 or 3 or 4) => current.Value,
            (Legacy, 2, 0) => 0,
            (Legacy, 1, 1 or 3 or 4) => current.Value,
            _ => throw new InvalidDataException("联想服务未返回可识别的性能档位。")
        };
        List<HardwareOption> choices = [new(1, "节能"), new(0, "智能"), new(3, "性能")];
        if (service == Dispatcher && pluggedIn) choices.Add(new(4, "极客"));
        return new HardwareState(mode, choices);
    }

    internal static int[] Commands(string service, int target) => (service, target) switch
    {
        (Dispatcher, 0) => [163],
        (Dispatcher, 1) => [164],
        (Dispatcher, 3) => [165],
        (Dispatcher, 4) => [172],
        (Legacy, 0) => [135],
        (Legacy, 1) => [134, 146],
        (Legacy, 3) => [134, 148],
        _ => throw new InvalidOperationException("当前联想服务不支持该档位。")
    };
}
