using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace HyperFluent.Desktop;

internal sealed record UpdateAsset(string Name, long Id, long Size, string Digest);

internal sealed record UpdateRelease(Version Version, string Notes, UpdateAsset? Asset)
{
    internal const string ReleaseApi = "https://api.github.com/repos/xiaobaiwud12/HyperFluent/releases/";

    internal static string CurrentVersion { get; } = typeof(UpdateRelease).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    internal bool IsNewerThan(string current)
    {
        var parts = current.Split("-rc.");
        var installed = Version.Parse(parts[0]);
        return Version > installed || (Version == installed && parts.Length == 2);
    }

    internal static UpdateRelease Parse(JsonElement root, bool installed)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            root.TryGetProperty("draft", out var draft) && draft.ValueKind != JsonValueKind.False ||
            root.TryGetProperty("prerelease", out var preview) && preview.ValueKind != JsonValueKind.False ||
            !root.TryGetProperty("tag_name", out var name) ||
            name.ValueKind != JsonValueKind.String || name.GetString() is not { } tag ||
            !tag.StartsWith('v') || !Version.TryParse(tag[1..], out var latest) || latest.Build < 0 ||
            latest.Revision >= 0 || tag != $"v{latest}")
            throw new JsonException("无法识别正式版版本号。");

        string format = installed ? "msi" : "zip";
        string file = $"HyperFluent-{latest}-win-x64.{format}";
        string notes = root.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.String
            ? body.GetString()! : "";
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object || !asset.TryGetProperty("name", out var filename) ||
                    filename.ValueKind != JsonValueKind.String || !filename.ValueEquals(file) ||
                    !asset.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.Number ||
                    !id.TryGetInt64(out long assetId) || assetId <= 0 || !asset.TryGetProperty("size", out var size) ||
                    size.ValueKind != JsonValueKind.Number || !size.TryGetInt64(out long bytes) || bytes <= 0 ||
                    !asset.TryGetProperty("digest", out var digest) || digest.ValueKind != JsonValueKind.String ||
                    digest.GetString() is not { Length: 71 } hash || !hash.StartsWith("sha256:", StringComparison.Ordinal) ||
                    hash.AsSpan(7).ContainsAnyExcept("0123456789ABCDEFabcdef")) continue;
                return new(latest, notes, new(file, assetId, bytes, hash[7..]));
            }
        }
        return new(latest, notes, null);
    }

    private static async Task VerifyUpdateAsync(string path, UpdateAsset asset, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, true);
        if (file.Length != asset.Size || !Convert.ToHexString(await SHA256.HashDataAsync(file, token))
            .Equals(asset.Digest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(Path.GetFileName(path) == asset.Name
                ? $"已有文件校验失败，请移走同名文件后重试：{path}" : "下载文件校验失败，请重新下载。");
    }

    internal static async Task<string> DownloadAsync(HttpClient client, UpdateAsset asset, string folder,
        IProgress<(string Label, int? Percent)> progress, CancellationToken token)
    {
        string path = Path.Combine(folder, asset.Name);
        if (File.Exists(path))
        {
            progress.Report(("正在校验下载目录中的同名文件…", null));
            await VerifyUpdateAsync(path, asset, token);
            return path;
        }
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleaseApi + "assets/" + asset.Id);
        request.Headers.Accept.ParseAdd("application/octet-stream");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var input = await response.Content.ReadAsStreamAsync(token);
        string partial = path + $".{Guid.NewGuid():N}.partial";
        try
        {
            await using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
                await PackageTransfer.CopyPackage(input, output, asset.Size, "正在下载更新", progress, token);
            progress.Report(("正在校验下载文件…", null));
            await VerifyUpdateAsync(partial, asset, token);
            token.ThrowIfCancellationRequested();
            File.Move(partial, path);
            return path;
        }
        finally { File.Delete(partial); }
    }
}
