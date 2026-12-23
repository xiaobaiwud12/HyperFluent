using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.InteropServices;
using Microsoft.Windows.Storage.Pickers;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folder, uint flags, nint token, [MarshalAs(UnmanagedType.LPWStr)] out string path);

    private static string DownloadsFolder()
    {
        const uint dontVerify = 0x4000;
        Marshal.ThrowExceptionForHR(SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), dontVerify, 0, out string downloads));
        return downloads;
    }

    private static string[] FindInstallers()
    {
        string downloads = DownloadsFolder();
        var sources = new List<string>();
        if (File.Exists(InstallerPackage.CachePath)) sources.Add(InstallerPackage.CachePath);
        foreach (var folder in new[] { AppContext.BaseDirectory, downloads })
        {
            if (!Directory.Exists(folder)) continue;
            sources.AddRange(Directory.EnumerateFiles(folder, "*XiaomiPCManager*", new EnumerationOptions())
                .Where(path => Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".zip"));
        }
        return sources.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private async Task<InstallerPackage?> ChooseInstaller(Window? owner = null, string? cacheError = null)
    {
        var paths = await Task.Run(FindInstallers);
        owner ??= quickWindow ?? this;
        var body = new StackPanel { Spacing = 12 };
        if (cacheError != null)
        {
            paths = paths.Where(path => !string.Equals(path, InstallerPackage.CachePath, StringComparison.OrdinalIgnoreCase)).ToArray();
            body.Children.Add(new TextBlock { Text = $"{cacheError} 可另选本地安装包或临时下载，保留原缓存。", TextWrapping = TextWrapping.Wrap });
        }
        var sources = new ComboBox { Header = "安装包来源", HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (string path in paths)
        {
            string label = path == InstallerPackage.CachePath ? "已下载" : "本地";
            sources.Items.Add(new ComboBoxItem { Content = $"{label} · {Path.GetFileName(path)}", Tag = path });
        }
        if (!paths.Contains(InstallerPackage.CachePath, StringComparer.OrdinalIgnoreCase))
            sources.Items.Add(new ComboBoxItem { Content = $"小米官方下载 · {ManagerRuntime.Version}" });
        var detail = new TextBlock { Style = (Style)Root.Resources["Detail"], IsTextSelectionEnabled = true };
        body.Children.Add(sources);
        body.Children.Add(detail);
        body.Children.Add(new TextBlock
        {
            Text = $"支持原始 EXE 或包含一个 EXE 的 ZIP。仅接受通过小米签名和组件清单检查的 {ManagerRuntime.Version}，不会运行安装程序。",
            TextWrapping = TextWrapping.Wrap
        });
        var dialog = new ContentDialog
        {
            XamlRoot = owner.Content.XamlRoot, RequestedTheme = Root.RequestedTheme, Title = "选择小米电脑管家安装包",
            Content = new ScrollViewer { Content = body }, SecondaryButtonText = "浏览本地文件", CloseButtonText = "取消"
        };
        sources.SelectionChanged += (_, _) =>
        {
            var path = ((ComboBoxItem)sources.SelectedItem).Tag as string;
            dialog.PrimaryButtonText = path == null ? "下载并检查" : "检查安装包";
            detail.Text = path ?? (cacheError == null
                ? $"来自小米官方服务器，约 771 MB。检查通过后保留原包，供补装组件或卸载使用。\n{InstallerPackage.CachePath}"
                : "来自小米官方服务器，约 771 MB。本次操作结束后删除临时下载。");
        };
        sources.SelectedIndex = 0;
        var choice = await dialog.ShowAsync();
        if (choice == ContentDialogResult.None) return null;
        var source = ((ComboBoxItem)sources.SelectedItem).Tag as string;
        if (choice == ContentDialogResult.Secondary)
        {
            var picker = new FileOpenPicker(owner.AppWindow.Id) { FileTypeFilter = { ".exe", ".zip" } };
            var file = await picker.PickSingleFileAsync();
            if (file == null) return null;
            source = file.Path;
        }
        return await PrepareInstaller(source, owner, cacheDownload: cacheError == null);
    }

    private Task<InstallerPackage?> PrepareInstaller(string? source, Window owner, bool cacheDownload = true) =>
        PrepareWithProgress(owner, "准备小米电脑管家", "小米官网", (progress, token) => InstallerPackage.OpenAsync(source, progress, token, cacheDownload));

    private async Task<T?> PrepareWithProgress<T>(Window owner, string title, string server,
        Func<IProgress<(string Label, int? Percent)>, CancellationToken, Task<T>> prepare) where T : class
    {
        using var cancel = new CancellationTokenSource();
        var label = new TextBlock { Text = "正在读取安装包", TextWrapping = TextWrapping.Wrap };
        var bar = new ProgressBar { IsIndeterminate = true };
        var progress = new Progress<(string Label, int? Percent)>(state =>
        {
            label.Text = state.Percent.HasValue ? $"{state.Label}  ·  {state.Percent}%" : state.Label;
            bar.IsIndeterminate = !state.Percent.HasValue;
            if (state.Percent.HasValue) bar.Value = state.Percent.Value;
        });
        var dialog = new ContentDialog
        {
            XamlRoot = owner.Content.XamlRoot, RequestedTheme = Root.RequestedTheme, Title = title,
            Content = new StackPanel { Spacing = 12, Children = { label, bar } }, CloseButtonText = "取消"
        };
        dialog.Closing += (_, _) => cancel.Cancel();
        void CancelOnClose(object sender, WindowEventArgs args) => cancel.Cancel();
        owner.Closed += CancelOnClose;
        var shown = dialog.ShowAsync();
        try
        {
            var package = await Task.Run(() => prepare(progress, cancel.Token));
            if (!cancel.IsCancellationRequested) return package;
            (package as IDisposable)?.Dispose();
            return null;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            return null;
        }
        catch (HttpRequestException error)
        {
            throw new IOException($"无法从{server}下载，请检查网络或选择本地来源。{error.Message}", error);
        }
        finally
        {
            owner.Closed -= CancelOnClose;
            if (!cancel.IsCancellationRequested) dialog.Hide();
            await shown;
        }
    }
}
