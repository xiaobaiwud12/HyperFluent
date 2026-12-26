using System.Text.Json;

namespace HyperFluent.Desktop;

internal sealed record RuntimeProfile(string Version, string Tier, string Id, string Service, string Download, bool ModernTm2431,
    string[] ModelCodes, string ManagerSha256)
{
    internal static readonly RuntimeProfile[] All = ReadCatalog();
    internal static RuntimeProfile Primary => All.Single(profile => profile.Tier == "primary");
    internal static RuntimeProfile For(string version) => All.Single(profile => profile.Version == version);
    internal bool SupportsModel(string? model) => model != null && ModelCodes.Contains(model, StringComparer.OrdinalIgnoreCase);

    private static RuntimeProfile[] ReadCatalog()
    {
        using var resource = typeof(RuntimeProfile).Assembly.GetManifestResourceStream("HyperFluent.runtimes.json")!;
        return JsonSerializer.Deserialize<RuntimeProfile[]>(resource, JsonSerializerOptions.Web)!;
    }
}
