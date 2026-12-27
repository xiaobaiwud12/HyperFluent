namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private static readonly HttpClient UpdateClient = new()
    {
        Timeout = TimeSpan.FromSeconds(12),
        DefaultRequestHeaders = { UserAgent = { new("HyperFluent", UpdateRelease.CurrentVersion) } }
    };
}
