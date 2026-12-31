using System.Text.Json;

namespace HyperFluent.Desktop;

internal readonly record struct DeviceOperation(string Label, string Command, Task Deadline, int? CastMode)
{
    private readonly TaskCompletionSource? padCallback = Command.StartsWith("padshare.", StringComparison.Ordinal)
        ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;

    internal void CompletePadCallback() => padCallback?.TrySetResult();

    // A terminal callback can precede the RPC reply. Keep observing the original request
    // without holding the window's Execute scope or applying a late error to the next action.
    internal async Task WaitForPadReply(Task reply, Action<Exception> reportLateError)
    {
        if (await Task.WhenAny(reply, padCallback!.Task) == reply)
        {
            await reply;
            return;
        }
        _ = ObserveLateReply();

        async Task ObserveLateReply()
        {
            try { await reply; }
            catch (Exception error) { reportLateError(error); }
        }
    }
}

internal sealed class CollaborationState
{
    internal readonly Dictionary<string, string> Screens = new(StringComparer.OrdinalIgnoreCase);
    internal readonly HashSet<string> SharedMouse = new(StringComparer.OrdinalIgnoreCase);
    internal readonly Dictionary<string, DeviceOperation> Pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, HashSet<string>> padAliases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, object> castReads = new(StringComparer.OrdinalIgnoreCase);

    internal bool Busy => Screens.Count != 0 || SharedMouse.Count != 0 || Pending.Count != 0;

    internal void Clear()
    {
        Screens.Clear();
        SharedMouse.Clear();
        Pending.Clear();
        padAliases.Clear();
        castReads.Clear();
    }

    // Keep the command's key stable when the device list changes before the exit callback.
    internal string Key(DeviceEntry device)
    {
        if (device.Find("deviceType") is not (null or "2") || padAliases.ContainsKey(device.Id)) return device.Id;
        return padAliases.FirstOrDefault(pair => pair.Value.Overlaps(device.Aliases)).Key ?? device.Id;
    }

    internal void Remember(string key, IEnumerable<string> ids)
    {
        if (!padAliases.TryGetValue(key, out var aliases))
            padAliases[key] = aliases = new(StringComparer.OrdinalIgnoreCase);
        aliases.UnionWith(ids);
    }

    internal void InvalidateCast(string key) => castReads.Remove(key);

    internal object? BeginCastRead(string key)
    {
        if (Pending.ContainsKey(key)) return null;
        var read = new object();
        return castReads.TryAdd(key, read) ? read : null;
    }

    internal bool ReadingCast(string key, object read) => castReads.GetValueOrDefault(key) == read;

    internal void EndCastRead(string key, object read)
    {
        if (ReadingCast(key, read)) castReads.Remove(key);
    }

