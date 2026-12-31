namespace HyperFluent.Desktop;

internal sealed class DesktopLaunch(string[] arguments, string? mode, string? pinned, bool configure)
{
    internal const string StandaloneMode = "独立部署";
    internal const string LocalMode = "仅本地功能";
    internal const string TakeoverMode = "接管互联";
    internal const string CoexistMode = "与原版共存";

    internal bool Background => arguments is ["--background"];
    internal bool Quick => arguments is ["--send", ..] or ["--control-center"];
    internal bool OpensMain => !configure && mode != LocalMode && !Background && !Quick;
    internal bool CheckDeviceService(string version, bool handled) =>
        !handled && !configure && mode == StandaloneMode && pinned == version;

    internal static bool WaitForServices(string[] names, Dictionary<string, string> states,
        Dictionary<string, int> modes)
    {
        bool waiting = false;
        foreach (string name in names)
        {
            if (states[name] == "running") continue;
            if (states[name] != "starting" && !(states[name] == "stopped" && modes[name] == 2))
                return false;
            waiting = true;
        }
        return waiting;
    }
}
