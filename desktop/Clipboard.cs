using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using Windows.Graphics;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private ClipboardWindow? clipboard;

    private async void OpenClipboard(bool shortcut = false)
    {
        if (clipboard != null)
        {
            if (shortcut) clipboard.Close();
            else clipboard.Activate();
            return;
        }
        if (!manager.Listening)
        {
            await Execute(async () =>
            {
                await manager.StartShareAsync();
                if (!manager.Listening) manager.ShowOfficialClipboard();
                else if (Home.Visibility == Visibility.Visible && AppWindow.IsVisible) loadPending = true;
            });
            if (!manager.Listening || clipboard != null) return;
        }
        try
        {
            clipboard = new ClipboardWindow(manager, Root.RequestedTheme, shortcut, (Style)Root.Resources["CompactPanel"]);
            clipboard.AppWindow.TitleBar.PreferredTheme = AppWindow.TitleBar.PreferredTheme;
            clipboard.Closed += (_, _) =>
            {
                clipboard = null;
                CloseIfIdle();
            };
            clipboard.ShowList();
        }
        catch (Win32Exception error)
        {
            Show(error.Message, InfoBarSeverity.Error);
        }
    }
}

internal sealed record ClipboardEntry(int Sequence, string Device, string Source, string Preview, string[] Icons, byte[]? Image)
{
    internal object Parameters => new { seq_id = Sequence, seqId = Sequence, device_id = Device, deviceId = Device };

    internal bool Matches(ClipboardEntry other) =>
        Sequence == other.Sequence && Device == other.Device && Source == other.Source &&
        Preview == other.Preview && Icons.SequenceEqual(other.Icons) && Image.AsSpan().SequenceEqual(other.Image);

    internal static IEnumerable<ClipboardEntry> Read(JsonElement list)
    {
        foreach (var entry in list.EnumerateArray().Take(20))
        {
            if (!entry.TryGetProperty("thumbnailData", out var thumbnails) || thumbnails.GetArrayLength() == 0) continue;
            string? text = null, rich = null;
            byte[]? image = null;
            int pictures = 0;
            var files = new List<string>();
            var icons = new List<string>(3);
            bool allVideos = true;
            foreach (var item in thumbnails.EnumerateArray())
            {
                var type = item.GetProperty("dataType").ToString();
                if (type is "1" or "2")
                {
                    string icon = "photo";
                    if (type == "1") pictures++;
                    else
                    {
                        string name = Path.GetFileName(item.GetProperty("fileName").GetString()!);
                        files.Add(name);
                        icon = FileArt.Clipboard(name);
                        allVideos &= icon == "movie";
                    }
                    if (icons.Count < 3) icons.Add(icon);
                }
                else if (type is "3" or "4" && item.TryGetProperty("transferData", out var data)
                    && data.GetString() is { Length: > 0 } content)
                {
                    if (item.TryGetProperty("isCompleteData", out var complete) && complete.ValueKind == JsonValueKind.False)
                        content += "…";
                    if (type == "3") text ??= content;
                    else rich ??= content;
                }
            }
            var preview = text ?? rich ?? (files.Count > 0 ? string.Join("、", files.Take(2)) :
                pictures > 0 ? "图片" : "剪贴板内容");
            if (text == null && rich == null && files.Count + pictures > 1) preview += $" 等 {files.Count + pictures} 项";
            bool imagePreview = pictures > 0 && files.Count == 0;
            if (imagePreview || files.Count > 0 && allVideos && pictures == 0)
            {
                var first = thumbnails.EnumerateArray().First(item => item.GetProperty("dataType").ToString() == (imagePreview ? "1" : "2"));
                if (first.TryGetProperty("transferData", out var encoded) && encoded.ValueKind == JsonValueKind.String
                    && encoded.GetString() is { Length: > 0 and <= 1048576 } && encoded.TryGetBytesFromBase64(out var bytes))
                    image = bytes;
                if (imagePreview || image != null) icons.RemoveRange(1, icons.Count - 1);
            }
            if (icons.Count == 0 && rich != null) icons.Add("rich");
            if (icons.Count == 0 && text != null)
                icons.Add(Uri.TryCreate(text, UriKind.Absolute, out var link) && link.Scheme is "https" or "http" ? "link" : "text");
            yield return new ClipboardEntry(entry.GetProperty("seqId").GetInt32(), entry.GetProperty("deviceId").GetString()!,
                entry.GetProperty("deviceName").GetString()!, preview, icons.ToArray(), image);
        }
    }
}

