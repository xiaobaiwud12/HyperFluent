using System.ComponentModel;
using System.Runtime.InteropServices;
using HyperFluent.Hardware;
using Microsoft.Win32.SafeHandles;

namespace HyperFluent.ThinkBook;

public sealed class KeyboardBacklight : IHardwarePlugin
{
    public string Name => "键盘背光";
    public string Provider => "ThinkBook · Lenovo EnergyDrv";
    public bool ShowInOverview => false;

    private const uint KeyboardControl = 0x83102144;
    private const uint FourLevels = 0x07;
    private const uint ReadLevel = 0x32;
    private const uint WriteLevel = 0x33;
    private static readonly HardwareOption[] Levels = [new(0, "关闭"), new(1, "低亮"), new(2, "高亮"), new(3, "自动")];

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref uint input, int inputSize,
        out uint output, int outputSize, out uint returned, nint overlapped);

    private static SafeFileHandle Open() =>
        File.OpenHandle(@"\\.\EnergyDrv", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

    private static uint Command(SafeFileHandle device, uint input)
    {
        if (!DeviceIoControl(device, KeyboardControl, ref input, sizeof(uint), out uint output, sizeof(uint),
                out uint returned, 0))
            throw new Win32Exception();
        if (returned != sizeof(uint)) throw new InvalidDataException("联想驱动返回的背光数据长度异常。");
        return output;
    }

    private static int ReadLevelFromDevice(SafeFileHandle device)
    {
        if (Command(device, 1) != FourLevels)
            throw new InvalidOperationException("联想驱动未报告此机型的四档键盘背光能力。");
        uint status = Command(device, ReadLevel);
        if ((status & 1) == 0) throw new InvalidDataException("联想驱动未返回有效的键盘背光档位。");
        return (int)(status >> 1) & 3;
    }

    public Task<HardwareState?> ReadAsync() => Task.Run<HardwareState?>(() =>
    {
        if (!ThinkBookModel.IsMatch()) return null;
        using var device = Open();
        return new HardwareState(ReadLevelFromDevice(device), Levels);
    });

    public Task SetAsync(int value) => Task.Run(async () =>
    {
        if (!ThinkBookModel.IsMatch() || !Levels.Any(level => level.Value == value))
            throw new InvalidOperationException("当前机型不支持所选键盘背光档位。");
        using var device = Open();
        if (ReadLevelFromDevice(device) == value) return;
        Command(device, WriteLevel | ((uint)value << 16));
        await Task.Delay(300);
    });
}
