using System.Diagnostics;
using System.Text.Json;
using HyperFluent.Desktop;
using Windows.Graphics;
using Point = System.Drawing.Point;

namespace HyperFluent.Tests.Panel;

internal static class Program
{
    private static int checks;
    private static int failures;

    private static async Task<int> Main(string[] args)
    {
        if (args is ["--host-fixture"])
        {
            Console.ReadLine();
            return 37;
        }
        await HostStartupChecks();
        ListenerChecks();
        ResponseChecks();
        FileSessionChecks();
        OptionalServiceChecks();
        ComputerDetailsChecks();
        PlacementChecks();
        PadConnectionChecks();
        DeviceSessionChecks();
        PadEventChecks();
        PadReadChecks();
        CameraChecks();
        await PadReplyChecks();
        TransferChecks();
        Console.WriteLine(failures == 0 ? $"PASS {checks} checks" : $"FAIL {failures} of {checks} checks");
        return failures == 0 ? 0 : 1;
    }

    private static void ListenerChecks()
    {
        var pending = new Queue<Action>();
        var first = new ListenerQueue(pending.Enqueue);
        var second = new ListenerQueue(pending.Enqueue);
        int applied = 0;
        first.Receive(() => first.TryEnqueue(() => applied = 1));
        first.Close();
        first.Receive(() => throw new Exception("retired listener parsed a new request"));
        second.Receive(() => second.TryEnqueue(() => applied = 2));
        pending.Dequeue()();
        Check("queued event from retired listener ignored", applied == 0);
        pending.Dequeue()();
        Check("new listener still delivers events", applied == 2);
    }

    private static void PadReadChecks()
    {
        var state = new CollaborationState();
        const string pad = "pad";
        object Begin() => state.BeginCastRead(pad)!;
        bool Apply(int mode) => state.ApplyCastMode(pad, mode, Begin());
        Check("live mirror read", Apply(0) && state.Screens[pad] == "屏幕镜像");
        Check("live extend read", Apply(1) && state.Screens[pad] == "屏幕扩展");
        object stale = Begin();
        Check("deduplicate concurrent read", state.BeginCastRead(pad) == null);
        state.InvalidateCast(pad);
        object latest = Begin();
        state.EndCastRead(pad, stale);
        Check("newer cast wins", !state.ApplyCastMode(pad, 2, stale) && state.ReadingCast(pad, latest));
        state.EndCastRead(pad, latest);
        Check("failed read retains screen", state.Screens[pad] == "屏幕扩展");
        state.SharedMouse.Add(pad);
        Check("OneMonitor leaves mouse alone", Apply(2) && !state.Screens.ContainsKey(pad) && state.SharedMouse.Contains(pad));
        state.Screens[pad] = "妙享桌面";
        Check("OneMonitor leaves desktop alone", !Apply(2) && state.Screens[pad] == "妙享桌面");
        state.Clear();
        Check("previous listener cannot restore an old screen", !state.ApplyCastMode(pad, 1, latest));
        Check("invalid pad reply remains unknown", !CollaborationState.TryParsePadMode(JsonSerializer.SerializeToElement(new { mode = 3 }), out _) &&
            !CollaborationState.TryParsePadMode(JsonSerializer.SerializeToElement(new { }), out _));
    }

    private static void CameraChecks()
    {
        var front = new CameraSource("phone_front", "Phone", "front");
        var back = new CameraSource("phone_back", "Phone", "back");
        var other = new CameraSource("other_front", "Phone", "front");
        Check("front and back belong to one phone", front.MatchesError(7, "Phone", [front, back]));
        Check("duplicate name is ambiguous", !front.MatchesError(7, "Phone", [front, other]));
        Check("other source cannot end selection", !front.MatchesError(7, "TV", [front]));
        Check("anonymous remote failure", !front.MatchesError(7, null, [front]));
        Check("local initialization failure", front.MatchesError(2, null, [front]));
    }

    private static void OptionalServiceChecks()
    {
        const string driver = "VirtualFileSystem2";
        const string remote = "MiRemoteDeskService";
        string running = OptionalServiceStatus.Read(driver, _ => "Running");
        string idle = FileClient.Describe(running, FileClientState.Released, true, true);
        Check("registered driver with idle file client",
            idle == "VirtualFileSystem2 已登记，运行中\n当前运行时的 distfile.exe 进程未运行。", idle);
        string missing = OptionalServiceStatus.Read(driver, _ => null);
        string active = FileClient.Describe(missing, FileClientState.Running, true, false);
        Check("running client does not imply a registered driver",
            active == "VirtualFileSystem2 未登记\n当前运行时的 distfile.exe 进程运行中。缺少 dokan2.dll。", active);
        string denied = OptionalServiceStatus.Read(driver, _ => throw new UnauthorizedAccessException("拒绝访问"));
        string partial = FileClient.Describe(denied, FileClientState.Unknown, false, true);
        Check("failed query preserves file diagnostics",
            partial == "VirtualFileSystem2 查询失败，拒绝访问\n当前运行时的 distfile.exe 进程无法核对路径。缺少 distfile.exe。", partial);
        Check("remote service missing", OptionalServiceStatus.Read(remote, _ => null) == "MiRemoteDeskService 未登记");
        Check("remote service stopped", OptionalServiceStatus.Read(remote, _ => "Stopped") == "MiRemoteDeskService 已登记，已停止");
        Check("remote service starting", OptionalServiceStatus.Read(remote, _ => "Start Pending") == "MiRemoteDeskService 已登记，正在启动");
        Check("remote service state unknown", OptionalServiceStatus.Read(remote, _ => "Unknown") == "MiRemoteDeskService 已登记，运行状态未知");
        Check("remote service running only", OptionalServiceStatus.Read(remote, _ => "Running") == "MiRemoteDeskService 已登记，运行中");
    }