internal sealed class ClipboardWindow : Window
{
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtr(nint window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);

    private readonly ManagerRuntime manager;
    private readonly StackPanel rows = new() { Spacing = 6 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer timeout = new() { Interval = TimeSpan.FromSeconds(30) };
    private readonly nint target;
    private readonly uint targetProcess;
    private readonly Microsoft.UI.Dispatching.DispatcherQueue queue;
    private readonly bool shortcut;
    private readonly Style rowStyle;
    private bool closed;
    private bool operating;
    private bool refreshPending;

    internal ClipboardWindow(ManagerRuntime manager, ElementTheme theme, bool shortcut, Style rowStyle)
    {
        this.manager = manager;
        this.shortcut = shortcut;
        this.rowStyle = rowStyle;
        queue = DispatcherQueue;
        Title = "跨设备剪贴板";
        App.SetWindowIcon(this);
        SystemBackdrop = new MicaBackdrop();
        var root = new Grid { Padding = new Thickness(12, 9, 12, 12), RowSpacing = 8, RequestedTheme = theme };
        var refresh = Compact.Tool("\uE72C", "刷新");
        refresh.Click += (_, _) => Refresh();
        root.Children.Add(Compact.Header(this, "clipboardSync", Title, refresh));
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        status.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
        status.Opacity = 0.72;
        status.Margin = new Thickness(6, 0, 6, 2);
        Grid.SetRow(status, 1);
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition());
        root.Children.Add(status);
        var scroll = new ScrollViewer { Content = rows };
        Grid.SetRow(scroll, 2);
        root.Children.Add(scroll);
        Content = root;
        var presenter = (OverlappedPresenter)AppWindow.Presenter;
        presenter.IsMaximizable = presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        presenter.SetBorderAndTitleBar(true, false);
        AppWindow.IsShownInSwitchers = false;
        var handle = Win32Interop.GetWindowFromWindowId(AppWindow.Id);
        if (shortcut)
        {
            var foreground = GetForegroundWindow();
            if (GetWindowThreadProcessId(foreground, out targetProcess) != 0 && targetProcess != Environment.ProcessId)
                target = foreground;
            PreventActivation(handle);
        }
        var point = System.Windows.Forms.Cursor.Position;
        var area = DisplayArea.GetFromPoint(new PointInt32(point.X, point.Y), DisplayAreaFallback.Primary).WorkArea;
        AppWindow.Move(new PointInt32(area.X, area.Y));
        double scale = GetDpiForWindow(handle) / 96.0;
        int side = (int)Math.Round(362 * scale);
        var size = Compact.WindowSize(this, side, side);
        int width = Math.Min(size.Width, area.Width - 24);
        int height = Math.Min(size.Height, area.Height - 24);
        AppWindow.MoveAndResize(new RectInt32(Math.Clamp(point.X + 12, area.X + 12, area.X + area.Width - width - 12),
            Math.Clamp(point.Y + 12, area.Y + 12, area.Y + area.Height - height - 12), width, height));
        timeout.Tick += (_, _) =>
        {
            timeout.Stop();
            status.Text = "未收到剪贴板列表，请检查账号及设备连接。";
        };
        root.KeyDown += (_, args) =>
        {
            if (args.Key == Windows.System.VirtualKey.Escape) Close();
        };
        Closed += (_, _) =>
        {
            closed = true;
            timeout.Stop();
            manager.Received -= Receive;
            rows.Children.Clear();
            if (manager.Listening) Run(() => RequestList(false));
        };
    }

    internal static void PreventActivation(nint handle)
    {
        const int extendedStyle = -20;
        const int noActivate = 0x08000000;
        var style = GetWindowLongPtr(handle, extendedStyle);
        if (SetWindowLongPtr(handle, extendedStyle, style | noActivate) == 0 && Marshal.GetLastWin32Error() != 0)
            throw new Win32Exception();
    }

