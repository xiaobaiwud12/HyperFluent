namespace HyperFluent.Desktop;

internal class XiaomiPowerState(bool identified)
{
    private int revision;
    private bool reading;
    private bool? longBatteryLife;
    internal bool? Preference { get; private set; }
    internal bool? OnBattery { get; private set; }
    internal bool? Desired => OnBattery switch
    {
        false => false,
        true when Preference == true => true,
        true when Preference == false => identified ? longBatteryLife : false,
        _ => null
    };

    internal bool NeedsMode => identified && OnBattery == true && Preference == false && longBatteryLife == null;

    internal void SetBattery(bool battery)
    {
        OnBattery = battery;
        InvalidateMode();
    }

    internal void SetPreference(bool enabled)
    {
        if (Preference != enabled) InvalidateMode();
        Preference = enabled;
    }

    internal void InvalidateMode()
    {
        revision++;
        longBatteryLife = null;
    }

    internal void SetMode(int mode)
    {
        revision++;
        longBatteryLife = mode == 11;
    }

    internal async Task<bool> RefreshAsync(Func<Task<int>> read, Func<bool> current)
    {
        if (reading) return false;
        reading = true;
        try
        {
            while (NeedsMode && current())
            {
                int requested = revision;
                int mode = await read();
                if (requested != revision || !current()) continue;
                SetMode(mode);
                return true;
            }
            return false;
        }
        finally { reading = false; }
    }
}
