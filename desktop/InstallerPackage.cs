using System.IO.Compression;
using System.Net;
using System.Text.Json;

namespace HyperFluent.Desktop;

internal sealed class InstallerPackage : IDisposable
{
    private static readonly HttpClient Client = new(new HttpClientHandler { AllowAutoRedirect = false });
    internal static string CachePath => InstallerCache.Location(ManagerRuntime.Version);

    internal static string? OwnedCachePath()
    {
        string version = ManagerRuntime.Version;
        string path = InstallerCache.Location(version);
        if (!File.Exists(path)) return null;
        if (InstallerCache.OwnedDownload(version) == null)
            throw new InvalidDataException("缓存与下载记录不匹配。");
        return path;
    }

    internal string FilePath { get; }
    internal string SourcePath { get; }
    internal string Publisher { get; }
    internal string Version { get; }
    private readonly string[] models;
    internal bool SupportsModel(string model) => models.Contains(model, StringComparer.OrdinalIgnoreCase);
    private readonly DirectoryInfo? temporary;

    private InstallerPackage(string path, JsonElement report, DirectoryInfo? directory, string? archive = null)
    {
        FilePath = path;
        SourcePath = archive ?? path;
        Publisher = report.GetProperty("publisher").GetString()!;
        Version = report.GetProperty("runtime").GetString()!;
        models = report.GetProperty("models").EnumerateArray().Select(item => item.GetString()!).ToArray();
        temporary = directory;
    }

    public void Dispose()
    {
        if (temporary == null) return;
        File.Delete(FilePath);
        temporary.Delete();
    }

    internal static async Task<InstallerPackage> OpenAsync(string? source, IProgress<(string Label, int? Percent)> progress,
        CancellationToken token, bool cacheDownload = true)
    {
        var runtime = RuntimeProfile.For(ManagerRuntime.Version);
        async Task<JsonElement> Inspect(string path)
        {
            token.ThrowIfCancellationRequested();
            progress.Report(("正在验证小米签名、版本和组件清单", null));
            var report = await ManagerRuntime.InspectAsync(path, token);
            string version = report.GetProperty("runtime").GetString()!;
            if (report.GetProperty("adapter").ValueKind == JsonValueKind.Null)
                throw new InvalidDataException($"已识别小米电脑管家 {version}，但尚未适配。请选择 {ManagerRuntime.Version}。未安装任何组件。");
            if (runtime.Version != ManagerRuntime.Version)
                throw new InvalidOperationException("运行时版本已变化，请重新选择安装包。");
            if (version != runtime.Version)
                throw new InvalidDataException($"此安装包为 {version}，与当前选择的 {runtime.Version} 不符。未安装任何组件。");
            return report;
        }

        if (source != null && Path.GetExtension(source).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return new InstallerPackage(source, await Inspect(source), null);
        if (source != null && !Path.GetExtension(source).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择小米电脑管家 EXE 或 ZIP 安装包。");
        if (source == null && cacheDownload && File.Exists(CachePath))
            throw new IOException($"下载目录中已有同名安装包，请先选择该文件，或移走后再下载。\n{CachePath}");

        token.ThrowIfCancellationRequested();
        var directory = Directory.CreateTempSubdirectory("HyperFluent-Installer-");
        string path = Path.Combine(directory.FullName, "XiaomiPCManager.exe");
        bool keepTemporary = false;
        try
        {
            bool direct = source == null && runtime.Download.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
            using (var archive = source == null
                ? new FileStream(direct ? path : Path.Combine(directory.FullName, "download.zip"), FileMode.CreateNew, FileAccess.ReadWrite,
                    FileShare.None, 81920, direct ? FileOptions.Asynchronous : FileOptions.DeleteOnClose | FileOptions.Asynchronous)
                : File.OpenRead(source))
            {
                if (source == null)
                {
                    progress.Report(("正在连接小米官方下载服务器", null));
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromMinutes(15));
                    try
                    {
                        using var response = await Client.GetAsync(runtime.Download, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                        if (response.StatusCode != HttpStatusCode.OK)
                            throw new IOException($"小米官方下载返回 HTTP {(int)response.StatusCode}，可改用本地安装包。");
                        using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
                        await PackageTransfer.CopyPackage(input, archive, response.Content.Headers.ContentLength, "正在下载小米电脑管家", progress, timeout.Token);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        throw new TimeoutException("下载小米电脑管家超时，请检查网络或选择本地安装包。");
                    }
                }
                if (!direct)
                {
                    archive.Position = 0;
                    using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
                    var candidates = zip.Entries.Where(entry => entry.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                    if (candidates.Length != 1)
                        throw new InvalidDataException("ZIP 中应只有一个 EXE 安装包。请解压后选择需要的原始 EXE。");
                    using var installer = candidates[0].Open();
                    await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
                    await PackageTransfer.CopyPackage(installer, output, candidates[0].Length, "正在提取安装包", progress, token);
                }
            }
            var report = await Inspect(path);
            token.ThrowIfCancellationRequested();
            if (source == null && cacheDownload)
            {
                InstallerCache.StoreDownload(path, runtime.Version);
                return new InstallerPackage(InstallerCache.Location(runtime.Version), report, null);
            }
            var package = new InstallerPackage(path, report, directory, source);
            keepTemporary = true;
            return package;
        }
        finally
        {
            if (!keepTemporary)
            {
                File.Delete(path);
                directory.Delete();
            }
        }
    }
}