    internal static void SetPopupStyle(nint handle, bool removeDialogFrame = false)
    {
        const int windowStyle = -16, popup = unchecked((int)0x80000000), dialogFrame = 0x00400000;
        var style = GetWindowLongPtr(handle, windowStyle) | popup;
        if (removeDialogFrame) style &= ~dialogFrame;
        if (SetWindowLongPtr(handle, windowStyle, style) == 0 && Marshal.GetLastWin32Error() != 0)
            throw new Win32Exception();
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    internal void ShowList()
    {
        manager.Received += Receive;
        if (shortcut) AppWindow.Show(false);
        else Activate();
        Refresh();
    }

    private Task RequestList(bool open) => manager.InvokeClipboardAsync("showClipboardList", new { open });

    private void Refresh()
    {
        if (operating)
        {
            refreshPending = true;
            return;
        }
        status.Text = "正在获取剪贴板记录…";
        timeout.Start();
        Run(() => RequestList(true));
    }

    private async void Run(Func<Task> action)
    {
        operating = true;
        if (!closed) rows.IsHitTestVisible = false;
        try
        {
            await action();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Thrift.TException
            or UnauthorizedAccessException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidDataException)
        {
            timeout.Stop();
            if (closed) manager.ReportClipboardError(error.Message);
            else status.Text = error is OperationCanceledException ? "剪贴板响应超时，请重新打开。" : error.Message;
        }
        finally
        {
            operating = false;
            if (!closed)
            {
                rows.IsHitTestVisible = true;
                if (refreshPending)
                {
                    refreshPending = false;
                    Refresh();
                }
            }
        }
    }

    private void Receive(JsonElement message)
    {
        string method = message.GetProperty("method").GetString()!;
        if (method == "smartshare.relayBox.event.clipboardSync" &&
            message.GetProperty("params").GetProperty("event_type").GetString() == "data_sync_notify")
            queue.TryEnqueue(() => { if (!closed) Refresh(); });
        if (method.EndsWith("clipboardSync.requestResult", StringComparison.OrdinalIgnoreCase))
        {
            var result = message.GetProperty("params");
            if (result.GetProperty("errorType").GetInt32() != 4) return;
            int sequence = result.GetProperty("seqId").GetInt32();
            string? device = result.GetProperty("deviceId").GetString();
            queue.TryEnqueue(() =>
            {
                if (closed) return;
                var missing = rows.Children.OfType<Grid>().FirstOrDefault(row =>
                    row.Tag is ClipboardEntry entry && entry.Sequence == sequence && entry.Device == device);
                if (missing == null) return;
                rows.Children.Remove(missing);
                status.Text = "源文件已不存在，请在原设备重新复制。";
            });
            return;
        }
        if (!method.EndsWith("clipboardSync.thumbnailDataList", StringComparison.OrdinalIgnoreCase)) return;
        var entries = ClipboardEntry.Read(message.GetProperty("params").GetProperty("list")).ToArray();
        queue.TryEnqueue(() =>
        {
            if (closed) return;
            timeout.Stop();
            status.Text = entries.Length == 0 ? "暂无剪贴板记录。" :
                target == 0 ? "点击一项复制到本机" : "点击一项粘贴到原窗口";
            UpdateRows(entries);
        });
    }

    private void UpdateRows(ClipboardEntry[] entries)
    {
        for (int index = rows.Children.Count - 1; index >= 0; index--)
        {
            var previous = (ClipboardEntry)((Grid)rows.Children[index]).Tag;
            if (!entries.Any(previous.Matches)) rows.Children.RemoveAt(index);
        }
        for (int index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            int match = index;
            while (match < rows.Children.Count && !entry.Matches((ClipboardEntry)((Grid)rows.Children[match]).Tag))
                match++;
            if (match == rows.Children.Count)
                rows.Children.Insert(index, CreateRow(entry));
            else if (match != index)
            {
                var row = (Grid)rows.Children[match];
                var focused = row.Children.OfType<Button>().FirstOrDefault(button => button.FocusState == FocusState.Keyboard);
                rows.Children.RemoveAt(match);
                rows.Children.Insert(index, row);
                focused?.Focus(FocusState.Keyboard);
            }
        }
        while (rows.Children.Count > entries.Length) rows.Children.RemoveAt(rows.Children.Count - 1);
    }

    private Grid CreateRow(ClipboardEntry entry)
    {
        var row = new Grid { Tag = entry, Style = rowStyle, Padding = new Thickness(1), ColumnSpacing = 0 };
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var content = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(new TextBlock { Text = entry.Preview, MaxLines = 2, TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis });
        content.Children.Add(new TextBlock { Text = entry.Source, FontSize = 12, Opacity = 0.7,
            TextTrimming = TextTrimming.CharacterEllipsis });
        var summary = new Grid { ColumnSpacing = 10 };
        if (entry.Icons.Length > 0)
        {
            summary.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            for (int index = entry.Icons.Length - 1; index >= 0; index--)
            {
                var icon = Art.Icon(entry.Icons[index], entry.Image == null ? 30 : 38);
                icon.HorizontalAlignment = HorizontalAlignment.Left;
                icon.Margin = new Thickness(index * 9, 0, 0, index * 4);
                summary.Children.Add(icon);
                if (entry.Image != null) LoadThumbnail(summary, icon, entry.Image);
            }
            Grid.SetColumn(content, 1);
        }
        summary.ColumnDefinitions.Add(new ColumnDefinition());
        summary.Children.Add(content);
        var button = new Button { Content = summary, HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(10, 6, 3, 6),
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"], CornerRadius = new CornerRadius(9), MinHeight = 54 };
        AutomationProperties.SetName(button, $"{entry.Source}，{entry.Preview}");
        button.Click += (_, _) => Apply(entry, target == 0 ? "startCopy" : "startPaste");
        row.Children.Add(button);
        var actions = new MenuFlyout();
        void Add(string text, string command)
        {
            var action = new MenuFlyoutItem { Text = text };
            action.Click += (_, _) => Apply(entry, command);
            actions.Items.Add(action);
        }
        Add("复制到本机", "startCopy");
        Add("删除这条记录", "deleteListItem");
        var more = Compact.Tool("\uE712", "更多操作");
        more.Margin = new Thickness(0, 0, 5, 0);
        more.Flyout = actions;
        Grid.SetColumn(more, 1);
        row.Children.Add(more);
        return row;
    }

    private async void LoadThumbnail(Grid parent, ImageIcon icon, byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        using var writer = new DataWriter(stream);
        writer.WriteBytes(bytes);
        await writer.StoreAsync();
        writer.DetachStream();
        stream.Seek(0);
        var source = new BitmapImage { DecodePixelWidth = 84, DecodePixelHeight = 84 };
        try
        {
            await source.SetSourceAsync(stream);
        }
        catch (Exception error) when (error is ArgumentException or COMException or IOException)
        {
            AutomationProperties.SetName(icon, "缩略图不可用");
            return;
        }
        if (closed) return;
        icon.Visibility = Visibility.Collapsed;
        var image = new Image { Width = 42, Height = 42, Source = source, Stretch = Stretch.Uniform };
        AutomationProperties.SetName(image, "剪贴板缩略图");
        parent.Children.Add(image);
    }

    private void Apply(ClipboardEntry entry, string command)
    {
        if (operating) return;
        bool CanSend()
        {
            if (closed || !rows.Children.OfType<Grid>().Any(row => ReferenceEquals(row.Tag, entry)))
                throw new InvalidOperationException("剪贴板记录已变化，未执行操作。请重新选择记录。");
            return command != "startPaste" || GetForegroundWindow() == target &&
                GetWindowThreadProcessId(target, out uint process) != 0 && process == targetProcess;
        }
        Run(async () =>
        {
            await manager.InvokeClipboardAsync(command, entry.Parameters, CanSend);
            if (closed) return;
            if (command == "deleteListItem") refreshPending = true;
            else Close();
        });
    }
}
