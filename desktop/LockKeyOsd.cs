using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;
using System.ComponentModel;
using Windows.Graphics;
using Forms = System.Windows.Forms;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private const string OsdPath = @"HKEY_CURRENT_USER\Software\MI\OSD\Switch";
    private readonly DispatcherTimer osdTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private Window? osdWindow;
    private long osdUntil;
    private bool capsLocked;
    private bool numLocked;

    private static bool ReadOsd(string name)
    {
        if (Registry.GetValue(OsdPath, name, null) is int value) return value == 1;
        Registry.SetValue(OsdPath, name, 1, RegistryValueKind.DWord);
        return true;
    }

    private async void ExpandOsd(Expander sender, ExpanderExpandingEventArgs args) => await Execute(() =>
    {
        LoadOsdSettings();
        return Task.CompletedTask;
    });

    private void LoadOsdSettings()
    {
        OsdRows.Children.Clear();
        var panel = new StackPanel { Spacing = 6 };
        var keys = new ContentControl { Content = panel, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        Grid Option(string name, string title, string detail) => SwitchRow(title, detail, ReadOsd(name), enabled =>
        {
            Registry.SetValue(OsdPath, name, enabled ? 1 : 0, RegistryValueKind.DWord);
            bool actual = ReadOsd(name);
            if (name == "OsdSwitch") keys.IsEnabled = actual;
            if (!actual) osdWindow?.AppWindow.Hide();
            return Task.FromResult(actual);
        });
        OsdRows.Children.Add(Option("OsdSwitch", "屏幕提示", "在屏幕上显示快捷键的触发提示。"));
        keys.IsEnabled = ReadOsd("OsdSwitch");
        panel.Children.Add(Option("OsdCapsLock", "CapsLock 通知", "切换大写锁定时显示提示。"));
        panel.Children.Add(Option("OsdNumLock", "NumLock 通知", "切换数字锁定时显示提示。"));
        OsdRows.Children.Add(keys);
    }

    private void UpdateOsd()
    {
        bool available = XiaomiModes.DetectHardwareModel() == null && !localView;
        OsdSettings.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        if (!available || Configuring || !manager.Ready || manager.UseOfficialHost)
        {
            osdTimer.Stop();
            osdWindow?.AppWindow.Hide();
            return;
        }
        if (osdTimer.IsEnabled) return;
        capsLocked = Forms.Control.IsKeyLocked(Forms.Keys.CapsLock);
        numLocked = Forms.Control.IsKeyLocked(Forms.Keys.NumLock);
        osdTimer.Start();
    }

    private void CheckLockKeys(object? sender, object args)
    {
        if (osdWindow?.AppWindow.IsVisible == true && Environment.TickCount64 >= osdUntil)
            osdWindow.AppWindow.Hide();
        bool caps = Forms.Control.IsKeyLocked(Forms.Keys.CapsLock);
        bool num = Forms.Control.IsKeyLocked(Forms.Keys.NumLock);
        if (caps == capsLocked && num == numLocked) return;
        bool changedCaps = caps != capsLocked;
        bool changedNum = num != numLocked;
        capsLocked = caps;
        numLocked = num;
        try
        {
            if (!ReadOsd("OsdSwitch") || manager.ProcessStatus("OSDUtility") != "未运行" ||
                manager.ProcessStatus("XiaomiPCManager") != "未运行") return;
            if (changedCaps && ReadOsd("OsdCapsLock")) ShowLockOsd("Caps", caps);
            else if (changedNum && ReadOsd("OsdNumLock")) ShowLockOsd("Num", num);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception
            or System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            Show($"无法显示锁定键提示：{error.Message}", InfoBarSeverity.Warning);
        }
    }

    private void ShowLockOsd(string key, bool locked)
    {
        var work = DisplayArea.Primary.WorkArea;
        if (osdWindow == null)
        {
            var popup = new Window { Title = "HyperFluent · OSD", SystemBackdrop = new MicaBackdrop() };
            var presenter = (OverlappedPresenter)popup.AppWindow.Presenter;
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
            presenter.SetBorderAndTitleBar(false, false);
            popup.AppWindow.IsShownInSwitchers = false;
            popup.AppWindow.Move(new PointInt32(work.X, work.Y));
            var windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(popup);
            try
            {
                ClipboardWindow.PreventActivation(windowHandle);
                ClipboardWindow.SetPopupStyle(windowHandle, removeDialogFrame: true);
            }
            catch (Win32Exception)
            {
                popup.Close();
                throw;
            }
            popup.Closed += (_, _) => osdWindow = null;
            osdWindow = popup;
        }
        var panel = new Grid { Style = (Style)Root.Resources["CompactPanel"], Padding = new Thickness(0),
            RequestedTheme = Root.RequestedTheme };
        var line = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, locked ? 4 : 0), Spacing = 7,
            Children =
            {
                new FontIcon { Glyph = locked ? "\uE72E" : "\uE785", FontSize = 16 },
                new TextBlock { Text = $"{key} Lock", FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center },
                new TextBlock { Text = locked ? "开启" : "关闭", Style = (Style)Root.Resources["Detail"],
                    VerticalAlignment = VerticalAlignment.Center }
            }
        };
        panel.Children.Add(line);
        if (locked) panel.Children.Add(new Border
        {
            Style = (Style)Root.Resources["QuickIndicator"], Height = 2.5, Width = 42,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 4)
        });
        AutomationProperties.SetName(panel, key + "Lock " + (locked ? "已开启" : "已关闭"));
        osdWindow.Content = panel;
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(osdWindow)) / 96d;
        panel.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        int width = (int)Math.Ceiling(Math.Max(144, panel.DesiredSize.Width + 16) * scale);
        int height = (int)Math.Ceiling(Math.Max(42, panel.DesiredSize.Height + 10) * scale);
        osdWindow.AppWindow.MoveAndResize(new RectInt32(work.X + (work.Width - width) / 2,
            work.Y + work.Height - (int)Math.Round(88 * scale) - height, width, height));
        osdUntil = Environment.TickCount64 + 1250;
        if (!osdWindow.AppWindow.IsVisible) osdWindow.AppWindow.Show(false);
    }
}
