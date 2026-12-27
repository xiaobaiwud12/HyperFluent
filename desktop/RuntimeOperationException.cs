namespace HyperFluent.Desktop;

internal sealed class RuntimeOperationException(string[] arguments, int code, string? detail)
    : InvalidOperationException($"{Label(arguments)}未完成（退出码 {code}）。{detail}")
{
    internal int ExitCode => code;
    internal string Stage { get; } = Label(arguments);

    private static string Label(string[] arguments) => DiagnosticHistory.Stage(arguments);
}
