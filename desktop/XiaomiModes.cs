using System.Text.Json;
using System.Text.RegularExpressions;
using HyperFluent.Hardware;
using Microsoft.Win32;

namespace HyperFluent.Desktop;

internal sealed class XiaomiModes(ManagerRuntime manager, string? model) : IHardwarePlugin
{
    private enum ModeGroup { P58, Modern, M59A2, M54, M59As, Traditional }

    // GamingBox uses the same TMxxxx board-code namespace, but its EC mode
    // table is owned by GamingBoxHost rather than Xiaomi PC Manager.
    private static readonly HashSet<string> GamingBoxModels = new(StringComparer.OrdinalIgnoreCase)
    {
        "TM1705", "TM1801", "TM1802", "TM1806", "TM1945", "TM2017", "TM2037", "TM2101"
    };

    internal XiaomiModes(ManagerRuntime manager) : this(manager, DetectModel()) { }
    internal bool Identified => model != null;

    public string Name => "性能档位";
    public string Provider => $"小米电脑管家 · {ManagerRuntime.Version}";

    private static bool Flag(JsonElement field) => field.ToString() switch
    {
        "True" or "1" => true,
        "False" or "0" => false,
        _ => throw new InvalidDataException("原厂业务宿主返回了未知的开关状态。")
    };

    internal static string? DetectModel()
    {
        return ModelFrom(ReadBiosFields());
    }

    // Hardware identity is separate from Xiaomi PC Manager performance support.
    // Callers that own OSD or hotkey handoff must still recognize excluded TM models.
    internal static string? DetectHardwareModel()
    {
        return HardwareModelFrom(ReadBiosFields());
    }

    private static string[] ReadBiosFields()
    {
        using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        return [.. new[] { "BaseBoardProduct", "SystemSKU", "SystemProductName" }
            .Select(key => bios?.GetValue(key)).OfType<string>()];
    }

    private static string? CodeFrom(string value)
    {
        string code = Regex.Match(value.ToUpperInvariant(), @"(?<![A-Z0-9])TM\d{4}(?![A-Z0-9])").Value;
        return code.Length == 0 ? null : code;
    }

    internal static string? HardwareModelFrom(IEnumerable<string> fields) =>
        fields.Select(CodeFrom).FirstOrDefault(code => code != null);

    internal static string? ModelFrom(IEnumerable<string> fields) =>
        fields.Select(CodeFrom).FirstOrDefault(code => code != null && !GamingBoxModels.Contains(code));

    internal static async Task<int> ReadModeAsync(ManagerRuntime manager)
    {
        if (!manager.Ready) await manager.ConnectAsync();
        if (manager.Services["MiDeviceService"] is not ("running" or "external"))
            throw new InvalidOperationException(manager.ManagedRuntime
                ? "请在「组件 → 系统服务」中启用小米设备服务（MiDeviceService），再使用性能档位。"
                : "请在原版管家中检查小米设备服务（MiDeviceService），再使用性能档位。");
        var value = (await manager.BusinessAsync("get_workLoad_mode", new { })).GetProperty("mode");
        if (!int.TryParse(value.ToString(), out int mode) || mode is not (0 or 1 or 2 or 3 or 10 or 11))
            throw new InvalidDataException("原厂业务宿主返回了未知的性能档位。");
        return mode;
    }

    public Task<HardwareState?> ReadAsync() => ReadAsync(selectingTurbo: false);

