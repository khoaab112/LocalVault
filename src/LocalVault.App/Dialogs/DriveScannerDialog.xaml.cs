using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalVault.App.Localization;
using LocalVault.Core;
using LocalVault.Core.Deployment;
using LocalVault.Core.Import;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using TextBlock = System.Windows.Controls.TextBlock;

namespace LocalVault.App.Dialogs;

public sealed class DriveScanSourceOption
{
    public string Path { get; init; } = string.Empty;
    public string DisplayText { get; init; } = string.Empty;
    public bool IsSameVolumeAsVault { get; init; }
}

public sealed class DriveScanFolderRow : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public event PropertyChangedEventHandler? PropertyChanged;

    public DriveScanFolderGroup Group { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value) return;
            _isSelected = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
        }
    }

    public string FullPath => Group.FolderPath;
    public string DisplayPath => Group.RelativeDisplayPath;
    public string SizeText => DuplicateRowViewModel.FormatHumanFileSize(Group.TotalBytes);

    public string BreakdownText => Strings.T(
        $"{Group.TotalFiles:N0} mục ({Group.PhotoCount:N0} ảnh, {Group.VideoCount:N0} video)",
        $"{Group.TotalFiles:N0} items ({Group.PhotoCount:N0} photos, {Group.VideoCount:N0} videos)");

    public Visibility DuplicateBadgeVisibility => Group.EstimatedDuplicateCount > 0
        ? Visibility.Visible
        : Visibility.Collapsed;

    public string DuplicateBadgeText => Strings.T(
        $"Dự kiến trùng {Group.EstimatedDuplicateCount}",
        $"Est. {Group.EstimatedDuplicateCount} dup");

    public DriveScanFolderRow(DriveScanFolderGroup group)
    {
        Group = group;
    }
}

public partial class DriveScannerDialog : FluentWindow
{
    private readonly VaultSession _session;
    private readonly ObservableCollection<DriveScanSourceOption> _sources = new();
    private readonly ObservableCollection<DriveScanFolderRow> _visibleRows = new();
    private List<DriveScanFolderRow> _allRows = new();
    private DriveScanResult? _lastResult;
    private CancellationTokenSource? _scanCts;
    private bool _isScanning;

    public List<string> SelectedFilePaths { get; private set; } = new();
    public bool MoveSourceOnSameVolume { get; private set; }
    public string SelectedBatchTitle { get; private set; } = string.Empty;

    public DriveScannerDialog(VaultSession session)
    {
        InitializeComponent();
        _session = session;
        SourceCombo.ItemsSource = _sources;
        FoldersListBox.ItemsSource = _visibleRows;

        ApplyLocalization();
        PopulateDriveSources();
        UpdateSummaryState();
    }

    private void ApplyLocalization()
    {
        Title = Strings.T("Quét ảnh & video trên ổ đĩa", "Scan Drive for Existing Media");
        DialogTitleBar.Title = Strings.T("Quét ảnh & video sẵn có trên ổ đĩa", "Scan Drive for Existing Media");
        LblSelectSource.Text = Strings.T("Chọn ổ đĩa hoặc thư mục muốn quét", "Select drive or folder to scan");
        BtnBrowseFolder.Content = Strings.T("Thư mục khác...", "Other folder...");
        BtnScanToggle.Content = Strings.T("Quét ngay", "Scan now");
        LblKpiFolders.Text = Strings.T("Thư mục tìm thấy", "Folders found");
        SubKpiFolders.Text = Strings.T("Tự bỏ qua thư mục hệ thống & kho", "Auto-skips Windows & vault folders");
        LblKpiSelected.Text = Strings.T("Đã chọn nhập", "Selected to import");
        LblKpiSpace.Text = Strings.T("Dung lượng trống ổ kho", "Vault drive free space");
        ChkSelectAll.Content = Strings.T("Chọn tất cả", "Select all");
        TxtFolderListHint.Text = Strings.T("Tick chọn các thư mục bạn muốn đưa vào LocalVault", "Check folders to bring into LocalVault");
        FilterFolderBox.PlaceholderText = Strings.T("Lọc theo tên thư mục...", "Filter folders...");
        EmptyScanTitle.Text = Strings.T("Sẵn sàng quét ảnh & video trên ổ đĩa", "Ready to scan drive for media");
        EmptyScanSub.Text = Strings.T(
            "Bấm 'Quét ngay' để xem trước danh sách thư mục, dung lượng và số ảnh dự kiến trùng trước khi quyết định nhập.",
            "Click 'Scan now' to preview folders, sizes, and estimated duplicates before importing.");
        LblModeTitle.Text = Strings.T("Chế độ đưa vào kho", "Import mode");
        TxtCopyModeTitle.Text = Strings.T("Sao chép vào kho — Khuyên dùng (Mặc định)", "Copy into vault — Recommended (Default)");
        TxtCopyModeDesc.Text = Strings.T(
            "Giữ nguyên toàn bộ ảnh/video gốc bên ngoài, tuyệt đối không chỉnh sửa hay xóa.",
            "Keeps all original files untouched outside the vault.");
        TxtMoveModeTitle.Text = Strings.T("Di chuyển vào kho (Chỉ áp dụng khi cùng ổ đĩa với kho)", "Move into vault (Same drive as vault only)");
        TxtMoveModeDesc.Text = Strings.T(
            "Chuyển vị trí tức thì để không tốn thêm dung lượng. Ghi nhật ký an toàn và tự giữ nguyên tệp trùng.",
            "Instant same-partition move with no extra disk space, move journal, and duplicates kept untouched.");
        BtnCancel.Content = Strings.T("Đóng", "Close");
        BtnStartImport.Content = Strings.T("Đưa vào hàng đợi nhập", "Add to Import Queue");
    }