    private static void FileSessionChecks()
    {
        const string local = @"C:\Runtime\MiSmartShare\distfile.exe";
        const string external = @"C:\External\MiSmartShare\distfile.exe";
        Check("file client ignores another installation", FileClient.Inspect(local, [external]) == FileClientState.Released);
        Check("file client detects current runtime among other copies",
            FileClient.Inspect(local, [external, local.ToUpperInvariant()]) == FileClientState.Running);
        Check("unreadable file client path cannot prove release", FileClient.Inspect(local, [null]) == FileClientState.Unknown);
        Check("file client exited", FileClient.Inspect(local, []) == FileClientState.Released);
        var sessions = new FileServiceSessions();
        int changes = 0;
        sessions.Changed += () => changes++;
        static (string, bool) Read(object data) => FileServiceSessions.Read(JsonSerializer.SerializeToElement(data));
        var phone = Read(new { deviceId = "phone", open = true });
        sessions.Update(phone);
        sessions.Update(phone);
        sessions.Update(Read(new { deviceId = "pad", open = true }));
        Check("file service deduplicates opens per device", sessions.Count == 2 && changes == 2);
        sessions.Update(Read(new { deviceId = "phone", open = false }));
        sessions.Update(Read(new { deviceId = "other", open = false }));
        Check("closing phone preserves tablet", sessions.Count == 1 && changes == 3);
        sessions.Update(Read(new { deviceId = "pad" }));
        Check("missing open follows server default", sessions.Count == 0);
        var pending = new Queue<Action>();
        var listener = new ListenerQueue(pending.Enqueue);
        sessions.Update(phone);
        listener.TryEnqueue(() => sessions.Update(phone));
        listener.Close();
        sessions.Clear();
        pending.Dequeue()();
        Check("retired listener cannot reopen file service", sessions.Count == 0 && changes == 6);
    }

    private static void ResponseChecks()
    {
        var file = new NoticeResponse(30, 1000);
        Check("unsent file reply retains original deadline", file.CanResume(22000, out int left) && left == 9);
        Check("expired file reply cannot be retried", !file.CanResume(31000, out _));
        var trust = new NoticeResponse(60, 0);
        trust.BeforeWrite();
        Check("lost authentication reply cannot repeat", !trust.CanResume(10, out _));
        var hotspot = new NoticeResponse(0, 0);
        Check("unsent hotspot reply has no local timer", hotspot.CanResume(31000, out left) && left == 0);
        hotspot.BeforeWrite();
        Check("lost hotspot reply must query pending", !hotspot.CanResume(31001, out _));
    }

    private static void ComputerDetailsChecks()
    {
        var access = new ComputerDetailsAccess();
        Check("no details or disks before confirmation", !access.Enabled && !access.TakeDiskRequest());
        access.Confirm(false);
        Check("details alone never request disks", access.Enabled && !access.TakeDiskRequest());
        access.Confirm(true);
        Check("explicit disk request", access.TakeDiskRequest());
        Check("refresh skips disks", access.Enabled && !access.TakeDiskRequest());
        access.Confirm(true);
        access.Reset();
        Check("leaving clears pending disk request and details", !access.Enabled && !access.TakeDiskRequest());
        access.Confirm(false);
        Check("reopening does not reuse previous consent", !access.TakeDiskRequest());
    }

    private sealed class StartupClock : TimeProvider
    {
        internal long Milliseconds;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    private static Process StartFixture() => Process.Start(new ProcessStartInfo("dotnet")
    {
        ArgumentList = { typeof(Program).Assembly.Location, "--host-fixture" },
        RedirectStandardInput = true,
        UseShellExecute = false,
        CreateNoWindow = true
    })!;

