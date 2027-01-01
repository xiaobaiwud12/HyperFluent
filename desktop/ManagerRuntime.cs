using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace HyperFluent.Desktop;

internal sealed class ManagerRuntime
{
    internal static string DefaultVersion => RuntimeProfile.Primary.Version;
    internal static readonly string[] Versions = RuntimeProfile.All.Select(profile => profile.Version).ToArray();
    internal static string Version { get; private set; } = DefaultVersion;
    private static readonly string Core = Path.Combine(AppContext.BaseDirectory, "hyperfluent-core.exe");
    private static readonly string ProgramFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
    private static string Official => Path.Combine(ProgramFiles, "MI", "XiaomiPCManager", Version);
    internal static bool HasOfficialClient => File.Exists(Path.Combine(Official, "XiaomiPCManager.exe"));
    internal static string ManagedPath(string version) => Path.Combine(ProgramFiles, "HyperFluent", "Runtime", version);
    internal static string Managed => ManagedPath(Version);
    internal static bool Installed(string version) => Directory.Exists(ManagedPath(version))
        || File.Exists(Path.Combine(ProgramFiles, "MI", "XiaomiPCManager", version, "XiaomiPCManager.exe"));

    internal void SelectVersion(string version)
    {
        if (!Versions.Contains(version)) throw new InvalidDataException($"尚未适配小米电脑管家 {version}。");
        if (version == Version) return;
        if (Ready || OwnsHost) throw new InvalidOperationException("已连接运行时，不能直接切换版本。");
        Version = version;
    }
    internal string DirectoryPath { get; private set; } = "";
    internal string Adapter { get; private set; } = "";
    internal bool Ready => Adapter.Length != 0;
    private string? approvedManagerDigest;
    internal bool UsesModifiedManager => Ready && approvedManagerDigest != null;
    private const string ShareHost = @"MiSmartShare\MiSmartShareHost";
    private const string SharePipe = "xpm2_mi_smart_share_host_thrift_v1";
    private Process? ownedHost;
    private readonly SemaphoreSlim clipboardRequests = new(1, 1);
    internal bool ClipboardBusy => clipboardRequests.CurrentCount == 0;
    private ShareEvents? events;
    private ListenerQueue? listenerQueue;
    internal string? ListenerId => events?.Endpoint;
    internal Action<Action> PostEvent { private get; set; } = null!;
    internal event Action<ListenerQueue, JsonElement>? Received;
    internal event Action? ListeningStopped;
    internal event Action? ListeningStarted;
    internal event Action<string>? EventError;
    internal event Action<int, bool>? HostExited;
    internal required Func<Task<bool>> AllowShare { get; init; }
    internal required Action ThrowIfExiting { get; init; }
    internal bool Listening => OwnsHost && events != null;
    internal bool OwnsHost => ownedHost is { HasExited: false };
    internal Dictionary<string, string> Services { get; private set; } = [];
    internal Dictionary<string, int> StartupModes { get; private set; } = [];
    internal uint? PendingHandoffPid { get; private set; }
    internal HashSet<string> LanServices { get; private set; } = [];
    internal string? MipcLanRecord { get; private set; }
    internal const string MipcLanHint = "发现 MIPCPlus 局域网修复记录。请先在原工具中核对并还原，再更改相关服务。";
    private bool ownsLanRepair;
    internal static readonly string[] Interconnect = ["XiaomiService", "MAFSvr", "micont_service",
        "DistributedService", "handoff_service", "dist_service"];
    internal bool ManagedRuntime => Ready && DirectoryPath == Managed;
    internal bool OfficialRuntime => Ready && DirectoryPath == Official && HasOfficialClient;

    internal static RuntimeFile Target => HasOfficialClient
        ? new(RuntimeProfile.For(Version), Official, true)
        : new(RuntimeProfile.For(Version), Managed, false);
    internal event Action<RuntimeFile>? Verified;
    private bool modifyingRuntime;
    private int revision;

    internal async Task ModifyRuntimeAsync(Func<Task> operation)
    {
        if (modifyingRuntime) throw new InvalidOperationException("正在处理运行时文件。");
        Adapter = "";
        revision++;
        modifyingRuntime = true;
        try { await operation(); }
        finally { modifyingRuntime = false; }
    }

    internal async Task ConnectAsync()
    {
        if (modifyingRuntime) throw new InvalidOperationException("正在处理运行时文件。");
        int current = ++revision;
        Adapter = "";
        await RefreshServicesAsync();
        var target = Target;
        DirectoryPath = target.Root;
        if (!Directory.Exists(DirectoryPath))
            throw new InvalidOperationException($"请在「组件」中导入小米电脑管家 {Version} 安装包。");
        var verified = await DiagnosticHistory.Track(DiagnosticStep.Verify, async () =>
        {
            var reply = await RunAsync(Core, "check-connection", target.Root);
            string? error = reply.GetProperty("managerError").GetString();
            string? approved = error == null ? null : await Task.Run(() => target.RequireApproval(error, target.Saved));
            return (Adapter: reply.GetProperty("adapter").GetString()!, Approved: approved);
        }, result => result.Approved == null ? DiagnosticResult.Completed : DiagnosticResult.Confirmed);
        if (current != revision || target != Target)
            throw new InvalidOperationException("运行时已变化，请重新检查。");
        approvedManagerDigest = verified.Approved;
        Adapter = verified.Adapter;
        if (!UsesModifiedManager) Verified?.Invoke(target);
    }

