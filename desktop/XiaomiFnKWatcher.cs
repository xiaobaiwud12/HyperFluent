using System.Management;

namespace HyperFluent.Desktop;

internal sealed class XiaomiFnKWatcher : IDisposable
{
    private readonly ManagementEventWatcher watcher = new(@"\\.\root\wmi", "SELECT * FROM HID_EVENT20");

    internal void Start(Action<XiaomiFnKWatcher, XiaomiFnKEventKind, long> notify)
    {
        watcher.EventArrived += (_, args) =>
        {
            if (args.NewEvent.Properties["EventDetail"]?.Value is not byte[] detail) return;
            var kind = XiaomiFnKInput.Classify(detail);
            if (kind != XiaomiFnKEventKind.None) notify(this, kind, Environment.TickCount64);
        };
        watcher.Start();
    }

    public void Dispose()
    {
        try { watcher.Stop(); }
        finally { watcher.Dispose(); }
    }
}
