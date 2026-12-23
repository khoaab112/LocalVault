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

public partial class VaultRestoreDialog : Window
{
    private readonly VaultSession _session;
    private readonly List<string> _selectedZipPaths = new();
    private VaultRestorePlan? _currentPlan;
    private int _inspectVersion;
    private CancellationTokenSource? _restoreCts;
    private bool _isRestoring;

    public bool DidModifyVault { get; private set; }

    public VaultRestoreDialog(VaultSession session)
    {
        InitializeComponent();
        _session = session;
        ApplyLocalization();
    }

    private void ApplyLocalization()
    {
        TitleText.Text = Strings.T("Khôi phục sao lưu (.zip / thư mục)", "Restore backup (.zip / folder)");
        Step1Label.Text = Strings.T("1. Chọn thư mục sao lưu hoặc tệp .zip", "1. Choose backup folder or .zip files");
        BtnAddFolder.Content = Strings.T("Chọn thư mục...", "Select folder...");
        BtnAddZips.Content = Strings.T("Chọn tệp .zip...", "Select .zip files...");
        BtnClearZips.Content = Strings.T("Xóa hết", "Clear all");
        EmptyZipHint.Text = Strings.T(
            "Chưa chọn nguồn nào. Bạn có thể chọn thư mục sao lưu đồng bộ hoặc nhiều tệp .zip (kể cả chia nhiều phần part001.zip...) — app tự gộp & bỏ qua phần trùng.",
            "No sources selected. Pick a sync backup folder or multiple .zip parts (part001.zip...) — duplicates are automatically skipped.");

        Step2Label.Text = Strings.T("2. Khi gặp ảnh đã có trong kho", "2. When media already exists");
        TxtKeepTitle.Text = Strings.T("Giữ bản hiện tại trong kho (Khuyên dùng)", "Keep existing vault version (Recommended)");
        TxtKeepDesc.Text = Strings.T(
            "Chỉ thêm ảnh mới và tự sửa file thiếu/hỏng. Không ghi đè mô tả, yêu thích hay ngày chụp đang có.",
            "Only adds missing items and heals damaged files. Never overwrites existing notes, favorites, or dates.");
        TxtNewerTitle.Text = Strings.T("Ưu tiên bản sao lưu mới hơn", "Prefer newer backup metadata");
        TxtNewerDesc.Text = Strings.T(
            "Cập nhật mô tả, yêu thích, vị trí, OCR từ tệp .zip mới hơn. Vẫn giữ nguyên trạng thái Khóa và Thùng rác hiện tại.",
            "Updates descriptions, favorites, places, and OCR from newer backups while preserving current Locked and Trash states.");

        Step3Label.Text = Strings.T("3. Báo cáo xem trước", "3. Preview summary");
        LblNew.Text = Strings.T("Thêm mới", "New items");
        LblHeal.Text = Strings.T("Tự sửa file", "Heal files");
        LblSkip.Text = Strings.T("Đã có sẵn", "Already in vault");
        LblConflict.Text = Strings.T("Khác thông tin", "Differences");

        PreviewNoteText.Text = Strings.T(
            "Trước khi gộp, app sẽ tự lưu 1 bản dự phòng cơ sở dữ liệu (vault.db.pre_restore.bak).",
            "Before merging, a safety snapshot of your current database is saved as vault.db.pre_restore.bak.");
        FooterHintText.Text = Strings.T(
            "App tự sắp xếp các bản sao lưu từ cũ → mới và bỏ qua trùng lặp theo mã băm.",
            "Backups are processed oldest → newest and deduplicated by SHA-256.");
        BtnCancel.Content = Strings.T("Hủy", "Cancel");
        BtnStartRestore.Content = Strings.T("Bắt đầu khôi phục", "Start restore");
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
            DragMove();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_isRestoring)
            Close();
    }

    private void OnPolicyChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _currentPlan is null)
            return;
        UpdatePreviewNote(_currentPlan);
    }

    private void OnAddFolderClick(object sender, RoutedEventArgs e)
    {
        if (_isRestoring) return;

        var dlg = new OpenFolderDialog
        {
            Title = Strings.T(
                "Chọn thư mục sao lưu LocalVault (chứa data/vault.db và media/)",
                "Select LocalVault backup folder (containing data/vault.db and media/)")
        };

        if (dlg.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return;

        string folder = Path.GetFullPath(dlg.FolderName);
        if (!_selectedZipPaths.Contains(folder, StringComparer.OrdinalIgnoreCase))
        {
            _selectedZipPaths.Add(folder);
            RefreshInspectionAsync();
        }
    }

    private void OnAddZipsClick(object sender, RoutedEventArgs e)
    {
        if (_isRestoring) return;

        var ofd = new OpenFileDialog
        {
            Title = Strings.T("Chọn tệp sao lưu LocalVault (.zip)", "Select LocalVault backup (.zip)"),
            Filter = Strings.T("Tệp sao lưu ZIP (*.zip)|*.zip", "ZIP Backup Files (*.zip)|*.zip"),
            Multiselect = true,
            CheckFileExists = true
        };

        if (ofd.ShowDialog(this) != true)
            return;

        bool added = false;
        foreach (string path in ofd.FileNames)
        {
            if (!_selectedZipPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                _selectedZipPaths.Add(path);
                added = true;
            }
        }

        if (added)
            RefreshInspectionAsync();
    }

    private void OnClearZipsClick(object sender, RoutedEventArgs e)
    {
        if (_isRestoring) return;
        _selectedZipPaths.Clear();
        _currentPlan = null;
        RenderZipList(null);
        ResetPreviewCards();
    }

    private void RemoveZipPath(string path)
    {
        if (_isRestoring) return;
        _selectedZipPaths.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        if (_selectedZipPaths.Count == 0)
        {
            _currentPlan = null;
            RenderZipList(null);
            ResetPreviewCards();
        }
        else
        {
            RefreshInspectionAsync();
        }
    }

    private void RefreshInspectionAsync()
    {
        int ver = Interlocked.Increment(ref _inspectVersion);
        var snapshot = _selectedZipPaths.ToList();

        BtnStartRestore.IsEnabled = false;
        BtnClearZips.Visibility = snapshot.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PreviewStatusText.Text = Strings.T("Đang kiểm tra nguồn sao lưu...", "Inspecting backup sources...");
        EmptyZipHint.Visibility = snapshot.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ZipListScroll.Visibility = snapshot.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        _ = Task.Run(async () =>
        {
            VaultRestorePlan? plan = null;
            string? err = null;
            try
            {
                plan = await _session.RestoreService.InspectZipFilesAsync(snapshot).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                err = ex.Message;
            }

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (ver != _inspectVersion || !IsLoaded)
                    return;

                if (err is not null || plan is null)
                {
                    PreviewStatusText.Text = Strings.T("Lỗi kiểm tra", "Inspection failed");
                    PreviewNoteText.Text = err ?? Strings.T("Không đọc được tệp .zip.", "Failed to inspect .zip files.");
                    PreviewNoteText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
                    return;
                }

                _currentPlan = plan;
                RenderZipList(plan);
                RenderPreview(plan);
            });
        });
    }

    private void RenderZipList(VaultRestorePlan? plan)
    {
        ZipListPanel.Children.Clear();
        bool hasAny = _selectedZipPaths.Count > 0;
        EmptyZipHint.Visibility = hasAny ? Visibility.Collapsed : Visibility.Visible;
        ZipListScroll.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;
        BtnClearZips.Visibility = hasAny ? Visibility.Visible : Visibility.Collapsed;

        if (!hasAny || plan is null)
            return;

        foreach (var info in plan.ZipInspections)
        {
            var border = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 7, 6, 7),
                Margin = new Thickness(0, 0, 0, 5),
                Background = info.IsValid
                    ? new SolidColorBrush(Color.FromArgb(20, 16, 185, 129))
                    : new SolidColorBrush(Color.FromArgb(24, 220, 38, 38)),
                BorderBrush = info.IsValid
                    ? new SolidColorBrush(Color.FromArgb(65, 16, 185, 129))
                    : new SolidColorBrush(Color.FromArgb(75, 220, 38, 38)),
                BorderThickness = new Thickness(1)
            };

            var dock = new DockPanel();

            var btnRemove = new Wpf.Ui.Controls.Button
            {
                Icon = new SymbolIcon(SymbolRegular.Dismiss12),
                Appearance = ControlAppearance.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(5),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                IsEnabled = !_isRestoring
            };
            string zipPath = info.ZipPath;
            btnRemove.Click += (_, _) => RemoveZipPath(zipPath);
            DockPanel.SetDock(btnRemove, Dock.Right);
            dock.Children.Add(btnRemove);

            var stack = new StackPanel();
            var topLine = new StackPanel { Orientation = Orientation.Horizontal };
            topLine.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = info.FileName,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 380
            });
            topLine.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = $"  •  {VaultBackupService.FormatSize(info.ZipFileBytes)}",
                FontSize = 11.5,
                Opacity = 0.72,
                VerticalAlignment = VerticalAlignment.Center
            });
            stack.Children.Add(topLine);

            string sub;
            Color subColor;
            if (!info.IsValid)
            {
                sub = info.ErrorMessage ?? Strings.T("Tệp không hợp lệ.", "Invalid backup file.");
                subColor = Color.FromRgb(220, 38, 38);
            }
            else if (info.AlreadyRestoredBefore)
            {
                sub = Strings.T(
                    $"Hợp lệ ({info.MediaCountInZip:N0} mục) • Đã từng khôi phục lúc {info.PreviouslyRestoredDisplay} (sẽ tự bỏ qua phần trùng)",
                    $"Valid ({info.MediaCountInZip:N0} items) • Previously restored {info.PreviouslyRestoredDisplay} (duplicates skipped)");
                subColor = Color.FromRgb(217, 119, 6);
            }
            else
            {
                string dateLabel = info.EffectiveCreatedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
                string scopeLabel = info.Manifest?.Scope ?? "Backup";
                sub = Strings.T(
                    $"Hợp lệ • {info.MediaCountInZip:N0} mục • {scopeLabel} • tạo {dateLabel}",
                    $"Valid • {info.MediaCountInZip:N0} items • {scopeLabel} • created {dateLabel}");
                subColor = Color.FromRgb(22, 163, 74);
            }

            stack.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = sub,
                FontSize = 11.2,
                Foreground = new SolidColorBrush(subColor),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 1, 0, 0)
            });

            dock.Children.Add(stack);
            border.Child = dock;
            ZipListPanel.Children.Add(border);
        }
    }

    private void ResetPreviewCards()
    {
        PreviewStatusText.Text = string.Empty;
        ValNewCount.Text = Strings.T("0 mục", "0 items");
        ValNewDetail.Text = "0 MB";
        ValHealCount.Text = Strings.T("0 file", "0 files");
        ValSkipCount.Text = Strings.T("0 mục", "0 items");
        ValSkipDetail.Text = Strings.T("Bỏ qua chép", "Skipped");
        ValConflictCount.Text = Strings.T("0 mục", "0 items");
        ValConflictDetail.Text = Strings.T("Album / mô tả", "Album / info");
        PreviewNoteText.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
        PreviewNoteText.Text = Strings.T(
            "Trước khi gộp, app sẽ tự lưu 1 bản dự phòng cơ sở dữ liệu (vault.db.pre_restore.bak).",
            "Before merging, a safety snapshot of your current database is saved as vault.db.pre_restore.bak.");
        BtnStartRestore.IsEnabled = false;
    }

    private void RenderPreview(VaultRestorePlan plan)
    {
        PreviewStatusText.Text = Strings.T(
            $"{plan.ValidZipsOldestFirst.Count}/{plan.ZipInspections.Count} tệp hợp lệ",
            $"{plan.ValidZipsOldestFirst.Count}/{plan.ZipInspections.Count} valid");

        ValNewCount.Text = Strings.T($"{plan.TotalNewMediaCount:N0} mục", $"{plan.TotalNewMediaCount:N0} items");
        ValNewDetail.Text = plan.TotalNewMediaCount > 0
            ? $"{plan.NewPhotoCount} ảnh • {plan.NewVideoCount} vid • {plan.NewLivePhotoCount} live ({VaultBackupService.FormatSize(plan.BytesToExtract)})"
            : VaultBackupService.FormatSize(plan.BytesToExtract);

        ValHealCount.Text = Strings.T($"{plan.HealableFileCount:N0} file", $"{plan.HealableFileCount:N0} files");
        ValSkipCount.Text = Strings.T($"{plan.AlreadyPresentCount:N0} mục", $"{plan.AlreadyPresentCount:N0} items");

        if (plan.ExistingInTrashCount > 0 || plan.ExistingLockedCount > 0)
        {
            ValSkipDetail.Text = Strings.T(
                $"Rác: {plan.ExistingInTrashCount} • Khóa: {plan.ExistingLockedCount}",
                $"Trash: {plan.ExistingInTrashCount} • Locked: {plan.ExistingLockedCount}");
        }
        else
        {
            ValSkipDetail.Text = Strings.T("Bỏ qua chép", "Skipped");
        }

        int totalConflicts = plan.MetadataConflictCount + plan.LockedAlbumConflictCount;
        ValConflictCount.Text = Strings.T($"{totalConflicts:N0} mục", $"{totalConflicts:N0} items");
        ValConflictDetail.Text = plan.LockedAlbumConflictCount > 0
            ? Strings.T($"{plan.LockedAlbumConflictCount} album Khóa khác loại", $"{plan.LockedAlbumConflictCount} Locked album conflict")
            : Strings.T("Mô tả / ngày / tim", "Notes / date / fav");

        UpdatePreviewNote(plan);
        BtnStartRestore.IsEnabled = plan.CanRestore && !_isRestoring;
    }

    private void UpdatePreviewNote(VaultRestorePlan plan)
    {
        if (!plan.HasEnoughSpace)
        {
            PreviewNoteText.Foreground = new SolidColorBrush(Color.FromRgb(220, 38, 38));
            PreviewNoteText.Text = Strings.T(
                $"Không đủ dung lượng trống trên ổ kho. Cần {VaultBackupService.FormatSize(plan.BytesToExtract)}, hiện còn {VaultBackupService.FormatSize(plan.DestinationFreeBytes)}.",
                $"Not enough free space on vault drive. Need {VaultBackupService.FormatSize(plan.BytesToExtract)}, available {VaultBackupService.FormatSize(plan.DestinationFreeBytes)}.");
            return;
        }

        var notes = new List<string>();
        if (plan.LockedAlbumConflictCount > 0)
        {
            notes.Add(Strings.T(
                $"Có {plan.LockedAlbumConflictCount} album trùng tên nhưng khác trạng thái Khóa — app sẽ bỏ qua liên kết chéo để bảo vệ ảnh riêng tư.",
                $"{plan.LockedAlbumConflictCount} album(s) share a name with opposite Locked state — cross-linking will be skipped to protect privacy."));
        }
        if (plan.MissingMediaInZipCount > 0)
        {
            notes.Add(Strings.T(
                $"Có {plan.MissingMediaInZipCount} bản ghi thiếu tệp vật lý trong .zip (sẽ được bỏ qua).",
                $"{plan.MissingMediaInZipCount} DB row(s) are missing files inside the .zip and will be skipped."));
        }
        if (plan.MetadataConflictCount > 0)
        {
            notes.Add(RbPreferNewer.IsChecked == true
                ? Strings.T(
                    $"Sẽ cập nhật thông tin khác biệt cho tối đa {plan.MetadataConflictCount} mục theo bản sao lưu mới hơn.",
                    $"Will update differing metadata for up to {plan.MetadataConflictCount} items from newer backup.")
                : Strings.T(
                    $"Giữ nguyên thông tin hiện tại cho {plan.MetadataConflictCount} mục khác biệt.",
                    $"Keeping existing metadata for {plan.MetadataConflictCount} differing items."));
        }
        if (notes.Count == 0)
        {
            notes.Add(Strings.T(
                $"Sẵn sàng! Ổ kho còn trống {VaultBackupService.FormatSize(plan.DestinationFreeBytes)}. App sẽ tự lưu bản dự phòng vault.db.pre_restore.bak trước khi gộp.",
                $"Ready! Free space: {VaultBackupService.FormatSize(plan.DestinationFreeBytes)}. A safety snapshot vault.db.pre_restore.bak is created first."));
        }

        PreviewNoteText.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
        PreviewNoteText.Text = string.Join(" ", notes);
    }

    private async void OnStartRestoreClick(object sender, RoutedEventArgs e)
    {
        if (_isRestoring || _currentPlan is null || !_currentPlan.CanRestore)
            return;

        _isRestoring = true;
        _restoreCts = new CancellationTokenSource();

        SetControlsEnabled(false);
        ProgressPanel.Visibility = Visibility.Visible;
        RestoreProgressBar.Value = 0;
        ProgressPercentText.Text = "0%";
        BtnCancel.Content = Strings.T("Dừng", "Stop");

        var policy = RbPreferNewer.IsChecked == true
            ? RestoreConflictPolicy.PreferNewerBackup
            : RestoreConflictPolicy.KeepExisting;

        var progress = new Progress<VaultRestoreProgress>(p =>
        {
            RestoreProgressBar.Value = p.Percent;
            ProgressPercentText.Text = $"{p.Percent:F0}%";
            ProgressStageText.Text = p.StageText;
            ProgressDetailText.Text = p.CurrentLabel;
        });

        try
        {
            var result = await _session.RestoreService.ExecuteRestoreAsync(
                _currentPlan,
                policy,
                verifyExistingHashes: true,
                progress: progress,
                ct: _restoreCts.Token);

            if (result.WasCancelled)
            {
                ModernMessageDialog.ShowInfo(
                    this,
                    Strings.T("Đã dừng khôi phục", "Restore stopped"),
                    Strings.T("Quá trình khôi phục đã dừng an toàn.", "Restore stopped safely."),
                    bullets: new[]
                    {
                        new ModernDialogBullet(SymbolRegular.Checkmark16, Color.FromRgb(22, 163, 74),
                            Strings.T(
                                "Các tệp đã hoàn tất trước đó vẫn nguyên vẹn.",
                                "Completed batches remain intact.")),
                        new ModernDialogBullet(SymbolRegular.ArrowSync20, Color.FromRgb(26, 115, 232),
                            Strings.T(
                                "Bạn có thể chọn lại tệp .zip bất kỳ lúc nào — app sẽ tự bỏ qua phần đã thêm.",
                                "Re-run anytime — already-restored items will be skipped."))
                    },
                    kind: ModernDialogKind.Info,
                    okText: Strings.T("Đóng", "Close"));
            }
            else
            {
                DidModifyVault = result.TotalNewAdded > 0 || result.FilesHealed > 0 || result.MetadataUpdated > 0 || result.AlbumsMerged > 0;
                var bullets = new List<ModernDialogBullet>
                {
                    new(SymbolRegular.Add16, Color.FromRgb(16, 185, 129),
                        Strings.T(
                            $"Đã thêm mới: {result.TotalNewAdded:N0} mục ({result.NewPhotosAdded} ảnh, {result.NewVideosAdded} video, {result.NewLivePhotosAdded} Live)",
                            $"Added: {result.TotalNewAdded:N0} items ({result.NewPhotosAdded} photos, {result.NewVideosAdded} videos, {result.NewLivePhotosAdded} Live)")),
                    new(SymbolRegular.Wrench20, Color.FromRgb(59, 130, 246),
                        Strings.T(
                            $"Đã tự sửa file thiếu/hỏng: {result.FilesHealed:N0} • Bỏ qua trùng có sẵn: {result.SkippedAlreadyPresent:N0}",
                            $"Healed missing/corrupt: {result.FilesHealed:N0} • Skipped existing: {result.SkippedAlreadyPresent:N0}")),
                    new(SymbolRegular.Folder20, Color.FromRgb(100, 116, 139),
                        Strings.T(
                            $"Album gộp mới: {result.AlbumsMerged:N0} • Cập nhật thông tin: {result.MetadataUpdated:N0}",
                            $"New albums merged: {result.AlbumsMerged:N0} • Metadata updated: {result.MetadataUpdated:N0}")),
                    new(SymbolRegular.ShieldCheckmark20, Color.FromRgb(22, 163, 74),
                        Strings.T(
                            "Bản dự phòng DB trước khi gộp: data/vault.db.pre_restore.bak",
                            "Pre-restore DB snapshot: data/vault.db.pre_restore.bak"))
                };

                if (result.HashMismatchSkipped > 0 || result.LockedAlbumConflicts > 0 || result.MissingInZip > 0)
                {
                    bullets.Add(new ModernDialogBullet(SymbolRegular.Warning20, Color.FromRgb(217, 119, 6),
                        Strings.T(
                            $"Lưu ý: {result.HashMismatchSkipped} file sai mã băm, {result.LockedAlbumConflicts} album Khóa xung đột, {result.MissingInZip} file thiếu trong ZIP.",
                            $"Note: {result.HashMismatchSkipped} hash mismatch, {result.LockedAlbumConflicts} Locked album conflict, {result.MissingInZip} missing in ZIP.")));
                }

                ModernMessageDialog.ShowInfo(
                    this,
                    Strings.T("Khôi phục hoàn tất", "Restore complete"),
                    Strings.T("Đã gộp dữ liệu từ tệp sao lưu .zip thành công!", "Backup .zip data merged successfully!"),
                    bullets: bullets,
                    kind: ModernDialogKind.Success,
                    okText: Strings.T("Hoàn tất", "Done"),
                    subtitle: Strings.T($"Thời gian: {result.Duration.TotalSeconds:F1} giây", $"Duration: {result.Duration.TotalSeconds:F1} s"));

                DialogResult = true;
                Close();
                return;
            }
        }
        catch (Exception ex)
        {
            ModernMessageDialog.ShowError(
                this,
                Strings.T($"Không thể hoàn tất khôi phục từ .zip:\n{ex.Message}", $"Could not finish restoring from .zip:\n{ex.Message}"),
                Strings.T("Lỗi khôi phục", "Restore failed"));
        }
        finally
        {
            _isRestoring = false;
            _restoreCts?.Dispose();
            _restoreCts = null;
            SetControlsEnabled(true);
            BtnCancel.Content = Strings.T("Đóng", "Close");
        }
    }

    private void SetControlsEnabled(bool enabled)
    {
        BtnAddZips.IsEnabled = enabled;
        BtnClearZips.IsEnabled = enabled;
        RbKeepExisting.IsEnabled = enabled;
        RbPreferNewer.IsEnabled = enabled;
        BtnHeaderClose.IsEnabled = enabled;
        BtnStartRestore.IsEnabled = enabled && _currentPlan is { CanRestore: true };
    }

    private void OnCancelOrCloseClick(object sender, RoutedEventArgs e)
    {
        if (_isRestoring)
        {
            _restoreCts?.Cancel();
            ProgressStageText.Text = Strings.T("Đang dừng an toàn...", "Stopping safely...");
            return;
        }
        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (!_isRestoring)
            Close();
    }
}
