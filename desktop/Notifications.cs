using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.ComponentModel;
using System.Text.Json;
using Windows.Graphics;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private sealed class ToastCard(int seconds)
    {
        internal readonly Grid Card = new();
        internal readonly StackPanel Body = new() { Spacing = 6 };
        internal readonly TextBlock Title = new() { VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis };
        internal readonly Button Close = Compact.Tool("\uE711", "关闭通知");
        internal CheckBox? Option;
        internal readonly TextBlock Detail = new() { TextWrapping = TextWrapping.Wrap, MaxLines = 4,
            TextTrimming = TextTrimming.CharacterEllipsis };
        internal readonly ProgressBar Progress = new() { Maximum = 1, Visibility = Visibility.Collapsed };
        internal readonly Grid Actions = new() { ColumnSpacing = 8 };
        internal bool Enabled
        {
            get => Actions.Children.Cast<Button>().All(button => button.IsEnabled);
            set { foreach (Button button in Actions.Children) button.IsEnabled = value; }
        }
        internal int Remaining = seconds;
        internal bool Hovered;
        internal bool PauseOnHover = true;
        internal Action? TimedOut;
        internal Action? CloseRequested;
        internal Action? Dismissed;
    }

    private Window? notificationWindow;
    private readonly List<ToastCard> toasts = [];
    private readonly DispatcherTimer toastTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private const int MaxVisibleToasts = 5;

    private ToastCard ShowToast(ToastCard? previous, string icon, string title, string detail, int? seconds,
        Action? open, params (string Label, Action Invoke)[] commands) =>
        BuildToast(previous, icon, title, detail, seconds, open, null, commands);

    private ToastCard CreateToast(string icon, string title, string detail, int? seconds,
        Action? open, params (string Label, Action Invoke)[] commands)
    {
        var toast = new ToastCard(seconds.GetValueOrDefault());
        var card = toast.Card;
        card.Style = (Style)Root.Resources["CompactPanel"];
        card.Padding = new Thickness(12, 6, 12, 12);
        card.PointerEntered += (_, _) => toast.Hovered = true;
        card.PointerExited += (_, _) => toast.Hovered = false;
        var header = new Grid { ColumnSpacing = 6 };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var heading = new Grid { ColumnSpacing = 6, Margin = new Thickness(2, 0, 0, 0) };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        heading.ColumnDefinitions.Add(new ColumnDefinition());
        heading.Children.Add(Art.Icon(icon, 19));
        toast.Title.Text = title;
        toast.Title.Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"];
        Grid.SetColumn(toast.Title, 1);
        heading.Children.Add(toast.Title);
        var subtle = (Style)Application.Current.Resources["SubtleButtonStyle"];
        if (open == null)
        {
            header.Children.Add(heading);
        }
        else
        {
            var link = new Button { Content = heading, Style = subtle, Padding = new Thickness(0, 3, 4, 3) };
            AutomationProperties.SetName(link, title);
            link.Click += (_, _) =>
            {
                if (!toasts.Contains(toast)) return;
                DismissToast(toast);
                open();
            };
            header.Children.Add(link);
        }
        var close = toast.Close;
        close.Click += (_, _) =>
        {
            if (toast.CloseRequested != null) toast.CloseRequested();
            else DismissToast(toast);
        };
        Grid.SetColumn(close, 1);
        header.Children.Add(close);
        toast.Body.Children.Add(header);
        card.Children.Add(toast.Body);
        toast.Detail.Text = detail;
        ToolTipService.SetToolTip(toast.Detail, detail);
        if (seconds == 0)
        {
            toast.Detail.MaxLines = 1;
            toast.Progress.Visibility = Visibility.Visible;
            toast.Progress.IsIndeterminate = true;
        }
        foreach (var (label, invoke) in commands)
        {
            var button = new Button { Content = label, HorizontalAlignment = HorizontalAlignment.Stretch,
                CornerRadius = new CornerRadius(7) };
            if (commands.Length > 1 && toast.Actions.Children.Count == 0)
                button.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
            button.Click += (_, _) => { if (toasts.Contains(toast)) invoke(); };
            Grid.SetColumn(button, toast.Actions.Children.Count);
            toast.Actions.ColumnDefinitions.Add(new ColumnDefinition());
            toast.Actions.Children.Add(button);
        }
        return toast;
    }

    private ToastCard BuildToast(ToastCard? previous, string icon, string title, string detail, int? seconds,
        Action? open, CheckBox? option, params (string Label, Action Invoke)[] commands)
    {
        var toast = CreateToast(icon, title, detail, seconds, open, commands);
        toast.Body.Children.Add(toast.Detail);
        toast.Option = option;
        if (option != null) toast.Body.Children.Add(option);
        if (seconds == 0) toast.Body.Children.Add(toast.Progress);
        if (commands.Length != 0) toast.Body.Children.Add(toast.Actions);
        return PresentToast(previous, toast);
    }

    private ToastCard PresentToast(ToastCard? previous, ToastCard toast)
    {
        int index = previous == null ? -1 : toasts.IndexOf(previous);
        if (index < 0) toasts.Insert(0, toast);
        else toasts[index] = toast;
        LayoutToasts();
        return toast;
    }

    private void DismissToast(ToastCard? toast)
    {
        if (toast == null || !toasts.Remove(toast)) return;
        toast.Dismissed?.Invoke();
        LayoutToasts();
    }

    private void TickToasts(object? sender, object args)
    {
        foreach (var toast in toasts.Take(MaxVisibleToasts).ToArray())
        {
            if ((toast.PauseOnHover && toast.Hovered) || toast.Remaining <= 0 || --toast.Remaining > 0) continue;
            if (toast.TimedOut != null) toast.TimedOut();
            else DismissToast(toast);
        }
    }

    private void LayoutToasts()
    {
        if (toasts.Count == 0)
        {
            toastTimer.Stop();
            notificationWindow?.Close();
            return;
        }
        var work = DisplayArea.Primary.WorkArea;
        if (notificationWindow == null)
        {
            var popup = new Window { Title = "HyperFluent · 通知", SystemBackdrop = new MicaBackdrop() };
            var presenter = (OverlappedPresenter)popup.AppWindow.Presenter;
            presenter.IsAlwaysOnTop = true;
            presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
            presenter.SetBorderAndTitleBar(false, false);
            popup.AppWindow.IsShownInSwitchers = false;
            popup.AppWindow.Move(new PointInt32(work.X, work.Y));
            try
            {
                var windowHandle = WinRT.Interop.WindowNative.GetWindowHandle(popup);
                ClipboardWindow.PreventActivation(windowHandle);
                ClipboardWindow.SetPopupStyle(windowHandle, removeDialogFrame: true);
            }
            catch (Win32Exception error)
            {
                popup.Close();
                toasts.Clear();
                Show($"通知窗口创建失败：{error.Message}", InfoBarSeverity.Warning);
                return;
            }
            notificationWindow = popup;
            var stack = new StackPanel { Spacing = 6, Padding = new Thickness(4), VerticalAlignment = VerticalAlignment.Top };
            popup.Content = new ScrollViewer { RequestedTheme = Root.RequestedTheme, Content = stack };
            stack.SizeChanged += (_, args) =>
            {
                if (notificationWindow == popup) PositionToasts(popup, args.NewSize.Height);
            };
            popup.Closed += (_, _) =>
            {
                toastTimer.Stop();
                notificationWindow = null;
                toasts.Clear();
            };
        }
        var panel = (StackPanel)((ScrollViewer)notificationWindow.Content).Content;
        panel.Children.Clear();
        foreach (var toast in toasts.Take(MaxVisibleToasts)) panel.Children.Add(toast.Card);
        PositionToasts(notificationWindow, null);
        if (!notificationWindow.AppWindow.IsVisible) notificationWindow.AppWindow.Show(false);
        if (!toastTimer.IsEnabled) toastTimer.Start();
    }

    private static void PositionToasts(Window popup, double? contentHeight)
    {
        var work = DisplayArea.Primary.WorkArea;
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(popup)) / 96d;
        int margin = (int)(20 * scale);
        int width = Math.Min(work.Width - 2 * margin, (int)(344 * scale));
        var app = popup.AppWindow;
        if (contentHeight == null)
        {
            var panel = (StackPanel)((ScrollViewer)popup.Content).Content;
            panel.Measure(new Windows.Foundation.Size(width / scale, double.PositiveInfinity));
            contentHeight = panel.DesiredSize.Height;
        }
        int height = Math.Min(work.Height - 2 * margin, (int)Math.Ceiling(contentHeight.Value * scale));
        app.MoveAndResize(new RectInt32(work.X + work.Width - width - margin,
            work.Y + work.Height - height - margin, width, height));
    }

    private async void RunNoticeAction(string title, Func<bool> current, Func<Task> action)
    {
        if (!current()) return;
        try
        {
            await action();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Thrift.TException
            or UnauthorizedAccessException or OperationCanceledException or JsonException or KeyNotFoundException
            or InvalidDataException or FormatException or OverflowException)
        {
            if (!current()) return;
            Show($"{title}：{error.Message}", InfoBarSeverity.Warning);
            if (!AppWindow.IsVisible) ShowToast(null, "warning", title, error.Message, 8, null);
        }
    }

    private void ViewComponents()
    {
        Reopen([]);
        Nav.SelectedItem = RuntimeNav;
    }
}
