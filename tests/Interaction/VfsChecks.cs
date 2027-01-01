namespace HyperFluent.Desktop;

// Exercise the component page handler with a scripted CLI and no Windows dependencies.
public sealed partial class MainWindow
{
    private readonly ManagerRuntime manager = new();
    private bool CanManageVfs = true;
    private bool FileAccessPending;
    private readonly List<string> fileSessions = [];
    private bool confirm = true;
    private bool cancelPackage;
    private int confirmations;
    private bool restartShown;
    private void DisplayVfsState(string? state) => vfsState = state;
    private Task<bool> Confirm(string title, string detail, string action)
    {
        confirmations++;
        return Task.FromResult(confirm);
    }

    private sealed class Package : IDisposable
    {
        internal string FilePath => "sample.exe";
        public void Dispose() { }
    }

    private Task<Package?> ChooseInstaller() => Task.FromResult(cancelPackage ? null : new Package());
    private Task ShowDriverRestartNotice()
    {
        restartShown = true;
        return Task.CompletedTask;
    }

    private sealed class ManagerRuntime
    {
        internal static readonly Queue<string> States = new();
        internal static readonly List<string?> Changes = [];
        internal static bool Restart;
        internal string? Occupied;
        internal string ProcessStatus(string name) => Occupied == name ? "运行中" : "未运行";
        internal static Task<string> PadDriverStatusAsync(string group) =>
            group == "vfs-drivers" ? Task.FromResult(States.Dequeue()) : throw new Exception(group);
        internal static Task<bool> SetPadDriversAsync(string group, string? path)
        {
            if (group != "vfs-drivers") throw new Exception(group);
            Changes.Add(path);
            return Task.FromResult(Restart);
        }
    }

    internal static async Task CheckVfs(Action<bool, string> check)
    {
        static MainWindow Page(string? state, params string[] results)
        {
            ManagerRuntime.Changes.Clear();
            ManagerRuntime.Restart = false;
            ManagerRuntime.States.Clear();
            foreach (string result in results) ManagerRuntime.States.Enqueue(result);
            return new MainWindow { vfsState = state };
        }

        async Task Reject(MainWindow window, string scenario)
        {
            try { await window.UpdateVfsDrivers(); }
            catch (InvalidOperationException error) when (error.Message.Contains("请"))
            {
                check(ManagerRuntime.Changes.Count == 0, scenario);
                return;
            }
            throw new Exception(scenario);
        }

        var page = Page(null);
        page.CanManageVfs = false;
        await page.UpdateVfsDrivers();
        check(page.vfsState == null, "unsupported mode skips query");
        foreach (string state in new[] { "missing", "installed", "external", "pending", "unsupported", "partial" })
        {
            page = Page(null, state);
            await page.UpdateVfsDrivers();
            check(page.vfsState == state && page.confirmations == 0, $"inspect {state}");
        }
        page = Page("missing", "missing");
        page.confirm = false;
        await page.UpdateVfsDrivers();
        check(page.confirmations == 1 && ManagerRuntime.Changes.Count == 0, "declined install");
        page = Page("missing", "missing");
        page.cancelPackage = true;
        await page.UpdateVfsDrivers();
        check(ManagerRuntime.Changes.Count == 0, "cancelled package");
        page = Page("installed", "installed");
        page.confirm = false;
        await page.UpdateVfsDrivers();
        check(page.confirmations == 1 && ManagerRuntime.Changes.Count == 0, "declined removal");
        page = Page("installed", "installed", "external");
        await Reject(page, "ownership changed during confirmation");
        page = Page("installed", "installed");
        page.FileAccessPending = true;
        await Reject(page, "request pending");
        page = Page("installed", "installed");
        page.fileSessions.Add("sample");
        await Reject(page, "file session");
        foreach (string name in new[] { FileClient.Name, @"MiSmartShare\MiSmartShareHost", "XiaomiPCManager" })
        {
            page = Page("installed", "installed");
            page.manager.Occupied = name;
            await Reject(page, name);
        }
        page = Page("missing", "missing", "missing", "installed");
        await page.UpdateVfsDrivers();
        check(ManagerRuntime.Changes.Single() == "sample.exe" && page.vfsState == "installed", "install readback");
        page = Page("partial", "partial", "partial", "installed");
        await page.UpdateVfsDrivers();
        check(page.confirmations == 1 && ManagerRuntime.Changes.Single() == "sample.exe" &&
            page.vfsState == "installed", "repair stopped driver from verified package");
        page = Page("partial", "partial", "external");
        await Reject(page, "repair blocked by external ownership");
        page = Page("partial", "partial", "partial", "missing");
        await page.UpdateVfsDrivers(removePartial: true);
        check(ManagerRuntime.Changes.Single() == null && page.vfsState == "missing", "remove stopped driver");
        foreach (string state in new[] { "external", "pending", "unsupported" })
        {
            page = Page(state, state);
            await page.UpdateVfsDrivers();
            check(page.confirmations == 0 && ManagerRuntime.Changes.Count == 0, $"no changes for {state}");
        }
        page = Page("installed", "installed", "installed", "missing");
        await page.UpdateVfsDrivers();
        check(ManagerRuntime.Changes.Single() == null && page.vfsState == "missing", "remove readback");
        page = Page("installed", "installed", "installed", "missing");
        ManagerRuntime.Restart = true;
        await page.UpdateVfsDrivers();
        check(page.restartShown && page.vfsState == "pending", "3010 waits for reboot");
        await page.UpdateVfsDrivers();
        check(page.vfsState == "missing" && ManagerRuntime.Changes.Count == 1, "recheck after reboot");
        page = Page("missing", "missing", "missing", "pending");
        await page.UpdateVfsDrivers();
        check(page.restartShown && page.vfsState == "pending", "pending on readback");
        foreach (var (initial, result) in new[] { ("missing", "partial"), ("partial", "external"), ("installed", "installed") })
        {
            page = Page(initial, initial, initial, result);
            try { await page.UpdateVfsDrivers(); }
            catch (InvalidOperationException error) when (error.Message.Contains("未能确认"))
            {
                check(page.vfsState == result && ManagerRuntime.Changes.Count == 1, $"unexpected result {result}");
                continue;
            }
            throw new Exception($"unexpected success {initial} to {result}");
        }
    }
}