    private void PopulateDriveSources()
    {
        _sources.Clear();
        var drives = PortableDeployerService.ListAvailableDrives();
        int vaultDriveIndex = -1;

        for (int i = 0; i < drives.Count; i++)
        {
            var d = drives[i];
            bool sameVol = _session.DriveScanner.IsSameVolumeAsVault(d.RootPath);
            string tag = sameVol ? Strings.T(" • Ổ chứa kho", " • Vault drive") : string.Empty;
            _sources.Add(new DriveScanSourceOption
            {
                Path = d.RootPath,
                IsSameVolumeAsVault = sameVol,
                DisplayText = $"{d.DriveTitleText} [{d.DriveFormat}] — {d.CapacityText}{tag}"
            });
            if (sameVol)
                vaultDriveIndex = i;
        }

        if (_sources.Count > 0)
            SourceCombo.SelectedIndex = vaultDriveIndex >= 0 ? vaultDriveIndex : 0;
    }

    private void SourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SourceCombo.SelectedItem is DriveScanSourceOption opt)
        {
            UpdateMoveModeAvailability(opt.IsSameVolumeAsVault);
        }
    }

    private void OnBrowseFolderClick(object sender, RoutedEventArgs e)
    {
        if (_isScanning) return;
        var dlg = new OpenFolderDialog
        {
            Title = Strings.T("Chọn thư mục gốc để quét xem trước ảnh & video", "Select root folder to scan")
        };
        if (dlg.ShowDialog() != true)
            return;

        string folder = dlg.FolderName;
        if (_session.DriveScanner.IsInsideVault(folder))
        {
            ModernMessageDialog.ShowError(this,
                Strings.T("Không thể quét thư mục nằm bên trong kho LocalVault hiện tại.", "Cannot scan a folder inside the current LocalVault directory."));
            return;
        }

        bool sameVol = _session.DriveScanner.IsSameVolumeAsVault(folder);
        var existing = _sources.FirstOrDefault(s => string.Equals(s.Path, folder, StringComparison.OrdinalIgnoreCase));
        if (existing is null)
        {
            existing = new DriveScanSourceOption
            {
                Path = folder,
                IsSameVolumeAsVault = sameVol,
                DisplayText = sameVol
                    ? $"{folder} {Strings.T("(Cùng ổ đĩa với kho)", "(Same drive as vault)")}"
                    : folder
            };
            _sources.Insert(0, existing);
        }
        SourceCombo.SelectedItem = existing;
    }

    private async void OnScanToggleClick(object sender, RoutedEventArgs e)
    {
        if (_isScanning)
        {
            _scanCts?.Cancel();
            return;
        }

        if (SourceCombo.SelectedItem is not DriveScanSourceOption source)
            return;

        _isScanning = true;
        _scanCts = new CancellationTokenSource();
        SourceCombo.IsEnabled = false;
        BtnBrowseFolder.IsEnabled = false;
        BtnStartImport.IsEnabled = false;
        BtnScanToggle.Content = Strings.T("Dừng quét", "Stop scan");
        BtnScanToggle.Icon = new SymbolIcon(SymbolRegular.Dismiss16);
        BtnScanToggle.Appearance = ControlAppearance.Danger;
        ScanProgressPanel.Visibility = Visibility.Visible;
        ScanProgressText.Text = Strings.T($"Đang quét {source.Path}...", $"Scanning {source.Path}...");
        ScanProgressStats.Text = Strings.T("0 tệp", "0 files");

        _allRows.Clear();
        _visibleRows.Clear();
        FoldersListBox.Visibility = Visibility.Collapsed;
        EmptyScanHint.Visibility = Visibility.Visible;
        EmptyScanTitle.Text = Strings.T("Đang quét ổ đĩa...", "Scanning drive...");
        EmptyScanSub.Text = Strings.T("Ứng dụng đang duyệt tuần tự nhẹ nhàng để bảo vệ ổ cứng.", "Scanning sequentially to stay gentle on your drive.");

        var progress = new Progress<DriveScanProgress>(p =>
        {
            ScanProgressText.Text = p.CurrentFolder;
            ScanProgressStats.Text = Strings.T(
                $"{p.FoundFiles:N0} tệp ({DuplicateRowViewModel.FormatHumanFileSize(p.FoundBytes)}) • {p.ScannedFolders:N0} thư mục",
                $"{p.FoundFiles:N0} files ({DuplicateRowViewModel.FormatHumanFileSize(p.FoundBytes)}) • {p.ScannedFolders:N0} folders");
        });

        try
        {
            var result = await _session.DriveScanner.ScanAsync(source.Path, progress, _scanCts.Token);
            _lastResult = result;
            _allRows = result.Folders.Select(g => new DriveScanFolderRow(g)).ToList();
            ChkSelectAll.IsChecked = true;
            ApplyFolderFilter();
            UpdateMoveModeAvailability(result.IsSameVolumeAsVault);
            UpdateSummaryState();
        }
        catch (OperationCanceledException)
        {
            EmptyScanTitle.Text = Strings.T("Đã dừng quét", "Scan stopped");
            EmptyScanSub.Text = Strings.T("Bạn có thể chọn lại nguồn và bấm Quét ngay.", "You can pick a source and scan again.");
        }
        catch (Exception ex)
        {
            ModernMessageDialog.ShowError(this, ex.Message);
        }
        finally
        {
            _isScanning = false;
            _scanCts?.Dispose();
            _scanCts = null;
            SourceCombo.IsEnabled = true;
            BtnBrowseFolder.IsEnabled = true;
            BtnScanToggle.Content = Strings.T("Quét lại", "Rescan");
            BtnScanToggle.Icon = new SymbolIcon(SymbolRegular.Search20);
            BtnScanToggle.Appearance = ControlAppearance.Primary;
            ScanProgressPanel.Visibility = Visibility.Collapsed;
            UpdateSummaryState();
        }
    }

    private void ApplyFolderFilter()
    {
        string q = FilterFolderBox.Text?.Trim() ?? string.Empty;
        _visibleRows.Clear();

        foreach (var row in _allRows)
        {
            if (string.IsNullOrWhiteSpace(q) ||
                row.DisplayPath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                row.FullPath.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                _visibleRows.Add(row);
            }
        }

        if (_allRows.Count == 0)
        {
            FoldersListBox.Visibility = Visibility.Collapsed;
            EmptyScanHint.Visibility = Visibility.Visible;
            EmptyScanTitle.Text = Strings.T("Không tìm thấy ảnh hoặc video mới ngoài kho", "No media found outside the vault");
            EmptyScanSub.Text = Strings.T(
                "Các thư mục hệ thống Windows và thư mục kho LocalVault đã được tự động bỏ qua.",
                "Windows system folders and the LocalVault directory were automatically excluded.");
        }
        else if (_visibleRows.Count == 0)
        {
            FoldersListBox.Visibility = Visibility.Collapsed;
            EmptyScanHint.Visibility = Visibility.Visible;
            EmptyScanTitle.Text = Strings.T("Không có thư mục nào khớp từ khóa lọc", "No folders match your filter");
            EmptyScanSub.Text = string.Empty;
        }
        else
        {
            EmptyScanHint.Visibility = Visibility.Collapsed;
            FoldersListBox.Visibility = Visibility.Visible;
        }
    }

    private void FilterFolderBox_TextChanged(object sender, TextChangedEventArgs e) => ApplyFolderFilter();

    private void OnSelectAllClick(object sender, RoutedEventArgs e)
    {
        bool checkAll = ChkSelectAll.IsChecked == true;
        foreach (var row in _visibleRows)
            row.IsSelected = checkAll;
        UpdateSummaryState();
    }

    private void OnFolderItemCheckClick(object sender, RoutedEventArgs e)
    {
        if (_visibleRows.Count > 0)
        {
            bool allChecked = _visibleRows.All(r => r.IsSelected);
            bool noneChecked = _visibleRows.All(r => !r.IsSelected);
            ChkSelectAll.IsChecked = allChecked ? true : (noneChecked ? false : null);
        }
        UpdateSummaryState();
    }

    private void OnImportModeChanged(object sender, RoutedEventArgs e) => UpdateSummaryState();

    private void UpdateMoveModeAvailability(bool sameVolume)
    {
        if (RadMoveMode is null || RadCopyMode is null)
            return;

        RadMoveMode.IsEnabled = sameVolume;
        if (!sameVolume && RadMoveMode.IsChecked == true)
            RadCopyMode.IsChecked = true;
    }

    private void UpdateSummaryState()
    {
        if (ValKpiFolders is null || ValKpiSelected is null || ValKpiSpace is null || BtnStartImport is null)
            return;

        if (_lastResult is null)
        {
            ValKpiFolders.Text = "—";
            ValKpiSelected.Text = Strings.T("0 tệp (0 MB)", "0 files (0 MB)");
            SubKpiDuplicates.Text = Strings.T("Dự kiến trùng: 0 tệp", "Est. duplicates: 0");
            ValKpiSpace.Text = "—";
            SubKpiSpace.Text = Strings.T("Bấm Quét ngay để kiểm tra", "Click Scan now to inspect");
            TxtFooterWarning.Text = string.Empty;
            BtnStartImport.IsEnabled = false;
            return;
        }

        var selectedFolders = _allRows.Where(r => r.IsSelected).ToList();
        int selFiles = selectedFolders.Sum(r => r.Group.TotalFiles);
        long selBytes = selectedFolders.Sum(r => r.Group.TotalBytes);
        int selDups = selectedFolders.Sum(r => r.Group.EstimatedDuplicateCount);

        ValKpiFolders.Text = $"{selectedFolders.Count} / {_allRows.Count}";
        SubKpiFolders.Text = Strings.T(
            $"Đã bỏ qua {_lastResult.SkippedSystemFolderCount} thư mục hệ thống/kho",
            $"Skipped {_lastResult.SkippedSystemFolderCount} system/vault folders");

        ValKpiSelected.Text = Strings.T(
            $"{selFiles:N0} tệp ({DuplicateRowViewModel.FormatHumanFileSize(selBytes)})",
            $"{selFiles:N0} files ({DuplicateRowViewModel.FormatHumanFileSize(selBytes)})");

        SubKpiDuplicates.Text = selDups > 0
            ? Strings.T($"Dự kiến trùng: ~{selDups:N0} tệp (sẽ kiểm tra SHA-256)", $"Est. duplicates: ~{selDups:N0} (SHA-256 verified)")
            : Strings.T("Chưa phát hiện tệp trùng dự kiến", "No estimated duplicates");

        double freeGb = _lastResult.VaultDriveFreeBytes / (1024.0 * 1024.0 * 1024.0);
        ValKpiSpace.Text = $"{freeGb:F2} GB";

        bool useMove = RadMoveMode.IsChecked == true && _lastResult.IsSameVolumeAsVault;
        bool enoughSpace = useMove
            ? _lastResult.HasEnoughSpaceForSameVolumeMove(selBytes)
            : _lastResult.HasEnoughSpaceForCopy(selBytes);

        if (selFiles == 0)
        {
            SubKpiSpace.Text = Strings.T("Hãy tick chọn ít nhất 1 thư mục", "Select at least 1 folder");
            ValKpiSpace.ClearValue(TextBlock.ForegroundProperty);
            TxtFooterWarning.Text = string.Empty;
            BtnStartImport.IsEnabled = false;
        }
        else if (!enoughSpace)
        {
            ValKpiSpace.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            SubKpiSpace.Text = Strings.T("Không đủ chỗ trống cho chế độ Copy!", "Not enough free space for Copy!");
            TxtFooterWarning.Text = _lastResult.IsSameVolumeAsVault
                ? Strings.T("Ổ kho không đủ dung lượng để sao chép thêm. Bạn có thể chọn chế độ 'Di chuyển vào kho' (cùng ổ đĩa) hoặc giảm bớt thư mục.",
                    "Not enough space to copy. Switch to same-drive 'Move into vault' or uncheck some folders.")
                : Strings.T("Ổ kho không đủ dung lượng trống (đã gồm vùng đệm an toàn). Hãy giảm bớt thư mục chọn.",
                    "Not enough free space on vault drive. Please deselect some folders.");
            BtnStartImport.IsEnabled = false;
        }
        else
        {
            ValKpiSpace.Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            SubKpiSpace.Text = useMove
                ? Strings.T("Đủ dung lượng (Di chuyển cùng ổ không tốn thêm chỗ)", "Space OK (Same-drive move uses minimal space)")
                : Strings.T("Đủ dung lượng trống để sao chép an toàn", "Enough free space for safe copy");
            TxtFooterWarning.Text = string.Empty;
            BtnStartImport.IsEnabled = !_isScanning;
        }
    }

    private void OnStartImportClick(object sender, RoutedEventArgs e)
    {
        if (_lastResult is null) return;
        var selectedFolders = _allRows.Where(r => r.IsSelected).ToList();
        if (selectedFolders.Count == 0) return;

        bool useMove = RadMoveMode.IsChecked == true && _lastResult.IsSameVolumeAsVault;
        int totalFiles = selectedFolders.Sum(r => r.Group.TotalFiles);
        long totalBytes = selectedFolders.Sum(r => r.Group.TotalBytes);

        if (useMove)
        {
            bool confirmed = ModernMessageDialog.ShowConfirm(
                owner: this,
                title: Strings.T("Xác nhận Di chuyển cùng ổ đĩa", "Confirm Same-Drive Move"),
                headline: Strings.T(
                    $"Xác nhận di chuyển {totalFiles:N0} tệp ({DuplicateRowViewModel.FormatHumanFileSize(totalBytes)}) từ {selectedFolders.Count} thư mục vào LocalVault?",
                    $"Confirm moving {totalFiles:N0} files ({DuplicateRowViewModel.FormatHumanFileSize(totalBytes)}) from {selectedFolders.Count} folder(s) into LocalVault?"),
                bullets: new[]
                {
                    new ModernDialogBullet(SymbolRegular.Checkmark16, Color.FromRgb(22, 163, 74),
                        Strings.T("Tệp hợp lệ được chuyển vị trí tức thì vào kho và ghi nhật ký an toàn.", "Valid files move atomically into the vault with a move journal.")),
                    new ModernDialogBullet(SymbolRegular.FolderOpen20, Color.FromRgb(71, 85, 105),
                        Strings.T("Tệp bị trùng 100% với kho sẽ được giữ nguyên ở thư mục cũ, không tự xóa.", "Exact duplicate files remain untouched in their original folder.")),
                    new ModernDialogBullet(SymbolRegular.ShieldError20, Color.FromRgb(217, 119, 6),
                        Strings.T("Nếu mất điện giữa chừng, hệ thống tự bảo toàn và khôi phục tệp gốc.", "If power is interrupted mid-move, startup recovery restores the original file."))
                },
                kind: ModernDialogKind.Warning,
                confirmText: Strings.T("Xác nhận di chuyển", "Move files"),
                cancelText: Strings.T("Hủy", "Cancel"));

            if (!confirmed)
                return;
        }

        SelectedFilePaths = selectedFolders.SelectMany(r => r.Group.FilePaths).ToList();
        MoveSourceOnSameVolume = useMove;
        SelectedBatchTitle = selectedFolders.Count == 1
            ? Strings.T($"Quét ổ đĩa: {selectedFolders[0].DisplayPath}", $"Drive Scan: {selectedFolders[0].DisplayPath}")
            : Strings.T($"Quét ổ đĩa ({selectedFolders.Count} thư mục)", $"Drive Scan ({selectedFolders.Count} folders)");

        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        _scanCts?.Cancel();
        DialogResult = false;
        Close();
    }

    private void DriveScannerDialog_Closing(object? sender, CancelEventArgs e)
    {
        _scanCts?.Cancel();
    }
}
