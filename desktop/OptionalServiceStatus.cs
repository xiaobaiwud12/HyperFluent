using System.Management;
using System.Runtime.InteropServices;

namespace HyperFluent.Desktop;

// Windows registration is independent of the active runtime and of device authorization.
internal static class OptionalServiceStatus
{
    internal static string FileSystem() => Read("VirtualFileSystem2", name => Query("Win32_SystemDriver", name));
    internal static string RemoteDesktop() => Read("MiRemoteDeskService", name => Query("Win32_Service", name));

    private static string? Query(string table, string name)
    {
        using var query = new ManagementObjectSearcher($"SELECT State FROM {table} WHERE Name='{name}'");
        using var services = query.Get();
        foreach (ManagementObject service in services)
        {
            using (service) return service["State"] as string ?? "Unknown";
        }
        return null;
    }

    internal static string Read(string name, Func<string, string?> query)
    {
        try
        {
            return $"{name} {Describe(query(name))}";
        }
        catch (Exception error) when (error is ManagementException or COMException or UnauthorizedAccessException)
        {
            return $"{name} 查询失败，{error.Message}";
        }
    }

    private static string Describe(string? state) => state switch
    {
        null => "未登记",
        "Running" => "已登记，运行中",
        "Stopped" => "已登记，已停止",
        "Start Pending" => "已登记，正在启动",
        "Stop Pending" => "已登记，正在停止",
        "Paused" => "已登记，已暂停",
        _ => "已登记，运行状态未知"
    };
}