    private static async Task HostStartupChecks()
    {
        // The child exits when its stdin closes. Only the deadline and pipe probe are simulated.
        using var host = StartFixture();
        using var input = host.StandardInput;
        var clock = new StartupClock();
        int probes = 0;
        bool ColdPipe()
        {
            clock.Milliseconds = ++probes == 1 ? 20046 : 21500;
            return probes == 2;
        }
        var exits = System.Threading.Channels.Channel.CreateUnbounded<(int Code, bool Ready)>();
        void OnExit(int code, bool ready) => exits.Writer.TryWrite((code, ready));
        Task<(int Code, bool Ready)> NextExit() => exits.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        await new ShareHostStartup(ColdPipe, () => { }, clock).WaitForLaunchAsync(host, OnExit);
        Check("cold host still initializing at 20046 ms can become ready", probes == 2 && !host.HasExited);

        try
        {
            await new ShareHostStartup(() =>
            {
                clock.Milliseconds += 20000;
                return false;
            }, () => { }, clock).WaitForExistingAsync(host);
            Check("existing host timeout required", false);
        }
        catch (TimeoutException error)
        {
            Check("existing host retains 20 s bound without cleanup", error.Message.Contains("20 秒") &&
                !error.Message.Contains("清理") && !host.HasExited);
            await CheckLoginRetry(error, false);
        }

        using var stalled = StartFixture();
        using var stalledInput = stalled.StandardInput;
        try
        {
            await new ShareHostStartup(() =>
            {
                clock.Milliseconds += 30000;
                return false;
            }, () => { }, clock).WaitForLaunchAsync(stalled, OnExit);
            Check("stalled host timeout required", false);
        }
        catch (TimeoutException error)
        {
            Check("30 s timeout cleans up only the launched process", stalled.HasExited && !host.HasExited &&
                error.Message.Contains("30 秒") && error.Message.Contains("已清理本次启动的宿主"));
            Check("timeout exit resets state without a competing notice", await NextExit() == (stalled.ExitCode, false));
            await CheckLoginRetry(error, true);
        }

        using var cancelled = StartFixture();
        using var cancelledInput = cancelled.StandardInput;
        int checksForExit = 0;
        try
        {
            await new ShareHostStartup(() => false, () =>
            {
                if (++checksForExit == 2) throw new OperationCanceledException();
            }, clock).WaitForLaunchAsync(cancelled, OnExit);
            Check("desktop exit cancels pending startup", false);
        }
        catch (OperationCanceledException error)
        {
            Check("desktop exit interrupts startup before timeout", checksForExit == 2 && !cancelled.HasExited);
            await CheckLoginRetry(error, false);
        }
        cancelledInput.Close();
        Check("cancelled startup has no session exit notice", await NextExit() == (37, false));

        using var early = StartFixture();
        using var earlyInput = early.StandardInput;
        earlyInput.Close();
        try
        {
            await new ShareHostStartup(() => false, () => { }, TimeProvider.System).WaitForLaunchAsync(early, OnExit)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Check("early exit must fail", false);
        }
        catch (InvalidOperationException error)
        {
            Check("early exit preserves child status", early.ExitCode == 37 && error.Message.Contains("0x00000025"));
            await CheckLoginRetry(error, true);
        }
        Check("early exit resets state without a competing notice", await NextExit() == (37, false));
        input.Close();
        Check("ready host still reports genuine exit", await NextExit() == (37, true));
    }

    private static async Task CheckLoginRetry(Exception failure, bool retry)
    {
        int attempts = 0, preparations = 0;
        Task Prepare() { preparations++; return Task.CompletedTask; }
        Task Start() => ++attempts == 1 ? Task.FromException(failure) : Task.CompletedTask;
        try
        {
            await ShareHostStartup.StartOnLoginAsync(Start, Prepare);
            Check("login retries only a failed new child", retry && attempts == 2 && preparations == 1);
        }
        catch (Exception error) when (error == failure)
        {
            Check("existing host or cancellation propagates directly", !retry && attempts == 1 && preparations == 0);
        }
        if (!retry) return;
        preparations = 0;
        try
        {
            await ShareHostStartup.StartOnLoginAsync(() => Task.FromException(failure), Prepare);
            Check("second host failure must surface", false);
        }
        catch (Exception error) when (error == failure)
        {
            Check("no further attempts after second failure", preparations == 1);
        }
    }

    private static void TransferChecks()
    {
        var facts = new TransferFacts();
        TransferUpdate Event(string action, object payload)
        {
            string method = $"smartshare.midrop.event.{action}";
            var update = TransferUpdate.Parse(method, JsonSerializer.SerializeToElement(payload))!;
            facts.Observe(method, update);
            return update;
        }
        var key = ("test", 1);
        var received = Event("taskCreated", new { task = new
        {
            deviceId = "test", taskId = 1, taskType = 1, nounce = 54, filesTotalSize = 65,
            files = new[] { new { fileName = @"C:\fixture\report.pdf" } }, foundByLyra = true
        }});
        Check("incoming single file", received is { Receiving: true, Icon: "pdf" });
        var progress = Event("updateProgress", new { deviceId = "test", taskId = 1, totalProgress = 66, currentProgress = 90 });
        Check("progress clamped", progress.Progress is { Current: 66, Fraction: 1 });
        var finished = Event("taskSucceeded", new { task = new { deviceId = "test", taskId = 1, filesTotalSize = 0 } });
        Check("latest completed row keeps size", finished.State == 12 &&
            facts.Read(key, 54, 1, null, 12, null) == ("report.pdf", 66L));
        Check("task IDs do not leak across devices", facts.Read(("other", 1), 54, 1, null, null, null) == default);
        Check("task reuse clears old data", facts.Read(key, 55, 1, null, null, null) == default);
        Event("taskCreated", new { task = new { deviceId = "test", taskId = 1, taskType = 0, filesTotalSize = 120 } });
        Check("direction change clears old total", facts.Read(key, null, 1, null, null, null).Total == null);
        var failure = Event("taskFailed", new { deviceId = "test", taskId = 1, error = 7, receive = false });
        Check("outgoing task error", failure is { State: 6, Receiving: false, Error: 7 });
        Check("unknown total not division by zero",
            TransferProgress.Read(JsonSerializer.SerializeToElement(new { totalProgress = 0 })) == null);
    }