    internal Task RepairManagerAsync(string package, string expected) =>
        ModifyRuntimeAsync(() => ElevateAsync(ReportStep, "repair-manager", package, expected));

    internal static Task<JsonElement> InspectAsync(string path, CancellationToken token) => RunAsync(Core, ["inspect", path], token);

    internal Action<int, int, string>? ReportStep { get; set; }

    private static async Task<string?> ReadSteps(NamedPipeServerStream pipe, Action<int, int, string>? report, CancellationToken exit)
    {
        try { await pipe.WaitForConnectionAsync(exit); }
        catch (OperationCanceledException) when (exit.IsCancellationRequested) { return null; }
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        while (await reader.ReadLineAsync() is { } line)
        {
            var fields = line.Split('\t', 3);
            const string failure = "!ERROR ";
            if (fields[2].StartsWith(failure, StringComparison.Ordinal)) return fields[2][failure.Length..];
            report?.Invoke(int.Parse(fields[0]), int.Parse(fields[1]), fields[2]);
        }
        return null;
    }

    private static Task<bool> ElevateAsync(params string[] arguments) => ElevateAsync(null, arguments);

    private static Task<bool> ElevateAsync(Action<int, int, string>? report, params string[] arguments)
    {
        var step = DiagnosticHistory.Command(arguments);
        return DiagnosticHistory.Track(step, () => RunElevatedAsync(report, arguments),
            restart => restart ? DiagnosticResult.Restart : DiagnosticResult.Completed);
    }

