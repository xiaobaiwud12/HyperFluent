using System.Text.Json;
using HyperFluent.Desktop;

namespace HyperFluent.ModesTests;

internal static partial class Program
{
    private static void RequireThrows<T>(Action action, string message) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException(message);
    }

    private static async Task DeviceServiceTests()
    {
        const string current = "6.0.2.47", previous = "6.0.0.39";
        const string independent = DesktopLaunch.StandaloneMode;
        Run("only completed pinned standalone setups qualify before preferences are backfilled", () =>
        {
            foreach (string version in new[] { current, previous })
            {
                var existing = new DesktopLaunch([], independent, version, false);
                Require(existing.OpensMain && existing.CheckDeviceService(version, false), version);
                Require(!existing.CheckDeviceService(version, true), "handled setup offered twice");
                var draft = new DesktopLaunch([], independent, version, true);
                Require(!draft.OpensMain && !draft.CheckDeviceService(version, false), "setup draft");
                foreach (string? mode in new[] { null, DesktopLaunch.CoexistMode, DesktopLaunch.TakeoverMode, DesktopLaunch.LocalMode })
                    Require(!new DesktopLaunch([], mode, version, false).CheckDeviceService(version, false), $"mode {mode}");
            }
            Require(!new DesktopLaunch([], independent, null, false).CheckDeviceService(current, false), "no saved runtime");
            Require(!new DesktopLaunch([], independent, previous, false).CheckDeviceService(current, false), "runtime changed");
        });
        Run("background, send and control center defer an eligible upgrade until main opens", () =>
        {
            foreach (string[] args in new string[][] { ["--background"], ["--send", "sample.txt"], ["--control-center"] })
            {
                var launch = new DesktopLaunch(args, independent, current, false);
                Require(!launch.OpensMain && launch.CheckDeviceService(current, false), args[0]);
                Require(launch.Background == (args[0] == "--background") && launch.Quick != launch.Background, args[0]);
            }
        });
        Run("device eligibility uses the detected model and the selected runtime catalog", () =>
        {
            var manager = new ManagerRuntime { ManagedRuntime = true };
            manager.Services["MiDeviceService"] = "missing";
            DeviceServiceStatus Status(params string[] fields) =>
                DeviceServiceStatus.Read(manager, XiaomiModes.ModelFrom(fields), independent, ManagerRuntime.Version);
            try
            {
                foreach (string version in new[] { previous, current })
                {
                    ManagerRuntime.Version = version;
                    Require(Status("tm2429").CanOffer, version);
                    Require(Status("TM2101", "TM2420").CanOffer == (version == current), "mixed fields");
                    Require(Status("TM2431").CanOffer == (version == current), "runtime-specific coverage");
                    foreach (string model in new[] { "TM2101", "21LF", "TM9999" })
                        Require(!Status(model).CanEnable, model);
                }
            }
            finally { ManagerRuntime.Version = ManagerRuntime.DefaultVersion; }
        });
        Run("only missing managed service is offered and other owners stay read-only", () =>
        {
            var manager = new ManagerRuntime { ManagedRuntime = true };
            DeviceServiceStatus Status(string mode = independent, string pinned = current) =>
                DeviceServiceStatus.Read(manager, "TM2420", mode, pinned);
            foreach (string state in new[] { "running", "stopped", "missing", "external", "starting", "stopping", "paused" })
            {
                manager.Services["MiDeviceService"] = state;
                var status = Status();
                Require(status.State == state && status.CanOffer == (state == "missing"), state);
                Require(status.CanEnable == (state is "missing" or "stopped"), state);
                Require(status.CanRemove == (state is "running" or "stopped"), state);
            }
            manager.Services.Clear();
            Require(!Status().CanOffer, "unknown was treated as missing");
            manager.Services["MiDeviceService"] = "missing";
            Require(!Status(pinned: previous).Managed && !Status(DesktopLaunch.LocalMode).Managed, "mode or version mismatch");
            try
            {
                ManagerRuntime.HasOfficialClient = true;
                Require(!Status().Managed, "official client appeared after connect");
                manager.ManagedRuntime = false;
                foreach (string mode in new[] { DesktopLaunch.TakeoverMode, DesktopLaunch.CoexistMode })
                {
                    manager.Services["MiDeviceService"] = "missing";
                    var status = Status(mode);
                    Require(status.Official && !status.CanEnable && !status.CanRemove, mode);
                    manager.Services["MiDeviceService"] = "external";
                    Require(Status(mode).State == "external" && !Status(mode).CanRemove, "external state");
                }
            }
            finally { ManagerRuntime.HasOfficialClient = false; }
        });
        Run("recheck rejects changed ownership, model, state and version before enabling", () =>
        {
            var offered = new DeviceServiceStatus("TM2429", RuntimeProfile.For(current), "missing", true);
            offered.RequireEnable(offered);
            foreach (var changed in new[] { offered with { Managed = false }, offered with { Model = "TM2430" },
                offered with { State = "external" }, offered with { State = "stopped" }, offered with { Runtime = RuntimeProfile.For(previous) } })
                RequireThrows<InvalidOperationException>(() => changed.RequireEnable(offered), "stale offer");
        });
        await RunAsync("owned cache still requires inspection, matching version and model", async () =>
        {
            var original = ManagerRuntime.InspectAsync;
            var status = new DeviceServiceStatus("TM2420", RuntimeProfile.For(current), "missing", true);
            string path = InstallerPackage.CachePath;
            Require(InstallerPackage.OwnedCachePath() == null, "missing cache");
            using (File.Create(path)) { }
            try
            {
                RequireThrows<InvalidDataException>(() => InstallerPackage.OwnedCachePath(), "unowned cache");
                InstallerCache.Owned = true;
                string source = InstallerPackage.OwnedCachePath()!;
                Require(source == path, "wrong cache");
                Task<InstallerPackage> Inspect() => InstallerPackage.OpenAsync(source, new Progress<(string, int?)>(), CancellationToken.None);
                Task<JsonElement> Report(string runtime, string model) => Task.FromResult(JsonSerializer.SerializeToElement(
                    new { runtime, adapter = "adapter", publisher = "test", models = new[] { model } }));
                ManagerRuntime.InspectAsync = (_, _) => throw new InvalidDataException("signature rejected");
                Require((await Capture(Inspect)).Message == "signature rejected", "inspection error lost");
                ManagerRuntime.InspectAsync = (_, _) => Report(previous, "TM2429");
                Require(await Capture(Inspect) is InvalidDataException, "wrong version");
                ManagerRuntime.InspectAsync = (_, _) => Report(current, "TM2429");
                using var unsupported = await Inspect();
                RequireThrows<InvalidDataException>(() => status.RequireEnable(status, unsupported), "wrong model");
                ManagerRuntime.InspectAsync = (_, _) => Report(current, "TM2420");
                using var supported = await Inspect();
                status.RequireEnable(status, supported);
                var stopped = status with { State = "stopped" };
                stopped.RequireEnable(stopped);
                RequireThrows<InvalidOperationException>(() => stopped.RequireEnable(stopped, supported), "duplicate installation");
                var older = new DeviceServiceStatus("TM2429", RuntimeProfile.For(previous), "missing", true);
                RequireThrows<InvalidDataException>(() => older.RequireEnable(older, unsupported), "package from another version");
                var canceled = new CancellationToken(canceled: true);
                Require(await Capture(() => InstallerPackage.OpenAsync(source, new Progress<(string, int?)>(), canceled))
                    is OperationCanceledException, "inspection cancellation");
                ManagerRuntime.InspectAsync = (_, _) =>
                {
                    ManagerRuntime.Version = previous;
                    return Report(previous, "TM2429");
                };
                Require(await Capture(Inspect) is InvalidOperationException, "selection changed during inspection");
            }
            finally
            {
                ManagerRuntime.InspectAsync = original;
                ManagerRuntime.Version = ManagerRuntime.DefaultVersion;
                InstallerCache.Owned = false;
                File.Delete(path);
            }
        });
    }
}
