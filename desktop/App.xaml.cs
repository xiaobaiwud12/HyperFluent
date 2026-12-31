using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace HyperFluent.Desktop;

public partial class App : Application
{
    private MainWindow? window;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);

    internal static void SetWindowIcon(Window target) =>
        target.AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "HyperFluent.ico"));

    public App()
    {
        Marshal.ThrowExceptionForHR(SetCurrentProcessExplicitAppUserModelID("HyperFluent.Desktop"));
        InitializeComponent();
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CommandLineToArgvW(string command, out int count);

    private static string[] Parse(string arguments)
    {
        nint argv = CommandLineToArgvW(arguments, out int count);
        if (argv == 0) throw new System.ComponentModel.Win32Exception();
        try
        {
            return Enumerable.Range(1, count - 1)
                .Select(index => Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, index * IntPtr.Size))!).ToArray();
        }
        finally
        {
            Marshal.FreeHGlobal(argv);
        }
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var command = Environment.GetCommandLineArgs()[1..];
        if (command is ["--msi-prepare-install"])
        {
            var preparePrimary = AppInstance.FindOrRegisterForKey("HyperFluent.Desktop");
            if (!preparePrimary.IsCurrent)
            {
                using var existing = Process.GetProcessById((int)preparePrimary.ProcessId);
                if (!string.Equals(existing.MainModule!.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                {
                    Exit();
                    return;
                }
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try
                {
                    await preparePrimary.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs()).AsTask(timeout.Token);
                    await existing.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                    Environment.ExitCode = 1603;
                }
            }
            Exit();
            return;
        }
        if (command is ["--msi-uninstall", "2" or "3" or "4" or "5"])
        {
            Environment.ExitCode = 1603;
            if (Environment.UserInteractive)
            {
                window = new MainWindow(uninstalling: true);
                Environment.ExitCode = await window.CompleteUninstall(command[1] == "2");
            }
            Exit();
            return;
        }
        var primary = AppInstance.FindOrRegisterForKey("HyperFluent.Desktop");
        if (!primary.IsCurrent)
        {
            // A second login command has no UI work. Avoid redirecting it as
            // a launch activation, where an empty argument list opens main.
            if (command is ["--background"])
            {
                Exit();
                return;
            }
            if (command is ["--send", ..] or ["--control-center"]) AllowSetForegroundWindow(primary.ProcessId);
            await primary.RedirectActivationToAsync(AppInstance.GetCurrent().GetActivatedEventArgs());
            Exit();
            return;
        }
        window = new MainWindow();
        var queue = window.DispatcherQueue;
        primary.Activated += (_, activation) =>
        {
            var arguments = Parse(((Windows.ApplicationModel.Activation.ILaunchActivatedEventArgs)activation.Data).Arguments);
            queue.TryEnqueue(() =>
            {
                if (arguments is ["--msi-uninstall", "2" or "3" or "4" or "5"] or ["--msi-prepare-install"]) window.ExitForMaintenance();
                else
                {
                    if (arguments.Length == 0) DiagnosticHistory.Record(DiagnosticStep.RedirectMain, DiagnosticResult.Started);
                    window.Reopen(arguments);
                }
            });
        };
        await window.Start(command);
    }
}
