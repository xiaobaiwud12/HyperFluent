namespace HyperFluent.Desktop;

internal enum FileClientState { Released, Running, Unknown }

internal static class FileClient
{
    internal const string Name = @"MiSmartShare\distfile";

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