    private static void Check(string name, bool condition, string detail = "")
    {
        checks++;
        if (condition) return;
        failures++;
        Console.WriteLine(detail.Length == 0 ? $"FAIL {name}" : $"FAIL {name}: {detail}");
    }

    private static void Placement(string name, RectInt32 monitor, RectInt32 work, Point? anchor,
        int width, int height, int margin, int expectedX, int expectedY, int expectedWidth, int expectedHeight)
    {
        RectInt32 actual = TrayPanelPlacement.Bounds(monitor, work, anchor, width, height, margin);
        bool matches = actual.X == expectedX && actual.Y == expectedY &&
            actual.Width == expectedWidth && actual.Height == expectedHeight;
        Check(name, matches,
            $"expected ({expectedX},{expectedY},{expectedWidth},{expectedHeight}), actual ({actual.X},{actual.Y},{actual.Width},{actual.Height})");
    }

    private static void PlacementChecks()
    {
        RectInt32 hundredMonitor = new(0, 0, 1920, 1080);
        Placement("100% left edge", hundredMonitor, hundredMonitor, new(4, 540), 328, 568, 20, 24, 256, 328, 568);
        Placement("100% right edge", hundredMonitor, hundredMonitor, new(1916, 540), 328, 568, 20, 1568, 256, 328, 568);
        Placement("100% top edge", hundredMonitor, hundredMonitor, new(960, 4), 328, 568, 20, 796, 24, 328, 568);
        Placement("100% bottom edge", hundredMonitor, hundredMonitor, new(960, 1076), 328, 568, 20, 796, 488, 328, 568);
        Placement("100% default", hundredMonitor, hundredMonitor, null, 328, 568, 20, 1572, 492, 328, 568);

        RectInt32 hundredFiftyMonitor = new(0, 0, 2880, 1620);
        Placement("150% left edge", hundredFiftyMonitor, hundredFiftyMonitor, new(6, 810), 492, 852, 30, 36, 384, 492, 852);
        Placement("150% right edge", hundredFiftyMonitor, hundredFiftyMonitor, new(2874, 810), 492, 852, 30, 2352, 384, 492, 852);
        Placement("150% top edge", hundredFiftyMonitor, hundredFiftyMonitor, new(1440, 6), 492, 852, 30, 1194, 36, 492, 852);
        Placement("150% bottom edge", hundredFiftyMonitor, hundredFiftyMonitor, new(1440, 1614), 492, 852, 30, 1194, 732, 492, 852);
        Placement("150% default", hundredFiftyMonitor, hundredFiftyMonitor, null, 492, 852, 30, 2358, 738, 492, 852);

        RectInt32 twoHundredMonitor = new(0, 0, 3840, 2160);
        Placement("200% left edge", twoHundredMonitor, twoHundredMonitor, new(8, 1080), 656, 1136, 40, 48, 512, 656, 1136);
        Placement("200% right edge", twoHundredMonitor, twoHundredMonitor, new(3832, 1080), 656, 1136, 40, 3136, 512, 656, 1136);
        Placement("200% top edge", twoHundredMonitor, twoHundredMonitor, new(1920, 8), 656, 1136, 40, 1592, 48, 656, 1136);
        Placement("200% bottom edge", twoHundredMonitor, twoHundredMonitor, new(1920, 2152), 656, 1136, 40, 1592, 976, 656, 1136);
        Placement("200% default", twoHundredMonitor, twoHundredMonitor, null, 656, 1136, 40, 3144, 984, 656, 1136);

        RectInt32 secondary = new(-2560, 0, 2560, 1600);
        Placement("secondary left edge", secondary, secondary, new(-2558, 800), 492, 852, 30, -2528, 374, 492, 852);
        Placement("secondary right edge", secondary, secondary, new(-2, 800), 492, 852, 30, -524, 374, 492, 852);
        Placement("secondary top edge", secondary, secondary, new(-1280, 2), 492, 852, 30, -1526, 32, 492, 852);
        Placement("secondary bottom edge", secondary, secondary, new(-1280, 1598), 492, 852, 30, -1526, 716, 492, 852);
        Placement("secondary default", secondary, secondary, null, 492, 852, 30, -522, 718, 492, 852);
        Placement("absolute work area without double offset", secondary, secondary, null, 492, 583, 30, -522, 987, 492, 583);

        Placement("secondary left appbar", secondary, new(-2488, 0, 2488, 1600), new(-2524, 1588), 492, 583, 30,
            -2458, 987, 492, 583);
        Placement("secondary top appbar", secondary, new(-2560, 72, 2560, 1528), new(-12, 36), 492, 583, 30,
            -522, 102, 492, 583);
        Placement("secondary right appbar", secondary, new(-2560, 0, 2488, 1600), new(-36, 1588), 492, 583, 30,
            -594, 987, 492, 583);
        Placement("secondary bottom appbar", secondary, new(-2560, 0, 2560, 1528), new(-12, 1564), 492, 583, 30,
            -522, 915, 492, 583);

        Placement("autohide left", hundredMonitor, hundredMonitor, new(10, 500), 328, 568, 20, 30, 216, 328, 568);
        Placement("autohide bottom", hundredMonitor, hundredMonitor, new(905, 1079), 328, 568, 20, 741, 491, 328, 568);
        Placement("taskbar click below work area", hundredMonitor, new(0, 0, 1920, 1040), new(710, 1050), 328, 568, 20,
            546, 452, 328, 568);
        Placement("small work area", new(0, 0, 340, 500), new(0, 0, 340, 460), new(312, 483), 328, 568, 20,
            20, 20, 300, 420);
        Placement("negative origin", new(-1920, -300, 1920, 1080), new(-1920, -300, 1920, 1032), new(-350, 761),
            328, 568, 20, -514, 144, 328, 568);
        Placement("outside negative origin", new(-1920, -300, 1920, 1080), new(-1920, -300, 1920, 1032), new(-2100, 902),
            328, 568, 20, -1900, 144, 328, 568);
    }

