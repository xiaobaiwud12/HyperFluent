namespace HyperFluent.Desktop;

internal enum FileClientState { Released, Running, Unknown }

internal static class FileClient
{
    internal const string Name = @"MiSmartShare\distfile";

    internal static string Describe(string driver, FileClientState process, bool clientPresent, bool dokanPresent)
    {
        string state = process switch
        {
            FileClientState.Running => "运行中",
            FileClientState.Released => "未运行",
            _ => "无法核对路径"
        };
        string status = $"{driver}\n当前运行时的 distfile.exe 进程{state}。";
        if (!clientPresent) status += "缺少 distfile.exe。";
        if (!dokanPresent) status += "缺少 dokan2.dll。";
        return status;
    }

    internal static FileClientState Inspect(string expected, IEnumerable<string?> paths)
    {
        var state = FileClientState.Released;
        foreach (string? path in paths)
        {
            if (string.Equals(path, expected, StringComparison.OrdinalIgnoreCase)) return FileClientState.Running;
            if (path == null) state = FileClientState.Unknown;
        }
        return state;
    }
}
