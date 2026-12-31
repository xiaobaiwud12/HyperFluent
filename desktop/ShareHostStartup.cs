using System.Diagnostics;

namespace HyperFluent.Desktop;

internal sealed class ShareHostStartup(Func<bool> ready, Action checkExit, TimeProvider clock)
{
    private sealed class LaunchExited(string message) : InvalidOperationException(message);
    private sealed class LaunchTimedOut(string message) : TimeoutException(message);

    internal static async Task StartOnLoginAsync(Func<Task> start, Func<Task> prepareRetry)
    {
        try { await start(); }
        catch (Exception error) when (error is LaunchExited or LaunchTimedOut)
        {
            // Only a new, confirmed-exited child can be replaced. Existing hosts
            // and callbacks on a live session must never be replayed here.
            await prepareRetry();
            await start();
        }
    }

    internal async Task WaitForLaunchAsync(Process host, Action<int, bool> onExit)
    {
        // Snapshot this launch's phase before dispatching the exit to the window.
        // Startup failures still reset session state but already have a specific error.
        bool pipeReady = false;
        host.Exited += (_, _) => onExit(host.ExitCode, Volatile.Read(ref pipeReady));
        host.EnableRaisingEvents = true;
        await WaitAsync(host, launched: true);
        Volatile.Write(ref pipeReady, true);
    }

    internal Task WaitForExistingAsync(Process? host) => WaitAsync(host, launched: false);

    private async Task WaitAsync(Process? host, bool launched)
    {
        // A cold MiSmartShareHost can still be initializing Lyra at 20 seconds.
        int seconds = launched ? 30 : 20;
        long start = clock.GetTimestamp();
        while (true)
        {
            checkExit();
            bool available = ready();
            if (host is { HasExited: true })
            {
                string message = $"互联宿主提前退出，退出码 0x{host.ExitCode:X8}。";
                if (launched) throw new LaunchExited(message);
                throw new InvalidOperationException(message);
            }
            if (available) return;
            if (clock.GetElapsedTime(start) >= TimeSpan.FromSeconds(seconds)) break;
            await Task.Delay(250);
        }

        string timeout = $"互联宿主未在 {seconds} 秒内就绪，";
        if (!launched || host == null)
            throw new TimeoutException(timeout + "请打开管家检查首次设置。");
        host.Kill();
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await host.WaitForExitAsync(cleanup.Token); }
        catch (OperationCanceledException error) when (cleanup.IsCancellationRequested)
        {
            throw new TimeoutException(timeout + "已请求结束本次启动的宿主，尚未确认退出。", error);
        }
        throw new LaunchTimedOut(timeout + "已清理本次启动的宿主。请重试或打开管家检查首次设置。");
    }
}
