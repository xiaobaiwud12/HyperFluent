using System.IO.Compression;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using HyperFluent.Hardware;

namespace HyperFluent.Desktop;

internal sealed class HardwarePluginManifest
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("version")]
    public string Version { get; set; } = "";

    [JsonPropertyName("entryAssembly")]
    public string EntryAssembly { get; set; } = "";

    [JsonPropertyName("description")]
    public string Description { get; set; } = "";
}

internal sealed class HardwarePluginRecord
{
    public required HardwarePluginManifest Manifest { get; init; }
    public required string Directory { get; init; }
    public required bool Bundled { get; init; }
    public bool Enabled { get; set; }
    public IHardwarePlugin[] Plugins { get; set; } = [];
    public string? Error { get; set; }
}

internal sealed class HardwarePluginCatalog
{
    private const string Preferences = @"HKEY_CURRENT_USER\Software\HyperFluent";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly List<HardwarePluginRecord> records = [];
    private readonly string bundledDirectory;
    private readonly string userDirectory;
    private readonly Func<string, bool> isEnabled;
    private readonly Action<string, bool> saveEnabled;

    internal static string UserDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HyperFluent", "Plugins");

    internal IReadOnlyList<HardwarePluginRecord> Records => records;

    internal HardwarePluginCatalog()
        : this(
            Path.Combine(AppContext.BaseDirectory, "Plugins"),
            UserDirectory,
            id => Registry.GetValue(Preferences, $"HardwarePlugin.{id}", null) is not 0,
            (id, enabled) => Registry.SetValue(Preferences, $"HardwarePlugin.{id}", enabled ? 1 : 0, RegistryValueKind.DWord))
    {
    }

    internal HardwarePluginCatalog(string bundledDirectory, string userDirectory,
        Func<string, bool> isEnabled, Action<string, bool> saveEnabled)
    {
        this.bundledDirectory = bundledDirectory;
        this.userDirectory = userDirectory;
        this.isEnabled = isEnabled;
        this.saveEnabled = saveEnabled;
    }