    private async Task<HardwareState?> ReadAsync(bool selectingTurbo)
    {
        if (model == null) return null;
        Task<JsonElement> Read(string method) => manager.BusinessAsync(method, new { });
        var mode = await ReadModeAsync(manager);
        bool ac = !Flag((await Read("get_ac_power_status")).GetProperty("ac_power_status"));
        bool modern = Flag((await Read("is_support_longbatterylife_and_intelligent")).GetProperty("result"));
        var group = GroupFor(model, modern);
        bool checkAdapter = ac && group is ModeGroup.Modern or ModeGroup.M59A2 or ModeGroup.M54;
        bool rated = (checkAdapter || selectingTurbo) &&
            Flag((await Read("get_workLoad_mode_decepticon_enable")).GetProperty("enable"));
        if (selectingTurbo && !rated) throw new InvalidOperationException("当前电源不支持狂暴模式。");
        return new HardwareState(mode, Options(group, ac, rated));
    }

    private static ModeGroup GroupFor(string model, bool modern) => model switch
    {
        "TM2429" or "TM2430" => ModeGroup.P58,
        "TM2409" or "TM2411" or "TM2424" or "TM2425" or "TM2426" or "TM2427" or "TM2428" => ModeGroup.Modern,
        "TM2431" when RuntimeProfile.For(ManagerRuntime.Version).ModernTm2431 => ModeGroup.Modern,
        _ when modern => ModeGroup.Modern,
        "TM2420" or "TM2421" => ModeGroup.M59A2,
        "TM2422" or "TM2423" => ModeGroup.M54,
        "TM2417" => ModeGroup.M59As,
        _ => ModeGroup.Traditional
    };

    private static HardwareOption[] Options(ModeGroup group, bool ac, bool rated)
    {
        HardwareOption quiet = new(0, "静谧"), balance = new(1, "均衡"), speed = new(2, "极速"),
            turbo = new(3, "狂暴"), smart = new(10, "智能"), saver = new(11, "省电");
        bool full = rated && ac;
        return group switch
        {
            ModeGroup.P58 => [ac ? quiet : saver, smart, speed],
            ModeGroup.Modern => [full ? quiet : saver, smart, full ? turbo : speed],
            ModeGroup.M59A2 => [full ? quiet : saver, balance, speed],
            ModeGroup.M54 => [full ? quiet : saver, smart, speed],
            ModeGroup.M59As => [quiet, balance, speed],
            _ => [quiet, balance, speed, turbo]
        };
    }

    internal async Task<bool> NeedsPowerSaveConfirmationAsync(int value) => value == 11 &&
        !Flag((await manager.BusinessAsync("get_first_set_powersave", new { })).GetProperty("result"));

    internal static int? NextMode(IReadOnlyList<HardwareOption> choices, int current)
    {
        if (choices.Count < 2) return null;
        for (int index = 0; index < choices.Count; index++)
            if (choices[index].Value == current) return choices[(index + 1) % choices.Count].Value;
        throw new InvalidDataException("原厂服务返回的性能档位不在当前机型支持列表中。");
    }

    private async Task ApplyAsync(HardwareState? state, int value)
    {
        if (state == null || !state.Choices.Any(option => option.Value == value))
            throw new InvalidOperationException("当前机型或供电条件不支持该档位。");
        if (state.Current == value) return;
        var result = await manager.BusinessAsync("set_workLoad_mode", new { mode = value });
        if (!Flag(result.GetProperty("result"))) throw new InvalidOperationException("原厂服务拒绝切换性能档位。");
    }

    public async Task SetAsync(int value) => await ApplyAsync(await ReadAsync(selectingTurbo: value == 3), value);

    internal async Task<int?> CycleAsync(Func<bool> canSwitch)
    {
        var state = await ReadAsync();
        if (state == null || NextMode(state.Choices, state.Current) is not { } value) return null;
        if (value == 3)
        {
            var verified = await ReadAsync(selectingTurbo: true);
            if (verified == null || verified.Current != state.Current) return null;
            state = verified;
        }
        if (!canSwitch()) return null;
        await ApplyAsync(state, value);
        if (!canSwitch()) return null;
        int actual = await ReadModeAsync(manager);
        if (actual != value) throw new InvalidOperationException("读回的性能档位与请求不一致，请检查供电和厂商服务。");
        return actual;
    }
}
