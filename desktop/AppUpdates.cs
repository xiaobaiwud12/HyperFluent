using System.Diagnostics;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace HyperFluent.Desktop;

public sealed partial class MainWindow
{
    private static bool InstalledApp => string.Equals(Environment.ProcessPath,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "HyperFluent", "App", "HyperFluent.Desktop.exe"),
        StringComparison.OrdinalIgnoreCase);
    private UpdateAsset? availableUpdate;
    private CancellationTokenSource? updateDownload;
    private Task updateTask = Task.CompletedTask;
    private string? downloadedUpdate;

    private async void CheckUpdateClick(object sender, RoutedEventArgs args) =>
        await CheckForUpdatesAsync(automatic: false);

    private async Task CheckForUpdatesAsync(bool automatic)
    {
        CheckUpdateButton.IsEnabled = false;
        UpdateDetails.Visibility = RevealUpdate.Visibility = Visibility.Collapsed;
        availableUpdate = null;
        downloadedUpdate = null;
        UpdateStatus.Text = "正在检查 GitHub 最新正式版…";
        try
        {
            using var response = await UpdateClient.GetAsync(UpdateRelease.ReleaseApi + "latest");
            response.EnsureSuccessStatusCode();
            using var release = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var update = UpdateRelease.Parse(release.RootElement, InstalledApp);
            string tag = $"v{update.Version}";
            if (!update.IsNewerThan(UpdateRelease.CurrentVersion))
            {
                UpdateStatus.Text = $"暂无可用更新。GitHub 最新正式版为 {tag}。";
                return;
            }
            string format = InstalledApp ? "msi" : "zip";
            UpdateNotes.Text = update.Notes;
            UpdateNotes.Visibility = string.IsNullOrWhiteSpace(UpdateNotes.Text) ? Visibility.Collapsed : Visibility.Visible;
            availableUpdate = update.Asset;
            UpdateVersion.Text = $"HyperFluent {tag} · 更新说明";
            UpdateDetails.Visibility = Visibility.Visible;
            DownloadUpdate.Visibility = availableUpdate == null ? Visibility.Collapsed : Visibility.Visible;
            DownloadUpdate.Content = InstalledApp ? "下载并安装" : "下载 ZIP";
            UpdateStatus.Text = availableUpdate == null ? $"未找到可校验的 {format.ToUpperInvariant()} 包，请查看「发行说明与下载」。"
                : $"发现新版本 {tag} · {format.ToUpperInvariant()} · {availableUpdate.Size / 1048576d:F1} MB";
            if (!automatic && Settings.Visibility == Visibility.Visible) RevealSection(AboutHeading);
            if (automatic && CheckUpdatesOnStart.IsOn && !quitting)
                ShowToast(null, "runtime", $"HyperFluent {tag} 已发布", "点击查看更新与下载入口。", 8, () =>
                {
                    Reopen([], false);
                    OpenSection((NavigationViewItem)Nav.SettingsItem, PageSection.About);
                });
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException)
        {
            UpdateStatus.Text = "无法连接 GitHub，请稍后重试或打开「发行说明与下载」。";
        }
        catch (JsonException)
        {
            UpdateStatus.Text = "无法识别 GitHub 发布信息，请打开「发行说明与下载」查看。";
        }
        finally { CheckUpdateButton.IsEnabled = true; }
    }

    private void CancelUpdateClick(object sender, RoutedEventArgs args) => updateDownload?.Cancel();

    private void RevealUpdateClick(object sender, RoutedEventArgs args) => _ = Execute(() =>
    {
        Process.Start(new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
            { Arguments = $"/select,\"{downloadedUpdate}\"" });
        return Task.CompletedTask;
    });

    private void DownloadUpdateClick(object sender, RoutedEventArgs args)
    {
        if (!closingTools && availableUpdate is { } asset) updateTask = RunUpdateAsync(asset);
    }

    private async Task RunUpdateAsync(UpdateAsset asset)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        using var download = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        updateDownload = download;
        DownloadUpdate.IsEnabled = CheckUpdateButton.IsEnabled = false;
        UpdateProgress.Value = 0;
        UpdateProgress.Visibility = CancelUpdate.Visibility = Visibility.Visible;
        RevealUpdate.Visibility = Visibility.Collapsed;
        UpdateStatus.Text = "正在连接 GitHub…";
        CancelUpdate.StartBringIntoView();
        try
        {
            var progress = new Progress<(string Label, int? Percent)>(step =>
            {
                if (updateDownload != download) return;
                if (step.Percent.HasValue) UpdateProgress.Value = step.Percent.Value;
                UpdateStatus.Text = step.Percent.HasValue ? $"{step.Label} · {step.Percent}%" : step.Label;
            });
            downloadedUpdate = await UpdateRelease.DownloadAsync(UpdateClient, asset, DownloadsFolder(), progress, download.Token);
            download.Token.ThrowIfCancellationRequested();
            RevealUpdate.Visibility = Visibility.Visible;
            if (!InstalledApp)
            {
                UpdateStatus.Text = "ZIP 已保存到下载目录。请退出后解压到新目录，保留原有自定义插件。";
                DownloadUpdate.Visibility = Visibility.Collapsed;
                return;
            }
            CancelUpdate.Visibility = Visibility.Collapsed;
            DownloadUpdate.Content = "启动安装向导";
            if (manager.Listening) await RequireIdleShare();
            if (quitting || closingTools) return;
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"))
            {
                UseShellExecute = true, ArgumentList = { "/i", downloadedUpdate, "/norestart" }
            });
            UpdateStatus.Text = "已打开安装向导，开始升级时将自动退出 HyperFluent。";
        }
        catch (OperationCanceledException)
        {
            UpdateStatus.Text = download.IsCancellationRequested && !timeout.IsCancellationRequested ? "下载已取消。" : "请求超时，请重试。";
            DownloadUpdate.Content = "重新下载";
        }
        catch (HttpRequestException error)
        {
            UpdateStatus.Text = error.StatusCode is { } status ? $"下载失败（HTTP {(int)status}），请重试。" : "无法下载更新，请检查网络后重试。";
            DownloadUpdate.Content = "重新下载";
        }
        catch (Exception error) when (IsOperationError(error))
        {
            UpdateStatus.Text = error.Message;
            if (RevealUpdate.Visibility != Visibility.Visible) DownloadUpdate.Content = "重新下载";
        }
        finally
        {
            updateDownload = null;
            UpdateProgress.Visibility = CancelUpdate.Visibility = Visibility.Collapsed;
            DownloadUpdate.IsEnabled = CheckUpdateButton.IsEnabled = true;
        }
    }
}
