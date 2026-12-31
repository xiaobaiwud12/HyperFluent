using System.Reflection;
using HyperFluent.Desktop;
using HyperFluent.Hardware;
using HyperFluent.ThinkBook;

namespace HyperFluent.ModesTests;

internal static partial class Program
{
    private static readonly MethodInfo GroupResolver =
        typeof(XiaomiModes).GetMethod("GroupFor", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo ChoiceBuilder =
        typeof(XiaomiModes).GetMethod("Options", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly List<string> Failures = [];

    private static async Task<int> Main()
    {
        Run("ThinkBook model names match only the declared Lenovo families", () =>
        {
            Require(ThinkBookModel.Matches("LENOVO", "21LF"), "21LF no longer detected");
            foreach (string name in new[] { "14 G6+ AHP", "14 G6+ IMH", "16p G5 IRX", "16p G6 IAX", "16p G6 ADR", "16 G8+ IPH" })
                Require(ThinkBookModel.Matches("Lenovo", "MTM", null, " ThinkBook  " + name), name);
            Require(!ThinkBookModel.Matches("Other", "21LF", "ThinkBook 14 G6+ AHP") &&
                !ThinkBookModel.Matches("LENOVO", "21LFX", "ThinkBook 16p G6 IAXS") &&
                !ThinkBookModel.Matches("LENOVO", null, "ThinkPad", "ThinkBook 16 G8"), "unsupported model matched");
        });
        Run("ThinkBook dispatcher version, capability, commands and AC constraint", () =>
        {
            string service = ItsProtocol.SelectService(8192, true);
            Require(service == "LenovoProcessManagement" && ItsProtocol.SettingKey(26) == "ITS_CurrentSettingV" &&
                ItsProtocol.SettingKey(10) == "ITS_CurrentSetting", "wrong dispatcher protocol");
            foreach (var (mode, command) in new[] { (0, 163), (1, 164), (3, 165), (4, 172) })
            {
                var state = ItsProtocol.State(service, mode, null, true);
                Require(state.Current == mode && ItsProtocol.Commands(service, mode).Single() == command, $"mode {mode}");
                RequireChoices("AC", state.Choices.Select(item => item.Value).ToArray(), [1, 0, 3, 4]);
            }
            RequireChoices("battery", ItsProtocol.State(service, 0, null, false).Choices.Select(item => item.Value).ToArray(), [1, 0, 3]);
        });
        Run("ThinkBook legacy mode pairs, ordered service commands and unsupported input", () =>
        {
            string service = ItsProtocol.SelectService(8191, true);
            Require(service == "LITSSVC" && ItsProtocol.SelectService(null, true) == service, "legacy not detected");
            foreach (var (auto, mode) in new[] { (2, 0), (1, 1), (1, 3), (1, 4) })
            {
                var state = ItsProtocol.State(service, mode, auto, true);
                Require(state.Current == mode && state.Choices.All(item => item.Value != 4), "legacy overlay advertised");
            }
            RequireChoices("intelligent", ItsProtocol.Commands(service, 0), [135]);
            RequireChoices("quiet", ItsProtocol.Commands(service, 1), [134, 146]);
            RequireChoices("performance", ItsProtocol.Commands(service, 3), [134, 148]);
            try { ItsProtocol.SelectService(8191, false); throw new Exception("missing provider accepted"); }
            catch (InvalidOperationException) { }
            try { ItsProtocol.Commands(service, 4); throw new Exception("unsupported overlay accepted"); }
            catch (InvalidOperationException) { }
            foreach (var (path, mode, auto) in new[] { (service, 0, 1), (service, 3, 2), (ItsProtocol.Dispatcher, 2, 0) })
            {
                try { ItsProtocol.State(path, mode, auto, false); throw new Exception("invalid readback accepted"); }
                catch (InvalidDataException) { }
            }
        });
        Run("BIOS model matching respects field priority and code boundaries", () =>
        {
            if (XiaomiModes.ModelFrom(["board tm2420-A", "TM2431"]) != "TM2420" ||
                XiaomiModes.ModelFrom(["STM2420", "TM24200", "TM24", "TM2421B"]) != null)
                throw new InvalidOperationException("Unexpected model detection");
        });
        Run("GamingBox models are not claimed by Xiaomi PC Manager", () =>
        {
            foreach (string code in new[] { "TM1705", "TM1801", "TM1802", "TM1806", "TM1945", "TM2017", "TM2037", "TM2101" })
                Require(XiaomiModes.ModelFrom([code, code + "-35172"]) == null, $"{code} must not use Xiaomi PC Manager");
            Require(XiaomiModes.ModelFrom(["A7R", "TM2101-35172", "TM2101"]) == null,
                "GamingBox BIOS fields must not resolve to a manager model");
            Require(XiaomiModes.ModelFrom(["TM2101", "TM2420"]) == "TM2420",
                "a supported code in a later field should still be found");
            Require(XiaomiModes.HardwareModelFrom(["A7R", "TM2101-35172", "TM2101"]) == "TM2101",
                "GamingBox hardware identity must remain available for OSD ownership");
            Require(XiaomiModes.HardwareModelFrom(["TM2101", "TM2420"]) == "TM2101",
                "hardware identity follows BIOS field priority");
            Require(XiaomiModes.ModelFrom(["TIMI", "A7R"]) == null,
                "a third-party machine without a TM code must remain unidentified");
        });
        Run("launch waits for automatic or starting services only", () =>
        {
            string[] names = ["micont_service", "handoff_service"];
            var states = new Dictionary<string, string> { [names[0]] = "running", [names[1]] = "stopped" };
            var modes = new Dictionary<string, int> { [names[0]] = 2, [names[1]] = 2 };
            bool Waiting() => DesktopLaunch.WaitForServices(names, states, modes);
            Require(Waiting(), "delayed automatic start");
            states[names[1]] = "starting";
            Require(Waiting(), "start pending");
            states[names[1]] = "running";
            Require(!Waiting(), "all running");
            states[names[0]] = "starting";
            modes[names[1]] = 3;
            foreach (string state in new[] { "stopped", "missing", "external", "paused", "stopping" })
            {
                states[names[1]] = state;
                Require(!Waiting(), $"cannot wait for {state}");
            }
            states[names[1]] = "starting";
            Require(Waiting(), "manual service already starting");
        });
        await DeviceServiceTests();
        HardwarePluginTests();
        XiaomiHardwareTests();
        await RunAsync("external mode events refresh battery-dependent sharing only", async () =>
        {
            var power = new XiaomiPowerState(identified: true);
            int reads = 0;
            Task<int> Read() => Task.FromResult(++reads == 1 ? 11 : 1);
            power.SetBattery(true);
            Require(!await power.RefreshAsync(Read, () => true), "preference unknown");
            power.SetPreference(false);
            Require(await power.RefreshAsync(Read, () => true) && power.Desired == true, "battery saver");
            power.InvalidateMode();
            Require(await power.RefreshAsync(Read, () => true) && power.Desired == false, "external normal mode");
            power.SetPreference(true);
            Require(!await power.RefreshAsync(Read, () => true) && power.Desired == true, "explicit preference");
            power.SetBattery(false);
            power.SetPreference(false);
            Require(!await power.RefreshAsync(Read, () => true) && power.Desired == false && reads == 2, "AC");
            var unrelated = new XiaomiPowerState(identified: false);
            unrelated.SetBattery(true);
            unrelated.SetPreference(false);
            Require(!await unrelated.RefreshAsync(Read, () => true) && unrelated.Desired == false && reads == 2, "third party");
        });
        await RunAsync("mode reads coalesce and yield to a newer event, local readback or stopped session", async () =>
        {
            var power = new XiaomiPowerState(identified: true);
            power.SetBattery(true);
            power.SetPreference(false);
            int reads = 0;
            TaskCompletionSource<int> pending = new();
            Task<int> Read() => ++reads == 1 ? pending.Task : Task.FromResult(1);
            var first = power.RefreshAsync(Read, () => true);
            power.InvalidateMode();
            power.InvalidateMode();
            Require(!await power.RefreshAsync(Read, () => true), "parallel read");
            pending.SetResult(11);
            Require(await first && power.Desired == false && reads == 2, "stale mode accepted");
            foreach (bool stop in new[] { true, false })
            {
                power.InvalidateMode();
                pending = new();
                bool current = true;
                var result = power.RefreshAsync(() => pending.Task, () => current);
                if (stop) current = false;
                else power.SetMode(1);
                pending.SetResult(11);
                Require(!await result && power.Desired != true, "late result applied");
            }
        });
        Run("P58 tier keeps its choices on battery", () =>
        {
            RequireGroup("TM2429", false, "P58");
            RequireGroup("TM2430", true, "P58");
            RequireChoices("P58 adapter", Choices(Group("TM2429", false), true, true), [0, 10, 2]);
            RequireChoices("P58 battery", Choices(Group("TM2429", false), false, false), [11, 10, 2]);
        });
        Run("modern capability outranks model groups", () =>
        {
            RequireGroup("TM2409", false, "Modern");
            RequireGroup("TM2420", true, "Modern");
            RequireGroup("TM2421", true, "Modern");
        });
        Run("TM2431 follows manager version", () =>
        {
            string savedVersion = ManagerRuntime.Version;
            try
            {
                ManagerRuntime.Version = ManagerRuntime.DefaultVersion;
                RequireGroup("TM2431", false, "Modern");
                ManagerRuntime.Version = "6.0.0.39";
                RequireGroup("TM2431", false, "Traditional");
                RequireGroup("TM2431", true, "Modern");
            }
            finally
            {
                ManagerRuntime.Version = savedVersion;
            }
        });
        Run("mode choices follow tier and adapter", () =>
        {
            RequireChoices("modern adapter rated", Choices(Group("TM2409", false), true, true), [0, 10, 3]);
            RequireChoices("modern adapter unrated", Choices(Group("TM2409", false), true, false), [11, 10, 2]);
            RequireChoices("modern battery", Choices(Group("TM2409", false), false, true), [11, 10, 2]);
            RequireChoices("M59A2 adapter rated", Choices(Group("TM2420", false), true, true), [0, 1, 2]);
            RequireChoices("M59A2 battery", Choices(Group("TM2420", false), false, false), [11, 1, 2]);
            RequireChoices("M54 adapter rated", Choices(Group("TM2422", false), true, true), [0, 10, 2]);
            RequireChoices("M54 battery", Choices(Group("TM2422", false), false, false), [11, 10, 2]);
            RequireChoices("M59As adapter rated", Choices(Group("TM2417", false), true, true), [0, 1, 2]);
            RequireChoices("M59As battery", Choices(Group("TM2417", false), false, false), [0, 1, 2]);
            RequireChoices("traditional battery", Choices(Group("TM9999", false), false, false), [0, 1, 2, 3]);
            RequireLabels("modern adapter rated labels", Labels(Group("TM2409", false), true, true), ["静谧", "智能", "狂暴"]);
        });
        Run("Fn+K event patterns are classified", () =>
        {
            Require(XiaomiFnKInput.Classify([0x01, 0x28, 0x01]) == XiaomiFnKEventKind.Pressed, "Fn+K pattern was not recognized");
            Require(XiaomiFnKInput.Classify([0x01, 0x28, 0x01, 0]) == XiaomiFnKEventKind.Pressed, "Fn+K with tail was ignored");
            Require(XiaomiFnKInput.Classify([0x01, 0x28, 0]) == XiaomiFnKEventKind.None, "release counted as a second press");
            Require(XiaomiFnKInput.Classify([0x01, 0x16, 0x00]) == XiaomiFnKEventKind.ModeChanged, "mode event was not recognized");
            Require(XiaomiFnKInput.Classify([0x01, 0x28]) == XiaomiFnKEventKind.None, "short event was accepted");
            Require(XiaomiFnKInput.Classify([0x01, 0x16]) == XiaomiFnKEventKind.None, "short mode event was accepted");
            Require(XiaomiFnKInput.Classify([0x02, 0x28, 0x01]) == XiaomiFnKEventKind.None, "unrelated event was accepted");
        });
        Run("Fn+K listener follows the runtime lifecycle gate", () =>
        {
            Require(XiaomiFnKInput.ShouldListen(false, false, false, true, false, true), "normal independent runtime was rejected");
            Require(!XiaomiFnKInput.ShouldListen(true, false, false, true, false, true), "quitting runtime listened");
            Require(!XiaomiFnKInput.ShouldListen(false, true, false, true, false, true), "configuration listened");
            Require(!XiaomiFnKInput.ShouldListen(false, false, true, true, false, true), "local mode listened");
            Require(!XiaomiFnKInput.ShouldListen(false, false, false, false, false, true), "unconnected runtime listened");
            Require(!XiaomiFnKInput.ShouldListen(false, false, false, true, true, true), "official host listened");
            Require(!XiaomiFnKInput.ShouldListen(false, false, false, true, false, false), "unidentified machine listened");
        });
        Run("Fn+K cycles only through the current choices", () =>
        {
            var choices = new[] { new HardwareOption(11, "省电"), new HardwareOption(10, "智能"), new HardwareOption(2, "极速") };
            Require(XiaomiModes.NextMode(choices, 11) == 10, "first mode did not advance");
            Require(XiaomiModes.NextMode(choices, 2) == 11, "last mode did not wrap");
            Require(XiaomiModes.NextMode([choices[0]], 11) == null, "singleton mode was written again");
            Exception? error = null;
            try { _ = XiaomiModes.NextMode(choices, 0); }
            catch (Exception captured) { error = captured; }
            Require(error is InvalidDataException, $"unknown mode raised {error?.GetType().Name ?? "no exception"}");
        });

        await RunAsync("Fn+K on TM2420 wraps to battery saver and reads the actual mode", async () =>
        {
            var manager = FnKManager(2, 11, battery: true);
            var input = new XiaomiFnKInput();
            var modes = new XiaomiModes(manager, "TM2420");
            Require(await input.PressAsync(100, modes, () => true) == 11, "battery wrap failed");
            Require(manager.RequestedMode == 11 && manager.Calls.Last() == "get_workLoad_mode", "missing write or readback");
            int calls = manager.Calls.Count;
            Require(await input.PressAsync(449, modes, () => true) == null && manager.Calls.Count == calls, "bounce accepted");
            manager.Reply("get_workLoad_mode", """{"mode":11}""", """{"mode":1}""");
            Require(await input.PressAsync(450, modes, () => true) == 1, "new press did not advance");
        });
        await RunAsync("Fn+K yields to the official client before or during a request", async () =>
        {
            var manager = FnKManager(0, 1);
            var modes = new XiaomiModes(manager, "TM2420");
            var input = new XiaomiFnKInput();
            bool owner = false;
            Require(await input.PressAsync(0, modes, () => owner) == null && manager.Calls.Count == 0, "official client not respected");
            owner = true;
            TaskCompletionSource ready = new();
            manager.WaitForHost = ready.Task;
            var pending = input.PressAsync(50, modes, () => owner);
            Require(input.Busy && !pending.IsCompleted && manager.Calls.Count == 1, "first press not waiting");
            Require(await input.PressAsync(600, modes, () => owner) == null && manager.Calls.Count == 1, "concurrent write");
            owner = false;
            ready.SetResult();
            Require(await pending == null && !input.Busy && manager.RequestedMode == null, "write or lock after handoff");
        });
        await RunAsync("Fn+K enforces turbo power checks before writing", async () =>
        {
            var manager = FnKManager(2, 2);
            manager.Reply("get_workLoad_mode_decepticon_enable", """{"enable":0}""");
            var modes = new XiaomiModes(manager, "TM9999");
            var input = new XiaomiFnKInput();
            var denied = await Capture(() => input.PressAsync(0, modes, () => true));
            Require(denied is InvalidOperationException && denied.Message.Contains("电源") && manager.RequestedMode == null, "unrated turbo write");
            manager.Reply("get_workLoad_mode_decepticon_enable", """{"enable":1}""");
            manager.Reply("get_workLoad_mode", """{"mode":2}""", """{"mode":1}""");
            Require(await input.PressAsync(400, modes, () => true) == null && manager.RequestedMode == null, "overwrote an external change");
            manager.Reply("get_workLoad_mode", """{"mode":2}""", """{"mode":2}""", """{"mode":3}""");
            Require(await input.PressAsync(800, modes, () => true) == 3 && manager.RequestedMode == 3, "rated turbo not applied");
        });
        await RunAsync("Fn+K rejects host refusal and mismatched readback", async () =>
        {
            var manager = FnKManager(0, 0);
            var modes = new XiaomiModes(manager, "TM2420");
            var input = new XiaomiFnKInput();
            manager.Reply("set_workLoad_mode", """{"result":0}""");
            var denied = await Capture(() => input.PressAsync(0, modes, () => true));
            Require(denied is InvalidOperationException && denied.Message.Contains("拒绝"), "host refusal ignored");
            manager.Reply("set_workLoad_mode", """{"result":1}""");
            var mismatch = await Capture(() => input.PressAsync(400, modes, () => true));
            Require(mismatch is InvalidOperationException && mismatch.Message.Contains("读回"), "stale readback reported as success");
        });
        await RunAsync("accepted mode codes read back", async () =>
        {
            foreach (int mode in new[] { 0, 1, 2, 3, 10, 11 })
            {
                ManagerRuntime manager = ModeManager(mode.ToString());
                int current = await XiaomiModes.ReadModeAsync(manager);
                Require(current == mode, $"mode {mode} returned {current}");
            }
        });
        await RunAsync("unknown mode codes are rejected", async () =>
        {
            foreach (string literal in new[] { "4", "12", "-1", "\"auto\"", "null" })
            {
                ManagerRuntime manager = ModeManager(literal);
                Exception error = await Capture(() => XiaomiModes.ReadModeAsync(manager));
                Require(error is InvalidDataException, $"mode {literal} raised {error.GetType().Name}");
            }
        });
        await RunAsync("managed runtime requires the device service", async () =>
        {
            ManagerRuntime manager = ModeManager("2");
            manager.ManagedRuntime = true;
            manager.Services["MiDeviceService"] = "stopped";
            Exception error = await Capture(() => XiaomiModes.ReadModeAsync(manager));
            Require(error is InvalidOperationException, $"service gate raised {error.GetType().Name}");
            Require(error.Message.Contains("MiDeviceService"), error.Message);
            Require(manager.Calls.Count == 0, "service gate ran after host calls");
        });
        await RunAsync("takeover with missing device service points to original manager before calling host", async () =>
        {
            ManagerRuntime manager = ModeManager("2");
            manager.ManagedRuntime = false;
            manager.Services["MiDeviceService"] = "missing";
            Exception error = await Capture(() => XiaomiModes.ReadModeAsync(manager));
            Require(error is InvalidOperationException && error.Message.Contains("原版管家") &&
                error.Message.Contains("MiDeviceService") && manager.Calls.Count == 0, error.Message);
        });
        await RunAsync("external service satisfies the gate", async () =>
        {
            ManagerRuntime manager = ModeManager("2");
            manager.ManagedRuntime = false;
            manager.Services["MiDeviceService"] = "external";
            int current = await XiaomiModes.ReadModeAsync(manager);
            Require(current == 2, $"external service returned {current}");
        });
        await RunAsync("connects before the first read", async () =>
        {
            ManagerRuntime manager = ModeManager("1");
            manager.Ready = false;
            int current = await XiaomiModes.ReadModeAsync(manager);
            Require(manager.ConnectRequested, "read ran without connecting");
            Require(current == 1, $"connected read returned {current}");
        });
        await RunAsync("power save confirmation follows the host flag", async () =>
        {
            Require(!await new XiaomiModes(new ManagerRuntime()).NeedsPowerSaveConfirmationAsync(2), "other modes asked");
            Require(await Confirmation("0"), "0 did not ask");
            Require(await Confirmation("False"), "False did not ask");
            Require(!await Confirmation("1"), "1 asked");
            Require(!await Confirmation("True"), "True asked");
            ManagerRuntime manager = new();
            manager.Reply("get_first_set_powersave", "{\"result\":\"maybe\"}");
            Exception error = await Capture(() => new XiaomiModes(manager).NeedsPowerSaveConfirmationAsync(11));
            Require(error is InvalidDataException, $"unknown flag raised {error.GetType().Name}");
        });

        Console.WriteLine(Failures.Count == 0 ? "ALL PASS" : $"FAILED {Failures.Count}: {string.Join(", ", Failures)}");
        return Failures.Count == 0 ? 0 : 1;
    }

    private static ManagerRuntime FnKManager(int before, int after, bool battery = false)
    {
        ManagerRuntime manager = new() { ManagedRuntime = true };
        manager.Reply("get_workLoad_mode", $"{{\"mode\":{before}}}", $"{{\"mode\":{after}}}");
        manager.Reply("get_ac_power_status", battery ? """{"ac_power_status":1}""" : """{"ac_power_status":0}""");
        manager.Reply("is_support_longbatterylife_and_intelligent", """{"result":0}""");
        manager.Reply("get_workLoad_mode_decepticon_enable", """{"enable":1}""");
        manager.Reply("set_workLoad_mode", """{"result":1}""");
        return manager;
    }

    private static ManagerRuntime ModeManager(string literal)
    {
        ManagerRuntime manager = new();
        manager.Reply("get_workLoad_mode", $"{{\"mode\":{literal}}}");
        return manager;
    }

    private static async Task<bool> Confirmation(string result)
    {
        ManagerRuntime manager = new();
        manager.Reply("get_first_set_powersave", $"{{\"result\":\"{result}\"}}");
        return await new XiaomiModes(manager).NeedsPowerSaveConfirmationAsync(11);
    }

    private static object Group(string model, bool modern) => GroupResolver.Invoke(null, [model, modern])!;

    private static int[] Choices(object group, bool ac, bool rated) =>
        Build(group, ac, rated).Select(option => option.Value).ToArray();

    private static string[] Labels(object group, bool ac, bool rated) =>
        Build(group, ac, rated).Select(option => option.Label).ToArray();

    private static HardwareOption[] Build(object group, bool ac, bool rated) =>
        (HardwareOption[])ChoiceBuilder.Invoke(null, [group, ac, rated])!;

    private static void RequireGroup(string model, bool modern, string expected)
    {
        string actual = Group(model, modern).ToString()!;
        if (actual != expected) throw new InvalidOperationException($"{model} resolved to {actual}, expected {expected}");
    }

    private static void RequireChoices(string note, int[] actual, int[] expected)
    {
        if (!actual.SequenceEqual(expected))
            throw new InvalidOperationException($"{note}: got [{string.Join(",", actual)}], expected [{string.Join(",", expected)}]");
    }

    private static void RequireLabels(string note, string[] actual, string[] expected)
    {
        if (!actual.SequenceEqual(expected))
            throw new InvalidOperationException($"{note}: got [{string.Join(",", actual)}], expected [{string.Join(",", expected)}]");
    }

    private static void Require(bool condition, string note)
    {
        if (!condition) throw new InvalidOperationException(note);
    }

    private static async Task<Exception> Capture(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception error)
        {
            return error;
        }
        throw new InvalidOperationException("Expected the call to fail.");
    }

    private static void Run(string name, Action body)
    {
        try
        {
            body();
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception error)
        {
            Failures.Add(name);
            Console.WriteLine($"FAIL {name}: {error.Message}");
        }
    }

    private static async Task RunAsync(string name, Func<Task> body)
    {
        try
        {
            await body();
            Console.WriteLine($"PASS {name}");
        }
        catch (Exception error)
        {
            Failures.Add(name);
            Console.WriteLine($"FAIL {name}: {error.Message}");
        }
    }
}
