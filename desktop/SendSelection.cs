using Microsoft.UI.Xaml.Controls;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private SendSelection? mainFiles;

    private sealed class SendSelection(string[] paths, byte[]? png = null)
    {
        internal string[] Paths { get; } = paths;
        internal byte[]? Png { get; } = png;
        internal string Names => string.Join("、", Paths.Select(path =>
            Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path));
        private CancellationTokenSource? scan;
        private Task<(string Icon, string Detail)>? statistics;

        internal void CancelScan()
        {
            statistics = null;
            scan?.Cancel();
        }

        internal async void ShowSummary(ContentControl icon, TextBlock detail, int iconSize = 44)
        {
            icon.Content = Art.Icon("file", iconSize);
            detail.Text = "正在计算大小…";
            var pending = statistics ??= MeasureAsync();
            (string Icon, string Detail) result;
            try { result = await pending; }
            catch (OperationCanceledException) when (pending.IsCanceled) { return; }
            if (pending != statistics) return;
            icon.Content = Art.Icon(result.Icon, iconSize);
            detail.Text = result.Detail;
        }

        private async Task<(string Icon, string Detail)> MeasureAsync()
        {
            if (Png != null) return ("photo", $"PNG  ·  {Size(Png.LongLength)}");
            using var cancel = new CancellationTokenSource();
            scan = cancel;
            try
            {
                return await Task.Run(() => Measure(cancel.Token), cancel.Token);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return ("warning", $"无法统计全部文件：{error.Message}");
            }
            finally { scan = null; }
        }

        private (string Icon, string Detail) Measure(CancellationToken token)
        {
            long count = 0, bytes = 0;
            string icon = FileArt.Send(Paths[0]);
            var folders = new Stack<DirectoryInfo>();
            void Count(FileSystemInfo item)
            {
                token.ThrowIfCancellationRequested();
                var attributes = item.Attributes;
                if (attributes == (FileAttributes)(-1)) throw new FileNotFoundException("文件或文件夹已移除。");
                if (attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("选区包含链接或重解析点。");
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    folders.Push(new DirectoryInfo(item.FullName));
                    return;
                }
                bytes += ((FileInfo)item).Length;
                count++;
            }
            for (int index = 0; index < Paths.Length; index++)
            {
                string path = Paths[index];
                token.ThrowIfCancellationRequested();
                if (!Path.IsPathFullyQualified(path) || Path.GetFileName(Path.TrimEndingDirectorySeparator(path)).Length == 0)
                    throw new IOException("请选择具体的文件或文件夹。");
                Count(new FileInfo(path));
                if (index == 0 && folders.Count > 0) icon = "folder";
            }
            while (folders.TryPop(out var folder))
            {
                token.ThrowIfCancellationRequested();
                foreach (var item in folder.EnumerateFileSystemInfos()) Count(item);
            }
            return (icon, $"{count} 个文件  ·  {Size(bytes)}");
        }

        internal static string Size(long bytes)
        {
            string[] units = ["B", "KB", "MB", "GB", "TB"];
            double value = bytes;
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            return $"{value:0.#}{units[unit]}";
        }
    }
}