    internal IHardwarePlugin[] Load()
    {
        records.Clear();
        var candidates = new Dictionary<string, (string Directory, bool Bundled)>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in new[] { bundledDirectory, userDirectory })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var directory in Directory.EnumerateDirectories(root))
            {
                var manifestPath = Path.Combine(directory, "plugin.json");
                if (File.Exists(manifestPath))
                    candidates[Path.GetFileName(directory)] = (directory, string.Equals(root, bundledDirectory, StringComparison.OrdinalIgnoreCase));
            }
        }

        var loaded = new List<IHardwarePlugin>();
        foreach (var candidate in candidates.Values.OrderBy(item => item.Directory, StringComparer.OrdinalIgnoreCase))
        {
            HardwarePluginRecord record;
            try
            {
                record = ReadRecord(candidate.Directory, candidate.Bundled);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                or InvalidDataException)
            {
                record = new HardwarePluginRecord
                {
                    Manifest = new HardwarePluginManifest
                    {
                        Id = Path.GetFileName(candidate.Directory),
                        Name = Path.GetFileName(candidate.Directory),
                        Version = "未知",
                        Description = "无法读取插件清单"
                    },
                    Directory = candidate.Directory,
                    Bundled = candidate.Bundled,
                    Enabled = false,
                    Error = error.Message
                };
            }
            records.Add(record);
            if (!record.Enabled) continue;
            try
            {
                record.Plugins = LoadAssembly(record);
                loaded.AddRange(record.Plugins);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                or BadImageFormatException or FileLoadException or FileNotFoundException or InvalidOperationException
                or InvalidDataException or ArgumentException or NotSupportedException or TypeLoadException)
            {
                record.Error = error.Message;
            }
        }
        return loaded.ToArray();
    }

    internal void SetEnabled(HardwarePluginRecord record, bool enabled)
    {
        record.Enabled = enabled;
        saveEnabled(record.Manifest.Id, enabled);
    }

    internal string Import(string source)
    {
        var extension = Path.GetExtension(source);
        if (!string.Equals(extension, ".zip", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(extension, ".dll", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请选择插件 ZIP 或 DLL 文件。");
        var name = Path.GetFileNameWithoutExtension(source);
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("插件名称无效。");
        var userRoot = Path.GetFullPath(userDirectory);
        Directory.CreateDirectory(userRoot);
        var target = Path.GetFullPath(Path.Combine(userRoot, name));
        var rootPrefix = userRoot + Path.DirectorySeparatorChar;
        if (!target.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("插件目录越界。");
        if (Directory.Exists(target) || File.Exists(target))
            throw new IOException($"插件目录已存在：{name}");
        var staging = Path.Combine(Path.GetDirectoryName(userRoot)!, $".hyperfluent-plugin-{Guid.NewGuid():N}.tmp");
        Directory.CreateDirectory(staging);
        try
        {
            if (string.Equals(extension, ".zip", StringComparison.OrdinalIgnoreCase))
                ExtractZip(source, staging);
            else
            {
                File.Copy(source, Path.Combine(staging, Path.GetFileName(source)));
                var adjacentManifest = Path.Combine(Path.GetDirectoryName(source)!, "plugin.json");
                if (File.Exists(adjacentManifest)) File.Copy(adjacentManifest, Path.Combine(staging, "plugin.json"));
                else
                {
                    var manifest = new HardwarePluginManifest
                    {
                        Id = name,
                        Name = name,
                        Version = "local",
                        EntryAssembly = Path.GetFileName(source),
                        Description = "从本地 DLL 导入的硬件插件"
                    };
                    File.WriteAllText(Path.Combine(staging, "plugin.json"), JsonSerializer.Serialize(manifest, JsonOptions));
                }
            }
            var entry = ReadManifest(staging).EntryAssembly;
            AssemblyName.GetAssemblyName(ResolveEntryAssembly(staging, entry));
            Directory.Move(staging, target);
        }
        finally
        {
            if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true);
        }
        return target;
    }

    private static void ExtractZip(string source, string target)
    {
        var root = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(source);
        foreach (var entry in archive.Entries)
        {
            var destination = Path.GetFullPath(Path.Combine(target, entry.FullName));
            if (!destination.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("插件压缩包包含越界路径。");
            if (string.IsNullOrEmpty(entry.Name))
            {
                Directory.CreateDirectory(destination);
                continue;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination);
        }
    }

    private HardwarePluginRecord ReadRecord(string directory, bool bundled)
    {
        var manifest = ReadManifest(directory);
        var enabled = isEnabled(manifest.Id);
        return new HardwarePluginRecord { Manifest = manifest, Directory = directory, Bundled = bundled, Enabled = enabled };
    }

    private static HardwarePluginManifest ReadManifest(string directory)
    {
        var manifest = JsonSerializer.Deserialize<HardwarePluginManifest>(
            File.ReadAllText(Path.Combine(directory, "plugin.json")), JsonOptions)
            ?? throw new InvalidDataException("插件清单为空。");
        if (string.IsNullOrWhiteSpace(manifest.Id) || string.IsNullOrWhiteSpace(manifest.EntryAssembly))
            throw new InvalidDataException("插件清单缺少 id 或 entryAssembly。");
        return manifest;
    }

    private static string ResolveEntryAssembly(string directory, string entryAssembly)
    {
        var root = Path.GetFullPath(directory) + Path.DirectorySeparatorChar;
        var assemblyPath = Path.GetFullPath(Path.Combine(directory, entryAssembly));
        if (!assemblyPath.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("插件入口程序集位于插件目录之外。");
        return assemblyPath;
    }

    private static IHardwarePlugin[] LoadAssembly(HardwarePluginRecord record)
    {
        var assemblyPath = ResolveEntryAssembly(record.Directory, record.Manifest.EntryAssembly);
        if (!File.Exists(assemblyPath))
            throw new FileNotFoundException("插件入口程序集不存在。", assemblyPath);
        var assembly = new PluginLoadContext(assemblyPath).LoadFromAssemblyPath(assemblyPath);
        return LoadPlugins(record, assembly);
    }

    internal static IHardwarePlugin[] LoadPlugins(HardwarePluginRecord record, Assembly assembly)
    {
        var errors = new List<string>();
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException error)
        {
            types = error.Types.OfType<Type>().ToArray();
            errors.AddRange(error.LoaderExceptions.OfType<Exception>().Select(Describe));
        }
        var plugins = new List<IHardwarePlugin>();
        foreach (var type in types)
        {
            try
            {
                if (type.IsAbstract || type.ContainsGenericParameters ||
                    !typeof(IHardwarePlugin).IsAssignableFrom(type))
                    continue;
                if (Activator.CreateInstance(type) is not IHardwarePlugin plugin)
                {
                    errors.Add($"无法创建插件类型 {type.FullName}。");
                    continue;
                }
                plugins.Add(plugin);
            }
            catch (Exception error) when (error is TargetInvocationException or TypeInitializationException
                or MemberAccessException or TypeLoadException or BadImageFormatException or IOException)
            {
                errors.Add($"插件类型 {type.FullName} 加载失败：{Describe(error)}");
            }
        }
        if (plugins.Count == 0 && errors.Count == 0)
            errors.Add("插件没有导出 IHardwarePlugin 实现。");
        if (errors.Count > 0)
            record.Error = string.Join("；", errors.Distinct(StringComparer.Ordinal));
        return plugins.ToArray();
    }

    private static string Describe(Exception error)
    {
        while ((error is TargetInvocationException or TypeInitializationException) && error.InnerException != null)
            error = error.InnerException;
        return error.Message;
    }

    private sealed class PluginLoadContext : AssemblyLoadContext
    {
        private readonly AssemblyDependencyResolver resolver;

        internal PluginLoadContext(string entryAssembly) : base(isCollectible: false)
        {
            resolver = new AssemblyDependencyResolver(entryAssembly);
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name == typeof(IHardwarePlugin).Assembly.GetName().Name)
                return typeof(IHardwarePlugin).Assembly;
            if (resolver.ResolveAssemblyToPath(assemblyName) is { } path)
                return LoadFromAssemblyPath(path);
            return null;
        }
    }
}
