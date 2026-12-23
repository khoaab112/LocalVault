using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using LocalVault.App.Controls;
using LocalVault.App.Localization;
using LocalVault.Core;
using LocalVault.Core.Import;
using LocalVault.Core.Updates;

namespace LocalVault.App.Dialogs;

public partial class AppUpdateDialog : Window
{
    private readonly VaultSession _session;
    private readonly AppUpdateInfo _update;
    private CancellationTokenSource? _cts;
    private bool _isUpdating;

    public bool UpdateLaunched { get; private set; }

    public AppUpdateDialog(VaultSession session, AppUpdateInfo update)
    {
        InitializeComponent();
        _session = session;
        _update = update;

        ApplyLocalization();
        PopulateInfo();
    }

    private void ApplyLocalization()
    {
        TitleText.Text = Strings.T("Có bản cập nhật mới", "Update Available");
        NotesHeaderText.Text = Strings.T("Nội dung cập nhật", "What's new");
        SafetyNoteText.Text = Strings.T(
            "✓ Toàn bộ ảnh, video, album và dữ liệu được giữ nguyên 100%. Ứng dụng sẽ tự sao lưu cơ sở dữ liệu trước khi thay phiên bản mới.",
            "✓ All photos, videos, albums and data are preserved 100%. A database backup is created before applying the update.");
        BtnOpenReleasePage.Content = Strings.T("Xem chi tiết", "Release notes");
        BtnLater.Content = Strings.T("Để sau", "Later");
        BtnUpdateNow.Content = Strings.T("Cập nhật ngay", "Update now");
    }

    private void PopulateInfo()
    {
        VersionBadgeText.Text = $"v{_update.CurrentVersion.ToString(3)} → v{_update.LatestVersion.ToString(3)}";
        ReleaseTitleText.Text = _update.ReleaseTitle;

        string sizeLabel = _update.DownloadSizeBytes > 0
            ? VaultBackupService.FormatSize(_update.DownloadSizeBytes)
            : Strings.T("Chưa có gói cài đặt đính kèm", "No package attached");
        string dateLabel = _update.PublishedAtUtc.HasValue
            ? $" • {_update.PublishedAtUtc.Value.ToLocalTime():dd/MM/yyyy}"
            : string.Empty;
        ReleaseMetaText.Text = Strings.T($"Dung lượng tải: {sizeLabel}{dateLabel}", $"Download size: {sizeLabel}{dateLabel}");

        string notes = string.IsNullOrWhiteSpace(_update.ReleaseNotes)
            ? Strings.T("Cải thiện hiệu năng và độ ổn định.", "Performance and stability improvements.")
            : _update.ReleaseNotes;
        bool isLight = string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase);
        ReleaseNotesViewer.Document = MarkdownDocumentBuilder.BuildFlowDocument(notes, isLight);

        bool canAutoDownload = !string.IsNullOrWhiteSpace(_update.DownloadUrl);
        BtnUpdateNow.IsEnabled = canAutoDownload;
        if (!canAutoDownload)
        {
            BtnUpdateNow.ToolTip = Strings.T(
                "Bản phát hành chưa đính kèm tệp .zip — bấm 'Xem chi tiết' để tải thủ công.",
                "No .zip package attached — click 'Release notes' to download manually.");
        }

        BtnOpenReleasePage.Visibility = !string.IsNullOrWhiteSpace(_update.ReleasePageUrl)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_isUpdating)
            Close();
    }

    private void OnOpenReleasePageClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_update.ReleasePageUrl))
            return;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = _update.ReleasePageUrl,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private async void OnUpdateNowClick(object sender, RoutedEventArgs e)
    {
        if (_isUpdating)
            return;

        if (_session.ImportQueue.GetSnapshot().IsBusy)
        {
            ModernMessageDialog.ShowInfo(
                owner: this,
                title: Strings.T("Cập nhật ứng dụng", "App Update"),
                headline: Strings.T("Hàng đợi nhập đang chạy", "Import queue is active"),
                subtitle: Strings.T(
                    "Vui lòng đợi hàng đợi nhập hoàn tất hoặc tạm dừng trước khi cập nhật ứng dụng.",
                    "Please wait for the import queue to finish or pause it before updating."),
                kind: ModernDialogKind.Info);
            return;
        }

        _isUpdating = true;
        _cts = new CancellationTokenSource();
        ProgressPanel.Visibility = Visibility.Visible;
        BtnUpdateNow.IsEnabled = false;
        BtnHeaderClose.IsEnabled = false;
        BtnLater.Content = Strings.T("Hủy tải", "Cancel");

        var progress = new Progress<AppUpdateProgress>(p =>
        {
            ProgressStageText.Text = p.StageText;
            DownloadProgressBar.Value = p.Percent;
            ProgressPercentText.Text = $"{p.Percent:F0}%";
            ProgressBytesText.Text = p.TotalBytes > 0
                ? $"{VaultBackupService.FormatSize(p.BytesReceived)} / {VaultBackupService.FormatSize(p.TotalBytes)}"
                : VaultBackupService.FormatSize(p.BytesReceived);
        });

        try
        {
            string extractedDir = await _session.UpdateService.DownloadAndStageUpdateAsync(_update, progress, _cts.Token);

            // Tạo bản sao lưu cơ sở dữ liệu an toàn trước khi thoát để cập nhật
            ProgressStageText.Text = Strings.T("Đang sao lưu cơ sở dữ liệu an toàn...", "Backing up database...");
            string backupPath = System.IO.Path.Combine(
                _session.Paths.BackupsDirectory,
                $"pre_upgrade_{DateTime.UtcNow:yyyyMMdd_HHmmss}.db");
            await Task.Run(() => _session.Repository.BackupDatabaseTo(backupPath), _cts.Token);

            // Khởi chạy script cập nhật tách rời rồi đóng app để giải phóng file khóa
            _session.UpdateService.LaunchDetachedUpdater(extractedDir, Environment.ProcessId);
            UpdateLaunched = true;
            Close();
            System.Windows.Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            ProgressStageText.Text = Strings.T("Đã hủy tải bản cập nhật.", "Download cancelled.");
        }
        catch (Exception ex)
        {
            ModernMessageDialog.ShowError(
                this,
                Strings.T($"Không thể cập nhật: {ex.Message}", $"Update failed: {ex.Message}"));
        }
        finally
        {
            _isUpdating = false;
            _cts?.Dispose();
            _cts = null;
            if (!UpdateLaunched && IsLoaded && IsVisible)
            {
                BtnUpdateNow.IsEnabled = !string.IsNullOrWhiteSpace(_update.DownloadUrl);
                BtnHeaderClose.IsEnabled = true;
                BtnLater.Content = Strings.T("Để sau", "Later");
            }
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (_isUpdating)
        {
            _cts?.Cancel();
            return;
        }
        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (!_isUpdating)
            Close();
    }
}
