using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace HyperFluent.Desktop;

internal sealed record RuntimeFile(RuntimeProfile Profile, string Root, bool Official)
{
    internal const string Missing = "missing";
    internal string FilePath => Path.Combine(Root, "XiaomiPCManager.dll");
    internal string Source => Official ? "原版管家" : "独立部署";
    internal string Preference => "ManagerFingerprint-" + Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes($"{Official}\n{Profile.Version}\n{Path.GetFullPath(FilePath).ToUpperInvariant()}")));
    internal string? Saved => Registry.GetValue(@"HKEY_CURRENT_USER\" + DiagnosticHistory.PreferencesPath, Preference, null) as string;

    internal bool Changed(string digest) => digest != Missing && digest != Profile.ManagerSha256;

    private FileStream Open()
    {
        if ((File.GetAttributes(FilePath) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("文件已重定向，请先核对实际安装目录。");
        return File.OpenRead(FilePath);
    }

    internal string ReadDigest()
    {
        try
        {
            using var stream = Open();
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (FileNotFoundException) { return Missing; }
    }

    internal sealed class ConfirmationRequired(RuntimeFile target, string digest, string error)
        : InvalidOperationException(error)
    {
        internal RuntimeFile Target { get; } = target;
        internal string Digest { get; } = digest;
    }

    internal string RequireApproval(string error, string? saved)
    {
        string digest = ReadDigest();
        if (!Changed(digest)) throw new InvalidOperationException(error);
        if (Parse(saved) is { Allowed: true } previous && previous.Digest == digest) return digest;
        throw new ConfirmationRequired(this, digest, error);
    }

    internal void Approve(string digest, Action<string> save)
    {
        using var stream = Open();
        if (!Changed(digest) || Convert.ToHexString(SHA256.HashData(stream)) != digest)
            throw new IOException("文件在确认期间发生变化，请重新检查。");
        save($"{digest}|{DateTimeOffset.UtcNow:O}|allow");
    }

    // 0.6.5 recorded only a digest and a timestamp, without permission to run.
    internal static (string Digest, DateTimeOffset Time, bool Allowed)? Parse(string? value) =>
        value?.Split('|') is [var hash, var time, .. var flags] && flags is [] or ["allow"]
            && hash.Length == 64 && hash.All(char.IsAsciiHexDigit)
            && DateTimeOffset.TryParseExact(time, "O", null, System.Globalization.DateTimeStyles.None, out var date)
            ? (hash, date, flags.Length == 1) : null;
}
