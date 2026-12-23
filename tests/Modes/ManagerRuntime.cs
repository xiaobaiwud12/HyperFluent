using System.Text.Json;

namespace HyperFluent.Desktop;

internal static class InstallerCache
{
    private static readonly string Prefix = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
    internal static string Location(string version) => $"{Prefix}-{version}.exe";
    internal static bool Owned { get; set; }
    internal static string? OwnedDownload(string version) => Owned ? version : null;
    internal static void StoreDownload(string path, string version) => throw new InvalidOperationException("不应写入缓存。");
}

internal sealed class ManagerRuntime
{
    internal static string DefaultVersion => RuntimeProfile.Primary.Version;

    internal static string Version { get; set; } = DefaultVersion;

    internal bool Ready { get; set; } = true;

    internal bool ManagedRuntime { get; set; }
    internal bool OfficialRuntime => Ready && !ManagedRuntime && HasOfficialClient;
    internal static bool HasOfficialClient { get; set; }
    internal static Func<string, CancellationToken, Task<JsonElement>> InspectAsync { get; set; } =
        (_, _) => throw new InvalidOperationException("未提供模拟原包检查结果。");

    internal Dictionary<string, string> Services { get; } = new(StringComparer.Ordinal)
    {
        ["MiDeviceService"] = "running"
    };

    internal bool ConnectRequested { get; private set; }

    internal List<string> Calls { get; } = [];

    internal Task? WaitForHost { get; set; }
    internal int? RequestedMode { get; private set; }

    private readonly Dictionary<string, Queue<string>> replies = new(StringComparer.Ordinal);

    internal void Reply(string method, params string[] data) => replies[method] = new(data);

    internal Task ConnectAsync()
    {
        ConnectRequested = true;
        Ready = true;
        return Task.CompletedTask;
    }

    internal async Task<JsonElement> BusinessAsync(string method, object parameters)
    {
        Calls.Add(method);
        if (WaitForHost != null) await WaitForHost;
        if (method == "set_workLoad_mode")
            RequestedMode = JsonSerializer.SerializeToElement(parameters).GetProperty("mode").GetInt32();
        if (!replies.TryGetValue(method, out var data))
            throw new InvalidOperationException($"测试未提供 {method} 的模拟响应。");
        using JsonDocument document = JsonDocument.Parse(data.Count > 1 ? data.Dequeue() : data.Peek());
        return document.RootElement.Clone();
    }
}