    private static void PadConnectionChecks()
    {
        PadConnection twoMonitors = new(2, null);
        string? warning = twoMonitors.Warning(true);
        Check("cast with two monitors warns", warning != null && warning.Contains("2 台显示器") &&
            warning.Contains("请断开多余显示器"), warning ?? "null");
        Check("two monitors without casting is quiet", twoMonitors.Warning(false) == null);
        Check("single monitor is quiet", new PadConnection(1, null).Warning(true) == null);
        Check("single monitor keeps driver issue", new PadConnection(1, "驱动异常").Warning(true) == "驱动异常");
        Check("unknown monitor count keeps driver issue", new PadConnection(null, "无法检查").Warning(true) == "无法检查");
        string? combined = new PadConnection(2, "驱动异常").Warning(true);
        Check("cast warning keeps driver issue", combined != null && combined.StartsWith("检测到 2 台显示器") &&
            combined.EndsWith("\n驱动异常"), combined ?? "null");
    }

    private static void DeviceSessionChecks()
    {
        DeviceEntry pad = Device("""{"deviceId":"pad","deviceType":"2","features":["padMirror","padShare"]}""");
        DeviceEntry phone = Device("""{"deviceId":"one","deviceType":"1","idhash":"hash-one","features":["mirror",3]}""");
        DeviceEntry otherPhone = Device("""{"deviceId":"two","deviceType":"1","idhash":"hash-two","features":["mirror",3]}""");
        DeviceEntry television = Device("""{"deviceId":"tv","deviceType":"4","features":["mirror",3]}""");
        DeviceEntry hotspot = Device("""{"deviceId":"hot","deviceType":"1","features":["hotspot",2]}""");
        DeviceEntry noHotspot = Device("""{"deviceId":"plain","deviceType":"1","features":["mirror",3]}""");
        DeviceEntry numericHotspot = Device("""{"deviceId":"hotn","deviceType":"1","features":[2]}""");

        Check("pad supports mirror and keyboard share", CollaborationAction.Supports(pad, "padMirrorClone") &&
            CollaborationAction.Supports(pad, "padMirrorExtend") &&
            CollaborationAction.Supports(pad, "padShare") && !CollaborationAction.Supports(pad, "smartDesktop"));
        Check("phone mirror 3 supports smart desktop", CollaborationAction.Supports(phone, "smartDesktop"));
        Check("television is not a smart desktop target", !CollaborationAction.Supports(television, "smartDesktop"));
        Check("hotspot 2 supports network collaboration", CollaborationAction.Supports(hotspot, "netCollab"));
        Check("device without hotspot is not network collaboration", !CollaborationAction.Supports(noHotspot, "netCollab"));
        Check("numeric hotspot feature 2 is accepted", numericHotspot.Has("hotspot", 2));

        CollaborationAction[] idlePad = CollaborationAction.Available(pad, null, false, null, null).ToArray();
        Check("idle pad offers mirror, extend and share", idlePad.Length == 3 &&
            idlePad[0].Tool == "padMirrorClone" && idlePad[0].Command == "padshare.coop.dropToPad" && idlePad[0].CastMode == 0 &&
            idlePad[1].Tool == "padMirrorExtend" && idlePad[1].Command == "padshare.coop.dropToPad" && idlePad[1].CastMode == 1 &&
            idlePad[2].Tool == "padShare" && idlePad[2].Command == "padshare.share.start", Format(idlePad));
        JsonElement cloneParameters = JsonSerializer.SerializeToElement(idlePad[0].Parameters);
        JsonElement extendParameters = JsonSerializer.SerializeToElement(idlePad[1].Parameters);
        JsonElement shareParameters = JsonSerializer.SerializeToElement(idlePad[2].Parameters);
        Check("mirror requests clone mode", cloneParameters.GetProperty("deviceId").GetString() == "pad" &&
            cloneParameters.GetProperty("projectStatus").GetInt32() == 0, cloneParameters.ToString());
        Check("extend requests extend mode", extendParameters.GetProperty("projectStatus").GetInt32() == 1,
            extendParameters.ToString());
        Check("share does not preempt another session", !shareParameters.GetProperty("canPreemptOther").GetBoolean(),
            shareParameters.ToString());

        CollaborationAction[] activePad = CollaborationAction.Available(pad, "屏幕扩展", true, null, null).ToArray();
        Check("active pad only offers exits", activePad.Length == 2 &&
            activePad[0].Tool == "padMirrorExtend" && activePad[0].Command == "padshare.coop.castExit" &&
            activePad[1].Tool == "padShare" && activePad[1].Command == "padshare.share.exit", Format(activePad));
        CollaborationAction[] mirroredPad = CollaborationAction.Available(pad, "屏幕镜像", false, null, null).ToArray();
        Check("mirrored pad exits clone mode", mirroredPad.Length == 1 && mirroredPad[0].Tool == "padMirrorClone" &&
            mirroredPad[0].Command == "padshare.coop.castExit", Format(mirroredPad));
        CollaborationAction[] sharedPad = CollaborationAction.Available(pad, null, true, null, null).ToArray();
        Check("shared mouse exits keyboard share", sharedPad.Length == 1 && sharedPad[0].Tool == "padShare" &&
            sharedPad[0].Command == "padshare.share.exit", Format(sharedPad));

        CollaborationAction[] pendingExtend = CollaborationAction.Available(pad, null, false, "padshare.coop.dropToPad", 1)
            .ToArray();
        Check("pending extend offers cancel", pendingExtend.Length == 1 && pendingExtend[0].Tool == "padMirrorExtend" &&
            pendingExtend[0].Command == "padshare.coop.castExit" && pendingExtend[0].Label == "取消投屏连接",
            Format(pendingExtend));
        CollaborationAction[] pendingClone = CollaborationAction.Available(pad, null, false, "padshare.coop.dropToPad", 0)
            .ToArray();
        Check("pending clone offers cancel", pendingClone.Length == 1 && pendingClone[0].Tool == "padMirrorClone" &&
            pendingClone[0].Command == "padshare.coop.castExit", Format(pendingClone));
        CollaborationAction[] pendingDesktop = CollaborationAction.Available(phone, null, false, "desktop.open", null)
            .ToArray();
        Check("pending desktop offers cancel", pendingDesktop.Length == 1 && pendingDesktop[0].Command == "desktop.close",
            Format(pendingDesktop));

        CollaborationAction[] desktop = CollaborationAction.Available(phone, null, false, null, null).ToArray();
        JsonElement desktopParameters = desktop.Length == 1 ? JsonSerializer.SerializeToElement(desktop[0].Parameters) : default;
        Check("phone opens smart desktop", desktop.Length == 1 && desktop[0].Command == "desktop.open" &&
            desktopParameters.GetProperty("source").GetInt32() == 1, Format(desktop));
        CollaborationAction[] activeDesktop = CollaborationAction.Available(phone, "妙享桌面", false, null, null).ToArray();
        Check("active smart desktop offers close", activeDesktop.Length == 1 && activeDesktop[0].Command == "desktop.close",
            Format(activeDesktop));

        JsonElement catalog = JsonSerializer.SerializeToElement(new[]
        {
            new { deviceId = "one", deviceType = "1", features = new[] { "mirror", "3" } }
        });
        JsonElement pins = JsonSerializer.SerializeToElement(new
        {
            currentAccountId = "account",
            accounts = new[]
            {
                new { accountId = "account", devices = new[] { new { deviceId = "one" }, new { deviceId = "two" } } }
            }
        });
        List<DeviceEntry> merged = DeviceEntry.Merge(catalog, pins);
        DeviceEntry online = merged.Single(device => device.Id == "one");
        DeviceEntry offline = merged.Single(device => device.Id == "two");
        Check("pinned missing device is offline", !online.Offline && offline.Offline);
        Check("offline pinned device is not actionable", !CollaborationAction.Supports(offline, "smartDesktop"));

        Check("remembered alias chooses target",
            CollaborationAction.Target(new[] { phone, otherPhone }, "smartDesktop", device => false, "HASH-TWO")?.Id == "two");
        Check("active target wins over remembered alias",
            CollaborationAction.Target(new[] { phone, otherPhone }, "smartDesktop", device => device.Id == "one", "hash-two")?.Id == "one");
        Check("single supported target is used",
            CollaborationAction.Target(new[] { phone }, "smartDesktop", device => false, null)?.Id == "one");
        Check("ambiguous targets are not guessed",
            CollaborationAction.Target(new[] { phone, otherPhone }, "smartDesktop", device => false, null) == null);
    }