    private static async Task<bool> RunElevatedAsync(Action<int, int, string>? report, string[] arguments)
    {
        bool capture = arguments[0] == "uninstall-full" && new System.Security.Principal.WindowsPrincipal(
            System.Security.Principal.WindowsIdentity.GetCurrent()).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        var start = new ProcessStartInfo(Core)
        {
            UseShellExecute = !capture, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden,
            CreateNoWindow = capture, RedirectStandardError = capture
        };
        if (capture) start.StandardErrorEncoding = Encoding.UTF8;
        string id = Guid.NewGuid().ToString("N");
        using var pipe = new NamedPipeServerStream("HyperFluent.Progress." + id,
            PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        start.ArgumentList.Add("--progress");
        start.ArgumentList.Add(id);
        start.ArgumentList.Add("--runtime");
        start.ArgumentList.Add(Version);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var installer = Process.Start(start)!;
        using var exit = new CancellationTokenSource();
        DiagnosticStep currentStep = DiagnosticHistory.Command(arguments);
        void Report(int current, int total, string label)
        {
            if (arguments[0] is "setup" or "setup-drivers")
            {
                currentStep = DiagnosticHistory.Progress(label);
                if (currentStep == DiagnosticStep.AccountStart)
                    DiagnosticHistory.Record(DiagnosticStep.AccountDeploy, DiagnosticResult.Completed);
                DiagnosticHistory.Record(currentStep, DiagnosticResult.Started);
            }
            report?.Invoke(current, total, label);
        }
        var steps = ReadSteps(pipe, Report, exit.Token);
        var error = capture ? installer.StandardError.ReadToEndAsync() : null;
        await installer.WaitForExitAsync();
        exit.Cancel();
        string? detail = await steps;
        if (installer.ExitCode == 3010) return true;
        if (installer.ExitCode != 0)
        {
            if (detail == null && error != null) detail = (await error).Trim();
            if (currentStep is DiagnosticStep.Bus or DiagnosticStep.Cast or DiagnosticStep.Camera)
            {
                int toolError = DiagnosticHistory.DriverError(detail);
                if (toolError != 0) DiagnosticHistory.Record(DiagnosticStep.DriverTool, DiagnosticResult.Failed, toolError);
            }
            throw new RuntimeOperationException(arguments, installer.ExitCode, detail);
        }
        return false;
    }

    internal async Task PrepareManagedRemovalAsync()
    {
        await ConnectAsync();
        if (!ManagedRuntime || Running(ShareHost) || Running("XiaomiPCManager") || Running("XiaomiClipboard"))
            throw new InvalidOperationException("请先退出小米电脑管家、互联宿主和剪贴板，再重新卸载。");
        CheckFileClientReleased();
    }

    internal async Task<bool> RemoveManagedAsync(string package)
    {
        bool restart = await ElevateAsync(ReportStep, "uninstall-full", package);
        if (!restart && Directory.Exists(Managed)) throw new IOException("托管运行时仍存在，请检查组件状态。");
        return restart;
    }

    internal async Task PrepareReconfigurationAsync()
    {
        await RefreshServicesAsync();
        if (!ManagedRuntime) return;
        var running = Interconnect.Where(name => Services[name] == "running").ToArray();
        if (running.Length != 0) await ManageAsync("stop", running);
    }

    internal async Task<bool> DeployAsync(string path, string[]? setupDrivers = null, bool withAccount = false, string? deviceModel = null)
    {
        if (Versions.Any(Installed)) throw new InvalidOperationException("已检测到原版管家或托管运行时，请刷新组件页核对现有安装。");
        bool restart;
        if (setupDrivers == null) restart = await ElevateAsync("deploy", path);
        else
        {
            var arguments = new List<string> { "setup", path };
            if (withAccount) arguments.Add("--account");
            if (deviceModel != null) arguments.Add($"--device-service={deviceModel}");
            arguments.AddRange(setupDrivers);
            restart = await ElevateAsync(ReportStep, arguments.ToArray());
        }
        await ConnectAsync();
        if (withAccount && setupDrivers != null && Services.GetValueOrDefault("MiService") == "running")
            DiagnosticHistory.Record(DiagnosticStep.AccountStart, DiagnosticResult.Completed);
        return restart;
    }

    internal Task<bool> InstallSetupDriversAsync(string path, string[] groups) =>
        ElevateAsync(ReportStep, ["setup-drivers", path, .. groups]);

    internal async Task CheckRemovalAsync()
    {
        await RefreshServicesAsync();
        if (MipcLanRecord != null && (ownsLanRepair || Path.GetDirectoryName(MipcLanRecord) == Managed))
            throw new InvalidOperationException(MipcLanHint);
        if (ownsLanRepair)
            throw new InvalidOperationException("请先在「组件」中还原局域网启动配置。");
        if (!ManagedRuntime || StartupModes.Count != 0)
            throw new InvalidOperationException("请先在「组件」中移除所有托管服务，包括已注册的无线投屏服务。");
        if (await DirectStatusAsync() != "missing")
            throw new InvalidOperationException("请先移除 Wi-Fi Direct 入站规则。");
        foreach (var group in new[] { "camera-drivers", "cast-drivers", "pad-drivers" })
            if (!DriverState.Unmanaged(await PadDriverStatusAsync(group)))
                throw new InvalidOperationException("请先在「组件」中检查并移除托管的摄像头、投屏和键鼠驱动。");
        if (await PadDriverStatusAsync("vfs-drivers") is "installed" or "partial")
            throw new InvalidOperationException("请先在「组件」中检查并移除托管的手机文件访问驱动。");
        if (Running(ShareHost) || Running("XiaomiPCManager") || Running("XiaomiHost") || Running("XiaomiClipboard"))
            throw new InvalidOperationException("请先退出管家、独立互联和业务宿主。");
        CheckFileClientReleased();
    }

    internal async Task<string> FileClientStatusAsync()
    {
        int current = revision;
        string? root = Ready ? DirectoryPath : null;
        string status = await Task.Run(() =>
        {
            string driver = OptionalServiceStatus.FileSystem();
            if (root == null) return driver + "\n互联运行时尚未就绪。";
            string client = Path.Combine(root, FileClient.Name + ".exe");
            return FileClient.Describe(driver, FileClientProcess(client), File.Exists(client),
                File.Exists(Path.Combine(root, @"MiSmartShare\dokan2.dll")));
        });
        return current == revision && root == (Ready ? DirectoryPath : null) ? status : "运行时已变更，请刷新。";
    }

    private static FileClientState FileClientProcess(string expected)
    {
        var paths = new List<string?>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileName(FileClient.Name)))
        {
            using (process) paths.Add(ProcessPath(process.Id));
        }
        return FileClient.Inspect(expected, paths);
    }

    private void CheckFileClientReleased()
    {
        var state = FileClientProcess(Executable(FileClient.Name));
        if (state == FileClientState.Unknown)
            throw new InvalidOperationException("无法核对 distfile.exe 的路径，请确认跨设备文件访问已结束后再试。");
        if (state == FileClientState.Running)
            throw new InvalidOperationException("请结束跨设备文件访问，等待托管的 distfile.exe 退出后再试。");
    }

    internal static async Task<string> DirectStatusAsync() =>
        (await RunAsync(Core, "direct", "status")).GetProperty("state").GetString()!;

    internal static Task SetDirectAsync(bool allow) => ElevateAsync("direct", allow ? "enable" : "remove");

    internal static async Task<string> PadDriverStatusAsync(string group) =>
        (await RunAsync(Core, group, "status")).GetProperty("state").GetString()!;

    internal static Task<bool> SetPadDriversAsync(string group, string? installer) => installer == null
        ? ElevateAsync(group, "remove")
        : ElevateAsync(group, "install", installer);

    internal static Task<JsonElement> PreviewRemovalAsync(string path) =>
        RunAsync(Core, "uninstall-preview", path);

    internal async Task UninstallAsync(string path)
    {
        await CheckRemovalAsync();
        await ElevateAsync("uninstall", path);
        if (Directory.Exists(Managed))
            throw new InvalidOperationException("运行时目录仍然存在，请检查组件状态。");
        Adapter = "";
        DirectoryPath = "";
    }

    internal Task DeployAccountAsync(string path) => ElevateAsync(ReportStep, "deploy-account", path);

    internal async Task EnableDeviceServiceAsync(string model, string? package)
    {
        if (!ManagedRuntime) throw new InvalidOperationException("只能为独立部署启用小米设备服务。");
        if (package == null) await ManageAsync("start", "MiDeviceService");
        else
        {
            try { await ElevateAsync(ReportStep, "deploy-device", package, model); }
            finally { await RefreshServicesAsync(); }
        }
        if (Services["MiDeviceService"] != "running")
            throw new InvalidOperationException("小米设备服务未就绪，请检查组件。");
    }

    internal static async Task<bool> ClientsRegisteredAsync() =>
        (await RunAsync(Core, "clients", "status")).GetProperty("state").GetString() == "registered";

    internal static async Task RegisterClientsAsync()
    {
        await ElevateAsync("clients", "register");
        if (!await ClientsRegisteredAsync()) throw new InvalidOperationException("未能核对管家和账号组件的安装信息。");
    }

    internal static Task<JsonElement> ReadServicesAsync() => RunAsync(Core, "services", "status");

    internal async Task RefreshServicesAsync() => UpdateServices(await ReadServicesAsync());

    internal void UpdateServices(JsonElement results)
    {
        Services = results.EnumerateArray().ToDictionary(
            item => item.GetProperty("name").GetString()!, item => item.GetProperty("state").GetString()!);
        StartupModes = results.EnumerateArray().Where(item => item.GetProperty("startType").ValueKind == JsonValueKind.Number)
            .ToDictionary(item => item.GetProperty("name").GetString()!, item => item.GetProperty("startType").GetInt32());
        var handoff = results.EnumerateArray().Single(item => item.GetProperty("name").ValueEquals("handoff_service"));
        PendingHandoffPid = handoff.GetProperty("pendingHandoffPid").Deserialize<uint?>();
        ownsLanRepair = results.EnumerateArray().Any(item => item.GetProperty("lanManaged").GetBoolean());
        MipcLanRecord = results.EnumerateArray().Select(item => item.GetProperty("mipcLanRecord").GetString())
            .FirstOrDefault(path => path != null);
        LanServices = results.EnumerateArray().Where(item => item.GetProperty("lanManaged").GetBoolean() ||
                item.GetProperty("mipcLanRecord").ValueKind == JsonValueKind.String)
            .Select(item => item.GetProperty("name").GetString()!).ToHashSet();
    }

    internal static Task<JsonElement> LanStatusAsync() => RunAsync(Core, "lan", "status");

    internal async Task RecoverLoginAsync(uint servicePid)
    {
        if (!ManagedRuntime || Running("XiaomiPCManager") || Running(ShareHost))
            throw new InvalidOperationException("请先退出原版管家和互联宿主。");
        try
        {
            await ElevateAsync("lan", "recover", servicePid.ToString());
        }
        finally
        {
            await RefreshServicesAsync();
        }
        if (Interconnect.Any(name => Services[name] != "running"))
            throw new InvalidOperationException("互联服务尚未全部恢复，请检查组件。");
    }

    internal async Task SetLanRepairAsync(bool apply)
    {
        try
        {
            await ElevateAsync("lan", apply ? "apply" : "restore");
        }
        finally
        {
            await RefreshServicesAsync();
        }
        var state = (await LanStatusAsync()).GetProperty("state").GetString();
        if (apply ? state != "applied" : LanServices.Count != 0)
            throw new InvalidOperationException("局域网服务配置与预期不符，请重新检查。");
    }

    internal Task RecoverAutomaticHandoffAsync() =>
        DiagnosticHistory.Track(DiagnosticStep.AutoHandoff, async () =>
        {
            try
            {
                await Task.Run(() =>
                {
                    using var recovery = new System.ServiceProcess.ServiceController("HyperFluentHandoffRecovery");
                    recovery.Start();
                    recovery.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(110));
                });
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or System.ServiceProcess.TimeoutException)
            {
                throw new InvalidOperationException("应用接力自动检查未完成，请在「组件 → 系统服务」检查应用接力。", error);
            }
            finally
            {
                await RefreshServicesAsync();
            }
            if (Services["handoff_service"] != "running")
                throw new InvalidOperationException("应用接力未自动恢复，请在「组件 → 系统服务」检查启动进度并手动修复。");
            return DiagnosticResult.Completed;
        }, result => result);

    internal async Task RepairHandoffAsync(uint pid)
    {
        if (!ManagedRuntime || Running("XiaomiPCManager") || Running(ShareHost))
            throw new InvalidOperationException("请先退出原版管家并停止独立互联。");
        if (MipcLanRecord != null) throw new InvalidOperationException(MipcLanHint);
        await RunServiceCommandAsync("repair-handoff", [pid.ToString()], true);
        if (Services["handoff_service"] != "running")
            throw new InvalidOperationException("应用接力尚未恢复，请刷新组件页核对。");
    }

    private async Task RunServiceCommandAsync(string action, string[] targets, bool allowConfirmedManager)
    {
        string[] confirmation = allowConfirmedManager && ManagedRuntime && approvedManagerDigest is { } digest
            ? ["--confirmed-manager", digest] : [];
        try
        {
            await ElevateAsync(ReportStep, ["services", action, .. confirmation, .. targets]);
        }
        finally
        {
            await RefreshServicesAsync();
        }
    }

    internal async Task ManageAsync(string action, params string[] services)
    {
        await RunServiceCommandAsync(action, services, action is "start" or "automatic" && services.All(Interconnect.Contains));
        if (action is "automatic" or "manual")
        {
            if (services.Any(name => StartupModes[name] != (action == "automatic" ? 2 : 3)))
                throw new InvalidOperationException("系统服务启动方式未生效，请刷新核对。");
            return;
        }
        if (action == "remove" && services is ["MiService" or "MiDeviceService"] && Services[services[0]] == "running")
            return;
        string target = action switch { "start" => "running", "stop" => "stopped", "remove" => "missing",
            _ => throw new ArgumentException(nameof(action)) };
        var changed = services.Where(name => Services[name] != target).ToArray();
        if (changed.Length != 0)
            throw new InvalidOperationException($"下列服务未达到预期状态，请刷新组件页核对。{string.Join("、", changed)}");
    }

    private string Executable(string name) => Path.Combine(DirectoryPath, name + ".exe");

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int id);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder path, ref int size);

    private static string? ProcessPath(int id)
    {
        using var handle = OpenProcess(0x1000, false, id);
        int size = 32768;
        var path = new StringBuilder(size);
        return !handle.IsInvalid && QueryFullProcessImageName(handle, 0, path, ref size) ? path.ToString() : null;
    }

    internal string ProcessStatus(string name)
    {
        string expected = Executable(name);
        string status = "未运行";
        foreach (var process in Process.GetProcessesByName(Path.GetFileName(name)))
        {
            using (process)
            {
                string? path = ProcessPath(process.Id);
                if (path == null)
                    return "无法核对路径";
                if (!string.Equals(path, expected, StringComparison.OrdinalIgnoreCase))
                    return "其他安装";
                status = "运行中";
            }
        }
        return status;
    }

    private bool Running(string name) => ProcessStatus(name) switch
    {
        "运行中" => true,
        "未运行" => false,
        var conflict => throw new InvalidOperationException($"{name} · {conflict}，请先退出对应进程。")
    };

    private Process Launch(string name, params string[] arguments)
    {
        var start = new ProcessStartInfo(Executable(name))
        {
            WorkingDirectory = Path.GetDirectoryName(Executable(name))!, UseShellExecute = false
        };
        if (name == ShareHost) start.WindowStyle = ProcessWindowStyle.Hidden;
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }

    internal async Task<Process> OpenAsync(params string[] arguments)
    {
        if (!Ready)
            throw new InvalidOperationException("请先连接受信任的运行时。");
        if (UsesModifiedManager) await ConnectAsync();
        bool host = Running("XiaomiHost");
        Running("XiaomiPCManager");
        if (ManagedRuntime && !host)
        {
            if (HasPipe("mi_pc_business_thrift"))
                throw new InvalidOperationException("业务管道已经被占用，无法核对来源。");
            Launch("XiaomiHost").Dispose();
        }
        if (ManagedRuntime)
            await WaitForPipeAsync("mi_pc_business_thrift", "业务宿主");
        return Launch("XiaomiPCManager", arguments);
    }

    internal async Task WaitForShareReleaseAsync()
    {
        long deadline = Environment.TickCount64 + 15_000;
        while (Running(ShareHost) || HasPipe(SharePipe))
        {
            if (Running("XiaomiPCManager") || Environment.TickCount64 >= deadline)
                throw new InvalidOperationException("互联仍被占用，请退出原版管家后在「组件」中启动互联。");
            await Task.Delay(250);
        }
        if (Running("XiaomiPCManager"))
            throw new InvalidOperationException("原版管家仍在运行，未恢复独立互联。");
    }

    private static bool HasPipe(string name) => Directory.EnumerateFiles(@"\\.\pipe\").Contains(@"\\.\pipe\" + name);

    internal async Task<JsonElement> BusinessAsync(string method, object parameters) =>
        (await BusinessReplyAsync(method, parameters)).GetProperty("data");

    internal Task SetManagerStartupAsync(bool enabled) =>
        BusinessReplyAsync("set_auto_start_enabled", new { on_off = enabled ? 1 : 0 });

    internal Task RequestLoginAsync() => BusinessReplyAsync("request_login", new { }, 180);

    internal Task RequestLogoutAsync() => BusinessReplyAsync("request_logout", new { });

    private const string BusinessPipe = "mi_pc_business_thrift";

    private bool IsBusinessHost(int id) =>
        string.Equals(ProcessPath(id), Executable("XiaomiHost"), StringComparison.OrdinalIgnoreCase);

    internal async Task<JsonElement> BusinessReplyAsync(string method, object parameters, int timeoutSeconds = 8)
    {
        if (!Ready) await ConnectAsync();
        if (!Running("XiaomiHost"))
        {
            if (!ManagedRuntime) throw new InvalidOperationException("请先启动原厂业务宿主。");
            if (HasPipe(BusinessPipe)) throw new InvalidOperationException("业务管道已被占用。");
            using var owner = Launch("XiaomiHost");
            await WaitForPipeAsync(BusinessPipe, "业务宿主", owner);
        }
        var reply = await SmartShare.CallAsync(BusinessPipe, method, JsonSerializer.Serialize(parameters), IsBusinessHost, timeoutSeconds);
        if (reply.GetProperty("code").ToString() != "0")
            throw new InvalidOperationException($"{method} · 原厂业务宿主返回 {reply.GetProperty("code")}");
        return reply;
    }

    internal async Task DownloadToolAsync(string key, IProgress<int> progress, CancellationToken stop)
    {
        string method = "download_" + key;
        var download = new ToolDownload(method, progress);
        string endpoint = $"mi_pc_ui_business_callback_thrift_{Environment.ProcessId}_{System.Security.Cryptography.RandomNumberGenerator.GetHexString(16, true)}";
        int registeredHost = 0;
        bool RegisterHost(int id)
        {
            if (!IsBusinessHost(id)) return false;
            registeredHost = id;
            return true;
        }
        bool VerifyHost(int id) => id == registeredHost && IsBusinessHost(id);
        using var listener = new ShareEvents(VerifyHost, download.Receive, download.Fail, endpoint);
        string client = listener.ClientId + "-" + key;
        string subscriptions = JsonSerializer.Serialize(new { subscriptions = new[] { method }, callbackToken = download.Token });
        await SmartShare.RegisterBusinessAsync(BusinessPipe, client, endpoint, subscriptions, RegisterHost);
        try
        {
            stop.ThrowIfCancellationRequested();
            var reply = await SmartShare.CallAsync(BusinessPipe, method, "{}", VerifyHost, 8);
            download.Accept(reply);
            await download.Completion.WaitAsync(TimeSpan.FromMinutes(13), stop);
        }
        finally
        {
            await SmartShare.UnregisterBusinessAsync(BusinessPipe, client, VerifyHost);
        }
    }

    private static async Task WaitForPipeAsync(string name, string label, Process? owner = null)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!HasPipe(name))
        {
            if (owner is { HasExited: true })
                throw new InvalidOperationException($"{label}提前退出，退出码 0x{owner.ExitCode:X8}。");
            if (timeout.IsCancellationRequested)
            {
                if (owner is null)
                    throw new TimeoutException($"{label}未在 20 秒内就绪，请打开管家检查首次设置。");
                owner.Kill();
                await owner.WaitForExitAsync();
                throw new TimeoutException($"{label}未在 20 秒内就绪，已清理本次启动的宿主。请重试或打开管家检查首次设置。");
            }
            await Task.Delay(250);
        }
    }

    internal bool AwaitingAutomaticServices()
    {
        if (!ManagedRuntime || Running(ShareHost) || Running("XiaomiPCManager")) return false;
        return DesktopLaunch.WaitForServices(Interconnect, Services, StartupModes);
    }

    internal bool AutomaticServicesChanged()
    {
        foreach (string name in Interconnect)
        {
            using var service = new System.ServiceProcess.ServiceController(name);
            string state = service.Status switch
            {
                System.ServiceProcess.ServiceControllerStatus.Running => "running",
                System.ServiceProcess.ServiceControllerStatus.StartPending => "starting",
                System.ServiceProcess.ServiceControllerStatus.Stopped => "stopped",
                _ => "unavailable"
            };
            if (state != Services[name] || state == "stopped" && (int)service.StartType != StartupModes[name])
                return true;
        }
        return false;
    }

    internal bool UseOfficialHost { get; set; }

    internal async Task StartShareAsync()
    {
        // Every RPC goes through this method. Keep actual launches in the bounded history.
        bool starting = !Listening;
        if (starting) DiagnosticHistory.Record(DiagnosticStep.HostStart, DiagnosticResult.Started);
        try { await StartShareCoreAsync(); }
        catch (Exception error)
        {
            DiagnosticHistory.Failure(DiagnosticStep.HostStart, error);
            throw;
        }
        if (starting) DiagnosticHistory.Record(DiagnosticStep.HostStart, DiagnosticResult.Completed);
    }

    private async Task StartShareCoreAsync()
    {
        if (!Ready)
            throw new InvalidOperationException("请先连接受信任的运行时。");
        if (UseOfficialHost)
        {
            if (ManagedRuntime) throw new InvalidOperationException("未检测到原版安装，请在设置中重新选择运行方式。");
            if (!Running("XiaomiPCManager")) (await OpenAsync("--AutoRun=1")).Dispose();
        }
        var startup = new ShareHostStartup(() => HasPipe(SharePipe), ThrowIfExiting, TimeProvider.System);
        if (!UseOfficialHost && !Running(ShareHost) && !Running("XiaomiPCManager"))
        {
            if (!await AllowShare())
                throw new InvalidOperationException("尚未确认本版本的互联授权。");
            ThrowIfExiting();
            if (HasPipe(SharePipe))
                throw new InvalidOperationException("互联管道已被其他程序占用。");
            if (ManagedRuntime && Interconnect.Any(name => Services[name] != "running"))
                throw new InvalidOperationException("请在「组件」中启用互联服务。");
            CloseEvents();
            ownedHost?.Dispose();
            var host = Launch(ShareHost, "--owner-pid", Environment.ProcessId.ToString());
            ownedHost = host;
            try { await startup.WaitForLaunchAsync(host, (code, ready) => HostExited?.Invoke(code, ready)); }
            catch (OperationCanceledException)
            {
                // On desktop exit the host follows --owner-pid. Maintenance must not
                // send system.shutdown to a pipe that hasn't become ready.
                host.Dispose();
                ownedHost = null;
                throw;
            }
        }
        else await startup.WaitForExistingAsync(OwnsHost ? ownedHost : null);
        if (OwnsHost && events == null)
        {
            int hostId = ownedHost!.Id;
            bool Verify(int id) => id == hostId && string.Equals(ProcessPath(id), Executable(ShareHost), StringComparison.OrdinalIgnoreCase);
            var callbacks = new ListenerQueue(PostEvent);
            var listener = new ShareEvents(Verify,
                message => callbacks.Receive(() => Received?.Invoke(callbacks, message)),
                error => callbacks.Receive(() => EventError?.Invoke(error)));
            try
            {
                CheckResult("callback.register", await SmartShare.InvokeAsync("smartshare.callback.register", new
                {
                    clientId = listener.ClientId, protocol = "thrift", endpoint = listener.Endpoint,
                    subscriptions = new[] { "smartshare.midrop.event.*", "smartshare.deviceCenter.event.*",
                        "smartshare.connection.event.deviceListGetResult", "smartshare.padshare.event.*",
                        "smartshare.desktop.event.*", "smartshare.relayBox.event.*",
                        "smartshare.distributedFile.event.*", "smartshare.telephoneCooperation.event.*",
                        "smartshare.earphone.event.*",
                        "smartshare.handoff.event.*", "smartshare.audioShare.event.*", "smartshare.nfcShare.event.*",
                        "smartshare.devicepin.event.pinnedDevicesChanged", "smartshare.netcollab.event.*",
                        "smartshare.deviceInfo.event.phoneBatteryLevelResult", "smartshare.deviceInfo.event.updateBatteryLevel",
                        "smartshare.deviceRing.event.*", "smartshare.miracast.event.*",
                        "smartshare.lowPowerNotification.event.*", "smartshare.cameraCooperation.event.*",
                        "smartshare.power.event.powerSaveModeChanged", "smartshare.hwRadio.event.*" }
                }, Verify));
                events = listener;
                listenerQueue = callbacks;
                await InitializeTelephoneAsync();
                if (events == listener) ListeningStarted?.Invoke();
            }
            finally
            {
                if (events != listener)
                {
                    callbacks.Close();
                    listener.Dispose();
                }
            }
        }
    }

    internal Task<bool> TelephoneSession { get; private set; } = Task.FromResult(false);
    internal bool TelephoneReady => TelephoneSession.IsCompletedSuccessfully && TelephoneSession.Result;

    internal Task InitializeTelephoneAsync()
    {
        if (!Listening || TelephoneReady || !TelephoneSession.IsCompleted) return TelephoneSession;
        return TelephoneSession = StartTelephoneAsync();
    }

    private async Task<bool> StartTelephoneAsync()
    {
        var listener = events;
        bool Current() => Listening && listener == events;
        try
        {
            var catalog = await InvokeSessionAsync("featureSettings.getAll", new { }, Current);
            if (!catalog.GetProperty("features").EnumerateArray().Any(item =>
                item.GetProperty("key").GetString() == "telephoneCooperation" && item.GetProperty("enabled").GetBoolean())) return false;
            await InvokeSessionAsync("telephoneCooperation.init", new { }, Current);
            return Current();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Thrift.TException
            or OperationCanceledException or JsonException or KeyNotFoundException or InvalidDataException)
        {
            if (Current()) EventError?.Invoke($"电话协同初始化失败：{error.Message}");
            return false;
        }
    }

    internal async Task UninitializeTelephoneAsync()
    {
        if (!Listening || !TelephoneReady) return;
        var listener = events;
        await InvokeSessionAsync("telephoneCooperation.uninit", new { }, () => listener == events);
        if (listener == events) TelephoneSession = Task.FromResult(false);
    }

    internal void CloseEvents()
    {
        listenerQueue?.Close();
        listenerQueue = null;
        if (Listening && TelephoneReady)
        {
            try { Task.Run(UninitializeTelephoneAsync).WaitAsync(TimeSpan.FromMilliseconds(500)).GetAwaiter().GetResult(); }
            catch (Exception error) when (error is IOException or InvalidOperationException or Thrift.TException
                or OperationCanceledException or TimeoutException or JsonException or KeyNotFoundException or InvalidDataException)
            {
                EventError?.Invoke($"电话协同退出失败：{error.Message}");
            }
        }
        TelephoneSession = Task.FromResult(false);
        if (events != null)
        {
            events.Dispose();
            events = null;
            ListeningStopped?.Invoke();
        }
    }

    internal async Task StopShareAsync()
    {
        if (!OwnsHost || Running("XiaomiPCManager"))
            throw new InvalidOperationException("只能停止本窗口独立启动的互联宿主。请先退出管家。");
        var host = ownedHost!;
        if (events != null)
        {
            await UninitializeTelephoneAsync();
            CheckResult("callback.unregister", await SmartShare.InvokeAsync("smartshare.callback.unregister",
                new { clientId = events.ClientId }, id => id == host.Id && !host.HasExited));
            CloseEvents();
        }
        CheckResult("system.shutdown", await SmartShare.InvokeAsync("smartshare.system.shutdown", new { }, id => id == host.Id && !host.HasExited));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await host.WaitForExitAsync(timeout.Token);
        host.Dispose();
        ownedHost = null;
    }

    internal async Task<JsonElement> InvokeAsync(string command, object parameters)
    {
        await StartShareAsync();
        string expected = Executable(ShareHost);
        var result = await SmartShare.InvokeAsync("smartshare." + command, parameters,
            id => string.Equals(ProcessPath(id), expected, StringComparison.OrdinalIgnoreCase));
        return CheckResult(command, result);
    }

    internal async Task<bool> CloseDesktopIfOpenAsync(string deviceId, Func<bool> current)
    {
        if (!Listening) throw new InvalidOperationException("独立互联已停止。");
        var host = ownedHost!;
        bool Verify(int id) => Listening && ownedHost == host && host.Id == id && current()
            && string.Equals(ProcessPath(id), Executable(ShareHost), StringComparison.OrdinalIgnoreCase);
        var parameters = new { deviceId };
        var status = await SmartShare.InvokeAsync("smartshare.desktop.isDeviceScreenShare", parameters, Verify);
        if (!CheckResult("desktop.isDeviceScreenShare", status).GetProperty("opened").GetBoolean() || !current())
            return false;
        CheckResult("desktop.close", await SmartShare.InvokeAsync("smartshare.desktop.close", parameters, Verify));
        return true;
    }

    internal async Task<JsonElement> InvokeSessionAsync(string command, object parameters, Func<bool> current,
        Action? beforeWrite = null)
    {
        if (!Listening) throw new InvalidOperationException("独立互联已停止。");
        var host = ownedHost!;
        var listener = events;
        bool Verify(int id)
        {
            if (!Listening || listener != events || host != ownedHost || id != host.Id || !current() ||
                !string.Equals(ProcessPath(id), Executable(ShareHost), StringComparison.OrdinalIgnoreCase)) return false;
            beforeWrite?.Invoke();
            return true;
        }
        var result = await SmartShare.InvokeAsync("smartshare." + command, parameters, Verify);
        return CheckResult(command, result);
    }

    internal async Task InvokeClipboardAsync(string method, object parameters, Func<bool>? stillCurrent = null)
    {
        if (!Listening) throw new InvalidOperationException("独立互联已停止。");
        var host = ownedHost!;
        string command = "relayBox.clipboardSync." + method;
        await clipboardRequests.WaitAsync();
        try
        {
            if (!Listening || host != ownedHost) throw new InvalidOperationException("独立互联已停止。");
            var result = await SmartShare.InvokeAsync("smartshare." + command, parameters, id =>
            {
                if (id != host.Id || host.HasExited ||
                    !string.Equals(ProcessPath(id), Executable(ShareHost), StringComparison.OrdinalIgnoreCase)) return false;
                if (stillCurrent != null && !stillCurrent())
                    throw new InvalidOperationException(method == "cancelPaste" ? "接收任务已变化，未发送取消请求。" :
                        "前台窗口已改变。请重新唤起剪贴板，或在更多操作中复制。");
                return true;
            });
            CheckResult(command, result);
        }
        finally
        {
            clipboardRequests.Release();
        }
    }

    internal void ReportClipboardError(string reason) => EventError?.Invoke(reason);

    internal void ShowOfficialClipboard()
    {
        if (!Running("XiaomiPCManager") || !Running("XiaomiClipboard"))
            throw new InvalidOperationException("管家的剪贴板进程未运行。退出管家后可使用独立互联。");
        if (!EventWaitHandle.TryOpenExisting("XiaomiPCManager2_ShowClipboardWindow", out var signal))
            throw new InvalidOperationException("原版剪贴板窗口尚未就绪。");
        using (signal) signal.Set();
    }

    internal class SettingUnavailable(string message) : InvalidOperationException(message);
    internal sealed class AccountNotReady() : SettingUnavailable("请先在管家中登录小米账号。");
    internal sealed class DeviceNotFound() : SettingUnavailable("设备已离线或不在当前设备列表中。");

    private static JsonElement CheckResult(string command, JsonElement result)
    {
        if (result.GetProperty("code").GetInt32() != 0)
            throw result.GetProperty("message").GetString() switch
            {
                "AccountNotReady" => new AccountNotReady(),
                "DeviceNotFound" => new DeviceNotFound(),
                var reason => new SettingUnavailable($"{command} · {reason}")
            };
        var data = result.GetProperty("data");
        if (command.StartsWith("earphone.info.", StringComparison.Ordinal))
        {
            if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("ok", out var ok) && !ok.GetBoolean())
                throw new SettingUnavailable($"{command} · {data.GetProperty("error")}");
            var code = data.ValueKind == JsonValueKind.Object ? data.GetProperty("result") : data;
            if (code.ToString() != "100") throw new SettingUnavailable($"耳机未接受模式切换（{code}）。");
            return data;
        }
        if (command is "earphone.devices.isSupportAutoFlowPod" or "earphone.devices.isEnableAutoFlow" &&
            !data.TryGetProperty("ok", out _)) return data;
        if (!data.GetProperty("ok").GetBoolean())
            throw new SettingUnavailable($"{command} · {data.GetProperty("error")}");
        return data;
    }

    private static Task<JsonElement> RunAsync(string executable, params string[] arguments) =>
        RunAsync(executable, arguments, CancellationToken.None);

    private static async Task<JsonElement> RunAsync(string executable, string[] arguments, CancellationToken token)
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("--runtime");
        start.ArgumentList.Add(Version);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        int seconds = arguments[0] == "uninstall-preview" ? 300 : 60;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            await process.WaitForExitAsync();
            token.ThrowIfCancellationRequested();
            throw new TimeoutException($"命令等待超过 {seconds} 秒。请在客户端确认操作结果。");
        }
        string text = await output;
        if (process.ExitCode != 0 && string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException((await error).Trim());
        var reply = JsonSerializer.Deserialize<JsonElement>(text);
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(executable)} 退出码 {process.ExitCode}");
        return reply;
    }
}
