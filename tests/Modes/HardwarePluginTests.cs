using System.IO.Compression;
using System.Text.Json;
using HyperFluent.Desktop;
using HyperFluent.Hardware;

namespace HyperFluent.ModesTests;

internal static partial class Program
{
    private static void HardwarePluginTests()
    {
        Run("plugin type and constructor failures are isolated", () =>
        {
            var record = new HardwarePluginRecord
            {
                Manifest = new HardwarePluginManifest
                {
                    Id = "test-assembly",
                    Name = "test-assembly",
                    Version = "1.0.0",
                    EntryAssembly = "test.dll"
                },
                Directory = ".",
                Bundled = false,
                Enabled = true
            };
            var plugins = HardwarePluginCatalog.LoadPlugins(record, typeof(Program).Assembly);
            Require(plugins.OfType<GoodTestHardwarePlugin>().Count() == 1, "working plugin type was not loaded");
            Require(record.Error != null && record.Error.Contains(nameof(ThrowingTestHardwarePlugin)) &&
                record.Error.Contains("构造失败") && record.Error.Contains(nameof(ParameterizedTestHardwarePlugin)),
                "per-type failures were not recorded");
        });
        Run("plugin catalog isolates records, preserves user precedence and honors toggles", () =>
        {
            string root = CreatePluginTestRoot();
            try
            {
                string bundled = Path.Combine(root, "bundled");
                string user = Path.Combine(root, "user");
                WritePluginManifest(Path.Combine(bundled, "Shared"), "bundled-id", "Broken.dll");
                File.WriteAllText(Path.Combine(bundled, "Shared", "Broken.dll"), "not an assembly");
                WritePluginManifest(Path.Combine(user, "Shared"), "shadow-id", "Shadow.dll");
                WritePluginManifest(Path.Combine(user, "Local"), "local-id", "../Outside.dll");
                var enabled = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
                {
                    ["bundled-id"] = true,
                    ["shadow-id"] = true
                };
                HardwarePluginCatalog Catalog() => new(bundled, user,
                    id => enabled.TryGetValue(id, out bool value) && value,
                    (id, value) => enabled[id] = value);
                var catalog = Catalog();
                var loaded = catalog.Load();
                Require(loaded.Length == 0, "invalid plugin reported as loaded");
                Require(catalog.Records.All(item => item.Manifest.Id != "bundled-id"), "duplicate plugin");
                var shadow = catalog.Records.Single(item => item.Manifest.Id == "shadow-id");
                Require(!shadow.Bundled && shadow.Error != null, "missing user entry was not isolated");
                var local = catalog.Records.Single(item => item.Manifest.Id == "local-id");
                Require(!local.Enabled && local.Error == null, "disabled plugin was inspected");
                catalog.SetEnabled(local, true);
                Require(enabled["local-id"], "toggle was not written through injected store");
                var reopened = Catalog();
                reopened.Load();
                Require(reopened.Records.Single(item => item.Manifest.Id == "local-id").Error != null,
                    "reopened catalog ignored enabled state or escaped entry path");
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        });
        Run("plugin import validates in staging and allows retry after failure", () =>
        {
            string root = CreatePluginTestRoot();
            try
            {
                string user = Path.Combine(root, "user");
                var catalog = new HardwarePluginCatalog(Path.Combine(root, "bundled"), user,
                    _ => false, (_, _) => { });
                string archive = Path.Combine(root, "Retry.zip");
                File.WriteAllText(archive, "broken zip");
                RequireThrows<InvalidDataException>(() => catalog.Import(archive), "broken archive accepted");
                Require(!Directory.Exists(Path.Combine(user, "Retry")), "failed import left target directory");
                RequireNoImportStaging(root);
                WriteZip(archive, ("plugin.json", PluginManifest("retry", "Retry.dll")), ("Retry.dll", "dll"));
                RequireThrows<BadImageFormatException>(() => catalog.Import(archive), "invalid DLL accepted");
                WriteZip(archive, ("plugin.json", PluginManifest("retry", "Retry.dll")), ("Retry.dll", ""));
                string target = catalog.Import(archive);
                Require(target == Path.Combine(user, "Retry"), "import target path mismatch");
                Require(File.Exists(Path.Combine(target, "plugin.json")) &&
                    File.Exists(Path.Combine(target, "Retry.dll")), "imported archive is incomplete");
                RequireNoImportStaging(root);
                string dll = Path.Combine(root, "Local.dll");
                File.Copy(typeof(Program).Assembly.Location, dll);
                string adjacentManifest = Path.Combine(root, "plugin.json");
                File.WriteAllText(adjacentManifest, "{");
                RequireThrows<JsonException>(() => catalog.Import(dll), "invalid adjacent manifest accepted");
                Require(!Directory.Exists(Path.Combine(user, "Local")), "failed DLL import left target directory");
                RequireNoImportStaging(root);
                File.Delete(adjacentManifest);
                string importedDll = catalog.Import(dll);
                Require(File.Exists(Path.Combine(importedDll, "plugin.json")), "generated DLL manifest is missing");
                RequireNoImportStaging(root);
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        });
        Run("plugin import rejects outside entries and preserves same-name targets", () =>
        {
            string root = CreatePluginTestRoot();
            try
            {
                string user = Path.Combine(root, "user");
                var catalog = new HardwarePluginCatalog(Path.Combine(root, "bundled"), user,
                    _ => false, (_, _) => { });
                string escape = Path.Combine(root, "Escape.zip");
                WriteZip(escape, ("plugin.json", PluginManifest("escape", "../Outside.dll")), ("Dummy.dll", "dll"));
                RequireThrows<InvalidDataException>(() => catalog.Import(escape), "outside entry accepted");
                Require(!Directory.Exists(Path.Combine(user, "Escape")), "outside entry left target directory");
                RequireNoImportStaging(root);
                string collision = Path.Combine(root, "Existing.zip");
                WriteZip(collision, ("plugin.json", PluginManifest("existing", "Existing.dll")), ("Existing.dll", ""));
                string existing = Path.Combine(user, "Existing");
                Directory.CreateDirectory(existing);
                File.WriteAllText(Path.Combine(existing, "keep.txt"), "keep");
                RequireThrows<IOException>(() => catalog.Import(collision), "existing directory was overwritten");
                Require(File.ReadAllText(Path.Combine(existing, "keep.txt")) == "keep", "existing plugin was changed");
                RequireNoImportStaging(root);
                Directory.Delete(existing, recursive: true);
                string imported = catalog.Import(collision);
                Require(Directory.Exists(imported), "retry after same-name collision failed");
                RequireNoImportStaging(root);
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        });
    }

    private static string CreatePluginTestRoot()
    {
        string path = Path.Combine(AppContext.BaseDirectory, $"HyperFluent.PluginTests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static string PluginManifest(string id, string entryAssembly) =>
        JsonSerializer.Serialize(new HardwarePluginManifest
        {
            Id = id,
            Name = id,
            Version = "1.0.0",
            EntryAssembly = entryAssembly,
            Description = "test"
        });

    private static void WritePluginManifest(string directory, string id, string entryAssembly)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "plugin.json"), PluginManifest(id, entryAssembly));
    }

    private static void WriteZip(string path, params (string Name, string Content)[] entries)
    {
        using var stream = File.Create(path);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = archive.CreateEntry(name);
            if (content.Length == 0)
            {
                using var output = entry.Open();
                using var input = File.OpenRead(typeof(Program).Assembly.Location);
                input.CopyTo(output);
                continue;
            }
            using var writer = new StreamWriter(entry.Open());
            writer.Write(content);
        }
    }

    private static void RequireNoImportStaging(string root)
    {
        Require(!Directory.EnumerateFileSystemEntries(root).Any(path =>
            Path.GetFileName(path).StartsWith(".hyperfluent-plugin-", StringComparison.Ordinal)),
            "plugin import left a staging directory");
    }
}

public sealed class GoodTestHardwarePlugin : IHardwarePlugin
{
    public GoodTestHardwarePlugin()
    {
    }

    public string Name => "Good test plugin";
    public string Provider => "Tests";
    public Task<HardwareState?> ReadAsync() => Task.FromResult<HardwareState?>(null);
    public Task SetAsync(int value) => Task.CompletedTask;
}

public sealed class ThrowingTestHardwarePlugin : IHardwarePlugin
{
    public ThrowingTestHardwarePlugin()
    {
        throw new InvalidOperationException("构造失败");
    }

    public string Name => "Throwing test plugin";
    public string Provider => "Tests";
    public Task<HardwareState?> ReadAsync() => Task.FromResult<HardwareState?>(null);
    public Task SetAsync(int value) => Task.CompletedTask;
}

public sealed class ParameterizedTestHardwarePlugin : IHardwarePlugin
{
    public ParameterizedTestHardwarePlugin(string value)
    {
        Name = value;
    }

    public string Name { get; }
    public string Provider => "Tests";
    public Task<HardwareState?> ReadAsync() => Task.FromResult<HardwareState?>(null);
    public Task SetAsync(int value) => Task.CompletedTask;
}