    private static void PadEventChecks()
    {
        const string prefix = "smartshare.padshare.event.";
        var pad = Device("""{"deviceId":"pad","devId":"old","idhash":"hash","deviceType":2,"features":["padShare","padMirror"]}""");
        var changed = Device("""{"deviceId":"new","idHash":"HASH","deviceType":2}""");
        var state = new CollaborationState();
        void Start(string command, int? mode = null)
        {
            state.Remember(pad.Id, pad.Aliases);
            state.Pending[pad.Id] = new("test", command, Task.CompletedTask, mode);
        }
        CollaborationState.PadUpdate? Event(string name, object data) =>
            state.ApplyPadEvent(prefix + name, JsonSerializer.SerializeToElement(data), [changed]);

        Start("padshare.coop.dropToPad", 1);
        Check("new device id resolves to pending pad", state.Pending.ContainsKey(state.Key(changed)));
        Event("coop.exceptionToast", new { deviceId = "other", exception = 6 });
        Event("share.shareModeExit", new { deviceId = "pad" });
        Event("*", new { deviceId = "pad", method = "unrelated", position = 1 });
        Event("*", new { deviceId = "other", idhash = "hash", exception = 6 });
        Event("*", new { id = "pad", exception = 6 });
        Event("*", new { deviceId = "pad", projectStatus = 0, position = 1 });
        Event("coop.cloneModeOn", new { deviceId = "pad" });
        Event("*", new { deviceId = "pad", projectStatus = 0, exception = 1 });
        Event("coop.exceptionToast", new { deviceId = "pad", projectStatus = 0, exception = 1 });
        Event("coop.castExit", new { deviceId = "pad", projectStatus = 0 });
        Check("other device, mouse and ambiguous events leave cast pending", state.Pending.ContainsKey("pad") && state.Screens.Count == 0);
        var failed = Event("*", new { devId = "OLD", exception = 6 });
        Check("wildcard cast timeout releases idle guard and retains mode for hint", failed is { Mode: 1, Mouse: false } && !state.Busy);
        Check("all pad actions available after error",
            CollaborationAction.Available(pad, state.Screens.GetValueOrDefault("pad"), state.SharedMouse.Contains("pad"),
                state.Pending.GetValueOrDefault("pad").Command, null).Count() == 3);

        Start("padshare.coop.dropToPad", 1);
        Event("coop.startDrop", new { deviceId = "pad", projectStatus = 1 });
        Event("coop.exceptionToast", new { deviceId = "pad", exception = 1, projectStatus = 1 });
        Check("observed projectStatus=1 failure finishes before command reply", !state.Busy);
        Start("padshare.coop.dropToPad", 1);
        Event("*", new { deviceId = "pad", exception = 6, position = 1 });
        Check("exception cannot be mistaken for position success", !state.Busy);
        Start("padshare.coop.dropToPad", 1);
        Event("*", new { idHash = "hash", position = 1 });
        Check("legacy position callback acknowledges extension", state.Screens["pad"] == "屏幕扩展" && state.Pending.Count == 0);
        Event("*", new { method = prefix + "coop.exceptionToast", deviceId = "new", exception = "6" });
        Check("initialization timeout clears an already reported screen", !state.Busy);
        Event("coop.castExit", new { deviceId = "pad" });
        Check("duplicate exit stays idle", !state.Busy);
        Event("coop.extendModeOn", new { deviceId = "new" });
        Event("*", new { deviceId = "new", exception = 1, projectStatus = 1 });
        Check("same-mode failure releases active extension", !state.Busy);
        Start("padshare.coop.dropToPad", 0);
        Event("coop.exceptionToast", new { deviceId = "pad", exception = 1, projectStatus = 0 });
        Check("observed projectStatus=0 failure releases mirror", !state.Busy);

        Start("padshare.coop.dropToPad", 0);
        Event("coop.exceptionToast", new { deviceId = "pad", exception = 14 });
        Event("*", new { deviceId = "pad", exception = 17 });
        Event("*", new { deviceId = "pad", method = prefix + "share.exceptionToast", exception = 6 });
        Event("*", new { deviceId = "pad", method = prefix + "dragdrop.failed", exception = 1 });
        Check("file transfer error does not cancel cast", state.Pending.ContainsKey("pad"));
        Event("coop.cloneModeOn", new { idhash = "hash" });
        Event("*", new { deviceId = "new", method = prefix + "share.shareModeOn" });
        Check("wildcard mouse and mirror coexist", state.SharedMouse.Contains("pad") && state.Screens["pad"] == "屏幕镜像");
        Event("*", new { deviceId = "pad", exception = 11 });
        Check("ambiguous raw disconnect preserves both sessions", state.SharedMouse.Contains("pad") && state.Screens.ContainsKey("pad"));
        Start("padshare.coop.castExit");
        Event("*", new { deviceId = "pad", exception = 6 });
        Check("possible mouse drag failure preserves cast exit", state.Pending.ContainsKey("pad") && state.Screens.ContainsKey("pad"));
        Event("coop.dropModeChanged", new { devId = "old", projectStatus = 1 });
        Check("late active mode does not acknowledge exit", state.Pending.ContainsKey("pad"));
        Event("coop.dropModeChanged", new { devId = "old", projectStatus = 2 });
        Check("cast exit preserves independent mouse session", state.Pending.Count == 0 && state.Screens.Count == 0 && state.SharedMouse.Contains("pad"));
        Start("padshare.share.exit");
        Event("*", new { idHash = "hash", exception = 6 });
        Event("share.exceptionToast", new { idHash = "hash", exception = 6 });
        Check("mouse error 6 is a file error", state.Pending.ContainsKey("pad") && state.SharedMouse.Contains("pad"));
        Event("*", new { method = prefix + "share.shareModeExit", idHash = "hash" });
        Check("wildcard mouse exit releases guard", !state.Busy);
        Start("padshare.share.start");
        Event("*", new { deviceId = "pad", projectStatus = 1, exception = 1 });
        Check("cast failure does not acknowledge mouse start", state.Pending.ContainsKey("pad"));
        Event("*", new { deviceId = "pad", exception = 8 });
        Check("raw mouse timeout releases guard", !state.Busy);

        Start("padshare.coop.dropToPad", 1);
        state.ApplyPadEvent(prefix + "coop.castExit", JsonSerializer.SerializeToElement(new { devId = "old" }), []);
        Check("exit still matches after catalog disappears", !state.Busy);
        state.Screens["phone"] = "妙享桌面";
        state.Pending["phone"] = new("phone", "desktop.close", Task.CompletedTask, null);
        Event("coop.castExit", new { deviceId = "phone" });
        Check("unrelated desktop is retained", state.Screens.ContainsKey("phone") && state.Pending.ContainsKey("phone"));
    }

