using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Forms = System.Windows.Forms;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private sealed class SharePowerSession(bool identified) : XiaomiPowerState(identified)
    {
        internal bool? Accepted;
        internal bool Sending;
        internal int RetrySeconds = 1;
        internal readonly DispatcherTimer Retry = new();
    }

    private SharePowerSession? sharePower;
    private Button? quickPowerTip;
    private Forms.PowerLineStatus lastPower = Forms.SystemInformation.PowerStatus.PowerLineStatus;

    private void StartSharePower()
    {
        StopSharePower();
        if (quitting || !manager.Listening) return;
        var session = sharePower = new SharePowerSession(xiaomiModes.Identified);
        session.Retry.Tick += (_, _) => SyncSharePower(session);
        ReadSystemPower();
        bool Current() => session == sharePower && manager.Listening && !quitting;
        RunNoticeAction("读取互联节能设置失败", Current, async () =>
        {
            var result = await manager.InvokeSessionAsync("featureSettings.getFeature", new { feature = "powerSavingMode" }, Current);
            if (Current() && session.Preference == null)
                SetSharePreference(result.GetProperty("feature").GetProperty("enabled").GetBoolean());
        });
    }

    private void StopSharePower()
    {
        if (sharePower == null) return;
        sharePower.Retry.Stop();
        sharePower = null;
        UpdatePowerTip();
    }

    private void ReadSystemPower(bool resumed = false)
    {
        if (quitting) return;
        var status = Forms.SystemInformation.PowerStatus.PowerLineStatus;
        if (status != Forms.PowerLineStatus.Unknown) SetBatteryPower(status == Forms.PowerLineStatus.Offline);
        if (!resumed && status == lastPower) return;
        lastPower = status;
        RequestHardwareRefresh();
    }

    private void RequestHardwareRefresh()
    {
        if (!HardwareVisible) return;
        refreshHardware = true;
        if (!changes.IsEnabled) changes.Start();
    }

    private void SetBatteryPower(bool battery)
    {
        if (sharePower is not { } session || !manager.Listening || quitting) return;
        session.SetBattery(battery);
        ApplySharePower(session);
    }

    private void SetSharePreference(bool enabled)
    {
        if (sharePower is not { } session || !manager.Listening || quitting) return;
        session.SetPreference(enabled);
        ApplySharePower(session);
    }

    private void ApplySharePower(SharePowerSession session)
    {
        if (session.NeedsMode)
        {
            bool Current() => session == sharePower && manager.Listening && !quitting && session.NeedsMode;
            Task<int> ReadMode() => XiaomiModes.ReadModeAsync(manager);
            RunNoticeAction("读取互联节能档位失败", Current, async () =>
            {
                if (await session.RefreshAsync(ReadMode, Current) && session == sharePower && manager.Listening && !quitting)
                    SyncSharePower(session);
            });
            return;
        }
        SyncSharePower(session);
    }

    private void UpdateShareMode(int mode)
    {
        if (sharePower is not { OnBattery: true } session) return;
        session.SetMode(mode);
        SyncSharePower(session);
    }

    private void UpdatePowerTip()
    {
        if (quickPowerTip != null)
            quickPowerTip.Visibility = sharePower is { OnBattery: true, Preference: true, Accepted: true }
                ? Visibility.Visible : Visibility.Collapsed;
    }

    private string PowerDetail() => sharePower switch
    {
        { OnBattery: false, Accepted: false } => "已接通电源，使用电池时按设置启用互联节能。",
        { OnBattery: true, Desired: true, Accepted: true, Preference: false } => "省电档位会自动请求互联节能。",
        { OnBattery: true, Desired: true, Accepted: true } => "正在使用电池，已向互联宿主请求节能。",
        _ => "使用电池时降低互联耗电，接通电源后自动暂停。"
    };

    private async void SyncSharePower(SharePowerSession session)
    {
        bool Current() => session == sharePower && manager.Listening && !quitting;
        if (!Current()) return;
        UpdatePowerTip();
        session.Retry.Stop();
        if (session.Sending || session.Desired is not bool target || session.Accepted == target) return;
        session.Sending = true;
        try
        {
            var response = await manager.InvokeSessionAsync("power.setBatteryPowerSaveMode", new { powerSaveMode = target }, Current);
            if (!response.TryGetProperty("powerSaveMode", out var value))
                value = response.GetProperty("data").GetProperty("powerSaveMode");
            if (value.GetBoolean() != target) throw new InvalidDataException("互联宿主确认的节能状态与请求不一致。");
            session.Accepted = target;
            session.RetrySeconds = 1;
        }
        catch (Exception error) when (IsOperationError(error))
        {
            if (!Current()) return;
            session.Accepted = null;
            if (session.Desired == target)
            {
                if (session.RetrySeconds == 1) Show($"互联节能同步失败：{error.Message}", InfoBarSeverity.Warning);
                session.Retry.Interval = TimeSpan.FromSeconds(session.RetrySeconds);
                session.RetrySeconds = Math.Min(30, session.RetrySeconds * 2);
                session.Retry.Start();
            }
        }
        finally { session.Sending = false; }
        if (!Current()) return;
        if (session.Desired != target) SyncSharePower(session);
        else
        {
            UpdatePowerTip();
            if (ReferenceEquals(Nav.SelectedItem, ConnectionNav) || quickWindow != null && quickPage == "connection")
            {
                refreshConnectionSettings = true;
                if (!changes.IsEnabled) changes.Start();
            }
        }
    }
}
