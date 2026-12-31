namespace HyperFluent.Desktop;

internal enum SetupDriverOutcome
{
    Ready,
    RestartRequired,
    Failed
}

internal sealed record SetupDriverGroupResult(string Group, string Name, string State, SetupDriverOutcome Outcome);

internal sealed class SetupDriverResult
{
    private SetupDriverResult(SetupDriverGroupResult[] groups, bool batchRestart)
    {
        Groups = groups;
        BatchRestart = batchRestart;
        NeedsRestart = batchRestart || groups.Any(item => item.Outcome == SetupDriverOutcome.RestartRequired);
    }

    internal SetupDriverGroupResult[] Groups { get; }
    internal bool BatchRestart { get; }
    internal bool NeedsRestart { get; }
    internal IEnumerable<string> ReviewGroups => Groups
        .Where(item => BatchRestart || item.Outcome == SetupDriverOutcome.RestartRequired)
        .Select(item => item.Group);
    internal bool HasFailures => Groups.Any(item => item.Outcome == SetupDriverOutcome.Failed);

    internal static SetupDriverResult Create(
        IEnumerable<(string Group, string Name, string State)> groups, bool batchRestart)
    {
        var results = groups.Select(item => new SetupDriverGroupResult(item.Group, item.Name, item.State,
            Classify(item.Group, item.State, batchRestart))).ToArray();
        return new SetupDriverResult(results, batchRestart);
    }

    // A batch exit code cannot identify which group requested the reboot.
    private static SetupDriverOutcome Classify(string group, string state, bool batchRestart)
    {
        if (DriverState.InstallationVerified(group, state)) return SetupDriverOutcome.Ready;
        if (state == "pending" || batchRestart && state == "partial") return SetupDriverOutcome.RestartRequired;
        return SetupDriverOutcome.Failed;
    }

    internal string FailureSummary()
    {
        string[] failed = Groups.Where(item => item.Outcome == SetupDriverOutcome.Failed)
            .Select(item => item.Name).ToArray();
        string[] pending = Groups.Where(item => item.Outcome == SetupDriverOutcome.RestartRequired)
            .Select(item => item.Name).ToArray();
        string summary = $"驱动未完成：{string.Join("、", failed)}。";
        if (pending.Length > 0) summary += $"待重启后复核：{string.Join("、", pending)}。";
        if (NeedsRestart && pending.Length == 0) summary += "请重启电脑后复核本批驱动。";
        return summary + "请重新检查，或稍后在组件页处理。";
    }
}
