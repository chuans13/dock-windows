using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using DockWindows.Models;
using DockWindows.Native;
using DockWindows.Services;

namespace DockWindows.Views;

public partial class UpdateDialog : Window
{
    private readonly UpdateService _updateService;
    private readonly ReleaseInfo _release;
    private readonly Action _onRequestShutdown;
    private readonly string? _dataDirectory;
    private readonly bool _hasZipAsset;
    private readonly bool _hasChecksumsAsset;
    private bool _isUpdating;

    public UpdateDialog(
        UpdateService updateService,
        ReleaseInfo release,
        Version currentVersion,
        Action onRequestShutdown,
        string? dataDirectory = null)
    {
        _updateService = updateService;
        _release = release;
        _onRequestShutdown = onRequestShutdown;
        _dataDirectory = dataDirectory;
        _hasZipAsset = !string.IsNullOrWhiteSpace(release.ZipDownloadUrl);
        _hasChecksumsAsset = !string.IsNullOrWhiteSpace(release.ChecksumsUrl);

        InitializeComponent();
        DwmGlassHelper.ApplyWin11Glass(this, GlassBackdropStyle.Blur, 0.56, isToolWindow: true);

        VersionSummaryText.Text = $"{UpdateService.FormatVersion(currentVersion)}  →  {UpdateService.FormatVersion(release.Version)}";
        ReleaseTitleText.Text = release.Title;

        var metaParts = new List<string>();
        if (release.PublishedAt.HasValue)
        {
            metaParts.Add($"发布于 {release.PublishedAt.Value.ToLocalTime():yyyy-MM-dd HH:mm}");
        }
        if (_hasZipAsset && !_hasChecksumsAsset)
        {
            metaParts.Add("缺少 SHA256SUMS 校验文件，请前往 GitHub 手动核验下载");
        }
        else if (_hasZipAsset && release.ZipSizeBytes > 0)
        {
            metaParts.Add($"更新包 {release.ZipSizeBytes / (1024.0 * 1024.0):F1} MB");
        }
        else if (!_hasZipAsset)
        {
            metaParts.Add("未检测到 ZIP 更新包，可前往 GitHub 手动下载");
        }
        ReleaseMetaText.Text = string.Join(" · ", metaParts);

        ReleaseNotesText.Text = string.IsNullOrWhiteSpace(release.Body)
            ? "（该版本未填写更新说明）"
            : release.Body.Trim();

        if (!_hasZipAsset || !_hasChecksumsAsset)
        {
            ActionButton.Content = "前往 GitHub 下载";
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_isUpdating)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }

    private void OnHeaderDrag(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnOpenReleasePageClick(object sender, RoutedEventArgs e)
    {
        UpdateService.OpenUrl(_release.HtmlUrl);
    }

    private void OnLaterClick(object sender, RoutedEventArgs e)
    {
        if (!_isUpdating)
        {
            Close();
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_isUpdating)
        {
            Close();
            e.Handled = true;
        }
    }

    private async void OnActionClick(object sender, RoutedEventArgs e)
    {
        if (!_hasZipAsset || !_hasChecksumsAsset)
        {
            UpdateService.OpenUrl(_release.HtmlUrl);
            Close();
            return;
        }

        if (_isUpdating)
        {
            return;
        }

        _isUpdating = true;
        ActionButton.IsEnabled = false;
        LaterButton.IsEnabled = false;
        CloseIconButton.IsEnabled = false;
        ProgressPanel.Visibility = Visibility.Visible;
        DownloadProgressBar.Value = 0;
        ProgressStatusText.Text = "正在连接 GitHub 下载校验文件与更新包…";
        StatusText.Text = "下载完成后将校验 SHA-256，并支持失败自动回滚。";
        StatusText.Foreground = new SolidColorBrush(Color.FromArgb(184, 255, 255, 255));

        string updatesRootDir = Path.Combine(UpdateService.GetUserPrivateUpdatesRoot(), $"stage_{Guid.NewGuid():N}");
        string? failureFlagPath = !string.IsNullOrWhiteSpace(_dataDirectory)
            ? Path.Combine(_dataDirectory, UpdateService.FailureFlagFileName)
            : null;
        var progress = new Progress<double>(pct =>
        {
            DownloadProgressBar.Value = pct;
            ProgressStatusText.Text = pct < 100
                ? $"正在下载更新包… {pct:F0}%"
                : "下载完成，正在校验 SHA-256 并解压…";
        });

        try
        {
            string payloadDir = await _updateService.DownloadAndStageZipAsync(_release, updatesRootDir, progress);
            ProgressStatusText.Text = "准备安装并重启 DockWindows…";

            if (!_updateService.LaunchUpdaterAndPrepareExit(payloadDir, updatesRootDir, out string? error, failureFlagPath))
            {
                CleanupTempDir(updatesRootDir);
                ShowUpdateError(error ?? "启动更新程序失败。");
                return;
            }

            _isUpdating = false;
            Close();
            _onRequestShutdown();
        }
        catch (Exception ex)
        {
            CleanupTempDir(updatesRootDir);
            ShowUpdateError($"下载或解压更新包失败：{ex.Message}");
        }
    }

    private void ShowUpdateError(string message)
    {
        _isUpdating = false;
        ActionButton.IsEnabled = true;
        LaterButton.IsEnabled = true;
        CloseIconButton.IsEnabled = true;
        ProgressStatusText.Text = "更新未完成";
        StatusText.Text = message;
        StatusText.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
    }

    private static void CleanupTempDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failures.
        }
    }
}
