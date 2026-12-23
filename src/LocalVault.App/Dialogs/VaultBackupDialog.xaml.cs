using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LocalVault.App.Localization;
using LocalVault.Core;
using LocalVault.Core.Import;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace LocalVault.App.Dialogs;

public partial class VaultBackupDialog : Window
{
    private readonly VaultSession _session;
    private VaultBackupPreview? _currentPreview;
    private BackupDestinationCheck? _currentDestCheck;
    private int _previewVersion;
    private CancellationTokenSource? _backupCts;
    private bool _isBackingUp;
    private bool _boundsInitialized;
    private string? _targetFolder;

    public VaultBackupDialog(VaultSession session)
    {
        InitializeComponent();
        _session = session;

        bool isEn = string.Equals(session.Config.Language, "en", StringComparison.OrdinalIgnoreCase);
        CustomRangePicker.SetLanguage(isEn);
        CustomRangePicker.SetSelectedRange(DateTime.Today.AddMonths(-2), DateTime.Today);

        ApplyLocalization();
        UpdateScopeInlineRangeHints(null, null);
        RefreshPreviewAsync();
    }

    private void ApplyLocalization()
    {
        TitleText.Text = Strings.T("Sao lưu", "Back up");
        ScopeSectionLabel.Text = Strings.T("1. Chọn phạm vi sao lưu", "1. Choose backup scope");
        TxtScopeFull.Text = Strings.T("Sao lưu toàn bộ kho", "Back up entire vault");
        TxtScopeMonths.Text = Strings.T("Các tháng gần đây:", "Recent months:");
        TxtMonthsUnit.Text = Strings.T("tháng", "months");
        TxtScopeYears.Text = Strings.T("Các năm gần đây:", "Recent years:");
        TxtYearsUnit.Text = Strings.T("năm", "years");
        TxtScopeCustom.Text = Strings.T("Tùy chỉnh khoảng thời gian", "Custom date range");

        ReportSectionLabel.Text = Strings.T("2. Báo cáo trước khi sao lưu", "2. Pre-backup summary");
        PreviewTotalTitleText.Text = Strings.T("Tổng dung lượng dự kiến", "Estimated total size");
        LblPreviewPhotos.Text = Strings.T("Ảnh", "Photos");
        LblPreviewVideos.Text = Strings.T("Video", "Videos");
        LblPreviewLive.Text = Strings.T("Ảnh động (Live)", "Live Photos");

        TargetSectionLabel.Text = Strings.T(
            "3. Định dạng & thư mục lưu sao lưu",
            "3. Format & destination folder");
        TxtFormatFolderTitle.Text = Strings.T(
            "Thư mục đồng bộ (Khuyên dùng cho kho lớn >100 GB)",
            "Sync folder (Recommended for large vaults >100 GB)");
        TxtFormatFolderDesc.Text = Strings.T(
            "Tự bỏ qua tệp đã chép xong; nếu mất điện hoặc dừng giữa chừng chỉ cần chạy lại để chép tiếp phần còn thiếu.",
            "Automatically skips already-copied files; safely resumes where it left off after power loss or pause.");
        TxtFormatZipTitle.Text = Strings.T(
            "Đóng gói tệp .zip (Hỗ trợ chia nhiều phần độc lập)",
            "Package as .zip (Supports independent multi-part splitting)");
        TxtFormatZipDesc.Text = Strings.T(
            "Mỗi phần partXXX.zip là 1 gói hoàn chỉnh riêng biệt, hỏng phần nào chỉ cần xuất lại phần đó.",
            "Each partXXX.zip is a standalone archive that can be restored individually or together.");
        TxtTargetFolder.PlaceholderText = Strings.T(
            "Chọn thư mục trên ổ đĩa dự phòng...",
            "Select a folder on a backup drive...");
        BtnBrowseTarget.Content = Strings.T("Chọn thư mục...", "Browse...");
        RestoreHintText.Text = Strings.T(
            "Cả Thư mục đồng bộ và tệp .zip (đơn/chia phần) đều khôi phục trực tiếp trong LocalVault.",
            "Both Sync Folder and .zip (single or multi-part) restore directly inside LocalVault.");
        BtnCancel.Content = Strings.T("Hủy", "Cancel");
        BtnStartBackup.Content = Strings.T("Bắt đầu sao lưu", "Start backup");
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_isBackingUp)
            Close();
    }

    private void OnScopeOptionChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;

        TxtMonthsCount.IsEnabled = RbRecentMonths.IsChecked == true;
        TxtYearsCount.IsEnabled = RbRecentYears.IsChecked == true;

        bool isCustom = RbCustomRange.IsChecked == true;
        CustomRangePicker.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
        if (isCustom)
            CustomRangePicker.SetExpanded(true);

        UpdateScopeInlineRangeHints(_currentPreview?.VaultMinDateLocal, _currentPreview?.VaultMaxDateLocal);
        RefreshPreviewAsync();
    }

    private void OnRangeInputChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded)
            return;
        UpdateScopeInlineRangeHints(_currentPreview?.VaultMinDateLocal, _currentPreview?.VaultMaxDateLocal);
        RefreshPreviewAsync();
    }

    private void OnCustomRangeChanged(DateTime start, DateTime end)
    {
        if (!IsLoaded)
            return;
        UpdateScopeInlineRangeHints(_currentPreview?.VaultMinDateLocal, _currentPreview?.VaultMaxDateLocal);
        RefreshPreviewAsync();
    }

    private void UpdateScopeInlineRangeHints(DateTime? vaultMinLocal, DateTime? vaultMaxLocal)
    {
        DateTime today = DateTime.Today;

        // 1. Toàn bộ kho
        TxtFullRangeHint.Text = (vaultMinLocal.HasValue && vaultMaxLocal.HasValue)
            ? $"{vaultMinLocal.Value:dd/MM/yyyy} → {vaultMaxLocal.Value:dd/MM/yyyy}"
            : Strings.T("Kho trống", "Empty vault");

        // 2. Các tháng gần đây (đúng X tháng lịch tính cả tháng hiện tại)
        int months = int.TryParse(TxtMonthsCount.Text.Trim(), out int m) && m >= 1 ? Math.Min(m, 600) : 1;
        var endMonth = new DateTime(today.Year, today.Month, 1);
        var startMonth = endMonth.AddMonths(-(months - 1));
        var monthList = new List<DateTime>();
        var cursor = startMonth;
        while (cursor <= endMonth && monthList.Count <= 24)
        {
            monthList.Add(cursor);
            cursor = cursor.AddMonths(1);
        }

        if (monthList.Count == 1)
        {
            TxtMonthsRangeHint.Text = Strings.T(
                $"Thg {today:MM/yyyy}",
                today.ToString("MMM yyyy"));
        }
        else if (monthList.Count <= 4 && monthList.Select(d => d.Year).Distinct().Count() == 1)
        {
            string mNums = string.Join(", ", monthList.Select(d => d.Month.ToString("D2")));
            TxtMonthsRangeHint.Text = Strings.T(
                $"Thg {mNums}/{today.Year}",
                $"{string.Join(", ", monthList.Select(d => d.ToString("MMM")))} {today.Year}");
        }
        else
        {
            TxtMonthsRangeHint.Text = Strings.T(
                $"Thg {startMonth:MM/yyyy} → {endMonth:MM/yyyy}",
                $"{startMonth:MMM yyyy} → {endMonth:MMM yyyy}");
        }

        // 3. Các năm gần đây (đúng X năm lịch tính cả năm hiện tại: 1 năm => 2026, 2 năm => 2025, 2026)
        int years = int.TryParse(TxtYearsCount.Text.Trim(), out int y) && y >= 1 ? Math.Min(y, 100) : 1;
        int startYear = Math.Max(1, today.Year - (years - 1));
        int endYear = today.Year;
        var yearList = Enumerable.Range(startYear, Math.Max(1, endYear - startYear + 1)).ToList();
        TxtYearsRangeHint.Text = yearList.Count <= 4
            ? Strings.T($"Năm {string.Join(", ", yearList)}", string.Join(", ", yearList))
            : Strings.T($"Năm {startYear} → {endYear}", $"{startYear} → {endYear}");

        // 4. Tùy chỉnh khoảng thời gian
        TxtCustomRangeHint.Text = $"{CustomRangePicker.StartDate:dd/MM/yyyy} → {CustomRangePicker.EndDate:dd/MM/yyyy}";

        // Tô đậm màu xanh cho dòng phạm vi đang chọn
        var activeBrush = new SolidColorBrush(Color.FromRgb(26, 115, 232));
        TxtFullRangeHint.Foreground = RbFullVault.IsChecked == true ? activeBrush : Foreground;
        TxtFullRangeHint.Opacity = RbFullVault.IsChecked == true ? 1.0 : 0.62;
        TxtFullRangeHint.FontWeight = RbFullVault.IsChecked == true ? FontWeights.SemiBold : FontWeights.Normal;

        TxtMonthsRangeHint.Foreground = RbRecentMonths.IsChecked == true ? activeBrush : Foreground;
        TxtMonthsRangeHint.Opacity = RbRecentMonths.IsChecked == true ? 1.0 : 0.62;
        TxtMonthsRangeHint.FontWeight = RbRecentMonths.IsChecked == true ? FontWeights.SemiBold : FontWeights.Normal;

        TxtYearsRangeHint.Foreground = RbRecentYears.IsChecked == true ? activeBrush : Foreground;
        TxtYearsRangeHint.Opacity = RbRecentYears.IsChecked == true ? 1.0 : 0.62;
        TxtYearsRangeHint.FontWeight = RbRecentYears.IsChecked == true ? FontWeights.SemiBold : FontWeights.Normal;

        TxtCustomRangeHint.Foreground = RbCustomRange.IsChecked == true ? activeBrush : Foreground;
        TxtCustomRangeHint.Opacity = RbCustomRange.IsChecked == true ? 1.0 : 0.62;
        TxtCustomRangeHint.FontWeight = RbCustomRange.IsChecked == true ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private VaultBackupRequest BuildCurrentRequest()
    {
        if (RbRecentMonths.IsChecked == true)
        {
            int months = int.TryParse(TxtMonthsCount.Text.Trim(), out int m) && m >= 1 ? Math.Min(m, 600) : 1;
            return new VaultBackupRequest(BackupScopeMode.RecentMonths, Amount: months);
        }

        if (RbRecentYears.IsChecked == true)
        {
            int years = int.TryParse(TxtYearsCount.Text.Trim(), out int y) && y >= 1 ? Math.Min(y, 100) : 1;
            return new VaultBackupRequest(BackupScopeMode.RecentYears, Amount: years);
        }

        if (RbCustomRange.IsChecked == true)
        {
            return new VaultBackupRequest(
                BackupScopeMode.CustomRange,
                StartDateLocal: CustomRangePicker.StartDate,
                EndDateLocal: CustomRangePicker.EndDate);
        }

        return new VaultBackupRequest(BackupScopeMode.FullVault);
    }

    private BackupOutputFormat GetSelectedOutputFormat() =>
        RbFormatZip.IsChecked == true ? BackupOutputFormat.Zip : BackupOutputFormat.Folder;

    private long GetSelectedMaxZipPartBytes()
    {
        if (CmbZipSplitSize.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out int gb) && gb > 0)
            return gb * 1024L * 1024L * 1024L;
        return 0;
    }

    private void OnFormatOptionChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded)
            return;
        CmbZipSplitSize.IsEnabled = RbFormatZip.IsChecked == true;
        RefreshPreviewAsync();
    }

    private void OnZipSplitSizeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
            return;
        if (_currentPreview is not null)
            ApplyPreviewToUi(_currentPreview, _currentDestCheck);
    }

    private void RefreshPreviewAsync()
    {
        int ver = Interlocked.Increment(ref _previewVersion);
        var req = BuildCurrentRequest();
        var fmt = GetSelectedOutputFormat();
        string? targetFolder = _targetFolder;

        PreviewTotalCountText.Text = Strings.T("Đang tính toán...", "Calculating...");
        BtnStartBackup.IsEnabled = false;

        _ = Task.Run(() =>
        {
            var preview = _session.BackupService.BuildPreview(req);
            BackupDestinationCheck? destCheck = !string.IsNullOrWhiteSpace(targetFolder)
                ? _session.BackupService.CheckDestination(preview, targetFolder, fmt)
                : null;
            return (preview, destCheck);
        }).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully || ver != _previewVersion)
                return;

            Dispatcher.BeginInvoke(() =>
            {
                if (ver != _previewVersion)
                    return;

                var (preview, destCheck) = t.Result;
                _currentPreview = preview;
                _currentDestCheck = destCheck;

                ApplyPreviewToUi(preview, destCheck);
            });
        }, TaskScheduler.Default);
    }

    private void ApplyPreviewToUi(VaultBackupPreview preview, BackupDestinationCheck? destCheck)
    {
        if (!_boundsInitialized && preview.VaultMinDateLocal.HasValue && preview.VaultMaxDateLocal.HasValue)
        {
            _boundsInitialized = true;
            CustomRangePicker.SetDataBounds(preview.VaultMinDateLocal.Value, preview.VaultMaxDateLocal.Value);
            CustomRangePicker.SetSelectedRange(preview.VaultMinDateLocal.Value, preview.VaultMaxDateLocal.Value);
        }

        UpdateScopeInlineRangeHints(preview.VaultMinDateLocal, preview.VaultMaxDateLocal);

        ReportRangeText.Text = preview.IsFullVault
            ? (preview.VaultMinDateLocal.HasValue && preview.VaultMaxDateLocal.HasValue
                ? $"{preview.VaultMinDateLocal.Value:dd/MM/yyyy} → {preview.VaultMaxDateLocal.Value:dd/MM/yyyy}"
                : Strings.T("Kho trống", "Empty vault"))
            : $"{preview.StartLocal:dd/MM/yyyy} → {preview.EndLocal:dd/MM/yyyy}";

        PreviewTotalSizeText.Text = VaultBackupService.FormatSize(preview.TotalBytes);
        if (GetSelectedOutputFormat() == BackupOutputFormat.Folder)
        {
            PreviewTotalCountText.Text = Strings.T(
                $"{preview.TotalMediaCount:N0} mục media • đồng bộ trực tiếp ra thư mục (tự bỏ qua tệp đã có)",
                $"{preview.TotalMediaCount:N0} media items • incremental folder sync (skips existing files)");
        }
        else
        {
            long maxPartBytes = GetSelectedMaxZipPartBytes();
            int estParts = maxPartBytes > 0
                ? VaultBackupService.EstimateZipPartCountAndSizes(preview, maxPartBytes).Count
                : 1;
            PreviewTotalCountText.Text = estParts > 1
                ? Strings.T(
                    $"{preview.TotalMediaCount:N0} mục media • dự kiến chia thành {estParts} tệp .zip độc lập",
                    $"{preview.TotalMediaCount:N0} media items • split into ~{estParts} standalone .zip parts")
                : Strings.T(
                    $"{preview.TotalMediaCount:N0} mục media • đóng gói thành 1 tệp .zip",
                    $"{preview.TotalMediaCount:N0} media items • packaged into 1 .zip archive");
        }

        ValPreviewPhotoCount.Text = Strings.T($"{preview.PhotoCount:N0} ảnh", $"{preview.PhotoCount:N0} photos");
        ValPreviewPhotoSize.Text = VaultBackupService.FormatSize(preview.PhotoBytes);

        ValPreviewVideoCount.Text = Strings.T($"{preview.VideoCount:N0} video", $"{preview.VideoCount:N0} videos");
        ValPreviewVideoSize.Text = VaultBackupService.FormatSize(preview.VideoBytes);

        ValPreviewLiveCount.Text = $"{preview.LivePhotoCount:N0} Live Photos";
        ValPreviewLiveSize.Text = VaultBackupService.FormatSize(preview.LivePhotoBytes);

        string stagingNote = preview.StagingCount > 0
            ? Strings.T($" • {preview.StagingCount:N0} tệp chờ xử lý ({VaultBackupService.FormatSize(preview.StagingBytes)})",
                $" • {preview.StagingCount:N0} pending file(s) ({VaultBackupService.FormatSize(preview.StagingBytes)})")
            : string.Empty;

        PreviewExtraInfoText.Text = Strings.T(
            $"Đã gồm cơ sở dữ liệu ({VaultBackupService.FormatSize(preview.DatabaseBytes)}) & ảnh thu nhỏ ({VaultBackupService.FormatSize(preview.ThumbnailBytes)}){stagingNote}. Bỏ qua app/, models/, cache/, logs/.",
            $"Includes database ({VaultBackupService.FormatSize(preview.DatabaseBytes)}) & thumbnails ({VaultBackupService.FormatSize(preview.ThumbnailBytes)}){stagingNote}. Skips app/, models/, cache/, logs/.");

        if (destCheck is null)
        {
            DestStatusText.Visibility = Visibility.Collapsed;
            BtnStartBackup.IsEnabled = false;
            return;
        }

        DestStatusText.Visibility = Visibility.Visible;
        if (destCheck.IsInsideActiveVault)
        {
            DestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            DestStatusText.Text = Strings.T(
                "Không thể sao lưu vào bên trong chính kho LocalVault đang mở. Hãy chọn thư mục hoặc ổ đĩa khác.",
                "Cannot back up inside the active LocalVault folder. Choose another folder or drive.");
            BtnStartBackup.IsEnabled = false;
        }
        else if (!destCheck.HasEnoughSpace)
        {
            DestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            DestStatusText.Text = Strings.T(
                $"Ổ đích không đủ chỗ trống! Cần chép mới {VaultBackupService.FormatSize(destCheck.BytesNeededToCopy)}, hiện còn {VaultBackupService.FormatSize(destCheck.FreeBytes)}.",
                $"Not enough free space! Needs {VaultBackupService.FormatSize(destCheck.BytesNeededToCopy)}, only {VaultBackupService.FormatSize(destCheck.FreeBytes)} free.");
            BtnStartBackup.IsEnabled = false;
        }
        else
        {
            string skipPart = destCheck.BytesAlreadyPresent > 0
                ? Strings.T($" • đã có sẵn {VaultBackupService.FormatSize(destCheck.BytesAlreadyPresent)} (sẽ bỏ qua)",
                    $" • {VaultBackupService.FormatSize(destCheck.BytesAlreadyPresent)} already synced")
                : string.Empty;

            if (destCheck.IsSameDriveAsVault)
            {
                DestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(217, 119, 6));
                DestStatusText.Text = Strings.T(
                    $"Cần chép mới {VaultBackupService.FormatSize(destCheck.BytesNeededToCopy)}{skipPart} • Trống {VaultBackupService.FormatSize(destCheck.FreeBytes)}. Lưu ý: thư mục này nằm cùng ổ đĩa với kho.",
                    $"Need to copy {VaultBackupService.FormatSize(destCheck.BytesNeededToCopy)}{skipPart} • {VaultBackupService.FormatSize(destCheck.FreeBytes)} free. Warning: same drive as vault.");
            }
            else
            {
                DestStatusText.Foreground = new SolidColorBrush(Color.FromRgb(21, 128, 61));
                DestStatusText.Text = Strings.T(
                    $"Sẵn sàng! Cần chép mới {VaultBackupService.FormatSize(destCheck.BytesNeededToCopy)}{skipPart} • Ổ đích còn trống {VaultBackupService.FormatSize(destCheck.FreeBytes)}.",
                    $"Ready! Need to copy {VaultBackupService.FormatSize(destCheck.BytesNeededToCopy)}{skipPart} • {VaultBackupService.FormatSize(destCheck.FreeBytes)} free.");
            }

            BtnStartBackup.IsEnabled = preview.TotalMediaCount > 0 || preview.IsFullVault;
        }
    }

    private void OnBrowseTargetClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = Strings.T(
                "Chọn thư mục lưu tệp sao lưu LocalVault (.zip)",
                "Choose destination folder for LocalVault backup (.zip)")
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _targetFolder = dlg.FolderName;
            TxtTargetFolder.Text = _targetFolder;
            RefreshPreviewAsync();
        }
    }

    private async void OnStartBackupClick(object sender, RoutedEventArgs e)
    {
        if (_isBackingUp || _currentPreview is null || string.IsNullOrWhiteSpace(_targetFolder))
            return;

        if (_currentDestCheck is { HasEnoughSpace: false } or { IsInsideActiveVault: true })
            return;

        _isBackingUp = true;
        _backupCts = new CancellationTokenSource();

        SetControlsEnabled(false);
        ProgressPanel.Visibility = Visibility.Visible;
        BtnCancel.Content = Strings.T("Dừng sao lưu", "Stop backup");
        BtnCancel.IsEnabled = true;

        var progress = new Progress<VaultBackupProgress>(p =>
        {
            BackupProgressBar.Value = p.Percent;
            ProgressPercentText.Text = $"{p.Percent:F0}%";
            ProgressStageText.Text = p.StageText;
            ProgressDetailText.Text = $"{p.ProcessedFiles:N0}/{p.TotalFiles:N0} • {p.CurrentRelativePath}";
        });

        var selectedFormat = GetSelectedOutputFormat();
        long maxZipPartBytes = selectedFormat == BackupOutputFormat.Zip ? GetSelectedMaxZipPartBytes() : 0;

        try
        {
            var result = await _session.BackupService.ExecuteBackupAsync(
                _currentPreview,
                _targetFolder,
                selectedFormat,
                maxZipPartBytes,
                progress,
                _backupCts.Token);

            if (result.WasCancelled)
            {
                ModernMessageDialog.ShowInfo(
                    owner: this,
                    title: Strings.T("Sao lưu kho", "Vault Backup"),
                    headline: Strings.T("Đã dừng sao lưu theo yêu cầu", "Backup cancelled"),
                    subtitle: selectedFormat == BackupOutputFormat.Folder
                        ? Strings.T(
                            "Các tệp đã chép xong vẫn được giữ nguyên. Lần sau chọn lại thư mục này app sẽ tự chép tiếp phần còn thiếu.",
                            "Already-copied files are preserved. Next time you choose this folder, backup will resume automatically.")
                        : Strings.T(
                            result.OutputZipPaths.Count > 0
                                ? $"Đã hoàn tất an toàn {result.OutputZipPaths.Count} phần .zip trước đó; phần đang chạy dở đã được dọn sạch."
                                : "Tệp .zip tạm đã được dọn sạch, không để lại dữ liệu dở dang trên ổ đích.",
                            result.OutputZipPaths.Count > 0
                                ? $"{result.OutputZipPaths.Count} completed .zip part(s) were kept intact; the partial file was cleaned up."
                                : "Temporary .zip file has been cleaned up with no partial files left behind."),
                    kind: ModernDialogKind.Info);
            }
            else
            {
                string outputPathDisplay = selectedFormat == BackupOutputFormat.Zip && result.OutputZipPaths.Count == 1
                    ? result.OutputZipPaths[0]
                    : result.TargetFolder;
                string summaryLine = selectedFormat == BackupOutputFormat.Folder
                    ? Strings.T(
                        $"Đã chép mới {result.FilesCopied:N0} tệp ({VaultBackupService.FormatSize(result.BytesCopied)}), bỏ qua {result.FilesSkippedUpToDate:N0} tệp đã đồng bộ.",
                        $"Copied {result.FilesCopied:N0} new file(s) ({VaultBackupService.FormatSize(result.BytesCopied)}), skipped {result.FilesSkippedUpToDate:N0} up-to-date file(s).")
                    : result.OutputZipPaths.Count > 1
                        ? Strings.T(
                            $"Đã đóng gói {result.FilesCopied:N0} tệp vào {result.OutputZipPaths.Count} phần .zip độc lập (tổng {VaultBackupService.FormatSize(result.TotalBackupBytes)}).",
                            $"Packaged {result.FilesCopied:N0} file(s) into {result.OutputZipPaths.Count} standalone .zip parts ({VaultBackupService.FormatSize(result.TotalBackupBytes)}).")
                        : Strings.T(
                            $"Đã đóng gói {result.FilesCopied:N0} tệp vào tệp .zip ({VaultBackupService.FormatSize(result.TotalBackupBytes)}).",
                            $"Packaged {result.FilesCopied:N0} file(s) into .zip ({VaultBackupService.FormatSize(result.TotalBackupBytes)}).");

                var bullets = new List<ModernDialogBullet>
                {
                    new(SymbolRegular.FolderOpen20, Color.FromRgb(37, 99, 235), outputPathDisplay),
                    new(SymbolRegular.CheckmarkCircle20, Color.FromRgb(21, 128, 61), summaryLine)
                };

                if (result.MissingSourceFiles > 0)
                {
                    bullets.Add(new(SymbolRegular.Warning20, Color.FromRgb(217, 119, 6),
                        Strings.T(
                            $"Có {result.MissingSourceFiles:N0} tệp gốc bị thiếu trong kho nguồn.",
                            $"{result.MissingSourceFiles:N0} source file(s) were missing in the vault.")));
                }

                string finishHint = Strings.T(
                    $"Hoàn tất trong {result.Duration:mm\\:ss}. Dùng tính năng Khôi phục trong LocalVault để nạp lại từ thư mục hoặc tệp .zip này.",
                    $"Finished in {result.Duration:mm\\:ss}. Use Restore inside LocalVault to restore from this folder or .zip.");

                bullets.Add(new(SymbolRegular.Info20, Color.FromRgb(100, 116, 139), finishHint));

                ModernMessageDialog.ShowInfo(
                    owner: this,
                    title: Strings.T("Sao lưu thành công", "Backup Completed"),
                    headline: Strings.T("Đã sao lưu kho hoàn tất!", "Vault backup completed!"),
                    bullets: bullets,
                    kind: result.MissingSourceFiles > 0 ? ModernDialogKind.Warning : ModernDialogKind.Success,
                    okText: Strings.T("Đóng", "Close"));

                try
                {
                    if (Directory.Exists(result.TargetFolder))
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = result.TargetFolder,
                            UseShellExecute = true
                        });
                    }
                }
                catch { }

                Close();
            }
        }
        catch (Exception ex)
        {
            ModernMessageDialog.ShowError(this, Strings.T($"Lỗi khi sao lưu: {ex.Message}", $"Backup error: {ex.Message}"));
        }
        finally
        {
            _isBackingUp = false;
            _backupCts?.Dispose();
            _backupCts = null;
            if (IsLoaded && IsVisible)
            {
                SetControlsEnabled(true);
                BtnCancel.Content = Strings.T("Hủy", "Cancel");
                RefreshPreviewAsync();
            }
        }
    }

    private void SetControlsEnabled(bool enabled)
    {
        RbFullVault.IsEnabled = enabled;
        RbRecentMonths.IsEnabled = enabled;
        RbRecentYears.IsEnabled = enabled;
        RbCustomRange.IsEnabled = enabled;
        RbFormatFolder.IsEnabled = enabled;
        RbFormatZip.IsEnabled = enabled;
        CmbZipSplitSize.IsEnabled = enabled && RbFormatZip.IsChecked == true;
        TxtMonthsCount.IsEnabled = enabled && RbRecentMonths.IsChecked == true;
        TxtYearsCount.IsEnabled = enabled && RbRecentYears.IsChecked == true;
        CustomRangePicker.IsEnabled = enabled && RbCustomRange.IsChecked == true;
        BtnBrowseTarget.IsEnabled = enabled;
        BtnStartBackup.IsEnabled = enabled;
        BtnHeaderClose.IsEnabled = enabled;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (_isBackingUp)
        {
            BtnCancel.IsEnabled = false;
            _backupCts?.Cancel();
            return;
        }
        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (!_isBackingUp)
            Close();
    }
}
