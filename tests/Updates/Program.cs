using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using HyperFluent.Desktop;

static void Require(bool result, string title)
{
    if (!result) throw new InvalidDataException(title);
    Console.WriteLine($"PASS {title}");
}

static async Task Reject<T>(Func<Task> action, string title) where T : Exception
{
    try { await action(); }
    catch (T) { Console.WriteLine($"PASS {title}"); return; }
    throw new InvalidDataException(title);
}

if (args is ["--release", var metadata, var destination, var version])
{
    var release = JsonNode.Parse(await File.ReadAllTextAsync(metadata))!;
    if (release["draft"]!.GetValue<bool>()) throw new InvalidDataException("Draft is not a public release");
    if (release["prerelease"]!.GetValue<bool>())
    {
        Require(release["tag_name"]!.GetValue<string>().StartsWith($"v{version}-rc.", StringComparison.Ordinal), "candidate tag");
        await Reject<JsonException>(() => Task.FromResult(UpdateRelease.Parse(JsonSerializer.SerializeToElement(release), true)),
            "candidate tag not offered to stable clients");
        release["tag_name"] = $"v{version}";
        release["prerelease"] = false;
    }
    else Require(release["tag_name"]!.GetValue<string>() == $"v{version}", "stable tag");
    Directory.CreateDirectory(destination);
    using var client = new HttpClient();
    client.DefaultRequestHeaders.UserAgent.ParseAdd($"HyperFluent/{version}");
    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
    foreach (bool installed in new[] { true, false })
    {
        var update = UpdateRelease.Parse(JsonSerializer.SerializeToElement(release), installed);
        var asset = update.Asset ?? throw new InvalidDataException("Missing verifiable asset");
        if (File.Exists(Path.Combine(destination, asset.Name))) throw new IOException("Download directory must be empty");
        var path = await UpdateRelease.DownloadAsync(client, asset, destination, new ProgressLog(), timeout.Token);
        Require(File.Exists(path), $"released asset verified: {asset.Name} ({asset.Size})");
    }
    return;
}
if (args.Length != 0) throw new ArgumentException("Expected --release <metadata.json> <empty-dir> <version>");
var bytes = new byte[150000];
bytes[100] = 77;
string hash = "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
JsonElement Manifest(string tag = "v2.1.0", string? digest = null) => JsonSerializer.SerializeToElement(new
{
    tag_name = tag, body = "notes",
    assets = new[] { "msi", "zip" }.Select((suffix, index) => new
        { name = $"HyperFluent-2.1.0-win-x64.{suffix}", id = index + 10, size = bytes.Length, digest = digest ?? hash })
});
var newer = UpdateRelease.Parse(Manifest(), true);
Require(newer.IsNewerThan("2.0.9") && !newer.IsNewerThan("2.1.0") && !newer.IsNewerThan("2.1.1"), "upgrade only");
Require(newer.IsNewerThan("2.1.0-rc.2") && !newer.IsNewerThan("2.1.1-rc.1"), "local RC can upgrade to its stable release");
Require(newer.Notes == "notes" && newer.Asset?.Id == 10 && UpdateRelease.Parse(Manifest(), false).Asset?.Id == 11,
    "release notes and edition selection");
await Reject<JsonException>(() => Task.FromResult(UpdateRelease.Parse(Manifest("v2.1.0-rc.1"), false)), "no preview in stable updater");
foreach (var flags in new[] { new { draft = true, prerelease = false }, new { draft = false, prerelease = true } })
{
    var marked = JsonSerializer.SerializeToElement(new { tag_name = "v2.1.0", flags.draft, flags.prerelease });
    await Reject<JsonException>(() => Task.FromResult(UpdateRelease.Parse(marked, true)), "no draft or preview with numeric tag");
}
foreach (string tag in new[] { "v1.2", "v1.2.3.4", "v01.2.3", "2.1.0" })
    await Reject<JsonException>(() => Task.FromResult(UpdateRelease.Parse(Manifest(tag), false)), $"reject non-release tag {tag}");
foreach (string bad in new[] { "", hash[..^1], hash[..^1] + "z", "sha1:" + hash[7..] })
    Require(UpdateRelease.Parse(Manifest(digest: bad), true).Asset == null, "reject missing or malformed digest");
var download = newer.Asset!;
var directory = Directory.CreateTempSubdirectory("hf-update-");
try
{
    var handler = new Fixture(bytes);
    using var client = new HttpClient(handler);
    var progress = new ProgressLog();
    Task<string> Fetch(CancellationToken token = default) =>
        UpdateRelease.DownloadAsync(client, download, directory.FullName, progress, token);
    handler.Data = bytes[..^1];
    await Reject<InvalidDataException>(() => Fetch(), "truncated download");
    handler.Data = new byte[bytes.Length + 1];
    await Reject<InvalidDataException>(() => Fetch(), "oversized download");
    handler.Data = new byte[bytes.Length];
    await Reject<InvalidDataException>(() => Fetch(), "wrong digest");
    handler.Data = bytes;
    using var cancel = new CancellationTokenSource();
    progress.Cancel = cancel;
    await Reject<OperationCanceledException>(() => Fetch(cancel.Token), "cancel during stream");
    Require(!directory.EnumerateFiles().Any(), "failure and cancellation removed partial files");
    progress.Cancel = null;
    var path = await Fetch();
    Require(progress.Last == 100 && File.ReadAllBytes(path).SequenceEqual(bytes), "retry and verified download");
    int calls = handler.Calls;
    Require(await Fetch() == path && calls == handler.Calls, "verified cache reuse");
    File.WriteAllText(path, "preserve");
    await Reject<InvalidDataException>(() => Fetch(), "conflicting local file");
    Require(File.ReadAllText(path) == "preserve" && handler.Calls == calls, "never replace user data");
}
finally { directory.Delete(recursive: true); }

sealed class Fixture(byte[] data) : HttpMessageHandler
{
    public byte[] Data { get; set; } = data;
    public int Calls { get; private set; }
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri?.AbsoluteUri != UpdateRelease.ReleaseApi + "assets/10" ||
            request.Headers.Accept.Single().MediaType != "application/octet-stream") throw new InvalidOperationException("Asset request");
        Calls++;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Data) });
    }
}

sealed class ProgressLog : IProgress<(string Label, int? Percent)>
{
    public int? Last { get; private set; }
    public CancellationTokenSource? Cancel { get; set; }
    public void Report((string Label, int? Percent) step)
    {
        if (step.Percent == null) return;
        Last = step.Percent;
        Cancel?.Cancel();
    }
}
