namespace HyperFluent.Desktop;

internal sealed record CameraSource(string CameraId, string? DeviceName, string? Facing, int CameraType = 0)
{
    private static string Suffix(string id) => id.EndsWith("_front", StringComparison.OrdinalIgnoreCase) ? "front" :
        id.EndsWith("_back", StringComparison.OrdinalIgnoreCase) ? "back" : "";
    internal string Device => Suffix(CameraId) is { Length: > 0 } side ? CameraId[..^(side.Length + 1)] : CameraId;
    internal string Side => Suffix(CameraId) is { Length: > 0 } side ? side : Facing?.ToLowerInvariant() switch
    {
        "front" => "front", "back" => "back", _ => ""
    };
    internal bool MatchesError(int code, string? name, IEnumerable<CameraSource> sources)
    {
        // ExceptionPayload has no camera id. An ambiguous device name cannot end a selection.
        if (string.IsNullOrWhiteSpace(name)) return code is 1 or 2 or 3 or 15;
        bool SameName(CameraSource source) =>
            string.Equals(source.DeviceName?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase);
        return SameName(this) && !sources.Any(other => other.Device != Device && SameName(other));
    }

    internal string Label => (string.IsNullOrWhiteSpace(DeviceName) ? "摄像头" : DeviceName) +
        (Side switch { "front" => " · 前置", "back" => " · 后置", _ => "" });
}