    private static async Task PadReplyChecks()
    {
        var state = new CollaborationState();
        var pad = Device("""{"deviceId":"pad","deviceType":2,"features":["padMirror"]}""");
        var extend = CollaborationAction.Available(pad, null, false, null, null)
            .Single(action => action.Tool == "padMirrorExtend");
        DeviceOperation Start()
        {
            var operation = new DeviceOperation(extend.Label, extend.Command, new TaskCompletionSource().Task, extend.CastMode);
            state.Pending[pad.Id] = operation;
            return operation;
        }
        void Event(string name, object data) =>
            state.ApplyPadEvent(CollaborationState.PadPrefix + name, JsonSerializer.SerializeToElement(data), [pad]);

        var late = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Record(Exception error) => late.SetResult(error);
        var limit = TimeSpan.FromSeconds(2);
        var reply = new TaskCompletionSource();
        var request = Start();
        var wait = request.WaitForPadReply(reply.Task, Record);
        Event("coop.exceptionToast", new { deviceId = "pad", exception = 14 });
        Event("coop.exceptionToast", new { deviceId = "other", projectStatus = 1, exception = 1 });
        Event("coop.dropModeChanged", new { deviceId = "pad", projectStatus = 0 });
        Check("unrelated callbacks cannot release the command wait", !wait.IsCompleted && state.Pending.ContainsKey(pad.Id));
        Event("coop.exceptionToast", new { deviceId = "pad", projectStatus = 1, exception = 1 });
        await wait.WaitAsync(limit);
        Check("error releases command wait before RPC success", !reply.Task.IsCompleted && !state.Busy);
        reply.SetResult();

        var staleReply = new TaskCompletionSource();
        var stale = Start();
        var waiting = stale.WaitForPadReply(staleReply.Task, Record);
        Event("*", new { deviceId = "pad", exception = 6 });
        await waiting.WaitAsync(limit);
        var current = Start();
        var error = new IOException("late RPC failure");
        staleReply.SetException(error);
        Check("late failure recorded without removing next request", await late.Task.WaitAsync(limit) == error &&
            !state.Finish(pad.Id, stale.Deadline) && state.Pending[pad.Id] == current);
        await current.WaitForPadReply(Task.CompletedTask, Record);
        Check("RPC success still requires the pad callback", state.Busy);
        Event("coop.castExit", new { deviceId = "pad" });
        Check("cast exit releases the next request", !state.Busy);

        var rejected = Start();
        try
        {
            await rejected.WaitForPadReply(Task.FromException(error), Record);
            Check("RPC failure must reach the caller", false);
        }
        catch (IOException caught)
        {
            Check("RPC failure reaches caller for cleanup", caught == error && state.Finish(pad.Id, rejected.Deadline) && !state.Busy);
        }
    }

    private static DeviceEntry Device(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        return new DeviceEntry(document.RootElement.Clone());
    }

    private static string Format(IEnumerable<CollaborationAction> actions) =>
        string.Join("; ", actions.Select(action => $"{action.Tool}:{action.Command}:{action.CastMode?.ToString() ?? "-"}"));
}
