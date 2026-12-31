namespace HyperFluent.Desktop;

internal static class ModuleAccess
{
    internal static bool CanStart(string tool, Func<string, bool> enabled) => tool switch
    {
        "share" or "miDrop" => enabled("miDrop"),
        "connection" or "clipboardSync" => enabled(tool),
        _ => enabled("connection") && enabled(tool)
    };

    internal static bool IsEnd(string command) => command is "desktop.close" or "padshare.coop.castExit"
        or "padshare.share.exit" or "netcollab.disconnect" or "miracast.stop" or "deviceRing.stopRingingDevice";
}
