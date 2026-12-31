using System.Text.Json;

namespace HyperFluent.Desktop;

// server.openClose describes remote access to this PC, independently of phone drives.
internal sealed class FileServiceSessions
{
    private readonly HashSet<string> devices = new(StringComparer.Ordinal);
    internal int Count => devices.Count;
    internal event Action? Changed;

    internal static (string Device, bool Open) Read(JsonElement data)
    {
        if (!data.TryGetProperty("deviceId", out var id) || id.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(id.GetString()))
            throw new InvalidDataException("文件服务通知缺少设备标识。");
        bool open = data.TryGetProperty("open", out var value) && value.GetBoolean();
        return (id.GetString()!, open);
    }

    internal void Update((string Device, bool Open) change)
    {
        if (change.Open ? devices.Add(change.Device) : devices.Remove(change.Device)) Changed?.Invoke();
    }

    internal void Clear()
    {
        if (devices.Count == 0) return;
        devices.Clear();
        Changed?.Invoke();
    }
}