    internal static bool TryParsePadMode(JsonElement result, out int mode)
    {
        mode = -1;
        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("mode", out var value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out int parsed) ||
            parsed is < 0 or > 2) return false;
        mode = parsed;
        return true;
    }

    internal bool ApplyCastMode(string key, int mode, object read)
    {
        if (Pending.ContainsKey(key) || Screens.GetValueOrDefault(key) == "妙享桌面" ||
            !ReadingCast(key, read)) return false;
        string? previous = Screens.GetValueOrDefault(key);
        switch (mode)
        {
            case 0: Screens[key] = "屏幕镜像"; break;
            case 1: Screens[key] = "屏幕扩展"; break;
            case 2: Screens.Remove(key); break;
            default: return false;
        }
        InvalidateCast(key);
        ForgetIdlePad(key);
        return previous != Screens.GetValueOrDefault(key);
    }

    internal bool Finish(string key, Task deadline)
    {
        var pending = Pending.GetValueOrDefault(key);
        if (pending.Deadline != deadline) return false;
        Pending.Remove(key);
        if (pending.Command.StartsWith("padshare.coop.", StringComparison.Ordinal)) InvalidateCast(key);
        ForgetIdlePad(key);
        return true;
    }

    private void ForgetIdlePad(string key)
    {
        if (!Screens.ContainsKey(key) && !SharedMouse.Contains(key) && !Pending.ContainsKey(key))
            padAliases.Remove(key);
    }

    internal sealed record PadUpdate(string Key, string Event, string? Reason = null, int? Mode = null)
    {
        internal bool Mouse => Event.StartsWith("share.", StringComparison.Ordinal);
        internal bool FileError => Reason is "14" or "17" or "18" || Mouse && Reason == "6";
    }

    internal const string PadPrefix = "smartshare.padshare.event.";

    internal PadUpdate? ApplyPadEvent(string method, JsonElement data, IEnumerable<DeviceEntry> devices)
    {
        if (method == PadPrefix + "*" && data.TryGetProperty("method", out var nested))
        {
            if (nested.ValueKind != JsonValueKind.String) return null;
            method = nested.GetString()!;
        }
        if (!method.StartsWith(PadPrefix, StringComparison.Ordinal)) return null;
        var source = new DeviceEntry(data);
        string? id = source.Find("deviceId", "devId", "idhash", "idHash");
        if (id == null) return null;
        var device = devices.FirstOrDefault(item => item.Aliases.Contains(id, StringComparer.OrdinalIgnoreCase));
        if (device?.Find("deviceType") is string type && type != "2") return null;
        // Only the catalog can relate two different device identifiers.
        string key = device != null ? Key(device) :
            padAliases.FirstOrDefault(pair => pair.Value.Contains(id)).Key ?? id;
        Pending.TryGetValue(key, out var pending);
        if (pending.Command != null && !pending.Command.StartsWith("padshare.", StringComparison.Ordinal)) return null;
        string? screen = Screens.GetValueOrDefault(key);
        if (screen == "妙享桌面") return null;
        string? project = source.Find("projectStatus");
        string? reason = source.Find("exception");
        string name = method[PadPrefix.Length..];
        bool raw = name == "*";
        if (raw)
        {
            if (data.TryGetProperty("exception", out _))
            {
                if (reason == null) return null;
                // The raw wildcard omits the domain. Error 6 means drag failure for mouse sharing.
                if (project is "0" or "1")
                    name = "coop.exceptionToast";
                else if (reason == "6" && SharedMouse.Contains(key))
                    name = "share.exceptionToast";
                else if (pending.Command is "padshare.coop.dropToPad" or "padshare.coop.castExit")
                    name = "coop.exceptionToast";
                else if (pending.Command is "padshare.share.start" or "padshare.share.exit")
                    name = "share.exceptionToast";
                else if ((screen != null) != SharedMouse.Contains(key))
                    name = screen != null ? "coop.exceptionToast" : "share.exceptionToast";
                else return null;
            }
            else if (data.TryGetProperty("position", out _) &&
                pending.Command == "padshare.coop.dropToPad" && pending.CastMode is 0 or 1)
                name = pending.CastMode == 0 ? "coop.cloneModeOn" : "coop.extendModeOn";
        }

        int? mode = pending.CastMode ?? (screen switch { "屏幕镜像" => 0, "屏幕扩展" => 1, _ => (int?)null });
        bool startingCast = pending.Command == "padshare.coop.dropToPad";
        if (raw || name is "coop.exceptionToast" or "coop.castExit" || startingCast && name == "coop.dropModeChanged")
        {
            if (project is "0" or "1" && mode.HasValue && project != mode.Value.ToString()) return null;
        }
        if (startingCast && (mode == 1 && name == "coop.cloneModeOn" || mode == 0 && name == "coop.extendModeOn")) return null;
        var update = new PadUpdate(key, name, reason, mode);
        switch (name)
        {
            case "share.startShareMode":
                if (Pending.ContainsKey(key) || SharedMouse.Contains(key)) return null;
                break;
            case "coop.startDrop":
                if (Pending.ContainsKey(key) || screen != null || project is not ("0" or "1")) return null;
                update = update with { Mode = project == "0" ? 0 : 1 };
                break;
            case "share.shareModeOn": SharedMouse.Add(key); break;
            case "share.shareModeExit": SharedMouse.Remove(key); break;
            case "coop.cloneModeOn": Screens[key] = "屏幕镜像"; break;
            case "coop.extendModeOn": Screens[key] = "屏幕扩展"; break;
            case "coop.dropModeChanged":
                switch (project)
                {
                    case "0": Screens[key] = "屏幕镜像"; break;
                    case "1": Screens[key] = "屏幕扩展"; break;
                    case "2": Screens.Remove(key); break;
                    default: return null;
                }
                break;
            case "coop.castExit": Screens.Remove(key); break;
            case "share.exceptionToast":
                if (update.FileError) return update;
                if (raw || reason is "2" or "11") SharedMouse.Remove(key);
                break;
            case "coop.exceptionToast":
                if (update.FileError) return update;
                if (raw || project is "0" or "1" || reason is "6" or "11" || startingCast)
                    Screens.Remove(key);
                break;
            default: return null;
        }
        if (name.StartsWith("coop.", StringComparison.Ordinal)) InvalidateCast(key);
        Remember(key, device?.Aliases ?? [id]);
        if (name is "share.startShareMode" or "coop.startDrop") return update;
        bool complete = pending.Command switch
        {
            "padshare.coop.dropToPad" => !update.Mouse,
            "padshare.coop.castExit" => !update.Mouse && (!Screens.ContainsKey(key) || name == "coop.exceptionToast"),
            "padshare.share.start" => update.Mouse,
            "padshare.share.exit" => update.Mouse && name != "share.shareModeOn",
            _ => false
        };
        if (complete)
        {
            Pending.Remove(key);
            pending.CompletePadCallback();
        }
        ForgetIdlePad(key);
        return update;
    }
}
