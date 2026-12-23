using System.ServiceProcess;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using HyperFluent.Hardware;

namespace HyperFluent.ThinkBook;

public sealed class ThinkBookModes : IHardwarePlugin
{
    public string Name => "性能档位";
    public string Provider => "ThinkBook · Lenovo ITS";
    private const string Slider = @"SYSTEM\CurrentControlSet\Services\LenovoProcessManagement\Performance\PowerSlider";
    private const string LegacySettings = @"SYSTEM\CurrentControlSet\Services\LITSSVC\LNBITS\IC\MMC";

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus
    {
        public byte AcLine, BatteryFlag, Percent, Saver;
        public uint Remaining, FullLife;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out PowerStatus status);

    private static (string Service, HardwareState State)? Read()
    {
        if (!ThinkBookModel.IsMatch()) return null;
        using var settings = Registry.LocalMachine.OpenSubKey(Slider);
        using var legacy = Registry.LocalMachine.OpenSubKey(LegacySettings);
        var name = ItsProtocol.SelectService(settings?.GetValue("Version") as int?, legacy != null);
        using var service = new ServiceController(name);
        if (service.Status != ServiceControllerStatus.Running)
            throw new InvalidOperationException($"{name} 服务未运行。");
        if (name == ItsProtocol.Legacy)
            return (name, ItsProtocol.State(name, legacy!.GetValue("CurrentSetting") as int?,
                legacy.GetValue("AutomaticModeSetting") as int?, false));
        if (settings!.GetValue("ITS_FN_Capability") is not int capability)
            throw new InvalidDataException("联想服务未返回档位能力。");
        var current = settings.GetValue(ItsProtocol.SettingKey(capability)) as int?;
        if (!GetSystemPowerStatus(out var power)) throw new System.ComponentModel.Win32Exception();
        return (name, ItsProtocol.State(name, current, null, power.AcLine == 1));
    }

    public Task<HardwareState?> ReadAsync() => Task.Run(() => Read()?.State);

    public Task SetAsync(int value) => Task.Run(async () =>
    {
        if (Read() is not { } selection || !selection.State.Choices.Any(option => option.Value == value))
            throw new InvalidOperationException("当前机型或供电条件不支持该档位。");
        if (value == selection.State.Current) return;
        using var service = new ServiceController(selection.Service);
        foreach (int command in ItsProtocol.Commands(selection.Service, value))
            service.ExecuteCommand(command);
        await Task.Delay(1000);
    });
}
