using HyperFluent.Desktop;

int checks = 0;
void Check(bool condition, string scenario)
{
    if (!condition) throw new InvalidOperationException(scenario);
    checks++;
}

foreach (string tool in new[] { "smartDesktop", "padMirrorClone", "padMirrorExtend", "padShare", "netCollab" })
{
    var enabled = new HashSet<string> { tool, "connection" };
    Check(ModuleAccess.CanStart(tool, enabled.Contains), tool);
    enabled.Remove(tool);
    Check(!ModuleAccess.CanStart(tool, enabled.Contains), $"disabled {tool}");
    enabled.Clear();
    enabled.Add(tool);
    Check(!ModuleAccess.CanStart(tool, enabled.Contains), $"connection disabled {tool}");
}
Check(ModuleAccess.CanStart("share", key => key == "miDrop"), "miDrop only");
Check(!ModuleAccess.CanStart("miDrop", key => key == "connection"), "disabled miDrop");
Check(ModuleAccess.CanStart("clipboardSync", key => key == "clipboardSync"), "clipboard only");
Check(!ModuleAccess.CanStart("clipboardSync", key => key == "connection"), "disabled clipboard");
foreach (string command in new[] { "desktop.close", "padshare.coop.castExit", "padshare.share.exit", "netcollab.disconnect" })
    Check(ModuleAccess.IsEnd(command), $"keep {command}");
foreach (string command in new[] { "desktop.open", "padshare.coop.dropToPad", "padshare.share.start", "netcollab.connect" })
    Check(!ModuleAccess.IsEnd(command), $"guard {command}");

var batch = SetupDriverResult.Create([
    ("pad-drivers", "HID", "installed"), ("cast-drivers", "Cast", "partial"),
    ("camera-drivers", "Camera", "binding-error")], true);
Check(batch.HasFailures && batch.NeedsRestart, "mixed outcomes");
Check(batch.ReviewGroups.SequenceEqual(["pad-drivers", "cast-drivers", "camera-drivers"]), "batch readback scope");
var single = SetupDriverResult.Create([("pad-drivers", "HID", "pending"), ("cast-drivers", "Cast", "installed")], false);
Check(single.ReviewGroups.SequenceEqual(["pad-drivers"]), "only pending group");
Check(batch.Groups[0].Outcome == SetupDriverOutcome.Ready, "installed readback");
Check(batch.Groups[1].Outcome == SetupDriverOutcome.RestartRequired, "partial plus reboot");
Check(batch.Groups[2].Outcome == SetupDriverOutcome.Failed, "binding failed despite reboot");
Check(batch.FailureSummary().Contains("Camera") && batch.FailureSummary().Contains("Cast"), "group names");
foreach (string state in new[] { "missing", "binding-error", "changed", "external", "in-use" })
    Check(SetupDriverResult.Create([("cast-drivers", "Cast", state)], true).HasFailures, state);
Check(SetupDriverResult.Create([("cast-drivers", "Cast", "partial")], false).HasFailures, "partial without reboot");
Check(SetupDriverResult.Create([("pad-drivers", "HID", "pending")], false).NeedsRestart, "pending");
Check(SetupDriverResult.Create([("cast-drivers", "Cast", "installed")], true).NeedsRestart, "keep batch reboot");
Check(!SetupDriverResult.Create([("cast-drivers", "Cast", "external-cast")], false).HasFailures, "external reuse");
Check(SetupDriverResult.Create([("pad-drivers", "HID", "external-cast")], false).HasFailures, "wrong group");

Check(InstallerFeedback.Completion(0).Contains("重新打开"), "success");
Check(InstallerFeedback.Completion(3010).Contains("重启"), "restart");
Check(InstallerFeedback.Completion(1602).Contains("取消"), "MSI cancel");
Check(InstallerFeedback.Completion(1223).Contains("取消"), "UAC cancel");
Check(InstallerFeedback.Completion(1603).Contains("1603"), "failure code");
const string target = "0.6.7";
foreach (string version in new[] { "0.6.6", "0.6.7-rc.4" })
    Check(InstallerFeedback.Review(target, version)?.Contains("尚未确认") == true, version);
foreach (string version in new[] { "0.6.7", "0.6.8" })
    Check(InstallerFeedback.Review(target, version)?.Contains("已生效") == true, version);
Check(InstallerFeedback.Review("3010:0.6.7", "0.6.6")?.Contains("重启") == true, "restart before upgrade");
Check(InstallerFeedback.Review("3010:0.6.7", "0.6.7")?.Contains("重启") == true, "restart after upgrade");
Check(InstallerFeedback.Review("3010:bad", "0.6.7") == null, "invalid update record");
await MainWindow.CheckVfs(Check);
Console.WriteLine($"PASS {checks} interaction checks");
