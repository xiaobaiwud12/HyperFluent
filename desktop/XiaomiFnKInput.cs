namespace HyperFluent.Desktop;

internal enum XiaomiFnKEventKind
{
    None,
    Pressed,
    ModeChanged
}

internal sealed class XiaomiFnKInput
{
    private long nextAllowed;
    private bool switching;
    internal bool Busy => switching;

    internal static bool ShouldListen(bool quitting, bool configuring, bool localView, bool ready, bool officialHost, bool identified) =>
        !quitting && !configuring && !localView && ready && !officialHost && identified;

    internal static XiaomiFnKEventKind Classify(ReadOnlySpan<byte> detail) => detail switch
    {
        [0x01, 0x28, 0x01, ..] => XiaomiFnKEventKind.Pressed,
        [0x01, 0x16, _, ..] => XiaomiFnKEventKind.ModeChanged,
        _ => XiaomiFnKEventKind.None
    };

    internal async Task<int?> PressAsync(long timestamp, XiaomiModes modes, Func<bool> canSwitch)
    {
        if (switching || timestamp < nextAllowed || !canSwitch()) return null;
        nextAllowed = timestamp + 350;
        switching = true;
        try { return await modes.CycleAsync(canSwitch); }
        finally { switching = false; }
    }
}
