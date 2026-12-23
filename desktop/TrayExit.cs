using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Win32;
using Windows.Graphics;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private Window? exitPrompt;
    private static bool ConfirmTrayExit => Registry.GetValue(Preferences, "ConfirmTrayExit", null) is null or 1;

    private async void RequestTrayExit()
    {
        if (closingTools) return;
        if (exitPrompt != null)
        {
            exitPrompt.Activate();
            return;
        }
        if (!ConfirmTrayExit)
        {
            await ExitFromTray();
            return;
        }

        var window = new Window { Title = "HyperFluent · 退出", SystemBackdrop = new MicaBackdrop() };
        var cancel = new Button { Content = "取消", HorizontalAlignment = HorizontalAlignment.Stretch, CornerRadius = new CornerRadius(8) };
        var confirm = new Button { Content = "退出", HorizontalAlignment = HorizontalAlignment.Stretch,
            Style = (Style)Application.Current.Resources["AccentButtonStyle"], CornerRadius = new CornerRadius(8) };
        var buttons = new Grid { ColumnSpacing = 8 };
        buttons.ColumnDefinitions.Add(new ColumnDefinition());
        buttons.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(cancel, 1);
        buttons.Children.Add(confirm);
        buttons.Children.Add(cancel);
        var remember = new CheckBox { Content = "不再提示" };
        var content = new StackPanel { Spacing = 10, Padding = new Thickness(12, 9, 12, 12) };
        content.Children.Add(Compact.Header(window, "exit", "退出 HyperFluent？"));
        var details = new StackPanel { Spacing = 4 };
        details.Children.Add(new TextBlock { Text = manager.Listening
            ? $"退出后，{Environment.MachineName} 将停止独立互联，正在进行的传输和设备协作可能中断。"
            : "退出后将关闭 HyperFluent 及其托盘入口。", TextWrapping = TextWrapping.Wrap });
        details.Children.Add(remember);
        content.Children.Add(new Grid { Style = (Style)Root.Resources["CompactPanel"], Children = { details } });
        content.Children.Add(buttons);
        var root = new ScrollViewer { RequestedTheme = Root.RequestedTheme, Content = content };
        window.Content = root;
        exitPrompt = window;
        App.SetWindowIcon(window);
        var app = window.AppWindow;
        app.TitleBar.PreferredTheme = AppWindow.TitleBar.PreferredTheme;
        var presenter = (OverlappedPresenter)app.Presenter;
        presenter.IsResizable = presenter.IsMaximizable = presenter.IsMinimizable = false;
        presenter.SetBorderAndTitleBar(true, false);
        var cursor = System.Windows.Forms.Cursor.Position;
        var work = DisplayArea.GetFromPoint(new PointInt32(cursor.X, cursor.Y), DisplayAreaFallback.Primary).WorkArea;
        app.Move(new PointInt32(work.X, work.Y));
        double scale = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window)) / 96d;
        int width = Math.Min((int)(344 * scale), work.Width - 40);
        void FitWindow(double height)
        {
            int pixels = Math.Min((int)Math.Ceiling(height * scale), work.Height - (int)(64 * scale));
            app.Resize(Compact.WindowSize(window, width, pixels));
            app.Move(new PointInt32(work.X + (work.Width - app.Size.Width) / 2, work.Y + (work.Height - app.Size.Height) / 2));
        }
        FitWindow(200);
        content.Loaded += (_, _) => FitWindow(content.ActualHeight);
        cancel.Click += (_, _) => window.Close();
        root.KeyDown += (_, args) =>
        {
            if (args.Key != Windows.System.VirtualKey.Escape) return;
            args.Handled = true;
            window.Close();
        };
        window.Closed += (_, _) => exitPrompt = null;
        confirm.Click += async (_, _) =>
        {
            if (remember.IsChecked == true)
            {
                try { Registry.SetValue(Preferences, "ConfirmTrayExit", 0); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    remember.IsChecked = false;
                    remember.Content = "无法保存偏好，请再次点击退出";
                    return;
                }
            }
            await ExitFromTray();
        };
        window.Activate();
        cancel.Focus(FocusState.Programmatic);
    }

    private async Task ExitFromTray()
    {
        quitting = true;
        await StopToolDownloads();
        Close();
    }
}
