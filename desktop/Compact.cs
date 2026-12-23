using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics;

namespace HyperFluent.Desktop;

internal static class Compact
{
    internal static SizeInt32 WindowSize(Window window, int clientWidth, int clientHeight)
    {
        var app = window.AppWindow;
        return new SizeInt32(clientWidth + app.Size.Width - app.ClientSize.Width,
            clientHeight + app.Size.Height - app.ClientSize.Height);
    }

    internal static Button Tool(string glyph, string label)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 15 },
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            CornerRadius = new CornerRadius(7), Width = 32, Height = 30, Padding = new Thickness(0)
        };
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
        return button;
    }

    internal static Grid Header(Window window, string icon, string title, params Button[] actions)
    {
        var row = new Grid { ColumnSpacing = 6, Margin = new Thickness(2, 0, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(Art.Icon(icon, 19));
        var name = new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        Grid.SetColumn(name, 1);
        row.Children.Add(name);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (var button in actions) buttons.Children.Add(button);
        var close = Tool("\uE711", "关闭");
        close.Click += (_, _) => window.Close();
        buttons.Children.Add(close);
        Grid.SetColumn(buttons, 2);
        row.Children.Add(buttons);
        row.Loaded += (_, _) =>
        {
            var input = InputNonClientPointerSource.GetForWindowId(window.AppWindow.Id);
            var root = row.XamlRoot;
            double scale = root.RasterizationScale;
            // Caption regions use physical pixels, even if moving screens keeps the same DIP size.
            void SetCaption()
            {
                var origin = row.TransformToVisual(null).TransformPoint(default);
                int width = (int)Math.Floor((row.ActualWidth - buttons.ActualWidth - row.ColumnSpacing) * scale);
                if (width <= 0) input.ClearRegionRects(NonClientRegionKind.Caption);
                else input.SetRegionRects(NonClientRegionKind.Caption,
                    [new RectInt32((int)(origin.X * scale), (int)(origin.Y * scale), width, (int)(row.ActualHeight * scale))]);
            }
            void Resize(object sender, SizeChangedEventArgs args) => SetCaption();
            void UpdateRoot(XamlRoot sender, XamlRootChangedEventArgs args)
            {
                if (scale == sender.RasterizationScale) return;
                scale = sender.RasterizationScale;
                SetCaption();
            }
            void Unload(object sender, RoutedEventArgs args)
            {
                root.Changed -= UpdateRoot;
                row.SizeChanged -= Resize;
                row.Unloaded -= Unload;
            }
            root.Changed += UpdateRoot;
            row.SizeChanged += Resize;
            row.Unloaded += Unload;
            SetCaption();
        };
        return row;
    }

    internal static Grid Summary(FrameworkElement icon, string title, TextBlock detail, int titleLines = 1)
    {
        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.Children.Add(icon);
        var label = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        var name = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, MaxLines = titleLines,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis };
        ToolTipService.SetToolTip(name, title);
        label.Children.Add(name);
        label.Children.Add(detail);
        Grid.SetColumn(label, 1);
        row.Children.Add(label);
        return row;
    }

    internal static Grid Pair(TextBlock text, FrameworkElement action)
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        text.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(text);
        Grid.SetColumn(action, 1);
        row.Children.Add(action);
        return row;
    }
}
