using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using LocalVault.App.Controls;
using LocalVault.App.Dialogs;
using LocalVault.App.Localization;
using LocalVault.App.Timeline;
using LocalVault.Core;
using LocalVault.Core.Import;
using LocalVault.Core.Media;
using LocalVault.Core.Models;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using Path = System.IO.Path;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;
using TextBlock = System.Windows.Controls.TextBlock;

namespace LocalVault.App;

public sealed class DuplicateRowViewModel
{
    public DuplicateCandidate Candidate { get; }
    public BitmapImage? Thumbnail { get; }
    public string IncomingOriginalName => Candidate.IncomingOriginalName;
    public string MatchBadgeText => Candidate.MatchType == DuplicateMatchType.ExactSha256
        ? "Trùng 100% • SHA-256"
        : $"Tương tự {Candidate.SimilarityPercent:F0}%";
    public Brush BadgeBackground => Candidate.MatchType == DuplicateMatchType.ExactSha256
        ? new SolidColorBrush(Color.FromRgb(220, 252, 231))
        : new SolidColorBrush(Color.FromRgb(254, 243, 199));
    public Brush BadgeForeground => Candidate.MatchType == DuplicateMatchType.ExactSha256
        ? new SolidColorBrush(Color.FromRgb(21, 128, 61))
        : new SolidColorBrush(Color.FromRgb(180, 83, 9));
    public string SizeText { get; }
    public Visibility VideoBadgeVisibility { get; }
    public string DurationText { get; }

    public DuplicateRowViewModel(DuplicateCandidate candidate, BitmapImage? thumbnail)
    {
        Candidate = candidate;
        Thumbnail = thumbnail;
        SizeText = FormatHumanFileSize(candidate.IncomingFileSize);

        bool isVideo = candidate.ExistingMedia?.MediaType == MediaKind.Video;
        VideoBadgeVisibility = isVideo ? Visibility.Visible : Visibility.Collapsed;
        DurationText = FormatShortDuration(candidate.ExistingMedia?.DurationMs);
    }

    public static string FormatHumanFileSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        if (bytes >= 1024L * 1024)
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{Math.Max(1, bytes / 1024.0):F0} KB";
    }

    public static string FormatShortDuration(long? ms)
    {
        if (!ms.HasValue || ms.Value <= 0) return "0:00";
        var ts = TimeSpan.FromMilliseconds(ms.Value);
        return ts.Hours > 0 ? $"{ts.Hours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes}:{ts.Seconds:D2}";
    }
}

public sealed class QueueTaskRowViewModel : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public Guid TaskId { get; }
    public QueuedImportTask Task { get; private set; }
    public string Title => Task.Title;
    public string StatusBadge { get; private set; } = string.Empty;
    public Brush BadgeBackground { get; private set; } = Brushes.Transparent;
    public Brush BadgeForeground { get; private set; } = Brushes.Gray;
    public string DetailLine { get; private set; } = string.Empty;
    public string MetricsLine { get; private set; } = string.Empty;
    public Visibility MetricsVisibility => string.IsNullOrWhiteSpace(MetricsLine) ? Visibility.Collapsed : Visibility.Visible;
    public double ProgressPercent { get; private set; }
    public bool IsIndeterminate { get; private set; }
    public Visibility ProgressVisibility { get; private set; }
    public Visibility CancelButtonVisibility { get; private set; }
    public Visibility RetryButtonVisibility { get; private set; }
    public Visibility ReportButtonVisibility { get; private set; }

    public QueueTaskRowViewModel(QueuedImportTask task)
    {
        Task = task;
        TaskId = task.TaskId;
        RefreshFrom(task);
    }

    public void RefreshFrom(QueuedImportTask task)
    {
        Task = task;
        ProgressPercent = task.ProgressPercent;
        IsIndeterminate = task.Status == QueueTaskStatus.Validating || (task.Status == QueueTaskStatus.Running && task.TotalFiles <= 0 && task.TotalBytes <= 0);

        ProgressVisibility = task.Status is QueueTaskStatus.Running or QueueTaskStatus.Paused or QueueTaskStatus.Validating
            ? Visibility.Visible
            : Visibility.Collapsed;
        CancelButtonVisibility = task.Status is QueueTaskStatus.Queued or QueueTaskStatus.Validating or QueueTaskStatus.Running or QueueTaskStatus.Paused
            ? Visibility.Visible
            : Visibility.Collapsed;
        RetryButtonVisibility = task.Status is QueueTaskStatus.Failed or QueueTaskStatus.Cancelled
            ? Visibility.Visible
            : Visibility.Collapsed;
        ReportButtonVisibility = task.Report is not null || !string.IsNullOrWhiteSpace(task.ErrorMessage)
            ? Visibility.Visible
            : Visibility.Collapsed;

        StatusBadge = task.Status switch
        {
            QueueTaskStatus.Queued => Strings.T("Đang chờ", "Queued"),
            QueueTaskStatus.Validating => Strings.T("Đang kiểm tra", "Validating"),
            QueueTaskStatus.Running => Strings.T(
                $"Đang nhập ({task.ProcessedFiles}/{Math.Max(1, task.TotalFiles)} • {task.ProgressPercent:F0}%)",
                $"Importing ({task.ProcessedFiles}/{Math.Max(1, task.TotalFiles)} • {task.ProgressPercent:F0}%)"),
            QueueTaskStatus.Paused => Strings.T("Đang tạm dừng", "Paused"),
            QueueTaskStatus.Completed => Strings.T("Hoàn tất", "Completed"),
            QueueTaskStatus.CompletedWithWarnings => Strings.T("Hoàn tất (lưu ý)", "Completed (warnings)"),
            QueueTaskStatus.Failed => Strings.T("Lỗi", "Failed"),
            QueueTaskStatus.Cancelled => Strings.T("Đã hủy", "Cancelled"),
            _ => task.Status.ToString()
        };

        (Color bg, Color fg) = task.Status switch
        {
            QueueTaskStatus.Running => (Color.FromRgb(219, 234, 254), Color.FromRgb(29, 78, 216)),
            QueueTaskStatus.Validating => (Color.FromRgb(224, 242, 254), Color.FromRgb(3, 105, 161)),
            QueueTaskStatus.Paused => (Color.FromRgb(254, 243, 199), Color.FromRgb(180, 83, 9)),
            QueueTaskStatus.Completed => (Color.FromRgb(220, 252, 231), Color.FromRgb(21, 128, 61)),
            QueueTaskStatus.CompletedWithWarnings => (Color.FromRgb(255, 237, 213), Color.FromRgb(194, 65, 12)),
            QueueTaskStatus.Failed => (Color.FromRgb(254, 226, 226), Color.FromRgb(185, 28, 28)),
            _ => (Color.FromRgb(241, 245, 249), Color.FromRgb(71, 85, 105))
        };
        BadgeBackground = new SolidColorBrush(bg);
        BadgeForeground = new SolidColorBrush(fg);

        if (task.Status is QueueTaskStatus.Running or QueueTaskStatus.Paused && task.TotalBytes > 0)
        {
            string doneStr = DuplicateRowViewModel.FormatHumanFileSize(task.ProcessedBytes);
            string totalStr = DuplicateRowViewModel.FormatHumanFileSize(task.TotalBytes);
            string speedStr = task.BytesPerSecond > 1024
                ? $" • {task.BytesPerSecond / (1024.0 * 1024.0):F1} MB/s"
                : string.Empty;
            string etaStr = task.EstimatedRemaining.HasValue && task.EstimatedRemaining.Value.TotalSeconds >= 1
                ? $" • Còn ~{FormatEta(task.EstimatedRemaining.Value)}"
                : string.Empty;
            MetricsLine = $"{doneStr} / {totalStr}{speedStr}{etaStr}";
        }
        else
        {
            MetricsLine = string.Empty;
        }

        if (task.Status is QueueTaskStatus.Running or QueueTaskStatus.Paused or QueueTaskStatus.Validating)
        {
            DetailLine = string.IsNullOrWhiteSpace(task.CurrentFileName)
                ? Strings.T("Đang chuẩn bị...", "Preparing...")
                : task.CurrentFileName;
        }
        else if (task.Report is { } r)
        {
            DetailLine = Strings.T(
                $"Nhập mới: {r.ImportedCount} • Trùng chờ duyệt: {r.DuplicatePendingCount} • Bị loại: {r.RejectedInvalidCount} • Lỗi: {r.FailedCount}",
                $"Imported: {r.ImportedCount} • Duplicates: {r.DuplicatePendingCount} • Rejected: {r.RejectedInvalidCount} • Failed: {r.FailedCount}");
        }
        else if (!string.IsNullOrWhiteSpace(task.ErrorMessage))
        {
            DetailLine = task.ErrorMessage;
        }
        else
        {
            DetailLine = Strings.T($"{task.SourcePaths.Count} nguồn đang chờ xử lý tuần tự...", $"{task.SourcePaths.Count} source(s) waiting in queue...");
        }

        NotifyAll();
    }

    private void NotifyAll()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
    }

    private static string FormatEta(TimeSpan eta)
    {
        if (eta.TotalHours >= 1)
            return $"{(int)eta.TotalHours} giờ {eta.Minutes} phút";
        if (eta.TotalMinutes >= 1)
            return $"{eta.Minutes} phút {eta.Seconds} giây";
        return $"{Math.Max(1, (int)Math.Ceiling(eta.TotalSeconds))} giây";
    }
}

public partial class MainWindow : FluentWindow
{
    private readonly VaultSession _session;
    private readonly ObservableCollection<TimelineRowViewModel> _timelineRows = new();
    private readonly ObservableCollection<DuplicateRowViewModel> _duplicates = new();
    private List<DuplicateRowViewModel> _allDuplicateRows = new();
    private string _dupSortMode = "size_desc";
    private readonly ObservableCollection<Album> _albums = new();
    private readonly ObservableCollection<QueueTaskRowViewModel> _queueRows = new();
    private readonly LruThumbnailCache _thumbCache = new(capacity: 600);
    private readonly SemaphoreSlim _thumbLoadConcurrency = new(2, 2); // 2 luồng đọc tuần tự nhẹ nhàng cho HDD cơ
    private int _mediaLoadVersion;
    private int _timelineGeneration;
    private string _lastScrubberLabelText = string.Empty;

    private List<MediaItem> _currentMediaItems = new();
    private TimelineBuildResult _currentTimeline = new();
    private readonly HashSet<long> _selectedMediaIds = new();
    private long? _lastSelectedMediaId;
    private bool _isDraggingScrubber;
    private double _lastLayoutWidth;
    private double _targetRowHeight = 204.0;
    private string _quickFilter = "all";
    private readonly DispatcherTimer _hidePillTimer;
    private readonly DispatcherTimer _resizeRebuildTimer;

    private string _currentSection = "library";
    private long? _selectedAlbumId;
    private string _albumSortMode = "newest";
    private MediaItem? _viewingMedia;
    private string? _viewingDirectPathOverride;
    private bool _initializingSettings = true;
    private bool _isTrashPurging;

    private LibVLC? _libVlc;
    private readonly SemaphoreSlim _libVlcInitLock = new(1, 1);
    private readonly SemaphoreSlim _vlcOpLock = new(1, 1);
    private MediaPlayer? _vlcPlayer;
    private volatile int _vlcPlaybackVersion;
    private volatile bool _vlcIsLiveClip;
    private string? _activeLiveVideoPath;
    private string? _tempExtractedMotionMp4;
    private bool _isPlayingLiveClip;
    private int _viewerOpenVersion;
    private double _viewerZoom = 1.0;
    private double _activeVideoAspectWidth;
    private double _activeVideoAspectHeight;
    private bool _isSeekingVideo;
    private double _seekRatio;
    private double _videoVolume = 100.0;
    private bool _isDraggingVolume;
    private bool _isVideoMuted;
    private float _videoSpeed = 1.0f;
    private bool _needsGridRefreshOnViewerClose;
    private WindowState _preFullscreenState = WindowState.Normal;
    private readonly DispatcherTimer _videoProgressTimer;
    private readonly DispatcherTimer _viewerIdleTimer;
    private DateTime _lastViewerActivityUtc = DateTime.UtcNow;
    private NativePoint _lastCursorPos;
    private bool _viewerChromeFaded;
    private bool _isImmersiveChromeHidden;
    private int _immersiveTransitionVersion;
    private bool _wasLeftMouseDown;
    private int _stageClickCount;
    private DateTime _lastStageClickUtc = DateTime.MinValue;
    private DateTime _lastStageClickDedupUtc = DateTime.MinValue;
    private NativePoint _lastStageClickPos;
    private DateTime _stageClickIgnoreUntilUtc = DateTime.MinValue;
    private bool _isPanningZoomedImage;
    private Point _panStartMousePos;
    private double _panStartHOffset;
    private double _panStartVOffset;
    private readonly DispatcherTimer _viewerToastTimer;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private const int VK_LBUTTON = 0x01;

    public MainWindow(VaultSession session)
    {
        InitializeComponent();
        _session = session;

        _hidePillTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        _hidePillTimer.Tick += (_, _) =>
        {
            _hidePillTimer.Stop();
            if (!_isDraggingScrubber)
            {
                ScrubberFloatingPill.Visibility = Visibility.Collapsed;
                ScrubberActiveBlueIndicator.Visibility = Visibility.Collapsed;
            }
        };

        _resizeRebuildTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _resizeRebuildTimer.Tick += (_, _) =>
        {
            _resizeRebuildTimer.Stop();
            RebuildTimelineLayout();
        };

        _videoProgressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _videoProgressTimer.Tick += VideoProgressTimer_Tick;

        _viewerIdleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(25) };
        _viewerIdleTimer.Tick += ViewerIdleTimer_Tick;

        _viewerToastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2600) };
        _viewerToastTimer.Tick += (_, _) =>
        {
            _viewerToastTimer.Stop();
            ViewerTopToastPill.Visibility = Visibility.Collapsed;
        };

        NativeVideoHost.VideoClicked += OnNativeVideoHostClicked;

        TimelineListBox.ItemsSource = _timelineRows;
        DuplicatesListBox.ItemsSource = _duplicates;
        QueueListBox.ItemsSource = _queueRows;

        VaultRootLabel.Text = $"Vault: {_session.Paths.VaultRoot}";
        UpdateSidebarDriveCard();
        InitSettingsControls();
        ApplyLocalization();

        _session.ImportQueue.QueueUpdated += OnImportQueueUpdated;
        _session.ImportQueue.TaskProgressDelta += OnImportTaskProgressDelta;
        _session.ImportQueue.TaskFinished += OnImportTaskFinished;
        _session.AiScanner.ProgressChanged += OnAiProgressChanged;
        _session.AiScanner.ScanCompleted += OnAiScanCompleted;
        _session.DocumentScanner.ProgressChanged += OnDocOcrProgressChanged;
        _session.DocumentScanner.ScanCompleted += OnDocOcrScanCompleted;
        _session.TakeoutInboxWatcher.StatusMessage += OnInboxWatcherStatusMessage;

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        KeyDown += MainWindow_KeyDown;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        EnsureWindowChromeDragAndResize();
        RefreshCurrentView();
        _session.TakeoutInboxWatcher.Start();

        // Khởi tạo sẵn LibVLC âm thầm ở background ngay khi mở app -> mở video đầu tiên chạy tức thì!
        _ = EnsureLibVlcAsync();

        // Báo cáo nếu có Crash Recovery vừa chạy lúc mở kho
        var rec = _session.StartupRecoveryReport;
        if (rec.DeletedTempPartFiles > 0 || rec.RecoveredOrphanedRecords > 0 || rec.InterruptedJobsMarked > 0)
        {
            StatusText.Text = Strings.T(
                $"Đã đối soát sau phiên gián đoạn: dọn {rec.DeletedTempPartFiles} tệp .part, khôi phục {rec.RecoveredOrphanedRecords} bản ghi.",
                $"Startup recovery completed: cleaned {rec.DeletedTempPartFiles} .part files, reconciled {rec.RecoveredOrphanedRecords} records.");
        }

        // Không bao giờ tự xóa rác! Nếu người dùng bật tùy chọn nhắc, chỉ báo nhẹ trên thanh trạng thái.
        if (_session.Config.AutoEmptyTrashAfter30Days)
        {
            int expired = _session.TrashCleanup.CountExpiredItems(_session.Config.TrashRetentionDays);
            if (expired > 0)
            {
                StatusText.Text = Strings.T(
                    $"Lưu ý: Có {expired} tệp trong Thùng rác đã quá {_session.Config.TrashRetentionDays} ngày (mở Thùng rác để kiểm tra & xác nhận nếu muốn xóa).",
                    $"Notice: {expired} item(s) in Trash are over {_session.Config.TrashRetentionDays} days old (open Trash to review).");
            }
        }
        // Nếu phiên trước bị tắt ngang khi còn hàng đợi đang dở -> hỏi người dùng có muốn tiếp tục không!
        var recovered = _session.ImportQueue.RecoveredTasks;
        if (recovered.Count > 0)
        {
            string previewList = string.Join("\n• ", recovered.Take(4).Select(r => r.Title));
            if (recovered.Count > 4)
                previewList += $"\n• ... (+{recovered.Count - 4} đợt khác)";

            var ask = MessageBox.Show(
                Strings.T(
                    $"Phát hiện {recovered.Count} đợt nhập chưa hoàn tất từ phiên trước:\n• {previewList}\n\nBạn có muốn xếp lại vào hàng đợi để tiếp tục ngay không?",
                    $"Found {recovered.Count} unfinished import batch(es) from the previous session:\n• {previewList}\n\nDo you want to resume them now?"),
                Strings.T("Khôi phục hàng đợi nhập — LocalVault", "Resume Import Queue — LocalVault"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (ask == MessageBoxResult.Yes)
            {
                int resumed = _session.ImportQueue.ResumeRecoveredTasks();
                StatusText.Text = Strings.T($"Đã khôi phục {resumed} đợt nhập vào hàng đợi.", $"Resumed {resumed} batch(es) into queue.");
            }
            else
            {
                _session.ImportQueue.DismissRecoveredTasks();
            }
        }

        if (recovered.Count == 0)
        {
            // Chủ động quét AI cho các mục mới/chưa quét sau khi mở app ổn định 3 giây (chỉ khi không bận import)
            ScheduleProactiveAiAutoScan(delayMs: 3000);
        }

        await Task.CompletedTask;
    }

    private void EnsureWindowChromeDragAndResize()
    {
        try
        {
            var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(this);
            if (chrome is not null)
            {
                if (chrome.CaptionHeight < 36)
                    chrome.CaptionHeight = 36;
                if (chrome.ResizeBorderThickness.Left < 6)
                    chrome.ResizeBorderThickness = new Thickness(6);
            }

            // Đảm bảo các nút Thu nhỏ / Phóng to / Đóng trên TitleBar luôn nhận click khi CaptionHeight = 36
            MarkButtonsHitTestVisibleInChrome(AppTitleBar);
        }
        catch { }
    }

    private static void MarkButtonsHitTestVisibleInChrome(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is System.Windows.Controls.Primitives.ButtonBase btn)
            {
                System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(btn, true);
            }
            MarkButtonsHitTestVisibleInChrome(child);
        }
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        var cur = source;
        while (cur is not null)
        {
            if (cur is System.Windows.Controls.Primitives.ButtonBase)
                return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void AppTitleBar_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsInsideButton(e.OriginalSource as DependencyObject))
            return;

        if (e.ClickCount == 2)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            e.Handled = true;
            return;
        }

        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try
            {
                if (WindowState == WindowState.Maximized)
                {
                    var mouseScreen = PointToScreen(e.GetPosition(this));
                    var dpi = VisualTreeHelper.GetDpi(this);
                    double ratioX = ActualWidth > 1 ? e.GetPosition(this).X / ActualWidth : 0.5;
                    WindowState = WindowState.Normal;
                    Left = (mouseScreen.X / dpi.DpiScaleX) - RestoreBounds.Width * ratioX;
                    Top = Math.Max(0, (mouseScreen.Y / dpi.DpiScaleY) - 18);
                }
                DragMove();
            }
            catch { }
        }
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        var qSnap = _session.ImportQueue.GetSnapshot();
        if (qSnap.IsBusy)
        {
            int remaining = qSnap.PendingCount + (qSnap.ActiveTask is not null ? 1 : 0);
            var confirm = MessageBox.Show(
                Strings.T(
                    $"Hàng đợi đang nhập dữ liệu vào ổ cứng (còn {remaining} đợt).\n\nNếu thoát ngay bây giờ, đợt đang chạy sẽ dừng an toàn (không hỏng file) và danh sách chờ được lưu lại để tiếp tục ở lần mở sau.\n\nBạn có chắc chắn muốn đóng LocalVault không?",
                    $"Import queue is still busy ({remaining} batch(es) remaining).\n\nIf you exit now, unfinished batches will be saved so you can resume next time.\n\nAre you sure you want to close LocalVault?"),
                Strings.T("Hàng đợi đang chạy — LocalVault", "Import Queue Active — LocalVault"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);

            if (confirm != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }

        _session.ImportQueue.QueueUpdated -= OnImportQueueUpdated;
        _session.ImportQueue.TaskProgressDelta -= OnImportTaskProgressDelta;
        _session.ImportQueue.TaskFinished -= OnImportTaskFinished;
        _session.AiScanner.ProgressChanged -= OnAiProgressChanged;
        _session.AiScanner.ScanCompleted -= OnAiScanCompleted;
        _session.DocumentScanner.ProgressChanged -= OnDocOcrProgressChanged;
        _session.DocumentScanner.ScanCompleted -= OnDocOcrScanCompleted;
        _session.TakeoutInboxWatcher.StatusMessage -= OnInboxWatcherStatusMessage;
        _session.TakeoutInboxWatcher.Stop();
        Interlocked.Increment(ref _viewerOpenVersion);
        DisposeVlcOnClosing();
        CleanupTempLivePreview();
    }

    private void MainWindow_KeyDown(object sender, KeyEventArgs e)
    {
        if (ViewerOverlay.Visibility != Visibility.Visible)
        {
            if (e.Key == Key.F5 && !SearchBox.IsFocused)
            {
                RefreshCurrentView();
                e.Handled = true;
                return;
            }

            // Phím tắt cho chế độ chọn nhiều ảnh/video (Multi-select)
            if (_selectedMediaIds.Count > 0 && !SearchBox.IsFocused)
            {
                if (e.Key == Key.Escape)
                {
                    ClearSelection();
                    e.Handled = true;
                }
                else if (e.Key == Key.Delete)
                {
                    OnBulkTrashClick(this, new RoutedEventArgs());
                    e.Handled = true;
                }
                else if (e.Key == Key.D && Keyboard.Modifiers == ModifierKeys.Shift)
                {
                    OnBulkDownloadClick(this, new RoutedEventArgs());
                    e.Handled = true;
                }
                else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Shift)
                {
                    OnBulkArchiveClick(this, new RoutedEventArgs());
                    e.Handled = true;
                }
            }
            return;
        }

        WakeViewerChrome();

        if (e.Key == Key.Escape)
        {
            if (_isImmersiveChromeHidden)
            {
                ExitImmersiveFullView();
                e.Handled = true;
                return;
            }
            if (WindowState == WindowState.Maximized && _preFullscreenState == WindowState.Normal && ViewerOverlay.Visibility == Visibility.Visible)
                WindowState = WindowState.Normal;
            CloseViewer();
            e.Handled = true;
        }
        else if (e.Key == Key.Right && !InfoDescriptionBox.IsFocused)
        {
            NavigateViewerByOffset(1);
            e.Handled = true;
        }
        else if (e.Key == Key.Left && !InfoDescriptionBox.IsFocused)
        {
            NavigateViewerByOffset(-1);
            e.Handled = true;
        }
        else if (e.Key == Key.I && !InfoDescriptionBox.IsFocused)
        {
            OnViewerInfoToggleClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Shift && !InfoDescriptionBox.IsFocused)
        {
            OnViewerArchiveClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if ((e.Key == Key.Space || e.Key == Key.K) && !InfoDescriptionBox.IsFocused && _viewingMedia?.MediaType == MediaKind.Video)
        {
            OnVideoPlayPauseClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.M && !InfoDescriptionBox.IsFocused && _viewingMedia?.MediaType == MediaKind.Video)
        {
            OnVideoMuteClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.F && !InfoDescriptionBox.IsFocused)
        {
            OnViewerFullscreenClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void InitSettingsControls()
    {
        _initializingSettings = true;
        ThemeCombo.SelectedIndex = string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        LanguageCombo.SelectedIndex = string.Equals(_session.Config.Language, "en", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        ProtectReadOnlyCheckBox.IsChecked = _session.Config.ProtectOriginalMediaReadOnly;
        AutoTrashCheckBox.IsChecked = _session.Config.AutoEmptyTrashAfter30Days;
        AutoScanAiCheckBox.IsChecked = _session.Config.AutoScanAiAfterImport;
        AutoDeleteTakeoutZipCheckBox.IsChecked = _session.Config.AutoDeleteVerifiedTakeoutZip;
        TakeoutInboxPathBox.Text = _session.TakeoutInboxWatcher.InboxDirectory;

        // Khôi phục trạng thái Đóng / Mở mục KHÁM PHÁ đã lưu cục bộ trong config/settings.json
        bool exploreExpanded = _session.Config.IsExploreExpanded;
        ExploreDropdownPanel.Visibility = exploreExpanded ? Visibility.Visible : Visibility.Collapsed;
        ExploreChevronIcon.Symbol = exploreExpanded ? SymbolRegular.ChevronDown20 : SymbolRegular.ChevronRight20;

        _initializingSettings = false;
    }

    private void ApplyLocalization()
    {
        NavGroupMain.Text = Strings.T("CHÍNH", "MAIN");
        NavGroupCategories.Text = Strings.T("PHÂN LOẠI", "CATEGORIES");
        NavGroupExplore.Text = Strings.T("KHÁM PHÁ", "EXPLORE");
        NavGroupManage.Text = Strings.T("QUẢN LÝ", "MANAGE");

        TxtNavLibrary.Text = Strings.T("Thư viện", "Library");
        TxtNavFavorites.Text = Strings.T("Yêu thích", "Favorites");
        TxtNavRecent.Text = Strings.T("Mới thêm gần đây", "Recently Added");

        TxtNavPhotosOnly.Text = Strings.T("Ảnh", "Photos");
        TxtNavVideos.Text = Strings.T("Video", "Videos");
        TxtNavLivePhotos.Text = Strings.T("Ảnh động", "Live Photos");

        TxtNavAlbums.Text = Strings.T("Albums", "Albums");
        TxtNavDocuments.Text = Strings.T("Tài liệu", "Documents");
        TxtNavScreenshots.Text = Strings.T("Screenshots", "Screenshots");
        TxtNavPeople.Text = Strings.T("Người", "People");
        TxtNavPets.Text = Strings.T("Thú cưng", "Pets");
        TxtNavPlaces.Text = Strings.T("Địa điểm", "Places");
        TxtNavArchive.Text = Strings.T("Lưu trữ", "Archive");

        TxtNavQueue.Text = Strings.T("Hàng đợi", "Queue");
        TxtNavDuplicates.Text = Strings.T("Trùng lặp", "Duplicates");
        TxtNavLocked.Text = Strings.T("Locked Folder", "Locked Folder");
        TxtNavTrash.Text = Strings.T("Thùng rác", "Trash");
        TxtNavSettings.Text = Strings.T("Cài đặt", "Settings");

        BtnTopCreate.Content = Strings.T("Tạo", "Create");
        BtnImportFolder.Content = Strings.T("Import Thư mục", "Import Folder");
        BtnImportTakeout.Content = Strings.T("Import Google Takeout (.zip)", "Import Google Takeout (.zip)");
        DropOverlayTitle.Text = Strings.T(
            "Thả tệp hoặc thư mục vào đây để xếp vào hàng đợi nhập",
            "Drop files or folders here to add to import queue");
        DropOverlaySubtitle.Text = Strings.T(
            "Có thể kéo thả nhiều đợt liên tiếp • Tự động kiểm tra định dạng, SHA-256 & xử lý tuần tự bảo vệ HDD",
            "Multiple consecutive drops supported • Auto format & SHA-256 validation, sequential HDD-safe queue");
        SearchBox.PlaceholderText = Strings.T(
            "Tìm theo tên tệp, năm (2024), thiết bị, mô tả...",
            "Search by filename, year (2024), camera, description...");

        UpdateDuplicateBadge();
        ApplyQueueSnapshot(_session.ImportQueue.GetSnapshot());
    }

    private void UpdateDuplicateBadge()
    {
        int pending = _session.Repository.GetSummaryCounts().PendingDuplicateCount;
        BadgeDupText.Text = pending.ToString();
        BadgeDupBorder.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSidebarDriveCard()
    {
        try
        {
            string? root = Path.GetPathRoot(_session.Paths.VaultRoot);
            if (!string.IsNullOrEmpty(root))
            {
                var d = new DriveInfo(root);
                if (d.IsReady && d.TotalSize > 0)
                {
                    double freeGb = d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                    double totalGb = d.TotalSize / (1024.0 * 1024.0 * 1024.0);
                    double usedPct = Math.Clamp((double)(d.TotalSize - d.AvailableFreeSpace) / d.TotalSize * 100.0, 2.0, 100.0);

                    VaultDriveFreeLabel.Text = Strings.T($"{freeGb:F1} GB trống / {totalGb:F1} GB", $"{freeGb:F1} GB free / {totalGb:F1} GB");
                    SidebarDriveUsedCol.Width = new GridLength(usedPct, GridUnitType.Star);
                    SidebarDriveFreeCol.Width = new GridLength(Math.Max(0.1, 100.0 - usedPct), GridUnitType.Star);
                }
            }
        }
        catch { }
    }

    private void UpdateActiveNavHighlight()
    {
        Wpf.Ui.Controls.Button[] navButtons =
        {
            BtnNavLibrary, BtnNavFavorites, BtnNavRecent,
            BtnNavPhotosOnly, BtnNavVideos, BtnNavLivePhotos,
            BtnNavAlbums, BtnNavDocuments, BtnNavScreenshots, BtnNavPeople, BtnNavPets, BtnNavPlaces, BtnNavArchive,
            BtnNavQueue, BtnNavDuplicates, BtnNavLocked, BtnNavTrash, BtnNavSettings
        };

        bool isLight = string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase);
        var activeBg = new SolidColorBrush(isLight ? Color.FromArgb(26, 26, 115, 232) : Color.FromArgb(42, 56, 189, 248));
        var activeFg = new SolidColorBrush(isLight ? Color.FromRgb(26, 115, 232) : Color.FromRgb(125, 211, 252));

        foreach (var btn in navButtons)
        {
            bool selected = string.Equals(btn.Tag as string, _currentSection, StringComparison.OrdinalIgnoreCase);
            if (selected)
            {
                btn.Background = activeBg;
                btn.Foreground = activeFg;
            }
            else
            {
                // Dùng ClearValue thay vì gán Transparent để không ghi đè hiệu ứng MouseOverBackground của Style!
                btn.ClearValue(BackgroundProperty);
                btn.ClearValue(ForegroundProperty);
            }
        }

        // Nếu đang ở mục con của Khám phá mà dropdown đang đóng -> tô màu nhấn nhẹ cho nút KHÁM PHÁ
        bool isExploreChild = _currentSection is "albums" or "documents" or "screenshots" or "people" or "pets" or "places" or "archive";
        if (isExploreChild && ExploreDropdownPanel.Visibility != Visibility.Visible)
        {
            BtnToggleExplore.Background = activeBg;
            BtnToggleExplore.Foreground = activeFg;
        }
        else
        {
            BtnToggleExplore.ClearValue(BackgroundProperty);
            BtnToggleExplore.ClearValue(ForegroundProperty);
        }

        // Đánh dấu thẻ Vault ở góc dưới trái khi đang mở Quản lý dung lượng
        if (_currentSection == "storage")
            SidebarVaultCard.BorderBrush = activeFg;
        else
            SidebarVaultCard.ClearValue(Border.BorderBrushProperty);
    }

    private void OnToggleExploreClick(object sender, RoutedEventArgs e)
    {
        bool expanding = ExploreDropdownPanel.Visibility != Visibility.Visible;
        ExploreDropdownPanel.Visibility = expanding ? Visibility.Visible : Visibility.Collapsed;
        ExploreChevronIcon.Symbol = expanding ? SymbolRegular.ChevronDown20 : SymbolRegular.ChevronRight20;

        // Lưu cờ đóng/mở mục KHÁM PHÁ cục bộ trong kho (config/settings.json)
        _session.Config.IsExploreExpanded = expanding;
        _session.SaveConfig();

        UpdateActiveNavHighlight();
    }

    private void SidebarVaultCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _currentSection = "storage";
        RefreshCurrentView();
    }

    private void OnDensityClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string mode)
            return;

        _targetRowHeight = mode switch
        {
            "large" => 250.0,
            "compact" => 150.0,
            _ => 204.0
        };

        BtnDensityLarge.Appearance = mode == "large" ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        BtnDensityMedium.Appearance = mode == "medium" ? ControlAppearance.Secondary : ControlAppearance.Transparent;
        BtnDensityCompact.Appearance = mode == "compact" ? ControlAppearance.Secondary : ControlAppearance.Transparent;

        RebuildTimelineLayout();
    }

    private void OnToggleQuickFilterClick(object sender, RoutedEventArgs e)
    {
        QuickFilterBar.Visibility = QuickFilterBar.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void OnQuickFilterSelect(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string filter)
        {
            _quickFilter = filter;
            LoadMediaGrid();
        }
    }

    private void OnNavClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string tag)
        {
            ClearSelection();
            _currentSection = tag;
            _selectedAlbumId = null;
            _selectedPersonId = null;
            _selectedPlaceKey = null;
            _selectedPetKind = "all";
            RefreshCurrentView();
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshCurrentView();

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            RefreshCurrentView();
    }

    private int _pendingNewMediaCount;

    private void RefreshCurrentView()
    {
        _pendingNewMediaCount = 0;
        UpdateRefreshNewBadge();

        MediaGridPanel.Visibility = Visibility.Collapsed;
        AlbumsGridPanel.Visibility = Visibility.Collapsed;
        PeopleOverviewPanel.Visibility = Visibility.Collapsed;
        PlacesOverviewPanel.Visibility = Visibility.Collapsed;
        DuplicatesPanel.Visibility = Visibility.Collapsed;
        StoragePanel.Visibility = Visibility.Collapsed;
        SettingsPanel.Visibility = Visibility.Collapsed;
        QueuePanel.Visibility = Visibility.Collapsed;

        UpdateDuplicateBadge();
        UpdateSidebarDriveCard();
        UpdateActiveNavHighlight();

        bool isAlbumOverview = _currentSection == "albums" && !_selectedAlbumId.HasValue;
        bool isAlbumDetail = _currentSection == "albums" && _selectedAlbumId.HasValue;
        bool isPersonDetail = _currentSection == "people" && _selectedPersonId.HasValue;
        bool isPlaceDetail = _currentSection == "places" && !string.IsNullOrEmpty(_selectedPlaceKey);

        bool isTimelineView = _currentSection is "library" or "favorites" or "recent"
            or "photos_only" or "videos" or "livephotos"
            or "documents" or "screenshots" or "pets" or "archive"
            or "locked" or "trash"
            || isAlbumDetail
            || isPersonDetail
            || isPlaceDetail;

        TimelineControlsBar.Visibility = isTimelineView ? Visibility.Visible : Visibility.Collapsed;
        SectionCountBadge.Visibility = _currentSection is "storage" or "settings" ? Visibility.Collapsed : Visibility.Visible;
        if (!isTimelineView)
            SectionBreakdownPanel.Visibility = Visibility.Collapsed;
        LockedNoticeBanner.Visibility = _currentSection == "locked" ? Visibility.Visible : Visibility.Collapsed;
        TrashNoticeBanner.Visibility = Visibility.Collapsed;
        AiHeaderControls.Visibility = Visibility.Collapsed;
        AiPeoplePetsBanner.Visibility = Visibility.Collapsed;
        PetsFilterChipsPanel.Visibility = Visibility.Collapsed;
        ChkShowHiddenPeople.Visibility = Visibility.Collapsed;
        PersonDetailActionsBar.Visibility = Visibility.Collapsed;
        BtnBackToAlbums.Visibility = (isAlbumDetail || isPersonDetail || isPlaceDetail) ? Visibility.Visible : Visibility.Collapsed;
        BtnBackToAlbums.ToolTip = isPersonDetail
            ? Strings.T("Quay lại danh sách Người", "Back to People")
            : isPlaceDetail
                ? Strings.T("Quay lại danh sách Địa điểm", "Back to Places")
                : Strings.T("Quay lại danh sách Album", "Back to Albums");
        BtnAlbumSort.Visibility = Visibility.Collapsed;
        if (!isTimelineView)
            QuickFilterBar.Visibility = Visibility.Collapsed;

        switch (_currentSection)
        {
            case "queue":
                SectionTitle.Text = Strings.T("Hàng đợi nhập dữ liệu", "Import Queue");
                QueuePanel.Visibility = Visibility.Visible;
                PopulateQueueTargetCombo();
                ApplyQueueSnapshot(_session.ImportQueue.GetSnapshot());
                break;

            case "duplicates":
                SectionTitle.Text = Strings.T("Trùng lặp chờ xác nhận", "Pending Duplicates");
                DuplicatesPanel.Visibility = Visibility.Visible;
                LoadDuplicates();
                break;

            case "storage":
                SectionTitle.Text = Strings.T("Quản lý dung lượng Portable", "Storage Management");
                StoragePanel.Visibility = Visibility.Visible;
                LoadStorageStats();
                break;

            case "settings":
                SectionTitle.Text = Strings.T("Cài đặt ứng dụng", "Settings");
                SettingsPanel.Visibility = Visibility.Visible;
                SectionCountLabel.Text = string.Empty;
                break;

            case "albums":
                LoadAlbums();
                if (_selectedAlbumId.HasValue)
                {
                    var selectedAlb = _albums.FirstOrDefault(a => a.Id == _selectedAlbumId.Value);
                    if (selectedAlb is null)
                    {
                        _selectedAlbumId = null;
                        RefreshCurrentView();
                        return;
                    }
                    SectionTitle.Text = selectedAlb.Name;
                    MediaGridPanel.Visibility = Visibility.Visible;
                    LoadMediaGrid();
                }
                else
                {
                    SectionTitle.Text = Strings.T("Album", "Albums");
                    SectionCountLabel.Text = Strings.T($"{_albums.Count} album", $"{_albums.Count} albums");
                    SectionBreakdownPanel.Visibility = Visibility.Collapsed;

                    if (_albums.Count == 0)
                    {
                        MediaGridPanel.Visibility = Visibility.Visible;
                        _currentMediaItems = new List<MediaItem>();
                        ConfigureEmptyStatePanel();
                        EmptyStatePanel.Visibility = Visibility.Visible;
                        RebuildTimelineLayout();
                    }
                    else
                    {
                        BtnAlbumSort.Visibility = Visibility.Visible;
                        AlbumsGridPanel.Visibility = Visibility.Visible;
                        BuildAlbumCardsGrid();
                    }
                }
                break;

            case "people":
                _peopleGroups = _session.Repository.GetPeopleGroups(includeHidden: _showHiddenPeople);
                if (_selectedPersonId.HasValue)
                {
                    var selectedPerson = _peopleGroups.FirstOrDefault(p => p.Id == _selectedPersonId.Value)
                        ?? _session.Repository.GetPeopleGroups(includeHidden: true).FirstOrDefault(p => p.Id == _selectedPersonId.Value);
                    if (selectedPerson is null)
                    {
                        _selectedPersonId = null;
                        RefreshCurrentView();
                        return;
                    }

                    SectionTitle.Text = selectedPerson.DisplayName;
                    PersonDetailActionsBar.Visibility = Visibility.Visible;
                    BtnPersonHide.Content = selectedPerson.IsHidden ? Strings.T("Hiện lại", "Unhide") : Strings.T("Ẩn", "Hide");
                    BtnPersonHide.Icon = new SymbolIcon(selectedPerson.IsHidden ? SymbolRegular.Eye20 : SymbolRegular.EyeOff20);
                    MediaGridPanel.Visibility = Visibility.Visible;
                    LoadMediaGrid();
                }
                else
                {
                    SectionTitle.Text = Strings.T("Người", "People");
                    SectionCountLabel.Text = Strings.T($"{_peopleGroups.Count} người", $"{_peopleGroups.Count} people");
                    SectionBreakdownPanel.Visibility = Visibility.Collapsed;
                    AiHeaderControls.Visibility = Visibility.Visible;
                    ChkShowHiddenPeople.Visibility = Visibility.Visible;
                    UpdateAiBannerState();

                    if (_peopleGroups.Count == 0)
                    {
                        MediaGridPanel.Visibility = Visibility.Visible;
                        _currentMediaItems = new List<MediaItem>();
                        ConfigureEmptyStatePanel();
                        EmptyStatePanel.Visibility = Visibility.Visible;
                        RebuildTimelineLayout();
                    }
                    else
                    {
                        PeopleOverviewPanel.Visibility = Visibility.Visible;
                        BuildPeopleCardsGrid();
                    }
                }
                break;

            case "pets":
                SectionTitle.Text = Strings.T("Thú cưng", "Pets");
                AiHeaderControls.Visibility = Visibility.Visible;
                UpdateAiBannerState();
                BuildPetFilterChips();
                MediaGridPanel.Visibility = Visibility.Visible;
                LoadMediaGrid();
                break;

            case "documents":
                SectionTitle.Text = Strings.T("Tài liệu", "Documents");
                AiHeaderControls.Visibility = Visibility.Visible;
                UpdateDocOcrBannerState();
                BuildDocumentFilterChips();
                MediaGridPanel.Visibility = Visibility.Visible;
                LoadMediaGrid();
                break;

            case "places":
                // Đảm bảo ảnh có GPS vừa nhập hoặc vừa nâng cấp DB địa danh v2 đều được phân giải chính xác trước khi hiển thị
                _session.Geocoder.EnsureUpToDate(_session.Repository, Path.Combine(_session.Paths.DataDirectory, ".geo_places_v2"));
                _placeGroups = _session.Repository.GetPlaceGroups();

                if (!string.IsNullOrEmpty(_selectedPlaceKey))
                {
                    var selectedPlace = _placeGroups.FirstOrDefault(p => p.PlaceKey == _selectedPlaceKey);
                    if (selectedPlace is null)
                    {
                        _selectedPlaceKey = null;
                        RefreshCurrentView();
                        return;
                    }

                    SectionTitle.Text = string.IsNullOrWhiteSpace(selectedPlace.Country)
                        ? selectedPlace.DisplayName
                        : $"{selectedPlace.DisplayName}, {selectedPlace.Country}";
                    MediaGridPanel.Visibility = Visibility.Visible;
                    LoadMediaGrid();
                }
                else
                {
                    SectionTitle.Text = Strings.T("Địa điểm", "Places");
                    SectionCountLabel.Text = Strings.T($"{_placeGroups.Count} địa điểm", $"{_placeGroups.Count} places");
                    SectionBreakdownPanel.Visibility = Visibility.Collapsed;

                    if (_placeGroups.Count == 0)
                    {
                        MediaGridPanel.Visibility = Visibility.Visible;
                        _currentMediaItems = new List<MediaItem>();
                        ConfigureEmptyStatePanel();
                        EmptyStatePanel.Visibility = Visibility.Visible;
                        RebuildTimelineLayout();
                    }
                    else
                    {
                        PlacesOverviewPanel.Visibility = Visibility.Visible;
                        BuildPlacesCardsGrid();
                    }
                }
                break;

            default:
                SectionTitle.Text = _currentSection switch
                {
                    "favorites" => Strings.T("Yêu thích", "Favorites"),
                    "recent" => Strings.T("Mới thêm gần đây", "Recently Added"),
                    "photos_only" => Strings.T("Ảnh", "Photos"),
                    "videos" => Strings.T("Video", "Videos"),
                    "livephotos" => Strings.T("Ảnh động (Live Photos)", "Live Photos"),
                    "documents" => Strings.T("Documents", "Documents"),
                    "screenshots" => Strings.T("Screenshots", "Screenshots"),
                    "people" => Strings.T("People", "People"),
                    "pets" => Strings.T("Pets", "Pets"),
                    "places" => Strings.T("Places", "Places"),
                    "archive" => Strings.T("Lưu trữ", "Archive"),
                    "locked" => Strings.T("Locked Folder", "Locked Folder"),
                    "trash" => Strings.T("Thùng rác", "Trash"),
                    _ => Strings.T("Thư viện", "Library")
                };
                MediaGridPanel.Visibility = Visibility.Visible;
                LoadMediaGrid();
                TrashNoticeBanner.Visibility = (_currentSection == "trash" && _currentMediaItems.Count > 0)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                break;
        }
    }

    private void LoadAlbums()
    {
        var fetched = _session.Repository.GetAlbums();
        IEnumerable<Album> sorted = _albumSortMode switch
        {
            "name_asc" => fetched.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase),
            "count_desc" => fetched.OrderByDescending(a => a.MediaCount).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase),
            _ => fetched.OrderByDescending(a => a.CreatedAtUtc).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
        };

        _albums.Clear();
        foreach (var alb in sorted)
            _albums.Add(alb);
    }

    private void OnBackToAlbumsClick(object sender, RoutedEventArgs e)
    {
        ClearSelection();
        if (_currentSection == "people")
            _selectedPersonId = null;
        else if (_currentSection == "places")
            _selectedPlaceKey = null;
        else
            _selectedAlbumId = null;
        RefreshCurrentView();
    }

    private void OnAlbumSortToggleClick(object sender, RoutedEventArgs e)
    {
        _albumSortMode = _albumSortMode switch
        {
            "newest" => "name_asc",
            "name_asc" => "count_desc",
            _ => "newest"
        };

        BtnAlbumSort.Content = _albumSortMode switch
        {
            "name_asc" => Strings.T("Sắp xếp: Tên A → Z", "Sort: Name A → Z"),
            "count_desc" => Strings.T("Sắp xếp: Nhiều ảnh ↓", "Sort: Most items ↓"),
            _ => Strings.T("Sắp xếp: Mới tạo ↓", "Sort: Newest ↓")
        };

        RefreshCurrentView();
    }

    private sealed record AlbumCardVisualEntry(
        Album Album,
        Border CardBorder,
        Border DropTargetBadge,
        ScaleTransform ScaleTransform);

    private readonly List<AlbumCardVisualEntry> _albumCardVisuals = new();
    private Grid? _createAlbumCardVisual;
    private Album? _hoveredDropAlbum;
    private bool _isDraggingOverAlbumsOverview;

    private bool IsAlbumsOverviewScreen => _currentSection == "albums" && !_selectedAlbumId.HasValue;

    private void BuildAlbumCardsGrid()
    {
        AlbumsCardsWrap.Children.Clear();
        _albumCardVisuals.Clear();
        _hoveredDropAlbum = null;
        _isDraggingOverAlbumsOverview = false;
        bool isLight = string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase);

        // 1. Thẻ đầu tiên: "Tạo album mới" viền nét đứt giống hệt thiết kế Ảnh 2
        var createCardContainer = new Grid
        {
            Width = 224,
            Height = 256,
            Margin = new Thickness(0, 0, 16, 16),
            Cursor = Cursors.Hand
        };
        _createAlbumCardVisual = createCardContainer;

        var dashedRect = new Rectangle
        {
            RadiusX = 14,
            RadiusY = 14,
            Stroke = new SolidColorBrush(isLight ? Color.FromRgb(203, 213, 225) : Color.FromRgb(71, 85, 105)),
            StrokeThickness = 1.5,
            StrokeDashArray = new DoubleCollection { 4, 3 },
            Fill = new SolidColorBrush(isLight ? Color.FromArgb(140, 248, 250, 252) : Color.FromArgb(40, 255, 255, 255))
        };

        var createStack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        createStack.Children.Add(new SymbolIcon
        {
            Symbol = SymbolRegular.Add28,
            FontSize = 32,
            Foreground = new SolidColorBrush(Color.FromRgb(26, 115, 232)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 12)
        });
        createStack.Children.Add(new TextBlock
        {
            Text = Strings.T("Tạo album mới", "Create new album"),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4)
        });
        createStack.Children.Add(new TextBlock
        {
            Text = Strings.T("Gom ảnh & video theo chủ đề", "Group photos & videos by topic"),
            FontSize = 12,
            Opacity = 0.62,
            HorizontalAlignment = HorizontalAlignment.Center
        });

        createCardContainer.Children.Add(dashedRect);
        createCardContainer.Children.Add(createStack);
        createCardContainer.MouseEnter += (_, _) =>
        {
            dashedRect.Stroke = new SolidColorBrush(Color.FromRgb(26, 115, 232));
            dashedRect.Fill = new SolidColorBrush(Color.FromArgb(18, 26, 115, 232));
        };
        createCardContainer.MouseLeave += (_, _) =>
        {
            dashedRect.Stroke = new SolidColorBrush(isLight ? Color.FromRgb(203, 213, 225) : Color.FromRgb(71, 85, 105));
            dashedRect.Fill = new SolidColorBrush(isLight ? Color.FromArgb(140, 248, 250, 252) : Color.FromArgb(40, 255, 255, 255));
        };
        createCardContainer.MouseLeftButtonUp += (_, _) => OnCreateAlbumClick(this, new RoutedEventArgs());
        AlbumsCardsWrap.Children.Add(createCardContainer);

        // Bảng màu pastel mềm cho bìa album chưa có ảnh (giống ảnh 2)
        var pastelPalettes = new (Color c1, Color c2)[]
        {
            (Color.FromRgb(203, 222, 242), Color.FromRgb(220, 242, 239)), // Xanh biển dịu -> Bạc hà
            (Color.FromRgb(228, 222, 220), Color.FromRgb(248, 229, 214)), // Xám ấm -> Cam đào
            (Color.FromRgb(224, 218, 246), Color.FromRgb(219, 234, 254)), // Tím lavender -> Xanh nhạt
            (Color.FromRgb(212, 238, 226), Color.FromRgb(236, 246, 224))  // Xanh lá pastel
        };

        // 2. Các thẻ Album hiện có
        for (int i = 0; i < _albums.Count; i++)
        {
            var alb = _albums[i];
            var (p1, p2) = pastelPalettes[i % pastelPalettes.Length];

            var cardScale = new ScaleTransform(1.0, 1.0);
            var cardBorder = new Border
            {
                Width = 224,
                Height = 256,
                Margin = new Thickness(0, 0, 16, 16),
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = cardScale
            };
            cardBorder.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
            cardBorder.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");

            cardBorder.MouseEnter += (_, _) =>
            {
                if (!_isDraggingOverAlbumsOverview)
                    cardBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(147, 197, 253));
            };
            cardBorder.MouseLeave += (_, _) =>
            {
                if (!_isDraggingOverAlbumsOverview)
                    cardBorder.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");
            };

            var cardGrid = new Grid();
            cardGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(178) });
            cardGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // Cover container (bo góc 10px)
            var coverBorder = new Border
            {
                Margin = new Thickness(10, 10, 10, 0),
                CornerRadius = new CornerRadius(10),
                ClipToBounds = true
            };

            var coverThumb = !string.IsNullOrWhiteSpace(alb.CoverThumbnailRelativePath)
                ? LoadCachedThumbnailBitmap(alb.CoverThumbnailRelativePath)
                : null;

            if (coverThumb is not null)
            {
                coverBorder.Child = new System.Windows.Controls.Image
                {
                    Source = coverThumb,
                    Stretch = Stretch.UniformToFill
                };
            }
            else
            {
                // Bìa pastel tinh tế + biểu tượng máy ảnh + nhãn "Chưa có ảnh"
                var emptyCoverGrid = new Grid
                {
                    Background = new LinearGradientBrush(p1, p2, new Point(0, 0), new Point(1, 1))
                };

                var tiltedDeco = new Border
                {
                    Width = 148,
                    Height = 112,
                    CornerRadius = new CornerRadius(12),
                    Background = new SolidColorBrush(Color.FromArgb(90, 255, 255, 255)),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(0, 0, -14, -12),
                    RenderTransform = new RotateTransform(-10, 74, 56)
                };
                emptyCoverGrid.Children.Add(tiltedDeco);

                emptyCoverGrid.Children.Add(new SymbolIcon
                {
                    Symbol = SymbolRegular.Camera24,
                    FontSize = 32,
                    Foreground = new SolidColorBrush(Color.FromArgb(145, 71, 85, 105)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                });

                var emptyPill = new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(10, 0, 0, 10),
                    Padding = new Thickness(9, 3, 9, 3),
                    CornerRadius = new CornerRadius(6),
                    Background = new SolidColorBrush(Color.FromArgb(225, 255, 255, 255)),
                    Child = new TextBlock
                    {
                        Text = Strings.T("Chưa có ảnh", "No photos yet"),
                        FontSize = 11,
                        FontWeight = FontWeights.Medium,
                        Foreground = new SolidColorBrush(Color.FromRgb(51, 65, 85))
                    }
                };
                emptyCoverGrid.Children.Add(emptyPill);
                coverBorder.Child = emptyCoverGrid;
            }

            Grid.SetRow(coverBorder, 0);
            cardGrid.Children.Add(coverBorder);

            // Bottom Footer: Album Name + Count/Date + "..." Menu
            var footerGrid = new Grid { Margin = new Thickness(12, 10, 6, 10) };
            footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(new TextBlock
            {
                Text = alb.Name,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            string dateLabel = (DateTime.UtcNow - alb.CreatedAtUtc).TotalHours < 24
                ? Strings.T("Mới tạo", "Just created")
                : alb.CreatedAtUtc.ToLocalTime().ToString("dd/MM/yyyy");
            titleStack.Children.Add(new TextBlock
            {
                Text = Strings.T($"{alb.MediaCount} mục • {dateLabel}", $"{alb.MediaCount} items • {dateLabel}"),
                FontSize = 11.5,
                Opacity = 0.62,
                Margin = new Thickness(0, 2, 0, 0)
            });

            Grid.SetColumn(titleStack, 0);
            footerGrid.Children.Add(titleStack);

            // "..." button for Rename / Delete Album
            var capturedAlbum = alb;
            var moreBtn = new Wpf.Ui.Controls.Button
            {
                Icon = new SymbolIcon(SymbolRegular.MoreHorizontal20),
                Appearance = ControlAppearance.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6),
                CornerRadius = new CornerRadius(8),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = Strings.T("Tùy chọn album", "Album options")
            };

            var albMenu = new ContextMenu();
            var renameItem = new System.Windows.Controls.MenuItem { Header = Strings.T("Đổi tên album", "Rename album") };
            renameItem.Click += (_, _) => OnRenameAlbumClick(capturedAlbum);
            var deleteItem = new System.Windows.Controls.MenuItem { Header = Strings.T("Xóa album (giữ nguyên ảnh gốc)", "Delete album (keep photos)") };
            deleteItem.Click += (_, _) => OnDeleteAlbumClick(capturedAlbum);
            albMenu.Items.Add(renameItem);
            albMenu.Items.Add(deleteItem);
            moreBtn.ContextMenu = albMenu;

            moreBtn.Click += (_, ev) =>
            {
                ev.Handled = true;
                albMenu.PlacementTarget = moreBtn;
                albMenu.IsOpen = true;
            };

            Grid.SetColumn(moreBtn, 1);
            footerGrid.Children.Add(moreBtn);

            Grid.SetRow(footerGrid, 1);
            cardGrid.Children.Add(footerGrid);

            // Nhãn nổi "Thả vào album" khi người dùng kéo tệp/thư mục/ZIP/RAR di chuột đúng lên thẻ album này
            var dropBadge = new Border
            {
                Visibility = Visibility.Collapsed,
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Padding = new Thickness(12, 7, 12, 7),
                CornerRadius = new CornerRadius(18),
                Background = new SolidColorBrush(Color.FromArgb(238, 26, 115, 232)),
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 12,
                    ShadowDepth = 2,
                    Opacity = 0.35,
                    Color = Colors.Black
                },
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new SymbolIcon
                        {
                            Symbol = SymbolRegular.ArrowDownload20,
                            FontSize = 14,
                            Foreground = Brushes.White,
                            Margin = new Thickness(0, 0, 6, 0),
                            VerticalAlignment = VerticalAlignment.Center
                        },
                        new TextBlock
                        {
                            Text = Strings.T("Thả vào album này", "Drop into this album"),
                            Foreground = Brushes.White,
                            FontSize = 12,
                            FontWeight = FontWeights.SemiBold,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
            };
            Grid.SetRow(dropBadge, 0);
            cardGrid.Children.Add(dropBadge);

            cardBorder.Child = cardGrid;
            cardBorder.MouseLeftButtonUp += (_, ev) =>
            {
                if (moreBtn.IsMouseOver)
                    return;
                _selectedAlbumId = capturedAlbum.Id;
                RefreshCurrentView();
            };

            _albumCardVisuals.Add(new AlbumCardVisualEntry(capturedAlbum, cardBorder, dropBadge, cardScale));
            AlbumsCardsWrap.Children.Add(cardBorder);
        }
    }

    private Album? FindAlbumCardUnderDragPoint(DragEventArgs e)
    {
        foreach (var entry in _albumCardVisuals)
        {
            if (entry.CardBorder.ActualWidth <= 0 || entry.CardBorder.ActualHeight <= 0)
                continue;
            Point pt = e.GetPosition(entry.CardBorder);
            if (pt.X >= 0 && pt.Y >= 0 && pt.X <= entry.CardBorder.ActualWidth && pt.Y <= entry.CardBorder.ActualHeight)
                return entry.Album;
        }
        return null;
    }

    private void UpdateAlbumOverviewDragSpotlight(Album? activeAlbum, bool isDraggingOnAlbums)
    {
        if (_isDraggingOverAlbumsOverview == isDraggingOnAlbums && _hoveredDropAlbum?.Id == activeAlbum?.Id)
            return;

        _isDraggingOverAlbumsOverview = isDraggingOnAlbums;
        _hoveredDropAlbum = activeAlbum;

        if (!isDraggingOnAlbums)
        {
            if (_createAlbumCardVisual is not null)
                _createAlbumCardVisual.Opacity = 1.0;

            foreach (var entry in _albumCardVisuals)
            {
                entry.CardBorder.Opacity = 1.0;
                entry.CardBorder.BorderThickness = new Thickness(1);
                entry.CardBorder.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");
                entry.CardBorder.Effect = null;
                entry.ScaleTransform.ScaleX = 1.0;
                entry.ScaleTransform.ScaleY = 1.0;
                entry.DropTargetBadge.Visibility = Visibility.Collapsed;
            }
            return;
        }

        // Thẻ "Tạo album mới" không nhận thả trực tiếp -> làm tối đi
        if (_createAlbumCardVisual is not null)
            _createAlbumCardVisual.Opacity = 0.28;

        foreach (var entry in _albumCardVisuals)
        {
            bool isTarget = activeAlbum is not null && entry.Album.Id == activeAlbum.Id;
            if (isTarget)
            {
                // Album đang được trỏ tới: sáng nổi bật hoàn toàn + viền xanh phát sáng + nổi nhẹ 1.03x
                entry.CardBorder.Opacity = 1.0;
                entry.CardBorder.BorderThickness = new Thickness(2.5);
                entry.CardBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(26, 115, 232));
                entry.CardBorder.Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    Color = Color.FromRgb(26, 115, 232),
                    BlurRadius = 22,
                    ShadowDepth = 0,
                    Opacity = 0.45
                };
                entry.ScaleTransform.ScaleX = 1.03;
                entry.ScaleTransform.ScaleY = 1.03;
                entry.DropTargetBadge.Visibility = Visibility.Visible;
            }
            else
            {
                // Các album còn lại tối đi để làm nổi rõ album đang chọn
                entry.CardBorder.Opacity = activeAlbum is not null ? 0.30 : 0.62;
                entry.CardBorder.BorderThickness = new Thickness(1);
                entry.CardBorder.BorderBrush = activeAlbum is not null
                    ? new SolidColorBrush(Color.FromRgb(203, 213, 225))
                    : new SolidColorBrush(Color.FromRgb(147, 197, 253));
                entry.CardBorder.Effect = null;
                entry.ScaleTransform.ScaleX = 1.0;
                entry.ScaleTransform.ScaleY = 1.0;
                entry.DropTargetBadge.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void OnRenameAlbumClick(Album album)
    {
        var existingAlbums = _session.Repository.GetAlbums();
        var dlg = new ModernAlbumDialog(
            title: Strings.T("Đổi tên album", "Rename album"),
            prompt: Strings.T("Nhập tên mới cho album (không được trùng tên album khác):", "Enter a new unique album name:"),
            confirmButtonText: Strings.T("Lưu tên mới", "Save"),
            existingAlbums: existingAlbums,
            initialName: album.Name,
            disallowDuplicate: true,
            excludeAlbumId: album.Id)
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.AlbumName))
        {
            try
            {
                _session.Repository.RenameAlbum(album.Id, dlg.AlbumName);
                RefreshCurrentView();
                StatusText.Text = Strings.T($"Đã đổi tên album thành \"{dlg.AlbumName}\".", $"Renamed album to \"{dlg.AlbumName}\".");
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "LocalVault", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void OnDeleteAlbumClick(Album album)
    {
        var confirm = MessageBox.Show(
            Strings.T(
                $"Bạn có chắc muốn xóa album \"{album.Name}\" không?\n\nLưu ý: Chỉ xóa album phân loại, toàn bộ {album.MediaCount} ảnh/video gốc vẫn được giữ an toàn trong Thư viện.",
                $"Delete album \"{album.Name}\"?\n\nAll {album.MediaCount} original photos/videos will remain safe in your Library."),
            Strings.T("Xác nhận xóa album — LocalVault", "Confirm delete album — LocalVault"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm == MessageBoxResult.Yes)
        {
            _session.Repository.DeleteAlbum(album.Id);
            if (_selectedAlbumId == album.Id)
                _selectedAlbumId = null;
            RefreshCurrentView();
            StatusText.Text = Strings.T($"Đã xóa album \"{album.Name}\" (ảnh gốc được giữ nguyên).", $"Deleted album \"{album.Name}\".");
        }
    }

    private void LoadMediaGrid()
    {
        string section = _currentSection;
        string? query = string.IsNullOrWhiteSpace(SearchBox.Text) ? null : SearchBox.Text.Trim();
        long? albumId = _selectedAlbumId;
        long? personId = _selectedPersonId;
        string? placeKey = _selectedPlaceKey;
        string petKind = _selectedPetKind;
        string docFilterMode = _selectedDocFilter;
        string quickFilter = _quickFilter;
        int loadVersion = Interlocked.Increment(ref _mediaLoadVersion);

        // Chịu tải tới 100.000+ mục, truy vấn SQLite trên luồng nền (không đơ UI khi đổi tab hay gõ tìm kiếm!)
        const int maxItems = 100_000;

        _ = Task.Run(() =>
        {
            var items = section switch
            {
                "favorites" => _session.Repository.QueryMedia(searchQuery: query, onlyFavorites: true, limit: maxItems),
                "recent" => _session.Repository.QueryMedia(searchQuery: query, sortByImportedAt: true, limit: maxItems),
                "photos_only" => _session.Repository.QueryMedia(searchQuery: query, kindFilter: MediaKind.Image, limit: maxItems),
                "videos" => _session.Repository.QueryMedia(searchQuery: query, kindFilter: MediaKind.Video, limit: maxItems),
                "livephotos" => _session.Repository.QueryMedia(searchQuery: query, kindFilter: MediaKind.LivePhoto, limit: maxItems),
                "screenshots" => _session.Repository.QueryMedia(searchQuery: query, onlyScreenshotsHeuristic: true, limit: maxItems),
                "places" => !string.IsNullOrEmpty(placeKey)
                    ? _session.Repository.QueryMediaByPlace(placeKey, searchQuery: query, limit: maxItems)
                    : _session.Repository.QueryMedia(searchQuery: query, onlyWithGps: true, limit: maxItems),
                "people" => personId.HasValue
                    ? _session.Repository.QueryMediaByPerson(personId.Value, searchQuery: query, limit: maxItems)
                    : new List<MediaItem>(),
                "pets" => _session.Repository.QueryMediaByPets(petKind, searchQuery: query, limit: maxItems),
                "documents" => _session.Repository.QueryDocuments(docFilterMode, searchQuery: query, limit: maxItems),
                "archive" => _session.Repository.QueryMedia(searchQuery: query, onlyArchived: true, limit: maxItems),
                "locked" => _session.Repository.QueryMedia(searchQuery: query, onlyLocked: true, limit: maxItems),
                "trash" => _session.Repository.QueryMedia(searchQuery: query, onlyTrashed: true, limit: maxItems),
                "albums" => albumId.HasValue
                    ? _session.Repository.QueryMedia(searchQuery: query, albumId: albumId, limit: maxItems)
                    : new List<MediaItem>(),
                _ => _session.Repository.QueryMedia(searchQuery: query, limit: maxItems)
            };

            if (quickFilter != "all")
            {
                items = quickFilter switch
                {
                    "image" => items.Where(m => m.MediaType == MediaKind.Image).ToList(),
                    "video" => items.Where(m => m.MediaType == MediaKind.Video).ToList(),
                    "live" => items.Where(m => m.MediaType == MediaKind.LivePhoto).ToList(),
                    "fav" => items.Where(m => m.IsFavorite).ToList(),
                    _ => items
                };
            }

            return items;
        }).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully)
                return;

            Dispatcher.BeginInvoke(() =>
            {
                if (loadVersion != _mediaLoadVersion || _currentSection != section)
                    return;

                _currentMediaItems = t.Result;
                SectionCountLabel.Text = Strings.T($"{_currentMediaItems.Count:N0} mục", $"{_currentMediaItems.Count:N0} items");
                bool showBreakdown = _currentSection is not ("photos_only" or "videos" or "livephotos") && _currentMediaItems.Count > 0;
                SectionBreakdownPanel.Visibility = showBreakdown ? Visibility.Visible : Visibility.Collapsed;
                if (showBreakdown)
                {
                    int imgCount = _currentMediaItems.Count(m => m.MediaType == MediaKind.Image);
                    int liveCount = _currentMediaItems.Count(m => m.MediaType == MediaKind.LivePhoto);
                    int vidCount = _currentMediaItems.Count(m => m.MediaType == MediaKind.Video);

                    CountPhotosText.Text = Strings.T($"{imgCount:N0} ảnh", $"{imgCount:N0} photos");
                    CountLiveText.Text = $"{liveCount:N0} Live Photos";
                    CountVideosText.Text = Strings.T($"{vidCount:N0} video", $"{vidCount:N0} videos");
                }

                if (_currentSection == "trash")
                {
                    TrashNoticeBanner.Visibility = _currentMediaItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                }

                ConfigureEmptyStatePanel();
                EmptyStatePanel.Visibility = _currentMediaItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                Interlocked.Increment(ref _timelineGeneration);
                RebuildTimelineLayout();
            });
        }, TaskScheduler.Default);
    }

    private void ConfigureEmptyStatePanel()
    {
        if (_currentMediaItems.Count > 0)
            return;

        // Màu chủ đạo & minh họa riêng cho từng tab trong Khám phá & toàn ứng dụng
        SymbolRegular mainIcon = SymbolRegular.Image24;
        SymbolRegular secondaryIcon = SymbolRegular.Image24;
        SymbolRegular badgeIcon = SymbolRegular.Add16;
        Color accent = Color.FromRgb(26, 115, 232); // Google Blue
        string title;
        string subtitle;
        string? primaryButtonText = null;
        SymbolRegular primaryButtonIcon = SymbolRegular.Add20;
        string? phasePillText = null;
        string hint = IsCurrentScreenDropAllowed()
            ? Strings.T(
                "Hoặc kéo thả ảnh, video, thư mục, tệp .zip hoặc .rar vào đây để import.",
                "Or drag & drop photos, videos, folders, .zip or .rar archives here to import.")
            : Strings.T(
                "Để kéo thả tệp/thư mục trực tiếp, hãy mở Thư viện, một Album đã tạo, Locked Folder hoặc Hàng đợi.",
                "To drag & drop files directly, open Library, a created Album, Locked Folder, or Queue.");

        switch (_currentSection)
        {
            case "albums":
                mainIcon = SymbolRegular.Book24;
                secondaryIcon = SymbolRegular.Image24;
                badgeIcon = SymbolRegular.Add16;
                accent = Color.FromRgb(26, 115, 232);
                if (_albums.Count == 0)
                {
                    title = Strings.T("Chưa có album nào", "No albums yet");
                    subtitle = Strings.T(
                        "Tạo album để gom các bức ảnh, video yêu thích theo chủ đề hoặc kỷ niệm.",
                        "Create albums to group your favorite photos and videos by topic or memory.");
                    primaryButtonText = Strings.T("Tạo album mới", "Create new album");
                }
                else
                {
                    var selectedAlb = _albums.FirstOrDefault(a => a.Id == _selectedAlbumId);
                    string albName = selectedAlb?.Name ?? "Album";
                    title = Strings.T($"Album \"{albName}\" chưa có mục nào", $"Album \"{albName}\" is empty");
                    subtitle = Strings.T(
                        "Chọn ảnh/video để nhập thẳng vào album này, hoặc chọn nhiều ảnh trong Thư viện → bấm \"Thêm album\". Ảnh vẫn được phân loại Năm/Quý bình thường và tự gắn thẻ album.",
                        "Pick photos/videos to import directly into this album, or select existing items in Library → \"Add to album\".");
                    primaryButtonText = Strings.T("Thêm ảnh vào album", "Add photos to album");
                    primaryButtonIcon = SymbolRegular.ImageAdd20;
                    hint = Strings.T(
                        $"Hoặc kéo thả ảnh, video, thư mục trực tiếp vào đây để tự động gắn vào album \"{albName}\".",
                        $"Or drag & drop photos, videos, or folders directly here to tag them into \"{albName}\".");
                }
                break;

            case "documents":
                mainIcon = SymbolRegular.Document24;
                secondaryIcon = SymbolRegular.DocumentText24;
                badgeIcon = SymbolRegular.Sparkle16;
                accent = Color.FromRgb(14, 165, 233);
                title = Strings.T("Chưa có tài liệu nào", "No documents yet");
                subtitle = _session.DocumentScanner.HasOcrModels
                    ? Strings.T(
                        "Bấm \"Quét OCR\" để tự động nhận diện giấy tờ, hóa đơn, CCCD, ghi chú và tìm kiếm chữ (Việt & Anh cả có dấu lẫn không dấu) — 100% Offline.",
                        "Click \"Scan OCR\" to detect receipts, IDs, and notes with offline Vietnamese & English full-text search.")
                    : Strings.T(
                        "Chưa tìm thấy model OCR trong models/ocr/ (vie.traineddata & eng.traineddata).",
                        "OCR models not found in models/ocr/ (vie.traineddata & eng.traineddata).");
                primaryButtonText = _session.DocumentScanner.HasOcrModels ? Strings.T("Quét OCR ngay", "Scan OCR now") : null;
                primaryButtonIcon = SymbolRegular.DocumentText20;
                break;

            case "screenshots":
                mainIcon = SymbolRegular.Desktop24;
                secondaryIcon = SymbolRegular.Phone24;
                badgeIcon = SymbolRegular.Camera16;
                accent = Color.FromRgb(99, 102, 241);
                title = Strings.T("Chưa có ảnh chụp màn hình", "No screenshots yet");
                subtitle = Strings.T(
                    "Các ảnh chụp màn hình từ điện thoại và máy tính sẽ tự động được gom gọn tại đây để không làm rối dòng thời gian.",
                    "Screenshots from your phone and PC are automatically grouped here to keep your main timeline clean.");
                primaryButtonText = Strings.T("Import Thư mục", "Import Folder");
                primaryButtonIcon = SymbolRegular.FolderOpen20;
                break;

            case "people":
                mainIcon = SymbolRegular.People24;
                secondaryIcon = SymbolRegular.Person24;
                badgeIcon = SymbolRegular.Sparkle16;
                accent = Color.FromRgb(139, 92, 246);
                title = Strings.T("Chưa có khuôn mặt nào được nhóm", "No people grouped yet");
                subtitle = _session.AiScanner.HasFaceModels
                    ? Strings.T(
                        "Bấm \"Quét AI ngay\" để nhận diện và gom nhóm khuôn mặt từ toàn bộ ảnh/video trong kho — xử lý 100% cục bộ bằng ONNX Runtime (DirectML/CPU).",
                        "Click \"Scan AI now\" to detect and group faces locally via ONNX Runtime (DirectML/CPU).")
                    : Strings.T(
                        "Chưa tìm thấy file model AI khuôn mặt trong thư mục models/faces/ (det_500m.onnx & w600k_mbf.onnx).",
                        "Face AI models not found in models/faces/ (det_500m.onnx & w600k_mbf.onnx).");
                primaryButtonText = _session.AiScanner.HasFaceModels ? Strings.T("Quét AI ngay", "Scan AI now") : null;
                primaryButtonIcon = SymbolRegular.Sparkle20;
                break;

            case "pets":
                mainIcon = SymbolRegular.AnimalCat24;
                secondaryIcon = SymbolRegular.Heart24;
                badgeIcon = SymbolRegular.Sparkle16;
                accent = Color.FromRgb(245, 158, 11);
                title = Strings.T("Chưa tìm thấy ảnh thú cưng nào", "No pets found yet");
                subtitle = _session.AiScanner.HasPetModels
                    ? Strings.T(
                        "Bấm \"Quét AI ngay\" để tự động phát hiện chó, mèo, chim và thú cưng trong ảnh/video bằng YOLOv8 Nano — 100% Offline, không gửi ảnh ra ngoài.",
                        "Click \"Scan AI now\" to detect dogs, cats, birds, and pets locally via YOLOv8 Nano — 100% offline.")
                    : Strings.T(
                        "Chưa tìm thấy file model AI thú cưng trong thư mục models/pets/ (yolov8n.onnx).",
                        "Pet AI model not found in models/pets/ (yolov8n.onnx).");
                primaryButtonText = _session.AiScanner.HasPetModels ? Strings.T("Quét AI ngay", "Scan AI now") : null;
                primaryButtonIcon = SymbolRegular.Sparkle20;
                break;

            case "places":
                mainIcon = SymbolRegular.Location24;
                secondaryIcon = SymbolRegular.Globe24;
                badgeIcon = SymbolRegular.CompassNorthwest16;
                accent = Color.FromRgb(16, 185, 129);
                title = Strings.T("Chưa có địa điểm nào", "No places yet");
                subtitle = Strings.T(
                    "Các ảnh và video có lưu tọa độ GPS khi chụp sẽ xuất hiện tại đây và được gom theo địa danh hoàn toàn offline.",
                    "Photos and videos with GPS metadata will appear here and be grouped by offline place names.");
                primaryButtonText = Strings.T("Import Google Takeout (.zip)", "Import Google Takeout (.zip)");
                primaryButtonIcon = SymbolRegular.CloudArrowDown20;
                break;

            case "archive":
                mainIcon = SymbolRegular.Archive24;
                secondaryIcon = SymbolRegular.Image24;
                badgeIcon = SymbolRegular.ArrowDownload16;
                accent = Color.FromRgb(100, 116, 139);
                title = Strings.T("Kho lưu trữ đang trống", "Archive is empty");
                subtitle = Strings.T(
                    "Đưa các ảnh/video ít xem vào Lưu trữ để dòng thời gian gọn gàng hơn — ảnh vẫn hiển thị trong album và tìm kiếm được.",
                    "Archive less-viewed items to keep your main timeline tidy — they remain searchable and inside albums.");
                hint = Strings.T(
                    "Mẹo: Mở ảnh bất kỳ → bấm nút ⋮ ở góc trên phải → chọn Lưu trữ (hoặc nhấn Shift+A).",
                    "Tip: Open any photo → click ⋮ → choose Archive (or press Shift+A).");
                break;

            case "favorites":
                mainIcon = SymbolRegular.Star24;
                secondaryIcon = SymbolRegular.Heart24;
                badgeIcon = SymbolRegular.Star16;
                accent = Color.FromRgb(234, 179, 8);
                title = Strings.T("Chưa có mục yêu thích nào", "No favorites yet");
                subtitle = Strings.T(
                    "Nhấn biểu tượng ngôi sao ☆ khi xem ảnh/video, hoặc kéo thả tệp, thư mục, .zip, .rar trực tiếp vào đây để tự động đánh dấu Yêu thích.",
                    "Click ☆ while viewing media, or drag & drop files, folders, .zip, or .rar directly here to auto-mark as Favorite.");
                hint = Strings.T("Tệp kéo thả vào đây vẫn được phân loại Năm/Quý bình thường và tự gắn nhãn Yêu thích (★).", "Items dropped here are organized normally and automatically starred (★).");
                break;

            case "locked":
                mainIcon = SymbolRegular.LockClosed24;
                secondaryIcon = SymbolRegular.Shield24;
                badgeIcon = SymbolRegular.LockClosed16;
                accent = Color.FromRgb(71, 85, 105);
                title = Strings.T("Locked Folder đang trống", "Locked Folder is empty");
                subtitle = Strings.T(
                    "Các ảnh và video thêm vào đây sẽ được giữ riêng trong Locked Folder và ẩn hoàn toàn khỏi Thư viện chính, Album và Tìm kiếm.",
                    "Items added here stay strictly inside Locked Folder and are hidden from Library, Albums, and Search.");
                primaryButtonText = Strings.T("Thêm ảnh/video vào Locked Folder", "Add media to Locked Folder");
                primaryButtonIcon = SymbolRegular.LockClosed20;
                hint = Strings.T(
                    "Bạn có thể kéo thả tệp/thư mục trực tiếp vào đây, hoặc chọn ảnh trong Thư viện → bấm \"Khóa\".",
                    "Drag & drop files directly here, or select items in Library → \"Lock\".");
                break;

            case "trash":
                mainIcon = SymbolRegular.Delete24;
                secondaryIcon = SymbolRegular.ArrowUndo24;
                badgeIcon = SymbolRegular.Clock16;
                accent = Color.FromRgb(239, 68, 68);
                title = Strings.T("Thùng rác đang trống", "Trash is empty");
                subtitle = Strings.T(
                    "Ảnh và video đã xóa được giữ an toàn tại đây vô thời hạn — ứng dụng không tự xóa vĩnh viễn khi chưa có xác nhận trực tiếp của bạn.",
                    "Deleted items stay safely here until you explicitly confirm permanent deletion.");
                hint = Strings.T("Bạn có thể khôi phục bất kỳ lúc nào hoặc tự chọn xóa vĩnh viễn khi muốn giải phóng ổ cứng.", "You can restore anytime or manually purge to free space.");
                break;

            default:
                mainIcon = _currentSection switch
                {
                    "videos" => SymbolRegular.Video24,
                    "livephotos" => SymbolRegular.Record24,
                    _ => SymbolRegular.ImageMultiple24
                };
                secondaryIcon = SymbolRegular.Camera24;
                badgeIcon = SymbolRegular.Add16;
                accent = Color.FromRgb(26, 115, 232);
                title = _currentSection switch
                {
                    "videos" => Strings.T("Chưa có video nào", "No videos yet"),
                    "livephotos" => Strings.T("Chưa có ảnh động (Live Photo) nào", "No Live Photos yet"),
                    _ => Strings.T("Thư viện chưa có ảnh hoặc video", "Your library is empty")
                };
                subtitle = Strings.T(
                    "Nhập ảnh, video từ thư mục máy tính, điện thoại hoặc gói Google Takeout (.zip) vào kho lưu trữ di động trên ổ cứng.",
                    "Import photos and videos from your PC, phone, or Google Takeout (.zip) into your portable vault.");
                primaryButtonText = Strings.T("Import Thư mục", "Import Folder");
                primaryButtonIcon = SymbolRegular.FolderOpen20;
                break;
        }

        EmptyIllusMainIcon.Symbol = mainIcon;
        EmptyIllusSecondaryIcon.Symbol = secondaryIcon;
        EmptyIllusBadgeIcon.Symbol = badgeIcon;

        var accentBrush = new SolidColorBrush(accent);
        EmptyIllusMainIcon.Foreground = accentBrush;
        EmptyIllusAccentCircle.Background = accentBrush;
        EmptyIllusHalo.Fill = new SolidColorBrush(Color.FromArgb(30, accent.R, accent.G, accent.B));
        EmptyIllusMainCard.BorderBrush = new SolidColorBrush(Color.FromArgb(88, accent.R, accent.G, accent.B));

        EmptyStateTitle.Text = title;
        EmptyStateSubtitle.Text = subtitle;
        EmptyStateHint.Text = hint;

        if (!string.IsNullOrWhiteSpace(phasePillText))
        {
            EmptyStatePhaseText.Text = phasePillText;
            EmptyStatePhasePill.Visibility = Visibility.Visible;
        }
        else
        {
            EmptyStatePhasePill.Visibility = Visibility.Collapsed;
        }

        if (!string.IsNullOrWhiteSpace(primaryButtonText))
        {
            BtnEmptyStatePrimary.Content = primaryButtonText;
            BtnEmptyStatePrimary.Icon = new SymbolIcon(primaryButtonIcon);
            BtnEmptyStatePrimary.Visibility = Visibility.Visible;
        }
        else
        {
            BtnEmptyStatePrimary.Visibility = Visibility.Collapsed;
        }
    }

    private void OnTopCreateClick(object sender, RoutedEventArgs e)
    {
        if (TopCreatePopup.IsOpen)
        {
            TopCreatePopup.IsOpen = false;
            return;
        }

        TopCreatePopup.HorizontalOffset = BtnTopCreate.ActualWidth - 252.0;
        TopCreatePopup.IsOpen = true;
    }

    private sealed record QueueTargetOption(string Key, string DisplayName, ImportTargetContext? Context);

    private void PopulateQueueTargetCombo()
    {
        string? prevKey = (QueueTargetCombo.SelectedItem as QueueTargetOption)?.Key;
        var albums = _session.Repository.GetAlbums();
        var options = new List<QueueTargetOption>
        {
            new("library", Strings.T("Thư viện chính (Năm / Quý)", "Main Library (Year / Quarter)"), null),
            new("favorites", Strings.T("Yêu thích (Tự gắn dấu ★)", "Favorites (Auto-star ★)"), new ImportTargetContext(MarkAsFavorite: true)),
            new("locked", Strings.T("Locked Folder (Ẩn khỏi Thư viện)", "Locked Folder (Hidden from Library)"), new ImportTargetContext(MarkAsLocked: true))
        };

        foreach (var alb in albums)
        {
            options.Add(new QueueTargetOption(
                $"album:{alb.Id}",
                Strings.T($"Album: {alb.Name}", $"Album: {alb.Name}"),
                new ImportTargetContext(alb.Id, alb.Name, MarkAsLocked: false)));
        }

        QueueTargetCombo.ItemsSource = options;
        QueueTargetCombo.SelectedItem = options.FirstOrDefault(o => o.Key == prevKey) ?? options[0];
    }

    private ImportTargetContext? BuildCurrentImportTargetContext()
    {
        if (_currentSection == "queue")
            return (QueueTargetCombo.SelectedItem as QueueTargetOption)?.Context;

        if (_currentSection == "locked")
            return new ImportTargetContext(MarkAsLocked: true);

        if (_currentSection == "favorites")
            return new ImportTargetContext(MarkAsFavorite: true);

        if (_currentSection == "albums" && _selectedAlbumId.HasValue)
        {
            var alb = _albums.FirstOrDefault(a => a.Id == _selectedAlbumId.Value);
            return new ImportTargetContext(
                TargetAlbumId: _selectedAlbumId.Value,
                TargetAlbumName: alb?.Name ?? "Album",
                MarkAsLocked: false);
        }

        return null;
    }

    private void OnEmptyStatePrimaryClick(object sender, RoutedEventArgs e)
    {
        switch (_currentSection)
        {
            case "albums" when _selectedAlbumId.HasValue:
            case "locked":
                ImportFilesIntoCurrentContext();
                break;
            case "albums":
                OnCreateAlbumClick(sender, e);
                break;
            case "people":
            case "pets":
            case "documents":
                OnAiScanNowClick(sender, e);
                break;
            case "places":
                OnImportTakeoutClick(sender, e);
                break;
            default:
                OnImportFolderClick(sender, e);
                break;
        }
    }

    private void ImportFilesIntoCurrentContext()
    {
        var ctx = BuildCurrentImportTargetContext();
        string title = ctx switch
        {
            { MarkAsLocked: true } => Strings.T("Chọn ảnh/video để nhập trực tiếp vào Locked Folder", "Select media to import into Locked Folder"),
            { MarkAsFavorite: true } => Strings.T("Chọn ảnh/video để nhập & đánh dấu Yêu thích (★)", "Select media to import as Favorite (★)"),
            { TargetAlbumName: not null } => Strings.T($"Chọn ảnh/video để nhập & gắn vào album \"{ctx.TargetAlbumName}\"", $"Select media to add to \"{ctx.TargetAlbumName}\""),
            _ => Strings.T("Chọn ảnh / video để nhập vào kho", "Select media files to import")
        };

        var dlg = new OpenFileDialog
        {
            Title = title,
            Multiselect = true,
            Filter = "Ảnh & Video (*.jpg;*.jpeg;*.png;*.webp;*.heic;*.heif;*.avif;*.gif;*.mp4;*.mov;*.mkv;*.avi;*.webm;*.dng)|*.jpg;*.jpeg;*.png;*.webp;*.heic;*.heif;*.avif;*.gif;*.mp4;*.mov;*.mkv;*.avi;*.webm;*.dng|Tất cả tệp (*.*)|*.*"
        };

        if (dlg.ShowDialog() != true || dlg.FileNames.Length == 0)
            return;

        var queued = _session.ImportQueue.EnqueuePaths(dlg.FileNames, targetContext: ctx);
        StatusText.Text = Strings.T(
            $"Đã xếp '{queued.Title}' vào hàng đợi nhập ở nền.",
            $"Queued '{queued.Title}' for background import.");
    }

    private void OnCreateAlbumClick(object sender, RoutedEventArgs e)
    {
        TopCreatePopup.IsOpen = false;

        var existingAlbums = _session.Repository.GetAlbums();
        var dlg = new ModernAlbumDialog(
            title: Strings.T("Tạo album mới", "Create new album"),
            prompt: Strings.T("Nhập tên album mới hoặc chọn nhanh gợi ý bên dưới:", "Enter a new album name or pick a suggestion:"),
            confirmButtonText: Strings.T("Tạo album", "Create"),
            existingAlbums: existingAlbums,
            disallowDuplicate: true)
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.AlbumName))
        {
            try
            {
                string name = dlg.AlbumName;
                _session.Repository.CreateAlbumStrict(name);
                _currentSection = "albums";
                _selectedAlbumId = null;
                RefreshCurrentView();
                StatusText.Text = Strings.T($"Đã tạo album \"{name}\".", $"Created album \"{name}\".");
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "LocalVault", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void RebuildTimelineLayout()
    {
        double gridWidth = TimelineListBox.ActualWidth;
        if (gridWidth < 200)
            gridWidth = Math.Max(700, ActualWidth - 330);

        _lastLayoutWidth = gridWidth;
        _currentTimeline = TimelineLayoutEngine.Build(
            _currentMediaItems,
            TryGetCachedThumbnailOnly,
            gridWidth,
            Strings.IsVietnamese,
            _targetRowHeight);

        _timelineRows.Clear();
        foreach (var row in _currentTimeline.Rows)
            _timelineRows.Add(row);

        SyncTimelineSelectionVisuals();
        RenderScrubberMarkers();
    }

    private void MediaGridPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (MediaGridPanel.Visibility != Visibility.Visible || _currentMediaItems.Count == 0)
            return;

        if (Math.Abs(TimelineListBox.ActualWidth - _lastLayoutWidth) >= 24)
        {
            _resizeRebuildTimer.Stop();
            _resizeRebuildTimer.Start();
        }
    }

    private void TimelineTile_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not TimelineTileViewModel tile)
            return;

        if (!tile.TryMarkThumbRequested())
            return;

        string? relPath = tile.Item.ThumbnailRelativePath;
        if (string.IsNullOrWhiteSpace(relPath))
            return;

        if (_thumbCache.TryGet(relPath, out var cached) && cached is not null)
        {
            tile.ThumbnailImage = cached;
            return;
        }

        int gen = _timelineGeneration;
        string fullPath = _session.Paths.ToFullPath(relPath);
        _ = Task.Run(async () =>
        {
            if (gen != _timelineGeneration)
            {
                tile.ClearPendingRequestFlag();
                return;
            }

            await _thumbLoadConcurrency.WaitAsync();
            try
            {
                // Bỏ qua ngay nếu người dùng đã chuyển tab hoặc cuộn nhanh qua khỏi màn hình (thread-safe!)
                if (gen != _timelineGeneration || !tile.IsInViewport)
                {
                    tile.ClearPendingRequestFlag();
                    return;
                }

                var bmp = LoadThumbnailFromDiskFast(fullPath, decodePixelHeight: 260);
                if (bmp is not null)
                {
                    _thumbCache.Set(relPath, bmp);
                    if (gen == _timelineGeneration && tile.IsInViewport)
                    {
                        await Dispatcher.BeginInvoke(() =>
                        {
                            if (gen == _timelineGeneration && tile.IsInViewport)
                                tile.ThumbnailImage = bmp;
                            else
                                tile.ClearPendingRequestFlag();
                        }, DispatcherPriority.Background);
                    }
                    else
                    {
                        tile.ClearPendingRequestFlag();
                    }
                }
                else
                {
                    tile.ClearPendingRequestFlag();
                }
            }
            finally
            {
                _thumbLoadConcurrency.Release();
            }
        });
    }

    private void TimelineTile_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is TimelineTileViewModel tile)
        {
            tile.ReleaseThumbnail();
        }
    }

    // --- Google Photos Multi-Select & Bulk Actions ---

    private void DateHeaderSelect_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not TimelineRowViewModel row || !row.DateKey.HasValue)
            return;

        e.Handled = true;
        DateOnly dateKey = row.DateKey.Value;
        if (!_currentTimeline.TilesByDate.TryGetValue(dateKey, out var dayTiles) || dayTiles.Count == 0)
            return;

        bool selectAll = !dayTiles.All(t => _selectedMediaIds.Contains(t.Item.Id));
        foreach (var tile in dayTiles)
        {
            if (selectAll)
                _selectedMediaIds.Add(tile.Item.Id);
            else
                _selectedMediaIds.Remove(tile.Item.Id);
        }

        _lastSelectedMediaId = selectAll ? dayTiles[^1].Item.Id : null;
        SyncTimelineSelectionVisuals();
    }

    private void TimelineTileCheck_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingScrubber)
            return;

        if (sender is FrameworkElement fe && fe.DataContext is TimelineTileViewModel tile)
        {
            e.Handled = true;
            ToggleTileSelection(tile, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        }
    }

    private void TimelineTile_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingScrubber)
            return;

        if (sender is FrameworkElement fe && fe.DataContext is TimelineTileViewModel tile)
        {
            e.Handled = true;

            // Khi đang ở chế độ chọn nhiều ảnh -> click thẳng vào ô ảnh sẽ chọn/bỏ chọn (hỗ trợ Shift+Click chọn cả dải!)
            if (_selectedMediaIds.Count > 0)
            {
                ToggleTileSelection(tile, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
                return;
            }

            _ = OpenViewerAsync(tile.Item);
        }
    }

    private void ToggleTileSelection(TimelineTileViewModel tile, bool shiftRange)
    {
        long id = tile.Item.Id;

        if (shiftRange && _lastSelectedMediaId.HasValue && _currentTimeline.AllTilesInOrder.Count > 0)
        {
            int fromIdx = _currentTimeline.AllTilesInOrder.FindIndex(t => t.Item.Id == _lastSelectedMediaId.Value);
            int toIdx = _currentTimeline.AllTilesInOrder.FindIndex(t => t.Item.Id == id);
            if (fromIdx >= 0 && toIdx >= 0)
            {
                int start = Math.Min(fromIdx, toIdx);
                int end = Math.Max(fromIdx, toIdx);
                for (int i = start; i <= end; i++)
                    _selectedMediaIds.Add(_currentTimeline.AllTilesInOrder[i].Item.Id);
                _lastSelectedMediaId = id;
                SyncTimelineSelectionVisuals();
                return;
            }
        }

        if (_selectedMediaIds.Contains(id))
            _selectedMediaIds.Remove(id);
        else
            _selectedMediaIds.Add(id);

        _lastSelectedMediaId = _selectedMediaIds.Contains(id) ? id : null;
        SyncTimelineSelectionVisuals();
    }

    private void ClearSelection()
    {
        _selectedMediaIds.Clear();
        _lastSelectedMediaId = null;
        SyncTimelineSelectionVisuals();
    }

    private void SyncTimelineSelectionVisuals()
    {
        // Loại bỏ các ID không còn nằm trong danh sách đang hiển thị
        if (_selectedMediaIds.Count > 0 && _currentTimeline.AllTilesInOrder.Count > 0)
        {
            var validIds = new HashSet<long>(_currentTimeline.AllTilesInOrder.Select(t => t.Item.Id));
            _selectedMediaIds.RemoveWhere(id => !validIds.Contains(id));
        }
        else if (_currentTimeline.AllTilesInOrder.Count == 0)
        {
            _selectedMediaIds.Clear();
        }

        int count = _selectedMediaIds.Count;
        bool isSelectionMode = count > 0;

        foreach (var tile in _currentTimeline.AllTilesInOrder)
        {
            tile.IsSelectionModeActive = isSelectionMode;
            tile.IsSelected = isSelectionMode && _selectedMediaIds.Contains(tile.Item.Id);
        }

        foreach (var kv in _currentTimeline.DateHeadersByDate)
        {
            kv.Value.IsSelectionModeActive = isSelectionMode;
            if (isSelectionMode && _currentTimeline.TilesByDate.TryGetValue(kv.Key, out var dayTiles) && dayTiles.Count > 0)
                kv.Value.IsAllSelected = dayTiles.All(t => _selectedMediaIds.Contains(t.Item.Id));
            else
                kv.Value.IsAllSelected = false;
        }

        SelectionActionBar.Visibility = isSelectionMode ? Visibility.Visible : Visibility.Collapsed;
        DefaultTopToolbar.Visibility = isSelectionMode ? Visibility.Collapsed : Visibility.Visible;

        if (isSelectionMode)
        {
            var selectedItems = GetSelectedMediaItems();
            SelectionCountText.Text = Strings.T($"Đã chọn {count} mục", $"{count} selected");

            int imgCount = selectedItems.Count(m => m.MediaType == MediaKind.Image);
            int liveCount = selectedItems.Count(m => m.MediaType == MediaKind.LivePhoto);
            int vidCount = selectedItems.Count(m => m.MediaType == MediaKind.Video);
            var parts = new List<string>();
            if (imgCount > 0) parts.Add(Strings.T($"{imgCount} ảnh", $"{imgCount} photos"));
            if (liveCount > 0) parts.Add($"{liveCount} Live");
            if (vidCount > 0) parts.Add(Strings.T($"{vidCount} video", $"{vidCount} videos"));
            SelectionBreakdownText.Text = string.Join(" · ", parts);

            if (_currentSection == "people" && _selectedPersonId.HasValue)
            {
                BtnBulkAiDismiss.Content = Strings.T("Gỡ khỏi người", "Remove from person");
                BtnBulkAiDismiss.ToolTip = Strings.T("Gỡ ảnh nhận nhầm khỏi nhóm người này (không xóa ảnh gốc)", "Unlink misclassified photo(s) from this person");
                BtnBulkAiDismiss.Visibility = Visibility.Visible;
            }
            else if (_currentSection == "pets")
            {
                BtnBulkAiDismiss.Content = Strings.T("Không phải thú cưng", "Not a pet");
                BtnBulkAiDismiss.ToolTip = Strings.T("Ẩn ảnh nhận nhầm khỏi mục Thú cưng (không xóa ảnh gốc)", "Dismiss false positive from Pets");
                BtnBulkAiDismiss.Visibility = Visibility.Visible;
            }
            else if (_currentSection == "documents")
            {
                BtnBulkAiDismiss.Content = Strings.T("Không phải tài liệu", "Not a document");
                BtnBulkAiDismiss.ToolTip = Strings.T("Gỡ ảnh khỏi mục Tài liệu (giữ nguyên văn bản OCR & ảnh gốc)", "Remove from Documents (keeps original & OCR text)");
                BtnBulkAiDismiss.Visibility = Visibility.Visible;
            }
            else
            {
                BtnBulkAiDismiss.Visibility = Visibility.Collapsed;
            }

            bool inTrash = _currentSection == "trash";
            BtnBulkTrash.Content = inTrash ? Strings.T("Khôi phục", "Restore") : Strings.T("Xóa", "Delete");
            BtnBulkTrash.Icon = new SymbolIcon(inTrash ? SymbolRegular.ArrowUndo20 : SymbolRegular.Delete20);
            BtnBulkTrash.Foreground = new SolidColorBrush(inTrash ? Color.FromRgb(21, 128, 61) : Color.FromRgb(220, 38, 38));
            BtnBulkTrash.Background = new SolidColorBrush(inTrash ? Color.FromRgb(240, 253, 244) : Color.FromRgb(254, 242, 242));
            BtnBulkTrash.BorderBrush = new SolidColorBrush(inTrash ? Color.FromRgb(187, 247, 208) : Color.FromRgb(254, 202, 202));

            BtnBulkArchive.Content = _currentSection == "archive"
                ? Strings.T("Bỏ lưu trữ", "Unarchive")
                : Strings.T("Lưu trữ", "Archive");

            BtnBulkLock.Content = _currentSection == "locked"
                ? Strings.T("Mở khóa", "Unlock")
                : Strings.T("Khóa", "Lock");

            bool allFav = selectedItems.Count > 0 && selectedItems.All(m => m.IsFavorite);
            BtnBulkFav.Content = allFav ? Strings.T("Bỏ yêu thích", "Unfavorite") : Strings.T("Yêu thích", "Favorite");
        }
    }

    private List<MediaItem> GetSelectedMediaItems()
    {
        if (_selectedMediaIds.Count == 0)
            return new List<MediaItem>();

        return _currentMediaItems.Where(m => _selectedMediaIds.Contains(m.Id)).ToList();
    }

    private void OnClearSelectionClick(object sender, RoutedEventArgs e) => ClearSelection();

    private void OnBulkAddToAlbumClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedMediaItems();
        if (selected.Count == 0) return;

        var existingAlbums = _session.Repository.GetAlbums();
        var dlg = new ModernAlbumDialog(
            title: Strings.T($"Thêm {selected.Count} mục vào album", $"Add {selected.Count} items to album"),
            prompt: Strings.T("Chọn album có sẵn hoặc gõ tên album mới:", "Choose an existing album or type a new name:"),
            confirmButtonText: Strings.T("Thêm", "Add"),
            existingAlbums: existingAlbums,
            coverThumbLoader: LoadCachedThumbnailBitmap)
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.AlbumName))
        {
            string albumName = dlg.AlbumName;
            long albumId = _session.Repository.GetOrCreateAlbum(albumName);
            foreach (var item in selected)
                _session.Repository.AddMediaToAlbum(albumId, item.Id);

            ClearSelection();
            StatusText.Text = Strings.T(
                $"Đã thêm {selected.Count} mục vào album \"{albumName}\".",
                $"Added {selected.Count} items to album \"{albumName}\".");
        }
    }

    private async void OnBulkDownloadClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedMediaItems();
        if (selected.Count == 0) return;

        var dlg = new OpenFolderDialog
        {
            Title = Strings.T($"Chọn thư mục trên máy tính để tải {selected.Count} tệp gốc về", $"Choose folder to export {selected.Count} original files")
        };

        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return;

        string targetFolder = dlg.FolderName;
        int copied = 0;
        int failed = 0;

        StatusText.Text = Strings.T($"Đang tải {selected.Count} tệp gốc về máy...", $"Exporting {selected.Count} original files...");
        await Task.Run(() =>
        {
            foreach (var item in selected)
            {
                try
                {
                    string src = _session.Paths.ToFullPath(item.RelativePath);
                    if (!File.Exists(src)) { failed++; continue; }

                    string dest = Path.Combine(targetFolder, item.OriginalFileName);
                    int suffix = 1;
                    string baseName = Path.GetFileNameWithoutExtension(item.OriginalFileName);
                    string ext = Path.GetExtension(item.OriginalFileName);
                    while (File.Exists(dest))
                    {
                        dest = Path.Combine(targetFolder, $"{baseName}_{suffix++}{ext}");
                    }
                    File.Copy(src, dest, overwrite: false);
                    copied++;
                }
                catch
                {
                    failed++;
                }
            }
        });

        ClearSelection();
        StatusText.Text = failed == 0
            ? Strings.T($"Đã tải xuống thành công {copied} tệp gốc vào {targetFolder}.", $"Exported {copied} files to {targetFolder}.")
            : Strings.T($"Đã tải xuống {copied} tệp ({failed} lỗi).", $"Exported {copied} files ({failed} failed).");

        MessageBox.Show(
            Strings.T(
                $"Đã tải thành công {copied}/{selected.Count} tệp nguyên bản về:\n{targetFolder}",
                $"Successfully exported {copied}/{selected.Count} original files to:\n{targetFolder}"),
            "Tải xuống — LocalVault",
            MessageBoxButton.OK,
            failed == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
    }

    private void OnBulkFavoriteClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedMediaItems();
        if (selected.Count == 0) return;

        bool targetFav = !selected.All(m => m.IsFavorite);
        foreach (var item in selected)
            _session.Repository.SetFavorite(item.Id, targetFav);

        ClearSelection();
        RefreshCurrentView();
        StatusText.Text = targetFav
            ? Strings.T($"Đã đánh dấu yêu thích {selected.Count} mục.", $"Marked {selected.Count} items as favorite.")
            : Strings.T($"Đã bỏ yêu thích {selected.Count} mục.", $"Removed {selected.Count} items from favorites.");
    }

    private void OnBulkArchiveClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedMediaItems();
        if (selected.Count == 0) return;

        bool targetArchive = _currentSection != "archive";
        foreach (var item in selected)
            _session.Repository.SetArchived(item.Id, targetArchive);

        ClearSelection();
        RefreshCurrentView();
        StatusText.Text = targetArchive
            ? Strings.T($"Đã lưu trữ {selected.Count} mục.", $"Archived {selected.Count} items.")
            : Strings.T($"Đã bỏ lưu trữ {selected.Count} mục.", $"Unarchived {selected.Count} items.");
    }

    private void OnBulkLockClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedMediaItems();
        if (selected.Count == 0) return;

        bool targetLock = _currentSection != "locked";
        foreach (var item in selected)
            _session.Repository.SetLocked(item.Id, targetLock);

        ClearSelection();
        RefreshCurrentView();
        StatusText.Text = targetLock
            ? Strings.T($"Đã chuyển {selected.Count} mục vào Locked Folder.", $"Moved {selected.Count} items to Locked Folder.")
            : Strings.T($"Đã đưa {selected.Count} mục ra khỏi Locked Folder.", $"Removed {selected.Count} items from Locked Folder.");
    }

    private void OnBulkTrashClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedMediaItems();
        if (selected.Count == 0) return;

        bool restore = _currentSection == "trash";
        foreach (var item in selected)
        {
            if (restore)
                _session.Repository.RestoreFromTrash(item.Id);
            else
                _session.Repository.MoveToTrash(item.Id);
        }

        ClearSelection();
        RefreshCurrentView();
        StatusText.Text = restore
            ? Strings.T($"Đã khôi phục {selected.Count} mục khỏi Thùng rác.", $"Restored {selected.Count} items from Trash.")
            : Strings.T($"Đã chuyển {selected.Count} mục vào Thùng rác.", $"Moved {selected.Count} items to Trash.");
    }

    // --- Google Photos Timeline Scrubber (Year Markers + Floating Month/Year Pill) ---

    private void ScrubberTrack_SizeChanged(object sender, SizeChangedEventArgs e) => RenderScrubberMarkers();

    private void RenderScrubberMarkers()
    {
        ScrubberMarkersCanvas.Children.Clear();
        double trackHeight = ScrubberTrack.ActualHeight;
        double trackWidth = ScrubberTrack.ActualWidth;
        if (trackHeight < 40 || trackWidth < 20 || _currentTimeline.Rows.Count == 0)
        {
            ScrubberThumbPill.Visibility = Visibility.Collapsed;
            return;
        }

        ScrubberThumbPill.Visibility = Visibility.Visible;

        // Đường ray dọc mảnh ở mép phải giống thiết kế mới
        var rail = new Line
        {
            X1 = trackWidth - 11,
            X2 = trackWidth - 11,
            Y1 = 14,
            Y2 = Math.Max(20, trackHeight - 14),
            Stroke = new SolidColorBrush(Color.FromArgb(55, 148, 163, 184)),
            StrokeThickness = 1
        };
        ScrubberMarkersCanvas.Children.Add(rail);

        // Vẽ các chấm tròn nhỏ dọc theo đường ray
        int dotCount = Math.Clamp((int)(trackHeight / 46), 5, 16);
        for (int i = 0; i < dotCount; i++)
        {
            double y = 18 + (trackHeight - 36) * i / Math.Max(1, dotCount - 1);
            var dot = new Ellipse
            {
                Width = 4.5,
                Height = 4.5,
                Fill = new SolidColorBrush(Color.FromArgb(120, 148, 163, 184))
            };
            Canvas.SetLeft(dot, trackWidth - 13.25);
            Canvas.SetTop(dot, y);
            ScrubberMarkersCanvas.Children.Add(dot);
        }

        // Vẽ các nhãn Năm (2026, 2025, 2024...) gọn bên trái đường ray
        double lastLabelY = -100;
        foreach (var marker in _currentTimeline.YearMarkers)
        {
            double y = 12 + marker.NormalizedY * Math.Max(10, trackHeight - 36);
            if (y - lastLabelY < 24)
                continue;

            var yearText = new TextBlock
            {
                Text = marker.Label,
                FontSize = 11,
                FontWeight = marker == _currentTimeline.YearMarkers[0] ? FontWeights.Bold : FontWeights.Medium,
                Opacity = marker == _currentTimeline.YearMarkers[0] ? 0.92 : 0.72,
                Foreground = Foreground
            };
            Canvas.SetLeft(yearText, 6);
            Canvas.SetTop(yearText, y - 4);
            ScrubberMarkersCanvas.Children.Add(yearText);
            lastLabelY = y;
        }
    }

    private void TimelineListBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_currentTimeline.Rows.Count == 0)
            return;

        double maxScroll = Math.Max(1.0, e.ExtentHeight - e.ViewportHeight);
        double ratio = Math.Clamp(e.VerticalOffset / maxScroll, 0.0, 1.0);
        UpdateScrubberThumbPosition(ratio);

        if (_isDraggingScrubber || Math.Abs(e.VerticalChange) < 1)
            return;

        ShowScrubberPillAtRatio(ratio, autoHide: true);
    }

    private void UpdateScrubberThumbPosition(double ratio)
    {
        double travel = Math.Max(0.0, ScrubberTrack.ActualHeight - ScrubberThumbPill.Height - 26.0);
        ScrubberThumbTranslate.Y = ratio * travel;
    }

    private void ScrubberTrack_MouseEnter(object sender, MouseEventArgs e)
    {
        if (_currentTimeline.Rows.Count == 0) return;
        double ratio = GetScrubberRatioFromPoint(e.GetPosition(ScrubberTrack));
        ShowScrubberPillAtRatio(ratio, autoHide: false);
    }

    private void ScrubberTrack_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isDraggingScrubber)
        {
            ScrubberFloatingPill.Visibility = Visibility.Collapsed;
            ScrubberActiveBlueIndicator.Visibility = Visibility.Collapsed;
        }
    }

    private void ScrubberTrack_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_currentTimeline.Rows.Count == 0) return;
        _isDraggingScrubber = true;
        ScrubberTrack.CaptureMouse();
        double ratio = GetScrubberRatioFromPoint(e.GetPosition(ScrubberTrack));
        ScrollTimelineToRatio(ratio);
        ShowScrubberPillAtRatio(ratio, autoHide: false);
    }

    private void ScrubberTrack_MouseMove(object sender, MouseEventArgs e)
    {
        if (_currentTimeline.Rows.Count == 0) return;
        double ratio = GetScrubberRatioFromPoint(e.GetPosition(ScrubberTrack));
        if (_isDraggingScrubber)
        {
            ScrollTimelineToRatio(ratio);
            ShowScrubberPillAtRatio(ratio, autoHide: false);
        }
        else if (ScrubberTrack.IsMouseOver)
        {
            ShowScrubberPillAtRatio(ratio, autoHide: false);
        }
    }

    private void ScrubberTrack_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingScrubber) return;
        _isDraggingScrubber = false;
        ScrubberTrack.ReleaseMouseCapture();
        _hidePillTimer.Stop();
        _hidePillTimer.Start();
    }

    private double GetScrubberRatioFromPoint(Point pt)
    {
        double h = Math.Max(1.0, ScrubberTrack.ActualHeight - 24.0);
        return Math.Clamp((pt.Y - 12.0) / h, 0.0, 1.0);
    }

    private void ScrollTimelineToRatio(double ratio)
    {
        var sv = FindDescendantScrollViewer(TimelineListBox);
        if (sv is null) return;

        double target = ratio * Math.Max(0.0, sv.ScrollableHeight);
        sv.ScrollToVerticalOffset(target);
    }

    private void ShowScrubberPillAtRatio(double ratio, bool autoHide)
    {
        if (_currentTimeline.Rows.Count == 0)
            return;

        double targetOffset = ratio * _currentTimeline.TotalEstimatedHeight;
        TimelineRowViewModel matchedRow = _currentTimeline.Rows[0];
        foreach (var row in _currentTimeline.Rows)
        {
            if (row.CumulativeTopOffset <= targetOffset)
                matchedRow = row;
            else
                break;
        }

        if (!string.Equals(_lastScrubberLabelText, matchedRow.ScrubberLabel, StringComparison.Ordinal))
        {
            _lastScrubberLabelText = matchedRow.ScrubberLabel;
            ScrubberPillText.Text = matchedRow.ScrubberLabel;
        }

        if (ScrubberFloatingPill.Visibility != Visibility.Visible)
            ScrubberFloatingPill.Visibility = Visibility.Visible;
        if (ScrubberActiveBlueIndicator.Visibility != Visibility.Visible)
            ScrubberActiveBlueIndicator.Visibility = Visibility.Visible;

        // Dịch chuyển bằng GPU TranslateTransform -> 0 lần gọi UpdateLayout(), cuộn 60fps siêu mượt!
        double barTravel = Math.Max(0.0, ScrubberTrack.ActualHeight - ScrubberActiveBlueIndicator.Height - 26.0);
        double barY = ratio * barTravel;
        ScrubberBlueTranslate.Y = barY;
        ScrubberPillTranslate.Y = Math.Clamp(barY, 0, Math.Max(0, MediaGridPanel.ActualHeight - 44));

        _hidePillTimer.Stop();
        if (autoHide)
            _hidePillTimer.Start();
    }

    private static ScrollViewer? FindDescendantScrollViewer(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer sv)
                return sv;
            var nested = FindDescendantScrollViewer(child);
            if (nested is not null)
                return nested;
        }
        return null;
    }

    private BitmapImage? TryGetCachedThumbnailOnly(string? relPath)
    {
        if (string.IsNullOrWhiteSpace(relPath))
            return null;
        return _thumbCache.TryGet(relPath, out var cached) ? cached : null;
    }

    private static BitmapImage? LoadThumbnailFromDiskFast(string fullPath, int decodePixelHeight)
    {
        if (!File.Exists(fullPath))
            return null;

        try
        {
            byte[] bytes = File.ReadAllBytes(fullPath);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelHeight = decodePixelHeight;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private BitmapImage? LoadCachedThumbnailBitmap(string? relPath)
    {
        if (string.IsNullOrWhiteSpace(relPath))
            return null;

        if (_thumbCache.TryGet(relPath, out var cached) && cached is not null)
            return cached;

        var loaded = LoadThumbnailBitmap(relPath);
        if (loaded is not null)
        {
            _thumbCache.Set(relPath, loaded);
        }
        return loaded;
    }

    private void LoadDuplicates()
    {
        var pending = _session.Repository.GetPendingDuplicates();
        _allDuplicateRows = pending
            .Select(d =>
            {
                BitmapImage? thumb = LoadCachedThumbnailBitmap(d.ExistingMedia?.ThumbnailRelativePath);
                return new DuplicateRowViewModel(d, thumb);
            })
            .ToList();

        SectionCountLabel.Text = Strings.T($"{pending.Count} cặp chờ xác nhận", $"{pending.Count} pending");
        DupListTitleText.Text = Strings.T($"Danh sách tệp trùng lặp ({pending.Count})", $"Duplicate files ({pending.Count})");
        ApplyDuplicateListFilterAndSort();
    }

    private void ApplyDuplicateListFilterAndSort()
    {
        string search = DupSearchBox?.Text?.Trim() ?? string.Empty;
        IEnumerable<DuplicateRowViewModel> filtered = _allDuplicateRows;
        if (!string.IsNullOrWhiteSpace(search))
        {
            filtered = filtered.Where(r =>
                r.IncomingOriginalName.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                (r.Candidate.ExistingMedia?.OriginalFileName.Contains(search, StringComparison.OrdinalIgnoreCase) == true));
        }

        filtered = _dupSortMode switch
        {
            "name_asc" => filtered.OrderBy(r => r.IncomingOriginalName, StringComparer.OrdinalIgnoreCase),
            "newest" => filtered.OrderByDescending(r => r.Candidate.Id),
            _ => filtered.OrderByDescending(r => r.Candidate.IncomingFileSize).ThenBy(r => r.IncomingOriginalName, StringComparer.OrdinalIgnoreCase)
        };

        _duplicates.Clear();
        foreach (var row in filtered)
            _duplicates.Add(row);

        bool hasItems = _duplicates.Count > 0;
        DuplicateCompareGrid.Visibility = hasItems ? Visibility.Visible : Visibility.Collapsed;
        DupEmptyPanel.Visibility = hasItems ? Visibility.Collapsed : Visibility.Visible;

        if (hasItems)
        {
            DuplicatesListBox.SelectedIndex = 0;
        }
        else
        {
            DupOldImage.Source = null;
            DupNewImage.Source = null;
        }
    }

    private void DupSearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_currentSection == "duplicates")
            ApplyDuplicateListFilterAndSort();
    }

    private void OnDupSortToggleClick(object sender, RoutedEventArgs e)
    {
        _dupSortMode = _dupSortMode switch
        {
            "size_desc" => "name_asc",
            "name_asc" => "newest",
            _ => "size_desc"
        };

        BtnDupSortToggle.Content = _dupSortMode switch
        {
            "name_asc" => Strings.T("Tên A → Z", "Name A → Z"),
            "newest" => Strings.T("Mới phát hiện ↓", "Newest ↓"),
            _ => Strings.T("Dung lượng ↓", "Size ↓")
        };

        ApplyDuplicateListFilterAndSort();
    }

    private void DupOldPreview_Click(object sender, MouseButtonEventArgs e)
    {
        if (DuplicatesListBox.SelectedItem is DuplicateRowViewModel row && row.Candidate.ExistingMedia is { } existing)
        {
            _ = OpenViewerAsync(existing);
        }
    }

    private void DupNewPreview_Click(object sender, MouseButtonEventArgs e)
    {
        if (DuplicatesListBox.SelectedItem is not DuplicateRowViewModel row)
            return;

        var c = row.Candidate;
        var existing = c.ExistingMedia;

        // Ưu tiên mở trực tiếp tệp mới nhập (staging -> nguồn gốc trên PC -> bản trùng 100% trong kho nếu từ ZIP)
        string? directPath = null;
        if (!string.IsNullOrWhiteSpace(c.StagingRelativePath))
        {
            string stg = _session.Paths.ToFullPath(c.StagingRelativePath);
            if (File.Exists(stg))
                directPath = stg;
        }
        if (directPath is null && !string.IsNullOrWhiteSpace(c.IncomingSourceDisplay) && File.Exists(c.IncomingSourceDisplay))
        {
            directPath = c.IncomingSourceDisplay;
        }
        if (directPath is null && existing is not null)
        {
            string existFull = _session.Paths.ToFullPath(existing.RelativePath);
            if (File.Exists(existFull))
                directPath = existFull;
        }

        if (string.IsNullOrWhiteSpace(directPath))
        {
            MessageBox.Show("Không tìm thấy tệp gốc để phát xem trước (tệp nguồn có thể đã bị di chuyển hoặc nằm trong tệp ZIP).",
                "LocalVault", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Tạo MediaItem tạm thời trỏ thẳng vào đường dẫn tệp để mở xem mượt trong Lightbox
        var previewItem = new MediaItem
        {
            Id = existing?.Id ?? -1,
            OriginalFileName = $"{c.IncomingOriginalName} (Bản mới nhập)",
            RelativePath = directPath,
            ThumbnailRelativePath = existing?.ThumbnailRelativePath,
            MediaType = existing?.MediaType ?? (MediaFormats.IsVideo(directPath) ? MediaKind.Video : MediaKind.Image),
            Extension = Path.GetExtension(c.IncomingOriginalName),
            FileSize = c.IncomingFileSize,
            Width = c.IncomingWidth > 0 ? c.IncomingWidth : (existing?.Width ?? 0),
            Height = c.IncomingHeight > 0 ? c.IncomingHeight : (existing?.Height ?? 0),
            DurationMs = existing?.DurationMs,
            DateTakenUtc = c.IncomingDateTakenUtc ?? existing?.DateTakenUtc,
            DateTakenSource = "unknown",
            ImportedAtUtc = DateTime.UtcNow,
            Sha256 = c.IncomingSha256 ?? existing?.Sha256 ?? new string('0', 64)
        };

        _ = OpenViewerAsync(previewItem, directFullPathOverride: directPath);
    }

    private static string FormatResolutionTag(int w, int h)
    {
        if (w <= 0 || h <= 0) return string.Empty;
        int shortSide = Math.Min(w, h);
        string tag = shortSide >= 2160 ? " (4K)" : shortSide >= 1440 ? " (2K)" : shortSide >= 1080 ? " (1080p)" : shortSide >= 720 ? " (720p)" : string.Empty;
        return $" • {w} × {h}{tag}";
    }

    private void DuplicatesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DuplicatesListBox.SelectedItem is not DuplicateRowViewModel row)
            return;

        var c = row.Candidate;
        var old = c.ExistingMedia;
        bool isExact = c.MatchType == DuplicateMatchType.ExactSha256;

        DupCompareHeader.Text = isExact
            ? "So sánh tệp trùng lặp (Trùng tuyệt đối 100% SHA-256)"
            : $"So sánh tệp trùng lặp (Tương tự {c.SimilarityPercent:F1}%)";

        DupHintText.Text = isExact
            ? "Gợi ý: Trùng tuyệt đối 100% SHA-256. Bạn nên giữ bản hiện có để tránh trùng lặp."
            : "Gợi ý: Hai tệp có nội dung tương tự nhau. Hãy so sánh độ phân giải & dung lượng trước khi chọn.";

        bool isVideo = old?.MediaType == MediaKind.Video;
        Visibility vidVis = isVideo ? Visibility.Visible : Visibility.Collapsed;
        string durStr = DuplicateRowViewModel.FormatShortDuration(old?.DurationMs);

        DupOldPlayOverlay.Visibility = vidVis;
        DupOldDurationBadge.Visibility = vidVis;
        DupOldDurationText.Text = durStr;

        DupNewPlayOverlay.Visibility = vidVis;
        DupNewDurationBadge.Visibility = vidVis;
        DupNewDurationText.Text = durStr;

        if (old is not null)
        {
            var oldThumb = LoadThumbnailBitmap(old.ThumbnailRelativePath);
            DupOldImage.Source = oldThumb;
            DupOldNameVal.Text = old.OriginalFileName;
            DupOldPathVal.Text = old.RelativePath;
            DupOldPathVal.ToolTip = old.RelativePath;
            DupOldSizeVal.Text = $"{DuplicateRowViewModel.FormatHumanFileSize(old.FileSize)}{FormatResolutionTag(old.Width, old.Height)}";
            DupOldTakenVal.Text = (old.DateTakenUtc ?? old.ImportedAtUtc).ToLocalTime().ToString("dd/MM/yyyy HH:mm");
            DupOldImportedVal.Text = old.ImportedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");

            // Với trùng tuyệt đối 100%, ảnh mới giống hệt ảnh cũ nên hiển thị từ thumbnail gốc
            DupNewImage.Source = !string.IsNullOrWhiteSpace(c.StagingRelativePath)
                ? LoadBitmapFromFile(_session.Paths.ToFullPath(c.StagingRelativePath))
                : oldThumb;
        }

        DupNewNameVal.Text = c.IncomingOriginalName;
        DupNewSourceVal.Text = c.IncomingSourceDisplay;
        DupNewSourceVal.ToolTip = c.IncomingSourceDisplay;
        DupNewSizeVal.Text = $"{DuplicateRowViewModel.FormatHumanFileSize(c.IncomingFileSize)}{FormatResolutionTag(c.IncomingWidth, c.IncomingHeight)}";
        DupNewTakenVal.Text = c.IncomingDateTakenUtc?.ToLocalTime().ToString("dd/MM/yyyy HH:mm") ?? "Chưa rõ";
        DupNewAlbumVal.Text = string.IsNullOrWhiteSpace(c.IncomingAlbumName) ? "(Không)" : c.IncomingAlbumName;
    }

    private async void OnDupKeepExistingClick(object sender, RoutedEventArgs e) =>
        await ResolveSelectedDuplicateAsync(DuplicateDecisionAction.KeepExisting);

    private async void OnDupKeepBothClick(object sender, RoutedEventArgs e) =>
        await ResolveSelectedDuplicateAsync(DuplicateDecisionAction.KeepBoth);

    private async void OnDupReplaceClick(object sender, RoutedEventArgs e) =>
        await ResolveSelectedDuplicateAsync(DuplicateDecisionAction.ReplaceExisting);

    private async Task ResolveSelectedDuplicateAsync(DuplicateDecisionAction action)
    {
        if (DuplicatesListBox.SelectedItem is not DuplicateRowViewModel row)
            return;

        try
        {
            await _session.DuplicateManager.ResolveAsync(row.Candidate, action);
            StatusText.Text = Strings.T("Đã lưu quyết định xử lý ảnh trùng.", "Duplicate decision saved.");
            LoadDuplicates();
            UpdateDuplicateBadge();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "LocalVault", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void LoadStorageStats()
    {
        var s = _session.GetStorageStats();
        double totalGb = s.DriveTotalBytes / (1024.0 * 1024.0 * 1024.0);
        double freeGb = s.DriveFreeBytes / (1024.0 * 1024.0 * 1024.0);
        double mediaMb = s.MediaBytes / (1024.0 * 1024.0);
        double thumbMb = s.ThumbnailBytes / (1024.0 * 1024.0);
        double stagingMb = s.StagingBytes / (1024.0 * 1024.0);
        double dbMb = s.DatabaseBytes / (1024.0 * 1024.0);

        StorageSummaryText.Text =
            $"• Thư mục kho hiện tại: {_session.Paths.VaultRoot}\n" +
            $"• Dung lượng ổ đĩa: Còn trống {freeGb:F2} GB / Tổng {totalGb:F2} GB\n" +
            $"• Tổng media đang quản lý: {s.TotalActiveMediaCount} tệp ({s.ImageCount} ảnh, {s.VideoCount} video)\n" +
            $"• Dung lượng kho media/: {mediaMb:F2} MB\n" +
            $"• Dung lượng thumbnails/ (WebP): {thumbMb:F2} MB\n" +
            $"• Dung lượng staging/: {stagingMb:F2} MB\n" +
            $"• Database SQLite (data/vault.db): {dbMb:F2} MB\n" +
            $"• Album: {s.AlbumCount} • Ảnh trùng chờ duyệt: {s.PendingDuplicateCount} • Thùng rác: {s.TrashCount}";

        SectionCountLabel.Text = string.Empty;
    }

    // --- Import & Queue Handlers (Cho phép xếp hàng nhiều đợt liên tiếp, 1 luồng HDD an toàn) ---

    private void OnImportFolderClick(object sender, RoutedEventArgs e)
    {
        TopCreatePopup.IsOpen = false;
        var dialog = new OpenFolderDialog
        {
            Title = Strings.T("Chọn thư mục chứa ảnh / video để thêm vào hàng đợi Import", "Select media folder to enqueue")
        };

        if (dialog.ShowDialog() != true)
            return;

        _session.ImportQueue.EnqueuePaths(new[] { dialog.FolderName }, targetContext: BuildCurrentImportTargetContext());
    }

    private void OnImportTakeoutClick(object sender, RoutedEventArgs e)
    {
        TopCreatePopup.IsOpen = false;
        var dialog = new OpenFileDialog
        {
            Title = Strings.T("Chọn 1 hoặc nhiều tệp ZIP Google Takeout để thêm vào hàng đợi", "Select Google Takeout ZIP file(s)"),
            Filter = "Google Takeout ZIP (*.zip)|*.zip",
            Multiselect = true
        };

        if (dialog.ShowDialog() != true || dialog.FileNames.Length == 0)
            return;

        string label = dialog.FileNames.Length == 1
            ? Path.GetFileName(dialog.FileNames[0])
            : $"Google Takeout ({dialog.FileNames.Length} gói ZIP)";
        _session.ImportQueue.EnqueuePaths(dialog.FileNames, label, targetContext: BuildCurrentImportTargetContext());
    }

    private void OnOpenQueueClick(object sender, RoutedEventArgs e)
    {
        _currentSection = "queue";
        RefreshCurrentView();
    }

    private void OnQueuePauseResumeClick(object sender, RoutedEventArgs e)
    {
        if (_session.ImportQueue.IsPaused)
            _session.ImportQueue.Resume();
        else
            _session.ImportQueue.Pause();
    }

    private void OnQueueClearDoneClick(object sender, RoutedEventArgs e) =>
        _session.ImportQueue.ClearFinishedHistory();

    private void OnQueueAddFilesClick(object sender, RoutedEventArgs e) =>
        ImportFilesIntoCurrentContext();

    private void OnQueueAddFolderClick(object sender, RoutedEventArgs e) =>
        OnImportFolderClick(sender, e);

    private void OnQueueAddArchiveClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Strings.T("Chọn tệp nén .zip (Google Takeout) hoặc .rar để xếp vào hàng đợi", "Select .zip or .rar archives"),
            Filter = "Gói nén hỗ trợ (*.zip;*.rar)|*.zip;*.rar|Google Takeout ZIP (*.zip)|*.zip|Tệp RAR (*.rar)|*.rar",
            Multiselect = true
        };

        if (dialog.ShowDialog() != true || dialog.FileNames.Length == 0)
            return;

        EnqueueWithPreValidation(dialog.FileNames, BuildCurrentImportTargetContext());
    }

    private void OnDismissQueueValidationBannerClick(object sender, RoutedEventArgs e) =>
        QueueValidationBanner.Visibility = Visibility.Collapsed;

    private void ShowQueueValidationWarning(string title, string detail)
    {
        QueueValidationTitle.Text = title;
        QueueValidationDetail.Text = detail;
        QueueValidationBanner.Visibility = Visibility.Visible;
        StatusText.Text = $"{title} — {detail}";
    }

    /// <summary>
    /// Kiểm tra nhanh phần mở rộng cho các tệp lẻ trước khi xếp vào hàng đợi (thư mục & ZIP/RAR tiếp tục kiểm duyệt sâu ở luồng nền).
    /// </summary>
    private void EnqueueWithPreValidation(IReadOnlyList<string> rawPaths, ImportTargetContext? ctx)
    {
        var validToEnqueue = new List<string>();
        var rejectedNames = new List<string>();

        foreach (string p in rawPaths)
        {
            if (string.IsNullOrWhiteSpace(p))
                continue;

            if (Directory.Exists(p))
            {
                validToEnqueue.Add(p);
                continue;
            }

            if (File.Exists(p))
            {
                string ext = Path.GetExtension(p);
                if (ext.Equals(".crdownload", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".part", StringComparison.OrdinalIgnoreCase) ||
                    ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    rejectedNames.Add($"{Path.GetFileName(p)} (đang tải dở)");
                    continue;
                }

                if (!MediaFormats.IsSupportedDropFile(p))
                {
                    rejectedNames.Add($"{Path.GetFileName(p)} ({(string.IsNullOrEmpty(ext) ? "không đuôi" : ext)})");
                    continue;
                }

                validToEnqueue.Add(p);
            }
            else
            {
                rejectedNames.Add($"{Path.GetFileName(p)} (không tồn tại)");
            }
        }

        if (rejectedNames.Count > 0)
        {
            string sample = string.Join(", ", rejectedNames.Take(5)) + (rejectedNames.Count > 5 ? $" (+{rejectedNames.Count - 5} tệp khác)" : string.Empty);
            if (validToEnqueue.Count == 0)
            {
                string title = Strings.T(
                    $"Đã từ chối {rejectedNames.Count} tệp không hợp lệ — không có dữ liệu nào được thêm vào hàng đợi",
                    $"Rejected {rejectedNames.Count} unsupported file(s) — nothing added to queue");
                string detail = Strings.T(
                    $"Chỉ hỗ trợ Ảnh, Video, Thư mục, .ZIP và .RAR. Tệp bị loại: {sample}",
                    $"Only Photos, Videos, Folders, .ZIP and .RAR are supported. Rejected: {sample}");
                ShowQueueValidationWarning(title, detail);
                if (_currentSection != "queue")
                {
                    MessageBox.Show($"{title}\n\n{detail}", "Kiểm duyệt tệp — LocalVault", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
                return;
            }

            ShowQueueValidationWarning(
                Strings.T($"Đã tự động lọc bỏ {rejectedNames.Count} tệp không thuộc định dạng hỗ trợ", $"Filtered out {rejectedNames.Count} unsupported file(s)"),
                Strings.T($"Chỉ xếp {validToEnqueue.Count} mục hợp lệ vào hàng đợi. Đã loại: {sample}", $"Queued {validToEnqueue.Count} valid item(s). Skipped: {sample}"));
        }
        else
        {
            QueueValidationBanner.Visibility = Visibility.Collapsed;
        }

        bool added = _session.ImportQueue.TryEnqueuePaths(validToEnqueue, out var queued, targetContext: ctx);
        StatusText.Text = added
            ? Strings.T($"Đã thêm '{queued.Title}' vào hàng đợi nhập (xử lý tuần tự ở nền).", $"Added '{queued.Title}' to background import queue.")
            : Strings.T($"Đợt '{queued.Title}' đã có sẵn trong hàng đợi (không xếp trùng).", $"Batch '{queued.Title}' is already in the queue.");
    }

    private void OnQueueCancelItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is Guid taskId)
            _session.ImportQueue.CancelTask(taskId);
    }

    private void OnQueueRetryItemClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is Guid taskId)
        {
            var retried = _session.ImportQueue.RetryTask(taskId);
            if (retried is not null)
            {
                StatusText.Text = Strings.T($"Đã xếp thử lại '{retried.Title}' vào hàng đợi.", $"Re-queued '{retried.Title}'.");
            }
        }
    }

    private void OnQueueShowReportClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not Guid taskId)
            return;

        var task = _session.ImportQueue.GetSnapshot().Tasks.FirstOrDefault(t => t.TaskId == taskId);
        if (task is null) return;

        var dlg = new ImportReportDialog(task) { Owner = this };
        dlg.ShowDialog();
        if (dlg.RequestedOpenDuplicates)
        {
            _currentSection = "duplicates";
            RefreshCurrentView();
        }
    }

    private ImportQueueSnapshot? _latestPendingQueueSnapshot;
    private int _queueUiDispatchScheduled;
    private long _lastBackgroundSidebarStatsTicks;

    private void OnImportQueueUpdated(ImportQueueSnapshot snapshot)
    {
        // Bảo vệ đầu từ HDD: hễ có đợt import đang chạy thì AI & OCR tự tạm nhường đường ngay, nhập xong sẽ tự quét tiếp!
        if (snapshot.IsBusy && (_session.AiScanner.IsRunning || _session.DocumentScanner.IsRunning))
        {
            _aiYieldedToImport = true;
            _session.AiScanner.CancelScan();
            _session.DocumentScanner.CancelScan();
        }

        // Gộp (coalesce) snapshot mới nhất — tối đa chỉ có 1 lệnh UI đang xếp hàng trên Dispatcher, chống nghẽn/lag UI tuyệt đối!
        Interlocked.Exchange(ref _latestPendingQueueSnapshot, snapshot);
        if (Interlocked.CompareExchange(ref _queueUiDispatchScheduled, 1, 0) == 0)
        {
            Dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _queueUiDispatchScheduled, 0);
                var latest = Interlocked.Exchange(ref _latestPendingQueueSnapshot, null);
                if (latest is not null)
                    ApplyQueueSnapshot(latest);
            }, DispatcherPriority.Background);
        }
    }

    private void OnImportTaskProgressDelta(QueuedImportTask task, int addedImported, int addedDuplicates)
    {
        // Tuyệt đối KHÔNG gọi SQLite hay DriveInfo đồng bộ trên UI thread theo từng file!
        Dispatcher.BeginInvoke(() =>
        {
            if (addedImported > 0 && DoesTaskAffectCurrentView(task))
            {
                _pendingNewMediaCount += addedImported;
                UpdateRefreshNewBadge();
            }

            // Cập nhật badge trùng lặp & dung lượng ổ đĩa ở luồng nền tối đa 1 lần / 2.5 giây
            long nowTicks = Environment.TickCount64;
            if (nowTicks - Interlocked.Read(ref _lastBackgroundSidebarStatsTicks) >= 2500)
            {
                Interlocked.Exchange(ref _lastBackgroundSidebarStatsTicks, nowTicks);
                RefreshSidebarStatsAsync();
            }
        }, DispatcherPriority.Background);
    }

    private void RefreshSidebarStatsAsync()
    {
        string vaultRoot = _session.Paths.VaultRoot;
        _ = Task.Run(() =>
        {
            int pendingDups = 0;
            double? freeGb = null;
            double? totalGb = null;
            double? usedPct = null;

            try
            {
                pendingDups = _session.Repository.GetSummaryCounts().PendingDuplicateCount;
            }
            catch { }

            try
            {
                string? root = Path.GetPathRoot(vaultRoot);
                if (!string.IsNullOrEmpty(root))
                {
                    var d = new DriveInfo(root);
                    if (d.IsReady && d.TotalSize > 0)
                    {
                        freeGb = d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                        totalGb = d.TotalSize / (1024.0 * 1024.0 * 1024.0);
                        usedPct = Math.Clamp((double)(d.TotalSize - d.AvailableFreeSpace) / d.TotalSize * 100.0, 2.0, 100.0);
                    }
                }
            }
            catch { }

            return (pendingDups, freeGb, totalGb, usedPct);
        }).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully)
                return;

            var (pendingDups, freeGb, totalGb, usedPct) = t.Result;
            Dispatcher.BeginInvoke(() =>
            {
                BadgeDupText.Text = pendingDups.ToString();
                BadgeDupBorder.Visibility = pendingDups > 0 ? Visibility.Visible : Visibility.Collapsed;

                if (freeGb.HasValue && totalGb.HasValue && usedPct.HasValue)
                {
                    VaultDriveFreeLabel.Text = Strings.T($"{freeGb.Value:F1} GB trống / {totalGb.Value:F1} GB", $"{freeGb.Value:F1} GB free / {totalGb.Value:F1} GB");
                    SidebarDriveUsedCol.Width = new GridLength(usedPct.Value, GridUnitType.Star);
                    SidebarDriveFreeCol.Width = new GridLength(Math.Max(0.1, 100.0 - usedPct.Value), GridUnitType.Star);
                }
            }, DispatcherPriority.Background);
        }, TaskScheduler.Default);
    }

    private bool DoesTaskAffectCurrentView(QueuedImportTask task)
    {
        bool isLockedTask = task.TargetContext?.MarkAsLocked == true;
        if (isLockedTask)
            return _currentSection is "locked" or "storage";

        if (_currentSection == "albums")
        {
            if (!_selectedAlbumId.HasValue)
                return true;
            return task.TargetContext?.TargetAlbumId == _selectedAlbumId.Value;
        }

        if (_currentSection == "favorites")
            return task.TargetContext?.MarkAsFavorite == true;

        return _currentSection is "library" or "recent" or "photos_only" or "videos" or "livephotos"
            or "screenshots" or "places" or "storage";
    }

    private void UpdateRefreshNewBadge()
    {
        if (_pendingNewMediaCount <= 0)
        {
            RefreshNewCountBadge.Visibility = Visibility.Collapsed;
            BtnRefresh.ClearValue(BackgroundProperty);
            BtnRefresh.ClearValue(BorderBrushProperty);
            BtnRefresh.ClearValue(ForegroundProperty);
            BtnRefresh.ToolTip = Strings.T("Làm mới (F5)", "Refresh (F5)");
            return;
        }

        RefreshNewCountText.Text = _pendingNewMediaCount > 99 ? "99+" : $"+{_pendingNewMediaCount}";
        RefreshNewCountBadge.Visibility = Visibility.Visible;
        BtnRefresh.Background = new SolidColorBrush(Color.FromRgb(239, 246, 255));
        BtnRefresh.BorderBrush = new SolidColorBrush(Color.FromRgb(147, 197, 253));
        BtnRefresh.Foreground = new SolidColorBrush(Color.FromRgb(26, 115, 232));
        BtnRefresh.ToolTip = Strings.T(
            $"Có {_pendingNewMediaCount} mục mới vừa nhập — Bấm để làm mới (F5)",
            $"{_pendingNewMediaCount} newly imported items — Click to refresh (F5)");
    }

    private void OnImportTaskFinished(QueuedImportTask task)
    {
        RefreshSidebarStatsAsync();
        Dispatcher.BeginInvoke(() =>
        {
            // Không tự RefreshCurrentView() để tránh làm nhảy trang, mất vùng chọn hoặc gián đoạn lúc người dùng đang xem ảnh!
            // Số ảnh mới đã hiển thị ngay trên nút Làm mới (↻) để người dùng chủ động bấm khi sẵn sàng.
            if (task.Status == QueueTaskStatus.Failed && !string.IsNullOrWhiteSpace(task.ErrorMessage))
            {
                StatusText.Text = Strings.T($"Lỗi đợt '{task.Title}': {task.ErrorMessage}", $"Failed '{task.Title}': {task.ErrorMessage}");
            }
            else if (task.Report is { } r)
            {
                string refreshHint = _pendingNewMediaCount > 0
                    ? Strings.T(" — Bấm nút Làm mới (↻) hoặc F5 để hiển thị.", " — Click Refresh (↻) or F5 to view.")
                    : string.Empty;
                StatusText.Text = Strings.T(
                    $"Xong '{task.Title}': +{r.ImportedCount} mới, {r.DuplicatePendingCount} trùng chờ duyệt, {r.RejectedInvalidCount} bị loại.{refreshHint}",
                    $"Finished '{task.Title}': +{r.ImportedCount} imported, {r.DuplicatePendingCount} duplicates, {r.RejectedInvalidCount} rejected.{refreshHint}");
            }

            // Khi hàng đợi nhập đã rảnh hoàn toàn -> chủ động xếp tự quét AI cho các mục mới sau 2.2s
            if (!_session.ImportQueue.GetSnapshot().IsBusy && ((task.Report?.ImportedCount ?? 0) > 0 || _aiYieldedToImport))
            {
                _aiYieldedToImport = false;
                ScheduleProactiveAiAutoScan(delayMs: 2200);
            }
        });
    }

    private void ApplyQueueSnapshot(ImportQueueSnapshot snapshot)
    {
        int activeAndWaiting = snapshot.PendingCount + (snapshot.ActiveTask is not null ? 1 : 0);
        BadgeQueueText.Text = activeAndWaiting.ToString();
        BadgeQueueBorder.Visibility = activeAndWaiting > 0 ? Visibility.Visible : Visibility.Collapsed;

        BtnStatusOpenQueue.Content = Strings.T($"Hàng đợi ({activeAndWaiting})", $"Queue ({activeAndWaiting})");

        string pauseText = snapshot.IsPaused
            ? Strings.T("Tiếp tục", "Resume")
            : Strings.T("Tạm dừng", "Pause");
        BtnQueuePauseResume.Content = pauseText;
        BtnStatusPauseResume.Content = pauseText;
        BtnStatusPauseResume.Visibility = snapshot.IsBusy ? Visibility.Visible : Visibility.Collapsed;

        if (!_isTrashPurging)
        {
            if (snapshot.ActiveTask is { } active)
            {
                MainProgressBar.Visibility = Visibility.Visible;
                MainProgressBar.IsIndeterminate = active.Status == QueueTaskStatus.Validating || (active.TotalFiles <= 0 && active.TotalBytes <= 0);
                if (!MainProgressBar.IsIndeterminate)
                {
                    MainProgressBar.Maximum = 100.0;
                    MainProgressBar.Value = active.ProgressPercent;
                }

                string statePrefix = snapshot.IsPaused
                    ? Strings.T("[TẠM DỪNG] ", "[PAUSED] ")
                    : active.Status == QueueTaskStatus.Validating
                        ? Strings.T("[Kiểm tra] ", "[Validating] ")
                        : $"[{active.ProcessedFiles}/{Math.Max(1, active.TotalFiles)} • {active.ProgressPercent:F0}%] ";

                string speedSuffix = active.BytesPerSecond > 1024
                    ? $" ({active.BytesPerSecond / (1024.0 * 1024.0):F1} MB/s)"
                    : string.Empty;

                string pendingSuffix = snapshot.PendingCount > 0
                    ? Strings.T($" • Còn {snapshot.PendingCount} đợt chờ", $" • {snapshot.PendingCount} queued")
                    : string.Empty;

                StatusText.Text = $"{statePrefix}{active.CurrentFileName}{speedSuffix}{pendingSuffix}";
            }
            else if (snapshot.PendingCount > 0 && snapshot.IsPaused)
            {
                MainProgressBar.Visibility = Visibility.Collapsed;
                StatusText.Text = Strings.T(
                    $"Hàng đợi đang tạm dừng ({snapshot.PendingCount} đợt đang chờ).",
                    $"Queue paused ({snapshot.PendingCount} waiting).");
            }
            else
            {
                MainProgressBar.Visibility = Visibility.Collapsed;
                MainProgressBar.IsIndeterminate = false;
            }
        }

        if (_currentSection == "queue")
        {
            // Cập nhật tại chỗ bằng INotifyPropertyChanged (KHÔNG gọi Clear() mỗi 120ms -> 0 chớp nháy, bấm Hủy ăn 100%!)
            var existingById = _queueRows.ToDictionary(r => r.TaskId);
            var incomingIds = new HashSet<Guid>(snapshot.Tasks.Select(t => t.TaskId));

            // Xóa các dòng không còn trong snapshot
            for (int i = _queueRows.Count - 1; i >= 0; i--)
            {
                if (!incomingIds.Contains(_queueRows[i].TaskId))
                    _queueRows.RemoveAt(i);
            }

            // Thêm mới hoặc cập nhật tại chỗ đúng thứ tự
            for (int i = 0; i < snapshot.Tasks.Count; i++)
            {
                var t = snapshot.Tasks[i];
                if (existingById.TryGetValue(t.TaskId, out var existingRow))
                {
                    existingRow.RefreshFrom(t);
                    int curIdx = _queueRows.IndexOf(existingRow);
                    if (curIdx != i && curIdx >= 0)
                        _queueRows.Move(curIdx, i);
                }
                else
                {
                    _queueRows.Insert(Math.Min(i, _queueRows.Count), new QueueTaskRowViewModel(t));
                }
            }

            SectionCountLabel.Text = Strings.T($"{snapshot.Tasks.Count} đợt", $"{snapshot.Tasks.Count} batch(es)");
            bool hasTasks = snapshot.Tasks.Count > 0;
            QueueListContainer.Visibility = hasTasks ? Visibility.Visible : Visibility.Collapsed;
            EmptyQueueDropZone.Visibility = hasTasks ? Visibility.Collapsed : Visibility.Visible;

            // Cập nhật 4 thẻ KPI trên đầu màn Hàng đợi
            QueueStatActiveText.Text = Strings.T($"{activeAndWaiting} đợt", $"{activeAndWaiting} batch(es)");
            if (snapshot.ActiveTask is { } activeTask)
            {
                QueueStatSpeedText.Text = snapshot.IsPaused
                    ? Strings.T("Tạm dừng", "Paused")
                    : activeTask.BytesPerSecond > 1024
                        ? $"{activeTask.BytesPerSecond / (1024.0 * 1024.0):F1} MB/s"
                        : Strings.T("Đang kiểm duyệt", "Validating");

                QueueStatEtaText.Text = activeTask.EstimatedRemaining is { TotalSeconds: >= 1 } eta
                    ? Strings.T($"Ước tính còn {(eta.TotalHours >= 1 ? eta.ToString(@"hh\:mm\:ss") : eta.ToString(@"mm\:ss"))} ({activeTask.ProgressPercent:F0}%)",
                                $"ETA {(eta.TotalHours >= 1 ? eta.ToString(@"hh\:mm\:ss") : eta.ToString(@"mm\:ss"))} ({activeTask.ProgressPercent:F0}%)")
                    : Strings.T($"Đã xử lý {activeTask.ProcessedFiles}/{Math.Max(1, activeTask.TotalFiles)} tệp",
                                $"Processed {activeTask.ProcessedFiles}/{Math.Max(1, activeTask.TotalFiles)} files");
            }
            else
            {
                QueueStatSpeedText.Text = snapshot.IsPaused ? Strings.T("Tạm dừng", "Paused") : Strings.T("Sẵn sàng", "Ready");
                QueueStatEtaText.Text = snapshot.PendingCount > 0
                    ? Strings.T($"Còn {snapshot.PendingCount} đợt đang chờ", $"{snapshot.PendingCount} batch(es) waiting")
                    : Strings.T("Chưa có tác vụ đang chạy", "No active transfer");
            }

            int totalImportedSession = snapshot.Tasks.Sum(t => t.Report?.ImportedCount ?? t.ImportedFiles);
            int totalDuplicatesSession = snapshot.Tasks.Sum(t => t.Report?.DuplicatePendingCount ?? t.DuplicateFiles);
            int totalRejectedSession = snapshot.Tasks.Sum(t => t.Report?.RejectedInvalidCount ?? 0);

            QueueStatImportedText.Text = Strings.T($"+{totalImportedSession} mục", $"+{totalImportedSession} items");
            QueueStatReviewText.Text = Strings.T($"{totalDuplicatesSession} trùng • {totalRejectedSession} loại", $"{totalDuplicatesSession} dup • {totalRejectedSession} skip");
        }
    }

    // --- Drag & Drop Handlers (Hỗ trợ kéo thả nhiều đợt liên tiếp, không chặn UI) ---

    private void MainWindow_PreviewDragEnter(object sender, DragEventArgs e)
    {
        if (IsAlbumsOverviewScreen && ViewerOverlay.Visibility != Visibility.Visible && e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            DropOverlay.Visibility = Visibility.Collapsed;
            var targetAlbum = FindAlbumCardUnderDragPoint(e);
            UpdateAlbumOverviewDragSpotlight(targetAlbum, isDraggingOnAlbums: true);
            e.Effects = targetAlbum is not null ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
            return;
        }

        if (CanAcceptFileDrop(e))
        {
            var ctx = BuildCurrentImportTargetContext();
            if (ctx is { MarkAsLocked: true })
            {
                DropOverlayTitle.Text = Strings.T(
                    "Thả vào đây để nhập trực tiếp vào Locked Folder",
                    "Drop here to import directly into Locked Folder");
                DropOverlaySubtitle.Text = Strings.T(
                    "Ảnh & video sẽ được ẩn hoàn toàn khỏi Thư viện chính, Album và Tìm kiếm — chỉ hiển thị trong Locked Folder",
                    "Items will stay hidden from Library, Albums, and Search — visible only inside Locked Folder");
            }
            else if (ctx is { MarkAsFavorite: true })
            {
                DropOverlayTitle.Text = Strings.T(
                    "Thả vào đây để nhập & tự đánh dấu Yêu thích (★)",
                    "Drop here to import & mark as Favorite (★)");
                DropOverlaySubtitle.Text = Strings.T(
                    "Hỗ trợ Ảnh, Video, Thư mục, .ZIP và .RAR • Phân loại Năm/Quý bình thường và tự gắn Yêu thích",
                    "Supports Photos, Videos, Folders, .ZIP & .RAR • Organized normally and auto-starred");
            }
            else if (ctx is { TargetAlbumName: not null and not "" })
            {
                DropOverlayTitle.Text = Strings.T(
                    $"Thả vào đây để nhập & tự gắn vào album \"{ctx.TargetAlbumName}\"",
                    $"Drop here to import & tag into album \"{ctx.TargetAlbumName}\"");
                DropOverlaySubtitle.Text = Strings.T(
                    "Ảnh vẫn được phân loại theo Năm/Quý bình thường và tự động gắn vào album này trong database",
                    "Media is organized normally by Year/Quarter and linked to this album in the database");
            }
            else
            {
                DropOverlayTitle.Text = Strings.T(
                    "Thả ảnh, video, thư mục, .zip hoặc .rar vào đây để xếp vào hàng đợi",
                    "Drop photos, videos, folders, .zip or .rar here to add to queue");
                DropOverlaySubtitle.Text = Strings.T(
                    "Tự động kiểm duyệt loại tệp, lọc rác/hỏng, chống trùng SHA-256 & xử lý tuần tự bảo vệ ổ HDD",
                    "Auto file-type & SHA-256 validation, sequential HDD-safe background queue");
            }

            e.Effects = DragDropEffects.Copy;
            DropOverlay.Visibility = Visibility.Visible;
        }
        else
        {
            e.Effects = DragDropEffects.None;
            DropOverlay.Visibility = Visibility.Collapsed;
        }
        e.Handled = true;
    }

    private void MainWindow_PreviewDragOver(object sender, DragEventArgs e)
    {
        if (IsAlbumsOverviewScreen && ViewerOverlay.Visibility != Visibility.Visible && e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            DropOverlay.Visibility = Visibility.Collapsed;
            var targetAlbum = FindAlbumCardUnderDragPoint(e);
            UpdateAlbumOverviewDragSpotlight(targetAlbum, isDraggingOnAlbums: true);
            e.Effects = targetAlbum is not null ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Effects = CanAcceptFileDrop(e) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void MainWindow_PreviewDragLeave(object sender, DragEventArgs e)
    {
        var pos = e.GetPosition(this);
        if (pos.X <= 0 || pos.Y <= 0 || pos.X >= ActualWidth || pos.Y >= ActualHeight)
        {
            DropOverlay.Visibility = Visibility.Collapsed;
            UpdateAlbumOverviewDragSpotlight(null, isDraggingOnAlbums: false);
        }
    }

    private void MainWindow_PreviewDrop(object sender, DragEventArgs e)
    {
        DropOverlay.Visibility = Visibility.Collapsed;

        if (IsAlbumsOverviewScreen && ViewerOverlay.Visibility != Visibility.Visible)
        {
            var targetAlbum = FindAlbumCardUnderDragPoint(e);
            UpdateAlbumOverviewDragSpotlight(null, isDraggingOnAlbums: false);

            if (targetAlbum is null)
                return;

            if (e.Data.GetData(DataFormats.FileDrop) is not string[] albumDroppedPaths || albumDroppedPaths.Length == 0)
                return;

            e.Handled = true;
            var albumCtx = new ImportTargetContext(targetAlbum.Id, targetAlbum.Name, MarkAsLocked: false);
            EnqueueWithPreValidation(albumDroppedPaths, albumCtx);
            return;
        }

        if (!CanAcceptFileDrop(e))
            return;

        if (e.Data.GetData(DataFormats.FileDrop) is not string[] droppedPaths || droppedPaths.Length == 0)
            return;

        e.Handled = true;

        // Kiểm tra nhanh loại tệp (lọc rác tức thì) + đẩy vào hàng đợi nền kèm ngữ cảnh đích!
        var ctx = BuildCurrentImportTargetContext();
        EnqueueWithPreValidation(droppedPaths, ctx);
    }

    private bool IsCurrentScreenDropAllowed() =>
        _currentSection == "library"
        || _currentSection == "favorites"
        || _currentSection == "locked"
        || _currentSection == "queue"
        || (_currentSection == "albums" && _selectedAlbumId.HasValue);

    private bool CanAcceptFileDrop(DragEventArgs e)
    {
        if (ViewerOverlay.Visibility == Visibility.Visible)
            return false;

        // Chỉ cho phép kéo thả ở 3 màn hình đích rõ ràng: Thư viện, Album đã được tạo & đang mở, và Locked Folder!
        if (!IsCurrentScreenDropAllowed())
            return false;

        return e.Data.GetDataPresent(DataFormats.FileDrop);
    }

    // --- Lightbox Viewer (100% Async, Non-Blocking UI, Deadlock-Free LibVLC) ---

    private void NavigateViewerByOffset(int delta)
    {
        if (_viewingMedia is null || _currentMediaItems.Count == 0)
            return;

        int idx = _currentMediaItems.FindIndex(m => m.Id == _viewingMedia.Id);
        if (idx < 0) return;

        int nextIdx = idx + delta;
        if (nextIdx >= 0 && nextIdx < _currentMediaItems.Count)
        {
            _ = OpenViewerAsync(_currentMediaItems[nextIdx]);
        }
    }

    private async Task<LibVLC?> EnsureLibVlcAsync()
    {
        if (_libVlc is not null)
            return _libVlc;

        await _libVlcInitLock.WaitAsync();
        try
        {
            if (_libVlc is null)
            {
                _libVlc = await Task.Run(() => new LibVLC("--no-video-title-show"));
            }
            return _libVlc;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Không thể khởi tạo trình phát video LibVLC: {ex.Message}";
            return null;
        }
        finally
        {
            _libVlcInitLock.Release();
        }
    }

    private async Task OpenViewerAsync(MediaItem item, string? directFullPathOverride = null)
    {
        int openVersion = Interlocked.Increment(ref _viewerOpenVersion);

        _viewingMedia = item;
        _viewingDirectPathOverride = directFullPathOverride;
        _viewerZoom = 1.0;
        _videoSpeed = 1.0f;
        UpdateVideoSpeedBadge();
        _videoProgressTimer.Stop();
        _viewerIdleTimer.Stop();
        _viewerToastTimer.Stop();
        ViewerTopToastPill.Visibility = Visibility.Collapsed;
        ResetImmersiveStateImmediate();
        SetViewerChromeFaded(false, immediate: true);
        CleanupTempLivePreview();
        _activeLiveVideoPath = null;
        _isPlayingLiveClip = false;
        BtnPlayLivePhoto.Visibility = Visibility.Collapsed;
        BtnPlayLivePhoto.ToolTip = "Bật chuyển động";
        GoogleLiveMotionIcon.ResetImmediate();

        string fullPath = !string.IsNullOrWhiteSpace(directFullPathOverride)
            ? directFullPathOverride
            : _session.Paths.ToFullPath(item.RelativePath);
        PopulateViewerInfoPanel(item, item.MediaType == MediaKind.LivePhoto ? "Đang kiểm tra luồng Live Photo..." : null);
        UpdateViewerTopBarStates(item);

        // Hiện Lightbox NGAY LẬP TỨC (< 5ms)
        ViewerOverlay.Visibility = Visibility.Visible;
        ApplyViewerZoomLayout();

        if (item.MediaType == MediaKind.Video)
        {
            ImageViewerScroll.Visibility = Visibility.Collapsed;
            FullViewerImage.Source = null;
            BtnViewerZoomToggle.Visibility = Visibility.Collapsed;
            ViewerZoomControlsStrip.Visibility = Visibility.Collapsed;
            BtnViewerPrev.Visibility = Visibility.Collapsed;
            BtnViewerNext.Visibility = Visibility.Collapsed;
            VideoControlsPanel.Visibility = Visibility.Visible;
            VideoHostContainer.Visibility = Visibility.Visible;
            _activeVideoAspectWidth = item.Width > 0 ? item.Width : 16;
            _activeVideoAspectHeight = item.Height > 0 ? item.Height : 9;
            ApplyVideoHostAspectLayout();
            ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
            ViewerTopLoadingText.Text = "Đang tải video...";
            ViewerTopLoadingPill.Visibility = Visibility.Visible;
            SetSeekBarVisualRatio(0);
            SetVolumeVisual(_isVideoMuted ? 0 : _videoVolume);
            VideoTimeText.Text = $"0:00 / {FormatShortTime(item.DurationMs ?? 0)}";
            IconVideoPlayPause.Symbol = SymbolRegular.Pause20;

            StartViewerIdleMonitor();
            await StartVlcPlaybackAsync(fullPath, openVersion, isLiveClip: false);
            if (_viewerOpenVersion == openVersion && ViewerOverlay.Visibility == Visibility.Visible)
            {
                _videoProgressTimer.Start();
            }
        }
        else
        {
            StopVlcInBackgroundSerialized(openVersion);
            VideoHostContainer.Visibility = Visibility.Collapsed;
            VideoControlsPanel.Visibility = Visibility.Collapsed;
            ViewerTopLoadingPill.Visibility = Visibility.Collapsed;
            ImageViewerScroll.Visibility = Visibility.Visible;
            BtnViewerZoomToggle.Visibility = Visibility.Visible;
            BtnViewerPrev.Visibility = Visibility.Visible;
            BtnViewerNext.Visibility = Visibility.Visible;
            StartViewerIdleMonitor();

            // Tải nhanh ảnh nét (< 50ms cho JPG/PNG bằng WIC native, ~40ms JPEG cho HEIC/WebP/RAW)
            var cachedThumb = LoadCachedThumbnailBitmap(item.ThumbnailRelativePath);
            if (cachedThumb is not null)
                FullViewerImage.Source = cachedThumb;

            ViewerLoadingText.Text = "Đang tải ảnh nét...";
            ViewerLoadingOverlay.Visibility = Visibility.Visible;
            ApplyViewerZoomLayout();

            _ = Task.Run(() => DecodeHighResImageFast(fullPath)).ContinueWith(t =>
            {
                if (_viewerOpenVersion == openVersion && ViewerOverlay.Visibility == Visibility.Visible)
                {
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (_viewerOpenVersion == openVersion && ViewerOverlay.Visibility == Visibility.Visible)
                        {
                            if (t.Result is not null)
                                FullViewerImage.Source = t.Result;
                            ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
                            ApplyViewerZoomLayout();
                        }
                    });
                }
            }, TaskScheduler.Default);

            // Nếu là Live Photo, kiểm tra & trích xuất luồng video ở background thread
            if (item.MediaType == MediaKind.LivePhoto)
            {
                var liveResult = await Task.Run(() =>
                {
                    string? videoPath = ResolveLivePhotoVideoPath(item, fullPath, out string desc, out string? tempExtracted);
                    return (videoPath, desc, tempExtracted);
                });

                if (_viewerOpenVersion != openVersion || ViewerOverlay.Visibility != Visibility.Visible)
                {
                    if (!string.IsNullOrEmpty(liveResult.tempExtracted))
                    {
                        try { File.Delete(liveResult.tempExtracted); } catch { }
                    }
                    return;
                }

                _activeLiveVideoPath = liveResult.videoPath;
                _tempExtractedMotionMp4 = liveResult.tempExtracted;
                PopulateViewerInfoPanel(item, liveResult.desc);

                if (!string.IsNullOrEmpty(_activeLiveVideoPath))
                {
                    BtnPlayLivePhoto.Visibility = Visibility.Visible;
                    BtnPlayLivePhoto.ToolTip = "Bật chuyển động";
                    GoogleLiveMotionIcon.ResetImmediate();
                }
            }
        }
    }

    private void PopulateViewerInfoPanel(MediaItem item, string? liveDescription)
    {
        InfoDescriptionBox.Text = item.Description ?? string.Empty;

        DateTime effectiveTakenLocal = (item.DateTakenUtc ?? item.ImportedAtUtc).ToLocalTime();
        string sourceLabel = item.DateTakenUtc.HasValue
            ? item.DateTakenSource switch
            {
                "takeout_json" => "Google Takeout",
                "exif" => "EXIF gốc",
                "video_metadata" => "Metadata video",
                _ => "Ngày thêm vào"
            }
            : "Ngày thêm vào";

        InfoDateTitle.Text = effectiveTakenLocal.ToString("dd/MM/yyyy");
        InfoDateSub.Text = $"{effectiveTakenLocal:ddd, HH:mm}  GMT+07:00 • {sourceLabel}";

        // Cập nhật tiêu đề 2 dòng gọn gàng trên Top Bar Lightbox (tên tệp + "12 thg 12, 2026 • 14:20")
        ViewerHeaderTitle.Text = item.OriginalFileName;
        ViewerHeaderSubtitle.Text = $"{effectiveTakenLocal.Day} thg {effectiveTakenLocal.Month}, {effectiveTakenLocal.Year} • {effectiveTakenLocal:HH:mm}";

        string camera = $"{item.CameraMake} {item.CameraModel}".Trim();
        if (!string.IsNullOrWhiteSpace(camera))
        {
            InfoCameraRow.Visibility = Visibility.Visible;
            InfoCameraTitle.Text = camera;
            InfoCameraSub.Text = $"Nhập ngày {item.ImportedAtUtc.ToLocalTime():dd/MM/yyyy HH:mm}";
        }
        else
        {
            InfoCameraRow.Visibility = Visibility.Collapsed;
        }

        InfoFileTitle.Text = item.OriginalFileName;
        double mp = (item.Width > 0 && item.Height > 0) ? (item.Width * (double)item.Height) / 1_000_000.0 : 0;
        string sizeText = item.FileSize >= 1024 * 1024
            ? $"{item.FileSize / (1024.0 * 1024.0):F2} MB"
            : $"{item.FileSize / 1024.0:F0} KB";
        string mpPrefix = mp >= 0.1 ? $"{mp:F1}MP  " : string.Empty;
        string dimText = item.Width > 0 ? $"{item.Width} × {item.Height}  •  " : string.Empty;
        InfoFileSub.Text = $"{mpPrefix}{dimText}{sizeText} ({item.Extension.TrimStart('.').ToUpperInvariant()})";

        if (!string.IsNullOrWhiteSpace(liveDescription))
        {
            InfoLiveRow.Visibility = Visibility.Visible;
            InfoLiveSub.Text = liveDescription;
        }
        else
        {
            InfoLiveRow.Visibility = Visibility.Collapsed;
        }

        InfoVaultSub.Text = $"{item.RelativePath}\nSHA-256: {item.Sha256[..16]}...";

        if (item.Latitude.HasValue && item.Longitude.HasValue)
        {
            InfoLocationTitle.Text = !string.IsNullOrWhiteSpace(item.PlaceCity)
                ? $"{item.PlaceCity}, {item.PlaceCountry}".Trim(',', ' ')
                : "Vị trí GPS";
            InfoLocationSub.Text = $"{item.Latitude:F5}, {item.Longitude:F5}";
        }
        else
        {
            InfoLocationTitle.Text = "Chưa có vị trí GPS";
            InfoLocationSub.Text = "Không tìm thấy tọa độ trong metadata";
        }

        if (!string.IsNullOrWhiteSpace(item.OcrText))
        {
            InfoOcrSection.Visibility = Visibility.Visible;
            InfoOcrTextBox.Text = item.OcrText;
        }
        else
        {
            InfoOcrSection.Visibility = Visibility.Collapsed;
            InfoOcrTextBox.Text = string.Empty;
        }
    }

    private void UpdateViewerTopBarStates(MediaItem item)
    {
        IconViewerFav.Symbol = item.IsFavorite ? SymbolRegular.Star20 : SymbolRegular.Star20;
        IconViewerFav.Filled = item.IsFavorite;
        IconViewerFav.Foreground = item.IsFavorite
            ? new SolidColorBrush(Color.FromRgb(255, 213, 79))
            : Brushes.White;

        IconViewerTrash.Symbol = item.TrashedAtUtc.HasValue ? SymbolRegular.ArrowUndo20 : SymbolRegular.Delete20;
        BtnViewerTrash.ToolTip = item.TrashedAtUtc.HasValue ? "Khôi phục từ Thùng rác" : "Đưa vào Thùng rác";

        TxtMenuArchive.Text = item.IsArchived ? "Bỏ lưu trữ (Unarchive)" : "Lưu trữ (Archive)";
        TxtMenuLock.Text = item.IsLocked ? "Đưa ra khỏi Locked Folder" : "Chuyển vào Locked Folder";
        TxtMenuDocument.Text = item.IsDocument ? "Bỏ đánh dấu Tài liệu" : "Đánh dấu là Tài liệu";
    }

    /// <summary>
    /// Fit-to-screen chuẩn khi zoom = 100% (tắt hoàn toàn thanh cuộn);
    /// khi zoom > 100% tính đúng kích thước thực ảnh, hỗ trợ neo zoom chính xác tại vị trí con trỏ chuột (hoặc chính giữa) không giật nhảy.
    /// </summary>
    private void ApplyViewerZoomLayout(Point? viewportAnchorPoint = null, Point? imageAnchorRatio = null)
    {
        double stageW = Math.Max(100, ViewerMediaStage.ActualWidth);
        double stageH = Math.Max(100, ViewerMediaStage.ActualHeight);

        if (_viewerZoom <= 1.005)
        {
            _viewerZoom = 1.0;
            _isPanningZoomedImage = false;
            if (ImageViewerScroll.IsMouseCaptured)
                ImageViewerScroll.ReleaseMouseCapture();
            ImageViewerScroll.Cursor = Cursors.Arrow;
            ImageViewerScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            ImageViewerScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            FullViewerImage.Width = double.NaN;
            FullViewerImage.Height = double.NaN;
            FullViewerImage.MaxWidth = stageW;
            FullViewerImage.MaxHeight = stageH;
            ViewerZoomControlsStrip.Visibility = Visibility.Collapsed;
            IconViewerZoom.Symbol = SymbolRegular.ZoomIn20;
        }
        else
        {
            // Lưu tỷ lệ điểm neo hiện tại (mặc định tâm ảnh 0.5, 0.5; khi lăn chuột sẽ neo đúng vị trí con trỏ!)
            double ratioX = imageAnchorRatio?.X ?? 0.5;
            double ratioY = imageAnchorRatio?.Y ?? 0.5;
            if (!imageAnchorRatio.HasValue)
            {
                if (ImageViewerScroll.ScrollableWidth > 1 && ImageViewerScroll.ExtentWidth > 1)
                    ratioX = (ImageViewerScroll.HorizontalOffset + ImageViewerScroll.ViewportWidth / 2.0) / ImageViewerScroll.ExtentWidth;
                if (ImageViewerScroll.ScrollableHeight > 1 && ImageViewerScroll.ExtentHeight > 1)
                    ratioY = (ImageViewerScroll.VerticalOffset + ImageViewerScroll.ViewportHeight / 2.0) / ImageViewerScroll.ExtentHeight;
            }

            // Tính đúng tỷ lệ thật của ảnh (ảnh dọc không bị kéo rộng thêm khoảng đen gây nhảy góc!)
            double imgW = 0, imgH = 0;
            if (FullViewerImage.Source is BitmapSource bs && bs.PixelWidth > 0 && bs.PixelHeight > 0)
            {
                imgW = bs.PixelWidth;
                imgH = bs.PixelHeight;
            }
            else if (_viewingMedia is not null && _viewingMedia.Width > 0 && _viewingMedia.Height > 0)
            {
                imgW = _viewingMedia.Width;
                imgH = _viewingMedia.Height;
            }

            double baseW = stageW;
            double baseH = stageH;
            if (imgW > 0 && imgH > 0)
            {
                double fitScale = Math.Min(stageW / imgW, stageH / imgH);
                baseW = imgW * fitScale;
                baseH = imgH * fitScale;
            }

            double newW = Math.Round(baseW * _viewerZoom);
            double newH = Math.Round(baseH * _viewerZoom);

            ImageViewerScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
            ImageViewerScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            ImageViewerScroll.Cursor = _isPanningZoomedImage ? Cursors.SizeAll : Cursors.Hand;
            FullViewerImage.MaxWidth = double.PositiveInfinity;
            FullViewerImage.MaxHeight = double.PositiveInfinity;
            FullViewerImage.Width = newW;
            FullViewerImage.Height = newH;
            ViewerZoomControlsStrip.Visibility = Visibility.Visible;
            ViewerZoomPercentText.Text = $"{_viewerZoom * 100:F0}%";
            IconViewerZoom.Symbol = SymbolRegular.ZoomOut20;

            // Cập nhật layout & cuộn đồng bộ ngay lập tức để lăn chuột zoom mượt tuyệt đối, không bị nhảy 1 frame!
            ImageViewerScroll.UpdateLayout();
            double vpAnchorX = viewportAnchorPoint?.X ?? (ImageViewerScroll.ViewportWidth / 2.0);
            double vpAnchorY = viewportAnchorPoint?.Y ?? (ImageViewerScroll.ViewportHeight / 2.0);
            double targetH = Math.Clamp(ratioX * ImageViewerScroll.ExtentWidth - vpAnchorX, 0, ImageViewerScroll.ScrollableWidth);
            double targetV = Math.Clamp(ratioY * ImageViewerScroll.ExtentHeight - vpAnchorY, 0, ImageViewerScroll.ScrollableHeight);
            ImageViewerScroll.ScrollToHorizontalOffset(targetH);
            ImageViewerScroll.ScrollToVerticalOffset(targetV);
        }
    }

    private static bool IsInsideScrollBar(DependencyObject? source)
    {
        var cur = source;
        while (cur is not null)
        {
            if (cur is System.Windows.Controls.Primitives.ScrollBar)
                return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private void ImageViewerScroll_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_viewerZoom <= 1.005 || ImageViewerScroll.Visibility != Visibility.Visible)
            return;

        // Không cản thao tác khi người dùng bấm vào thanh cuộn hoặc nút chuyển ảnh trái/phải
        if (IsInsideScrollBar(e.OriginalSource as DependencyObject))
            return;
        if ((BtnViewerPrev.Visibility == Visibility.Visible && BtnViewerPrev.IsMouseOver) ||
            (BtnViewerNext.Visibility == Visibility.Visible && BtnViewerNext.IsMouseOver))
            return;

        // Kéo chuột di chuyển toàn bộ ảnh 1:1 khi đang phóng to
        _isPanningZoomedImage = true;
        _panStartMousePos = e.GetPosition(ImageViewerScroll);
        _panStartHOffset = ImageViewerScroll.HorizontalOffset;
        _panStartVOffset = ImageViewerScroll.VerticalOffset;
        ImageViewerScroll.Cursor = Cursors.SizeAll;
        ImageViewerScroll.CaptureMouse();
        e.Handled = true;
    }

    private void ImageViewerScroll_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (!_isPanningZoomedImage)
            return;

        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndZoomedImagePan();
            return;
        }

        var cur = e.GetPosition(ImageViewerScroll);
        double dx = cur.X - _panStartMousePos.X;
        double dy = cur.Y - _panStartMousePos.Y;

        if (Math.Abs(dx) > 4 || Math.Abs(dy) > 4)
            _stageClickCount = 0; // Đang kéo di chuyển ảnh -> không tính nhầm là click chuyển Full View

        double targetH = Math.Clamp(_panStartHOffset - dx, 0, ImageViewerScroll.ScrollableWidth);
        double targetV = Math.Clamp(_panStartVOffset - dy, 0, ImageViewerScroll.ScrollableHeight);
        ImageViewerScroll.ScrollToHorizontalOffset(targetH);
        ImageViewerScroll.ScrollToVerticalOffset(targetV);
        e.Handled = true;
    }

    private void ImageViewerScroll_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isPanningZoomedImage)
            return;

        EndZoomedImagePan();
        e.Handled = true;
    }

    private void ImageViewerScroll_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isPanningZoomedImage)
            EndZoomedImagePan();
    }

    private void EndZoomedImagePan()
    {
        _isPanningZoomedImage = false;
        if (ImageViewerScroll.IsMouseCaptured)
            ImageViewerScroll.ReleaseMouseCapture();
        ImageViewerScroll.Cursor = _viewerZoom > 1.005 ? Cursors.Hand : Cursors.Arrow;
    }

    private void ApplyVideoHostAspectLayout()
    {
        double stageW = ViewerMediaStage.ActualWidth;
        double stageH = ViewerMediaStage.ActualHeight;
        if (stageW < 64 || stageH < 64)
        {
            stageW = Math.Max(320, ActualWidth - (ViewerInfoPanel.Visibility == Visibility.Visible ? 340 : 0));
            stageH = Math.Max(240, ActualHeight - 180);
        }

        if (_activeVideoAspectWidth > 0 && _activeVideoAspectHeight > 0)
        {
            double scale = Math.Min(stageW / _activeVideoAspectWidth, stageH / _activeVideoAspectHeight);
            NativeVideoHost.Width = Math.Max(64, Math.Floor(_activeVideoAspectWidth * scale));
            NativeVideoHost.Height = Math.Max(64, Math.Floor(_activeVideoAspectHeight * scale));
        }
        else
        {
            NativeVideoHost.Width = stageW;
            NativeVideoHost.Height = stageH;
        }
    }

    private void ViewerMediaStage_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ViewerOverlay.Visibility != Visibility.Visible)
            return;

        WakeViewerChrome();

        if (ImageViewerScroll.Visibility == Visibility.Visible)
            ApplyViewerZoomLayout();
        if (VideoHostContainer.Visibility == Visibility.Visible)
            ApplyVideoHostAspectLayout();
    }

    private void ImageViewerScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (ViewerOverlay.Visibility != Visibility.Visible || ImageViewerScroll.Visibility != Visibility.Visible)
            return;

        // Lăn con lăn chuột trực tiếp để phóng to / thu nhỏ ảnh (từ 100% tới 600%), neo đúng vị trí con trỏ chuột!
        Point vpPos = e.GetPosition(ImageViewerScroll);
        Point? imgRatio = null;
        if (FullViewerImage.ActualWidth > 1 && FullViewerImage.ActualHeight > 1)
        {
            Point imgPos = e.GetPosition(FullViewerImage);
            imgRatio = new Point(
                Math.Clamp(imgPos.X / FullViewerImage.ActualWidth, 0.0, 1.0),
                Math.Clamp(imgPos.Y / FullViewerImage.ActualHeight, 0.0, 1.0));
        }

        double factor = e.Delta > 0 ? 1.18 : (1.0 / 1.18);
        double nextZoom = Math.Clamp(_viewerZoom * factor, 1.0, 6.0);
        if (nextZoom <= 1.03 && e.Delta < 0)
            nextZoom = 1.0;

        _viewerZoom = nextZoom;
        ApplyViewerZoomLayout(vpPos, imgRatio);
        e.Handled = true;
    }

    private void OnViewerZoomToggleClick(object sender, RoutedEventArgs e)
    {
        _viewerZoom = _viewerZoom > 1.05 ? 1.0 : 2.0;
        ApplyViewerZoomLayout();
    }

    private void OnZoomInClick(object sender, RoutedEventArgs e)
    {
        _viewerZoom = Math.Min(6.0, _viewerZoom * 1.25);
        ApplyViewerZoomLayout();
    }

    private void OnZoomOutClick(object sender, RoutedEventArgs e)
    {
        double next = _viewerZoom / 1.25;
        _viewerZoom = next <= 1.05 ? 1.0 : next;
        ApplyViewerZoomLayout();
    }

    private void OnZoomResetClick(object sender, RoutedEventArgs e)
    {
        _viewerZoom = 1.0;
        ApplyViewerZoomLayout();
    }

    private void OnViewerInfoToggleClick(object sender, RoutedEventArgs e)
    {
        ViewerInfoPanel.Visibility = ViewerInfoPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void OnViewerMoreClick(object sender, RoutedEventArgs e)
    {
        WakeViewerChrome();
        if (ViewerMorePopup.IsOpen)
        {
            ViewerMorePopup.IsOpen = false;
            return;
        }

        // Canh mép phải của khung dropdown thẳng hàng với nút ⋮ (width 296 + margin phải 10)
        ViewerMorePopup.HorizontalOffset = BtnViewerMore.ActualWidth - 306.0;
        BtnViewerMore.Background = new SolidColorBrush(Color.FromRgb(239, 246, 255));
        IconViewerMore.Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59));
        ViewerMorePopup.IsOpen = true;
    }

    private void ViewerMorePopup_Closed(object? sender, EventArgs e)
    {
        BtnViewerMore.ClearValue(BackgroundProperty);
        IconViewerMore.Foreground = Brushes.White;
    }

    private void OnViewerPrevClick(object sender, RoutedEventArgs e) => NavigateViewerByOffset(-1);
    private void OnViewerNextClick(object sender, RoutedEventArgs e) => NavigateViewerByOffset(1);

    private void OnViewerDownloadClick(object sender, RoutedEventArgs e)
    {
        if (_viewingMedia is null) return;
        string srcFull = _session.Paths.ToFullPath(_viewingMedia.RelativePath);
        if (!File.Exists(srcFull))
        {
            MessageBox.Show("Không tìm thấy tệp gốc trong kho.", "LocalVault", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Tải tệp nguyên bản về máy tính",
            FileName = _viewingMedia.OriginalFileName,
            Filter = $"Tệp gốc (*{_viewingMedia.Extension})|*{_viewingMedia.Extension}|Tất cả tệp (*.*)|*.*"
        };

        if (dlg.ShowDialog() == true)
        {
            try
            {
                File.Copy(srcFull, dlg.FileName, overwrite: true);
                StatusText.Text = $"Đã tải về: {dlg.FileName}";
                MessageBox.Show($"Đã lưu bản gốc thành công tại:\n{dlg.FileName}", "Tải về — LocalVault", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Không thể lưu tệp:\n{ex.Message}", "LocalVault", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void OnViewerAddToAlbumClick(object sender, RoutedEventArgs e)
    {
        ViewerMorePopup.IsOpen = false;
        if (_viewingMedia is null) return;

        var existingAlbums = _session.Repository.GetAlbums();
        var dlg = new ModernAlbumDialog(
            title: Strings.T("Thêm vào album", "Add to album"),
            prompt: Strings.T("Chọn album có sẵn hoặc gõ tên album mới:", "Choose an existing album or type a new name:"),
            confirmButtonText: Strings.T("Thêm", "Add"),
            existingAlbums: existingAlbums,
            coverThumbLoader: LoadCachedThumbnailBitmap)
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.AlbumName))
        {
            string albumName = dlg.AlbumName;
            long albumId = _session.Repository.GetOrCreateAlbum(albumName);
            _session.Repository.AddMediaToAlbum(albumId, _viewingMedia.Id);
            _needsGridRefreshOnViewerClose = true;
            ShowViewerToast($"Đã thêm vào album \"{albumName}\"");
        }
    }

    private void OnViewerRevealFileClick(object sender, RoutedEventArgs e)
    {
        ViewerMorePopup.IsOpen = false;
        if (_viewingMedia is null) return;
        string full = _session.Paths.ToFullPath(_viewingMedia.RelativePath);
        if (File.Exists(full))
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{full}\"",
                UseShellExecute = true
            });
        }
    }

    private void InfoDescriptionBox_LostFocus(object sender, RoutedEventArgs e) => SaveViewerDescription();

    private void InfoDescriptionBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SaveViewerDescription();
            Keyboard.ClearFocus();
        }
    }

    private void SaveViewerDescription()
    {
        if (_viewingMedia is null) return;
        string newDesc = InfoDescriptionBox.Text?.Trim() ?? string.Empty;
        if (string.Equals(_viewingMedia.Description ?? string.Empty, newDesc, StringComparison.Ordinal))
            return;

        _viewingMedia.Description = string.IsNullOrWhiteSpace(newDesc) ? null : newDesc;
        _session.Repository.UpdateDescription(_viewingMedia.Id, _viewingMedia.Description);
        StatusText.Text = "Đã lưu mô tả ảnh.";
    }

    /// <summary>
    /// Giải mã 100% chất lượng & độ phân giải ẢNH GỐC nguyên bản (không giới hạn 1600px/2048px, không nén lại):
    /// - JPG/PNG/BMP/GIF: đọc full độ phân giải gốc bằng WIC native + tự xoay chuẩn EXIF Orientation.
    /// - HEIC/AVIF/WebP/RAW: đọc full pixel BGRA32 thô không mất mát từ Magick.NET.
    /// </summary>
    private static BitmapSource? DecodeHighResImageFast(string fullPath)
    {
        if (!File.Exists(fullPath))
            return null;

        string ext = Path.GetExtension(fullPath);
        bool isWicNative = ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                           ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                           ext.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                           ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase) ||
                           ext.Equals(".gif", StringComparison.OrdinalIgnoreCase);

        if (isWicNative)
        {
            try
            {
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                BitmapSource frame = decoder.Frames[0];

                // Áp dụng đúng EXIF Orientation (1..8) để ảnh chụp dọc từ điện thoại luôn thẳng đứng mà vẫn giữ 100% pixel gốc
                ushort orientation = 1;
                if (frame.Metadata is BitmapMetadata meta && meta.ContainsQuery("/app1/ifd/{ushort=274}"))
                {
                    object? val = meta.GetQuery("/app1/ifd/{ushort=274}");
                    if (val is ushort u) orientation = u;
                }

                Transform? transform = orientation switch
                {
                    2 => new ScaleTransform(-1, 1),
                    3 => new RotateTransform(180),
                    4 => new ScaleTransform(1, -1),
                    5 => new TransformGroup { Children = { new RotateTransform(90), new ScaleTransform(-1, 1) } },
                    6 => new RotateTransform(90),
                    7 => new TransformGroup { Children = { new RotateTransform(270), new ScaleTransform(-1, 1) } },
                    8 => new RotateTransform(270),
                    _ => null
                };

                if (transform is not null)
                {
                    var transformed = new TransformedBitmap(frame, transform);
                    transformed.Freeze();
                    return transformed;
                }

                frame.Freeze();
                return frame;
            }
            catch
            {
                // Fallback sang Magick.NET nếu tệp có ICC/CMYK hoặc cấu trúc đặc biệt
            }
        }

        try
        {
            var raw = ThumbnailService.DecodeOriginalBgraPixels(fullPath);
            if (raw is { } px)
            {
                int stride = px.Width * 4;
                var bmp = BitmapSource.Create(px.Width, px.Height, 96, 96, PixelFormats.Bgra32, null, px.BgraPixels, stride);
                bmp.Freeze();
                return bmp;
            }
        }
        catch
        {
            // Fallback cuối nếu không đọc được BGRA32 thô
            try
            {
                byte[] decoded = ThumbnailService.DecodeImageForViewer(fullPath, maxDimension: 8192);
                return LoadBitmapFromBytes(decoded);
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    // --- Video Control Bar (Custom Red Seek Bar, Volume, Speed, Fullscreen) ---

    private void VideoProgressTimer_Tick(object? sender, EventArgs e)
    {
        var p = _vlcPlayer;
        if (p is null || _isSeekingVideo || ViewerOverlay.Visibility != Visibility.Visible)
            return;

        try
        {
            long len = p.Length;
            long cur = p.Time;
            if (len > 0)
            {
                double ratio = Math.Clamp((double)cur / len, 0.0, 1.0);
                SetSeekBarVisualRatio(ratio);
                VideoTimeText.Text = $"{FormatShortTime(cur)} / {FormatShortTime(len)}";
            }
            IconVideoPlayPause.Symbol = p.IsPlaying ? SymbolRegular.Pause20 : SymbolRegular.Play20;
            if (p.IsPlaying)
            {
                // Đảm bảo cửa sổ con Direct3D11 nội bộ của LibVLC không nuốt cú click chuột (để click 3 lần luôn ăn!)
                NativeVideoHost.DisableChildMouseCapture();
                if (ViewerLoadingOverlay.Visibility == Visibility.Visible)
                    ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
                if (ViewerTopLoadingPill.Visibility == Visibility.Visible)
                    ViewerTopLoadingPill.Visibility = Visibility.Collapsed;
            }
        }
        catch { }
    }

    private void CustomSeekBar_SizeChanged(object sender, SizeChangedEventArgs e) => SetSeekBarVisualRatio(_seekRatio);

    private void CustomSeekBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        _isSeekingVideo = true;
        CustomSeekBarTrack.CaptureMouse();
        double ratio = ComputeSeekRatioFromPoint(e.GetPosition(CustomSeekBarTrack));
        SetSeekBarVisualRatio(ratio);
        SeekVlcToRatio(ratio);
        e.Handled = true;
    }

    private void CustomSeekBar_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isSeekingVideo) return;
        double ratio = ComputeSeekRatioFromPoint(e.GetPosition(CustomSeekBarTrack));
        SetSeekBarVisualRatio(ratio);
        SeekVlcToRatio(ratio);
    }

    private void CustomSeekBar_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isSeekingVideo) return;
        _isSeekingVideo = false;
        CustomSeekBarTrack.ReleaseMouseCapture();
        double ratio = ComputeSeekRatioFromPoint(e.GetPosition(CustomSeekBarTrack));
        SetSeekBarVisualRatio(ratio);
        SeekVlcToRatio(ratio);
        e.Handled = true;
    }

    private double ComputeSeekRatioFromPoint(Point pt)
    {
        double w = Math.Max(1.0, CustomSeekBarTrack.ActualWidth);
        return Math.Clamp(pt.X / w, 0.0, 1.0);
    }

    private void SetSeekBarVisualRatio(double ratio)
    {
        _seekRatio = Math.Clamp(ratio, 0.0, 1.0);
        double w = CustomSeekBarTrack.ActualWidth;
        if (w <= 1) return;

        double fillW = _seekRatio * w;
        CustomSeekBarFill.Width = fillW;
        CustomSeekThumbTranslate.X = fillW - 6.0;
    }

    private void SeekVlcToRatio(double ratio)
    {
        var p = _vlcPlayer;
        if (p is null) return;
        float pos = (float)Math.Clamp(ratio, 0.0, 1.0);
        _ = Task.Run(() =>
        {
            try
            {
                if (p.Length > 0)
                    p.Time = (long)(pos * p.Length);
                else
                    p.Position = pos;
            }
            catch { }
        });
    }

    private void CustomVolume_SizeChanged(object sender, SizeChangedEventArgs e)
        => SetVolumeVisual(_isVideoMuted ? 0 : _videoVolume);

    private void CustomVolume_MouseDown(object sender, MouseButtonEventArgs e)
    {
        WakeViewerChrome();
        _isDraggingVolume = true;
        CustomVolumeTrack.CaptureMouse();
        ApplyVolumeFromPoint(e.GetPosition(CustomVolumeTrack));
        e.Handled = true;
    }

    private void CustomVolume_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingVolume) return;
        ApplyVolumeFromPoint(e.GetPosition(CustomVolumeTrack));
    }

    private void CustomVolume_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingVolume) return;
        _isDraggingVolume = false;
        CustomVolumeTrack.ReleaseMouseCapture();
        ApplyVolumeFromPoint(e.GetPosition(CustomVolumeTrack));
        e.Handled = true;
    }

    private void ApplyVolumeFromPoint(Point pt)
    {
        double w = Math.Max(1.0, CustomVolumeTrack.ActualWidth);
        double pct = Math.Clamp(pt.X / w, 0.0, 1.0) * 100.0;
        _videoVolume = pct;
        _isVideoMuted = pct < 0.5;
        SetVolumeVisual(pct);

        int vol = (int)Math.Round(pct);
        bool muted = _isVideoMuted;
        var p = _vlcPlayer;
        if (p is not null)
            _ = Task.Run(() => { try { p.Volume = vol; p.Mute = muted; } catch { } });
    }

    private void SetVolumeVisual(double percent)
    {
        double clamped = Math.Clamp(percent, 0.0, 100.0);
        if (IconVideoVolume is not null)
            IconVideoVolume.Symbol = clamped < 0.5 ? SymbolRegular.SpeakerMute20 : SymbolRegular.Speaker220;

        double w = CustomVolumeTrack.ActualWidth;
        if (w <= 1) w = CustomVolumeTrack.Width;
        if (double.IsNaN(w) || w <= 1) w = 76.0;

        double fillW = (clamped / 100.0) * w;
        CustomVolumeFill.Width = fillW;
        CustomVolumeThumbTranslate.X = fillW - 5.5;
    }

    private void OnVideoMuteClick(object sender, RoutedEventArgs e)
    {
        WakeViewerChrome();
        _isVideoMuted = !_isVideoMuted;
        if (!_isVideoMuted && _videoVolume < 5.0)
            _videoVolume = 60.0;

        SetVolumeVisual(_isVideoMuted ? 0 : _videoVolume);
        var p = _vlcPlayer;
        bool muted = _isVideoMuted;
        int vol = (int)Math.Round(_videoVolume);
        if (p is not null)
            _ = Task.Run(() => { try { p.Volume = vol; p.Mute = muted; } catch { } });
    }

    private void UpdateVideoSpeedBadge()
    {
        TxtVideoSpeedLabel.Text = $"{_videoSpeed:0.##}x";
        TxtVideoSpeedLabel.Foreground = Math.Abs(_videoSpeed - 1.0f) < 0.01f
            ? Brushes.White
            : new SolidColorBrush(Color.FromRgb(96, 165, 250));
    }

    private void OnVideoSpeedMenuClick(object sender, RoutedEventArgs e)
    {
        WakeViewerChrome();
        if (BtnVideoSpeed.ContextMenu is { } menu)
        {
            menu.PlacementTarget = BtnVideoSpeed;
            menu.IsOpen = true;
        }
    }

    private void OnVideoSpeedOptionClick(object sender, RoutedEventArgs e)
    {
        WakeViewerChrome();
        if (sender is System.Windows.Controls.MenuItem mi &&
            mi.Tag is string tagStr &&
            float.TryParse(tagStr, NumberStyles.Float, CultureInfo.InvariantCulture, out float rate))
        {
            _videoSpeed = rate;
            UpdateVideoSpeedBadge();
            var p = _vlcPlayer;
            if (p is not null)
                _ = Task.Run(() => { try { p.SetRate(rate); } catch { } });
        }
    }

    // --- Auto-Fade Video Controls + Triple-Click Immersive Full View (works even over Win32 HWND!) ---

    private void StartViewerIdleMonitor()
    {
        GetCursorPos(out _lastCursorPos);
        _lastViewerActivityUtc = DateTime.UtcNow;
        _stageClickCount = 0;
        _wasLeftMouseDown = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
        _stageClickIgnoreUntilUtc = DateTime.UtcNow.AddMilliseconds(280);
        SetViewerChromeFaded(false, immediate: true);
        _viewerIdleTimer.Start();
    }

    private void WakeViewerChrome()
    {
        _lastViewerActivityUtc = DateTime.UtcNow;
        if (!_isImmersiveChromeHidden && _viewerChromeFaded)
            SetViewerChromeFaded(false, immediate: false);
    }

    private void ViewerMediaStage_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (ViewerOverlay.Visibility != Visibility.Visible || DateTime.UtcNow < _stageClickIgnoreUntilUtc)
            return;

        // Không đếm click khi bấm nút chuyển ảnh trái/phải, thanh cuộn hoặc đang mở popup
        if (ViewerMorePopup.IsOpen || VideoSpeedMenu.IsOpen || IsInsideScrollBar(e.OriginalSource as DependencyObject))
            return;
        if (BtnViewerPrev.Visibility == Visibility.Visible && BtnViewerPrev.IsMouseOver)
            return;
        if (BtnViewerNext.Visibility == Visibility.Visible && BtnViewerNext.IsMouseOver)
            return;

        if (GetCursorPos(out var pt))
        {
            RegisterMediaStageClick(pt);
        }
    }

    private void OnNativeVideoHostClicked()
    {
        if (ViewerOverlay.Visibility != Visibility.Visible || DateTime.UtcNow < _stageClickIgnoreUntilUtc)
            return;

        if (ViewerMorePopup.IsOpen || VideoSpeedMenu.IsOpen)
            return;

        if (GetCursorPos(out var pt))
        {
            RegisterMediaStageClick(pt);
        }
    }

    private void RegisterMediaStageClick(NativePoint screenPt)
    {
        var now = DateTime.UtcNow;
        // Chống đếm trùng khi cả WPF/Win32 event và fallback cùng bắt 1 cú click
        if ((now - _lastStageClickDedupUtc).TotalMilliseconds < 55)
            return;
        _lastStageClickDedupUtc = now;

        HandleMediaStageClick(screenPt);
    }

    private void ViewerIdleTimer_Tick(object? sender, EventArgs e)
    {
        if (ViewerOverlay.Visibility != Visibility.Visible)
        {
            _viewerIdleTimer.Stop();
            SetViewerChromeFaded(false, immediate: true);
            return;
        }

        // 1. Backup bắt click trên Win32 child HWND của Direct3D11 (dùng GetForegroundWindow thay IsActive để luôn chính xác!)
        short keyState = GetAsyncKeyState(VK_LBUTTON);
        bool isDownNow = (keyState & 0x8000) != 0;
        bool clickedEdge = !_wasLeftMouseDown && isDownNow;
        _wasLeftMouseDown = isDownNow;

        if (clickedEdge && DateTime.UtcNow >= _stageClickIgnoreUntilUtc)
        {
            IntPtr myHwnd = new WindowInteropHelper(this).Handle;
            if (myHwnd != IntPtr.Zero && GetForegroundWindow() == myHwnd)
            {
                if (GetCursorPos(out var clickScreenPos) && IsPointInsideMediaStageOnly(clickScreenPos))
                {
                    RegisterMediaStageClick(clickScreenPos);
                }
            }
        }

        // Nếu đang ở chế độ Xem Full (ẩn 2 thanh bằng triple-click), không tự hiện lại khi chỉ rê chuột
        if (_isImmersiveChromeHidden)
            return;

        if (VideoControlsPanel.Visibility != Visibility.Visible)
            return;

        // 2. Tự động làm mờ nhẹ khi đang phát video & không di chuột quá 2,5 giây
        if (GetCursorPos(out var curPos))
        {
            if (Math.Abs(curPos.X - _lastCursorPos.X) >= 3 || Math.Abs(curPos.Y - _lastCursorPos.Y) >= 3)
            {
                _lastCursorPos = curPos;
                WakeViewerChrome();
                return;
            }
        }

        bool videoIsPlaying = false;
        try { videoIsPlaying = _vlcPlayer?.IsPlaying == true; } catch { }

        bool keepVisible = !videoIsPlaying
            || _isSeekingVideo
            || _isDraggingVolume
            || ViewerInfoPanel.Visibility == Visibility.Visible
            || ViewerTopBar.IsMouseOver
            || VideoControlsPanel.IsMouseOver
            || ViewerMorePopup.IsOpen
            || (BtnVideoSpeed.ContextMenu?.IsOpen == true);

        if (keepVisible)
        {
            WakeViewerChrome();
            return;
        }

        if (!_viewerChromeFaded && (DateTime.UtcNow - _lastViewerActivityUtc).TotalSeconds >= 2.5)
        {
            SetViewerChromeFaded(true, immediate: false);
        }
    }

    private bool IsPointInsideMediaStageOnly(NativePoint screenPt)
    {
        if (ViewerMediaStage.ActualWidth <= 0 || ViewerMediaStage.ActualHeight <= 0)
            return false;

        if (ViewerMorePopup.IsOpen || VideoSpeedMenu.IsOpen)
            return false;

        if (BtnViewerPrev.Visibility == Visibility.Visible && BtnViewerPrev.IsMouseOver)
            return false;
        if (BtnViewerNext.Visibility == Visibility.Visible && BtnViewerNext.IsMouseOver)
            return false;

        try
        {
            var local = ViewerMediaStage.PointFromScreen(new Point(screenPt.X, screenPt.Y));
            return local.X >= 0 && local.X <= ViewerMediaStage.ActualWidth &&
                   local.Y >= 0 && local.Y <= ViewerMediaStage.ActualHeight;
        }
        catch
        {
            return false;
        }
    }

    private void HandleMediaStageClick(NativePoint screenPt)
    {
        // Đang ở chế độ Xem Full -> click lại 1 lần để trượt 2 thanh hiện ra!
        if (_isImmersiveChromeHidden)
        {
            _stageClickCount = 0;
            _stageClickIgnoreUntilUtc = DateTime.UtcNow.AddMilliseconds(320);
            ExitImmersiveFullView();
            return;
        }

        var now = DateTime.UtcNow;
        bool withinWindow = (now - _lastStageClickUtc).TotalMilliseconds <= 800 &&
                            Math.Abs(screenPt.X - _lastStageClickPos.X) <= 90 &&
                            Math.Abs(screenPt.Y - _lastStageClickPos.Y) <= 90;

        _stageClickCount = withinWindow ? _stageClickCount + 1 : 1;
        _lastStageClickUtc = now;
        _lastStageClickPos = screenPt;

        if (_stageClickCount >= 3)
        {
            _stageClickCount = 0;
            _stageClickIgnoreUntilUtc = DateTime.UtcNow.AddMilliseconds(380);
            EnterImmersiveFullView();
        }
    }

    private void EnterImmersiveFullView()
    {
        _isImmersiveChromeHidden = true;
        int transVer = ++_immersiveTransitionVersion;

        ViewerInfoPanel.Visibility = Visibility.Collapsed;
        BtnViewerPrev.Visibility = Visibility.Collapsed;
        BtnViewerNext.Visibility = Visibility.Collapsed;

        // Xóa HoldEnd animation cũ (auto-fade) trước khi chạy animation trượt ra ngoài!
        double topStartOpacity = ViewerTopBar.Opacity < 0.25 ? 0.9 : ViewerTopBar.Opacity;
        ViewerTopBar.BeginAnimation(OpacityProperty, null);
        ViewerTopBar.Opacity = topStartOpacity;

        double botStartOpacity = VideoControlsPanel.Opacity < 0.25 ? 0.9 : VideoControlsPanel.Opacity;
        VideoControlsPanel.BeginAnimation(OpacityProperty, null);
        VideoControlsPanel.Opacity = botStartOpacity;

        var slideDuration = TimeSpan.FromMilliseconds(240);
        var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };

        // Trượt thanh trên lên trên & mờ đi
        ViewerTopBarSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, -56, slideDuration) { EasingFunction = easeIn });
        var topFade = new DoubleAnimation(topStartOpacity, 0.0, slideDuration) { EasingFunction = easeIn };
        topFade.Completed += (_, _) =>
        {
            if (_immersiveTransitionVersion != transVer || !_isImmersiveChromeHidden)
                return;

            ViewerTopBar.Visibility = Visibility.Collapsed;
            VideoControlsPanel.Visibility = Visibility.Collapsed;

            // Mở rộng khung xem phủ kín 100% cửa sổ (chế độ xem Full)
            Grid.SetRow(ViewerOverlay, 0);
            Grid.SetRowSpan(ViewerOverlay, 3);
            Dispatcher.BeginInvoke(() =>
            {
                if (VideoHostContainer.Visibility == Visibility.Visible)
                    ApplyVideoHostAspectLayout();
                if (ImageViewerScroll.Visibility == Visibility.Visible)
                    ApplyViewerZoomLayout();
            }, DispatcherPriority.Render);
        };
        ViewerTopBar.BeginAnimation(OpacityProperty, topFade);

        // Trượt thanh dưới xuống dưới & mờ đi (nếu đang mở video)
        if (VideoControlsPanel.Visibility == Visibility.Visible)
        {
            VideoControlsSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 82, slideDuration) { EasingFunction = easeIn });
            VideoControlsPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(VideoControlsPanel.Opacity, 0.0, slideDuration) { EasingFunction = easeIn });
        }
    }

    private void ExitImmersiveFullView()
    {
        _isImmersiveChromeHidden = false;
        _viewerChromeFaded = false;
        _immersiveTransitionVersion++;
        _lastViewerActivityUtc = DateTime.UtcNow;

        // Trả ViewerOverlay về ngay dưới TitleBar Windows
        Grid.SetRow(ViewerOverlay, 1);
        Grid.SetRowSpan(ViewerOverlay, 2);

        var slideDuration = TimeSpan.FromMilliseconds(240);
        var easeOut = new CubicEase { EasingMode = EasingMode.EaseOut };

        // Trượt thanh trên từ trên xuống
        ViewerTopBar.Visibility = Visibility.Visible;
        ViewerTopBarSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-56, 0, slideDuration) { EasingFunction = easeOut });
        ViewerTopBar.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, slideDuration) { EasingFunction = easeOut });

        // Trượt thanh dưới từ dưới lên (nếu đang xem video)
        if (_viewingMedia?.MediaType == MediaKind.Video)
        {
            VideoControlsPanel.Visibility = Visibility.Visible;
            VideoControlsSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(82, 0, slideDuration) { EasingFunction = easeOut });
            VideoControlsPanel.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, slideDuration) { EasingFunction = easeOut });
        }
        else if (!_isPlayingLiveClip)
        {
            BtnViewerPrev.Visibility = Visibility.Visible;
            BtnViewerNext.Visibility = Visibility.Visible;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (VideoHostContainer.Visibility == Visibility.Visible)
                ApplyVideoHostAspectLayout();
            if (ImageViewerScroll.Visibility == Visibility.Visible)
                ApplyViewerZoomLayout();
        }, DispatcherPriority.Render);
    }

    private void ResetImmersiveStateImmediate()
    {
        _isImmersiveChromeHidden = false;
        _immersiveTransitionVersion++;
        Grid.SetRow(ViewerOverlay, 1);
        Grid.SetRowSpan(ViewerOverlay, 2);
        ViewerTopBar.Visibility = Visibility.Visible;
        ViewerTopBarSlide.BeginAnimation(TranslateTransform.YProperty, null);
        ViewerTopBarSlide.Y = 0;
        VideoControlsSlide.BeginAnimation(TranslateTransform.YProperty, null);
        VideoControlsSlide.Y = 0;
    }

    private void SetViewerChromeFaded(bool faded, bool immediate)
    {
        _viewerChromeFaded = faded;
        double targetOpacity = faded ? 0.0 : 1.0;

        if (immediate)
        {
            ViewerTopBar.BeginAnimation(OpacityProperty, null);
            VideoControlsPanel.BeginAnimation(OpacityProperty, null);
            ViewerTopBar.Opacity = targetOpacity;
            VideoControlsPanel.Opacity = targetOpacity;
            return;
        }

        var anim = new DoubleAnimation
        {
            To = targetOpacity,
            Duration = TimeSpan.FromMilliseconds(faded ? 350 : 160),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        ViewerTopBar.BeginAnimation(OpacityProperty, anim);
        VideoControlsPanel.BeginAnimation(OpacityProperty, anim);
    }

    private void OnViewerFullscreenClick(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            WindowState = _preFullscreenState == WindowState.Maximized ? WindowState.Normal : _preFullscreenState;
        }
        else
        {
            _preFullscreenState = WindowState;
            WindowState = WindowState.Maximized;
        }
    }

    private static string FormatShortTime(long ms)
    {
        if (ms <= 0) return "0:00";
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.Hours > 0 ? $"{ts.Hours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes}:{ts.Seconds:D2}";
    }

    private MediaPlayer EnsureSingleVlcPlayerLocked(LibVLC vlc, IntPtr hwnd)
    {
        if (_vlcPlayer is null)
        {
            var player = new MediaPlayer(vlc)
            {
                Hwnd = hwnd,
                EnableMouseInput = false,
                EnableKeyInput = false
            };

            player.Playing += (_, _) =>
            {
                int playVer = _vlcPlaybackVersion;
                uint vw = 0, vh = 0;
                try
                {
                    player.Size(0, ref vw, ref vh);
                    // Nếu video điện thoại quay dọc có cờ xoay 90/270 trong track metadata, kiểm tra & đảo chiều
                    var tracks = player.Media?.Tracks;
                    if (tracks is not null)
                    {
                        foreach (var tr in tracks)
                        {
                            if (tr.TrackType == TrackType.Video)
                            {
                                var ori = tr.Data.Video.Orientation;
                                if (ori is VideoOrientation.LeftBottom or VideoOrientation.RightTop or VideoOrientation.LeftTop or VideoOrientation.RightBottom)
                                {
                                    (vw, vh) = (vh, vw);
                                }
                                break;
                            }
                        }
                    }
                }
                catch { }

                Dispatcher.BeginInvoke(() =>
                {
                    if (_viewerOpenVersion == playVer)
                    {
                        if (vw > 0 && vh > 0)
                        {
                            _activeVideoAspectWidth = vw;
                            _activeVideoAspectHeight = vh;
                            ApplyVideoHostAspectLayout();
                        }
                        NativeVideoHost.DisableChildMouseCapture();
                        ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
                        ViewerTopLoadingPill.Visibility = Visibility.Collapsed;
                        IconVideoPlayPause.Symbol = SymbolRegular.Pause20;

                        if (_vlcIsLiveClip && _isPlayingLiveClip)
                        {
                            GoogleLiveMotionIcon.State = MotionPhotoIconState.Playing;
                            BtnPlayLivePhoto.ToolTip = "Tắt chuyển động";
                        }
                    }
                });
            };

            player.EndReached += (_, _) =>
            {
                int playVer = _vlcPlaybackVersion;
                bool wasLive = _vlcIsLiveClip;
                Dispatcher.BeginInvoke(() =>
                {
                    if (_viewerOpenVersion != playVer)
                        return;

                    if (wasLive && _isPlayingLiveClip)
                    {
                        StopLivePhotoClip();
                    }
                    else
                    {
                        SetSeekBarVisualRatio(1.0);
                        IconVideoPlayPause.Symbol = SymbolRegular.Play20;
                    }
                });
            };

            _vlcPlayer = player;
        }

        return _vlcPlayer;
    }

    private async Task StartVlcPlaybackAsync(string videoFullPath, int expectedVersion, bool isLiveClip)
    {
        if (!File.Exists(videoFullPath))
        {
            ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
            ViewerTopLoadingPill.Visibility = Visibility.Collapsed;
            StatusText.Text = $"Không tìm thấy tệp video: {videoFullPath}";
            return;
        }

        // Chờ 1 nhịp render để Win32VideoHost chắc chắn đã tạo xong child HWND
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Loaded);
        IntPtr hwnd = NativeVideoHost.VideoHandle;
        for (int i = 0; i < 15 && hwnd == IntPtr.Zero; i++)
        {
            await Task.Delay(25);
            hwnd = NativeVideoHost.VideoHandle;
        }

        if (hwnd == IntPtr.Zero || _viewerOpenVersion != expectedVersion || ViewerOverlay.Visibility != Visibility.Visible)
        {
            ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
            ViewerTopLoadingPill.Visibility = Visibility.Collapsed;
            return;
        }

        var vlc = await EnsureLibVlcAsync();
        if (vlc is null || _viewerOpenVersion != expectedVersion || ViewerOverlay.Visibility != Visibility.Visible)
        {
            ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
            ViewerTopLoadingPill.Visibility = Visibility.Collapsed;
            return;
        }

        int targetVolume = (int)Math.Clamp(Math.Round(_videoVolume), 0, 100);
        bool targetMuted = _isVideoMuted;

        try
        {
            // Tuần tự hóa 100% thao tác Stop cũ -> Play mới trên CÙNG 1 MediaPlayer + CÙNG 1 HWND
            // Loại bỏ tuyệt đối xung đột Direct3D11 SwapChain gây bung cửa sổ rời "VLC (Direct3D11 output)"!
            await Task.Run(async () =>
            {
                await _vlcOpLock.WaitAsync();
                try
                {
                    if (_viewerOpenVersion != expectedVersion)
                        return;

                    var player = EnsureSingleVlcPlayerLocked(vlc, hwnd);

                    // Dừng dứt điểm luồng cũ trước khi nạp luồng mới vào cùng HWND
                    if (player.State is VLCState.Playing or VLCState.Paused or VLCState.Opening or VLCState.Buffering or VLCState.Ended)
                    {
                        player.Stop();
                    }

                    if (_viewerOpenVersion != expectedVersion)
                        return;

                    if (player.Hwnd != hwnd)
                        player.Hwnd = hwnd;

                    _vlcPlaybackVersion = expectedVersion;
                    _vlcIsLiveClip = isLiveClip;

                    player.Volume = targetVolume;
                    player.Mute = targetMuted;
                    player.SetRate(1.0f);

                    using var vlcMedia = new LibVLCSharp.Shared.Media(vlc, new Uri(videoFullPath));
                    player.Play(vlcMedia);
                }
                finally
                {
                    _vlcOpLock.Release();
                }
            });
        }
        catch (Exception ex)
        {
            ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
            ViewerTopLoadingPill.Visibility = Visibility.Collapsed;
            if (isLiveClip)
                StopLivePhotoClip();
            StatusText.Text = $"Không thể phát video qua LibVLC: {ex.Message}";
        }
    }

    private string? ResolveLivePhotoVideoPath(MediaItem item, string fullImagePath, out string sourceDescription, out string? tempExtractedPath)
    {
        tempExtractedPath = null;

        // 1. Apple Live Photo (HEIC/JPG + tệp companion .MOV/.MP4 đi kèm)
        if (!string.IsNullOrWhiteSpace(item.LiveVideoRelativePath))
        {
            string companionFull = _session.Paths.ToFullPath(item.LiveVideoRelativePath);
            if (File.Exists(companionFull))
            {
                sourceDescription = $"Apple Live Photo ({Path.GetFileName(companionFull)})";
                return companionFull;
            }
        }

        // 2. Android / Pixel / Samsung Motion Photo (video MP4 nhúng bên trong file .JPG)
        string tempPreview = Path.Combine(_session.Paths.StagingTempDirectory, $"live_preview_{item.Sha256[..12]}_{Guid.NewGuid():N}.mp4");
        string? extracted = MotionPhotoExtractor.ExtractEmbeddedMp4ToFile(fullImagePath, tempPreview);
        if (!string.IsNullOrEmpty(extracted) && File.Exists(extracted))
        {
            tempExtractedPath = extracted;
            sourceDescription = "Motion Photo (MP4 nhúng trong ảnh)";
            return extracted;
        }

        sourceDescription = "Live Photo (chưa có luồng video đi kèm)";
        return null;
    }

    private async void OnPlayLivePhotoClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_activeLiveVideoPath) || !File.Exists(_activeLiveVideoPath))
            return;

        if (_isPlayingLiveClip)
        {
            StopLivePhotoClip();
            return;
        }

        int currentVersion = _viewerOpenVersion;
        _isPlayingLiveClip = true;
        GoogleLiveMotionIcon.State = MotionPhotoIconState.Loading;
        BtnPlayLivePhoto.ToolTip = "Đang tải chuyển động...";
        ImageViewerScroll.Visibility = Visibility.Collapsed;
        BtnViewerPrev.Visibility = Visibility.Collapsed;
        BtnViewerNext.Visibility = Visibility.Collapsed;
        VideoHostContainer.Visibility = Visibility.Visible;
        _activeVideoAspectWidth = (_viewingMedia?.Width ?? 0) > 0 ? _viewingMedia!.Width : 16;
        _activeVideoAspectHeight = (_viewingMedia?.Height ?? 0) > 0 ? _viewingMedia!.Height : 9;
        ApplyVideoHostAspectLayout();
        ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
        ViewerTopLoadingPill.Visibility = Visibility.Collapsed;

        await StartVlcPlaybackAsync(_activeLiveVideoPath, currentVersion, isLiveClip: true);
    }

    private void StopLivePhotoClip()
    {
        _isPlayingLiveClip = false;
        GoogleLiveMotionIcon.State = MotionPhotoIconState.Idle;
        BtnPlayLivePhoto.ToolTip = "Bật chuyển động";
        StopVlcInBackgroundSerialized(_viewerOpenVersion);
        ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
        ViewerTopLoadingPill.Visibility = Visibility.Collapsed;
        VideoHostContainer.Visibility = Visibility.Collapsed;
        ImageViewerScroll.Visibility = Visibility.Visible;
        BtnViewerPrev.Visibility = Visibility.Visible;
        BtnViewerNext.Visibility = Visibility.Visible;
    }

    private void CleanupTempLivePreview()
    {
        string? toDelete = _tempExtractedMotionMp4;
        _tempExtractedMotionMp4 = null;
        if (string.IsNullOrWhiteSpace(toDelete))
            return;

        _ = Task.Run(async () =>
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    if (File.Exists(toDelete))
                        File.Delete(toDelete);
                    break;
                }
                catch
                {
                    await Task.Delay(250);
                }
            }
        });
    }

    private void CloseViewer()
    {
        ViewerMorePopup.IsOpen = false;
        int closeVersion = Interlocked.Increment(ref _viewerOpenVersion);
        _videoProgressTimer.Stop();
        _viewerIdleTimer.Stop();
        _viewerToastTimer.Stop();
        ViewerTopToastPill.Visibility = Visibility.Collapsed;
        ResetImmersiveStateImmediate();
        SetViewerChromeFaded(false, immediate: true);
        _isPlayingLiveClip = false;
        _viewerZoom = 1.0;
        StopVlcInBackgroundSerialized(closeVersion);
        CleanupTempLivePreview();
        _activeLiveVideoPath = null;
        BtnPlayLivePhoto.Visibility = Visibility.Collapsed;
        BtnPlayLivePhoto.ToolTip = "Bật chuyển động";
        GoogleLiveMotionIcon.ResetImmediate();
        ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
        ViewerTopLoadingPill.Visibility = Visibility.Collapsed;
        VideoHostContainer.Visibility = Visibility.Collapsed;
        ViewerInfoPanel.Visibility = Visibility.Collapsed;
        FullViewerImage.Source = null;
        ViewerOverlay.Visibility = Visibility.Collapsed;
        _viewingMedia = null;

        if (_needsGridRefreshOnViewerClose)
        {
            _needsGridRefreshOnViewerClose = false;
            RefreshCurrentView();
        }
    }

    /// <summary>
    /// Dừng MediaPlayer tuần tự trên background thread qua _vlcOpLock (không deadlock, không tranh chấp HWND).
    /// </summary>
    private void StopVlcInBackgroundSerialized(int expectedVersion)
    {
        _ = Task.Run(async () =>
        {
            await _vlcOpLock.WaitAsync();
            try
            {
                // Nếu đã có lệnh mở video mới hơn thay thế, để StartVlcPlaybackAsync tự xử lý Stop->Play
                if (_viewerOpenVersion != expectedVersion)
                    return;

                var p = _vlcPlayer;
                if (p is not null && p.State is VLCState.Playing or VLCState.Paused or VLCState.Opening or VLCState.Buffering or VLCState.Ended)
                {
                    try { p.Stop(); } catch { }
                }
            }
            finally
            {
                _vlcOpLock.Release();
            }
        });
    }

    private void DisposeVlcOnClosing()
    {
        var p = _vlcPlayer;
        _vlcPlayer = null;
        var vlc = _libVlc;
        _libVlc = null;

        if (p is not null)
        {
            try { p.Stop(); } catch { }
            try { p.Hwnd = IntPtr.Zero; } catch { }
            try { p.Dispose(); } catch { }
        }
        if (vlc is not null)
        {
            try { vlc.Dispose(); } catch { }
        }
    }

    private void OnCloseViewerClick(object sender, RoutedEventArgs e) => CloseViewer();
    private void OnVideoPlayPauseClick(object sender, RoutedEventArgs e)
    {
        var p = _vlcPlayer;
        if (p is null) return;

        // Nếu video đã chạy hết (Ended), bấm Play sẽ phát lại từ đầu trên cùng MediaPlayer!
        if (p.State == VLCState.Ended && _viewingMedia is not null)
        {
            string full = !string.IsNullOrWhiteSpace(_viewingDirectPathOverride)
                ? _viewingDirectPathOverride
                : _session.Paths.ToFullPath(_viewingMedia.RelativePath);
            int ver = _viewerOpenVersion;
            _ = StartVlcPlaybackAsync(full, ver, isLiveClip: false);
            return;
        }

        bool wasPlaying = p.IsPlaying;
        IconVideoPlayPause.Symbol = wasPlaying ? SymbolRegular.Play20 : SymbolRegular.Pause20;
        _ = Task.Run(() => { try { p.Pause(); } catch { } });
    }

    private void OnViewerFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (_viewingMedia is null) return;
        _viewingMedia.IsFavorite = !_viewingMedia.IsFavorite;
        _session.Repository.SetFavorite(_viewingMedia.Id, _viewingMedia.IsFavorite);
        UpdateViewerTopBarStates(_viewingMedia);
        _needsGridRefreshOnViewerClose = true;
    }

    private void ShowViewerToast(string message)
    {
        ViewerTopToastText.Text = message;
        ViewerTopToastPill.Visibility = Visibility.Visible;
        StatusText.Text = message;
        WakeViewerChrome();
        _viewerToastTimer.Stop();
        _viewerToastTimer.Start();
    }

    private void RemoveCurrentViewerItemAndAdvance(string toastMessage)
    {
        if (_viewingMedia is null)
            return;

        long removedId = _viewingMedia.Id;
        int idx = _currentMediaItems.FindIndex(m => m.Id == removedId);
        if (idx >= 0)
            _currentMediaItems.RemoveAt(idx);

        _needsGridRefreshOnViewerClose = true;

        if (_currentMediaItems.Count == 0)
        {
            CloseViewer();
            StatusText.Text = toastMessage;
            return;
        }

        int nextIdx = idx >= 0 ? Math.Min(idx, _currentMediaItems.Count - 1) : 0;
        _ = OpenViewerAsync(_currentMediaItems[nextIdx]);
        ShowViewerToast(toastMessage);
    }

    private void OnViewerArchiveClick(object sender, RoutedEventArgs e)
    {
        ViewerMorePopup.IsOpen = false;
        if (_viewingMedia is null) return;
        bool targetArchive = !_viewingMedia.IsArchived;
        _viewingMedia.IsArchived = targetArchive;
        _session.Repository.SetArchived(_viewingMedia.Id, targetArchive);
        string msg = targetArchive
            ? $"Đã lưu trữ '{_viewingMedia.OriginalFileName}'"
            : $"Đã bỏ lưu trữ '{_viewingMedia.OriginalFileName}'";
        RemoveCurrentViewerItemAndAdvance(msg);
    }

    private void OnViewerLockClick(object sender, RoutedEventArgs e)
    {
        ViewerMorePopup.IsOpen = false;
        if (_viewingMedia is null) return;
        bool targetLocked = !_viewingMedia.IsLocked;
        _viewingMedia.IsLocked = targetLocked;
        _session.Repository.SetLocked(_viewingMedia.Id, targetLocked);
        string msg = targetLocked
            ? $"Đã chuyển '{_viewingMedia.OriginalFileName}' vào Locked Folder"
            : $"Đã đưa '{_viewingMedia.OriginalFileName}' ra khỏi Locked Folder";
        RemoveCurrentViewerItemAndAdvance(msg);
    }

    private void OnViewerTrashClick(object sender, RoutedEventArgs e)
    {
        if (_viewingMedia is null) return;
        string name = _viewingMedia.OriginalFileName;
        string msg;
        if (_viewingMedia.TrashedAtUtc.HasValue)
        {
            _session.Repository.RestoreFromTrash(_viewingMedia.Id);
            msg = $"Đã khôi phục '{name}' thành công";
        }
        else
        {
            _session.Repository.MoveToTrash(_viewingMedia.Id);
            msg = $"Đã xóa '{name}' (chuyển vào Thùng rác)";
        }

        RemoveCurrentViewerItemAndAdvance(msg);
    }

    // --- Storage, Backup & Trash 30-day Cleanup ---

    private void OnBackupNowClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string backupPath = _session.CreateManualBackup();
            MessageBox.Show($"Đã sao lưu database thành công tại:\n{backupPath}\n\nLưu ý: Sao lưu trên cùng ổ HDD chỉ phòng lỗi database, hãy sao lưu thêm sang ổ đĩa thứ 2 định kỳ.",
                "LocalVault Backup", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "LocalVault", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnManualCheckTrashClick(object sender, RoutedEventArgs e) =>
        await CheckAndPurgeExpiredTrashAsync(showWhenEmpty: true);

    private async Task CheckAndPurgeExpiredTrashAsync(bool showWhenEmpty)
    {
        int expiredCount = _session.TrashCleanup.CountExpiredItems(_session.Config.TrashRetentionDays);
        if (expiredCount == 0)
        {
            if (showWhenEmpty)
                MessageBox.Show("Không có tệp media rác nào quá hạn 30 ngày.", "LocalVault", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(
            $"Phát hiện {expiredCount} tệp trong Thùng rác đã quá {_session.Config.TrashRetentionDays} ngày.\n" +
            "Nhấn OK để tiến hành xóa vĩnh viễn cả tệp vật lý và bản ghi database (có thanh tiến trình).",
            "Dọn dẹp Thùng rác quá hạn — LocalVault",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.OK)
            return;

        SetBusy(true, $"Đang dọn {expiredCount} tệp media rác quá 30 ngày...");
        try
        {
            var progress = new Progress<TrashCleanupProgress>(p =>
            {
                MainProgressBar.Maximum = Math.Max(1, p.Total);
                MainProgressBar.Value = p.Processed;
                StatusText.Text = $"Đang xóa file rác [{p.Processed}/{p.Total}]: {p.CurrentFileName}";
            });

            int purged = await _session.TrashCleanup.PurgeExpiredTrashAsync(_session.Config.TrashRetentionDays, progress);
            StatusText.Text = $"Đã xóa vĩnh viễn {purged} tệp rác quá hạn 30 ngày.";
            RefreshCurrentView();
        }
        finally
        {
            SetBusy(false, StatusText.Text);
        }
    }

    // --- Settings Handlers ---

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingSettings || ThemeCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag)
            return;

        _session.Config.Theme = tag;
        _session.SaveConfig();
        ApplicationThemeManager.Apply(tag == "Light" ? ApplicationTheme.Light : ApplicationTheme.Dark);
        UpdateActiveNavHighlight();
        RenderScrubberMarkers();
    }

    private void LanguageCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingSettings || LanguageCombo.SelectedItem is not ComboBoxItem item || item.Tag is not string tag)
            return;

        _session.Config.Language = tag;
        _session.SaveConfig();
        Strings.CurrentLanguage = tag;
        ApplyLocalization();
        RefreshCurrentView();
    }

    private void OnTrashRestoreAllClick(object sender, RoutedEventArgs e)
    {
        var trashed = _session.Repository.QueryMedia(onlyTrashed: true, limit: 10000);
        if (trashed.Count == 0) return;

        foreach (var item in trashed)
            _session.Repository.RestoreFromTrash(item.Id);

        ClearSelection();
        RefreshCurrentView();
        StatusText.Text = Strings.T($"Đã khôi phục toàn bộ {trashed.Count} tệp về Thư viện.", $"Restored all {trashed.Count} items to Library.");
    }

    private async void OnTrashEmptyAllClick(object sender, RoutedEventArgs e)
    {
        var trashed = _session.Repository.QueryMedia(onlyTrashed: true, limit: 10000);
        if (trashed.Count == 0) return;

        var confirm = MessageBox.Show(
            $"XÁC NHẬN XÓA VĨNH VIỄN\n\nBạn có chắc chắn muốn xóa vĩnh viễn toàn bộ {trashed.Count} ảnh/video trong Thùng rác không?\n\nHành động này sẽ xóa cả tệp vật lý trong thư mục media/ và KHÔNG THỂ hoàn tác!",
            "Xóa vĩnh viễn Thùng rác — LocalVault",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (confirm != MessageBoxResult.Yes)
            return;

        SetBusy(true, $"Đang xóa vĩnh viễn {trashed.Count} tệp trong Thùng rác...");
        try
        {
            var progress = new Progress<TrashCleanupProgress>(p =>
            {
                MainProgressBar.Maximum = Math.Max(1, p.Total);
                MainProgressBar.Value = p.Processed;
                StatusText.Text = $"Đang xóa vĩnh viễn [{p.Processed}/{p.Total}]: {p.CurrentFileName}";
            });

            int purged = await _session.TrashCleanup.PurgeItemsPermanentlyAsync(trashed, progress);
            ClearSelection();
            StatusText.Text = $"Đã xóa vĩnh viễn {purged} tệp khỏi Thùng rác theo xác nhận của bạn.";
            RefreshCurrentView();
        }
        finally
        {
            SetBusy(false, StatusText.Text);
        }
    }

    private void ProtectReadOnlyCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;
        _session.Config.ProtectOriginalMediaReadOnly = ProtectReadOnlyCheckBox.IsChecked == true;
        _session.SaveConfig();
    }

    private void AutoTrashCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;
        _session.Config.AutoEmptyTrashAfter30Days = AutoTrashCheckBox.IsChecked == true;
        _session.SaveConfig();
    }

    private void AutoScanAiCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;
        _session.Config.AutoScanAiAfterImport = AutoScanAiCheckBox.IsChecked == true;
        _session.SaveConfig();
        if (_session.Config.AutoScanAiAfterImport)
            ScheduleProactiveAiAutoScan(delayMs: 1200);
    }

    private void AutoDeleteTakeoutZipCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;
        _session.Config.AutoDeleteVerifiedTakeoutZip = AutoDeleteTakeoutZipCheckBox.IsChecked == true;
        _session.SaveConfig();
    }

    private void OnOpenTakeoutInboxClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string dir = _session.TakeoutInboxWatcher.InboxDirectory;
            Directory.CreateDirectory(dir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = Strings.T($"Không thể mở thư mục takeout_inbox: {ex.Message}", $"Could not open takeout_inbox: {ex.Message}");
        }
    }

    private void OnScanTakeoutInboxNowClick(object sender, RoutedEventArgs e)
    {
        int added = _session.TakeoutInboxWatcher.ScanNow(requireTwoCycleStability: false);
        StatusText.Text = added > 0
            ? Strings.T($"Đã phát hiện và xếp {added} gói Takeout .zip từ takeout_inbox/ vào Hàng đợi.", $"Queued {added} Takeout .zip file(s) from takeout_inbox/.")
            : Strings.T("Chưa có gói .zip hoàn chỉnh mới nào trong takeout_inbox/.", "No new completed .zip files found in takeout_inbox/.");
    }

    private void OnInboxWatcherStatusMessage(string message)
    {
        Dispatcher.BeginInvoke(() => StatusText.Text = message, DispatcherPriority.Background);
    }

    // --- Helpers ---

    private void SetBusy(bool busy, string status)
    {
        _isTrashPurging = busy;
        MainProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = status;
    }

    private BitmapImage? LoadThumbnailBitmap(string? relPath)
    {
        if (string.IsNullOrWhiteSpace(relPath))
            return null;

        string full = _session.Paths.ToFullPath(relPath);
        return LoadBitmapFromFile(full);
    }

    private static BitmapImage? LoadBitmapFromFile(string fullPath)
    {
        if (!File.Exists(fullPath))
            return null;

        try
        {
            byte[] bytes = File.ReadAllBytes(fullPath);
            return LoadBitmapFromBytes(bytes);
        }
        catch
        {
            return null;
        }
    }

    private static BitmapImage LoadBitmapFromBytes(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    // ==================== AI LOCAL: PEOPLE & PETS UI ====================

    private long? _selectedPersonId;
    private string _selectedPetKind = "all";
    private bool _showHiddenPeople;
    private List<PersonGroup> _peopleGroups = new();
    private LocalVault.Core.AI.AiScanProgress? _latestAiProgress;
    private int _aiUiDispatchScheduled;
    private DispatcherTimer? _aiAutoScanDebounceTimer;
    private volatile bool _aiYieldedToImport;

    private void ScheduleProactiveAiAutoScan(int delayMs = 2500)
    {
        if (!_session.Config.AutoScanAiAfterImport)
            return;
        if (!_session.AiScanner.HasFaceModels && !_session.AiScanner.HasPetModels)
            return;

        if (_aiAutoScanDebounceTimer is null)
        {
            _aiAutoScanDebounceTimer = new DispatcherTimer();
            _aiAutoScanDebounceTimer.Tick += (_, _) =>
            {
                _aiAutoScanDebounceTimer.Stop();
                TriggerProactiveAiAutoScanIfNeeded();
            };
        }

        _aiAutoScanDebounceTimer.Stop();
        _aiAutoScanDebounceTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(500, delayMs));
        _aiAutoScanDebounceTimer.Start();
    }

    private void TriggerProactiveAiAutoScanIfNeeded()
    {
        if (!_session.Config.AutoScanAiAfterImport || _session.AiScanner.IsRunning || _session.ImportQueue.GetSnapshot().IsBusy)
            return;

        _ = Task.Run(() =>
        {
            try
            {
                var (uf, up, _) = _session.Repository.GetAiScanPendingCounts();
                bool needFaces = _session.AiScanner.HasFaceModels && uf > 0;
                bool needPets = _session.AiScanner.HasPetModels && up > 0;
                if (needFaces || needPets)
                {
                    _session.AiScanner.TryStartScan(scanFaces: needFaces, scanPets: needPets, rescanAll: false);
                }
                else if (_session.DocumentScanner.HasOcrModels && !_session.DocumentScanner.IsRunning)
                {
                    var (unscannedDocs, _) = _session.Repository.GetDocumentScanPendingCounts();
                    if (unscannedDocs > 0)
                        _session.DocumentScanner.TryStartScan(rescanAll: false);
                }
            }
            catch { }
        });
    }

    private void OnAiProgressChanged(LocalVault.Core.AI.AiScanProgress progress)
    {
        Interlocked.Exchange(ref _latestAiProgress, progress);
        if (Interlocked.CompareExchange(ref _aiUiDispatchScheduled, 1, 0) == 0)
        {
            Dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _aiUiDispatchScheduled, 0);
                var latest = Interlocked.Exchange(ref _latestAiProgress, null);
                if (latest is not null)
                    ApplyAiProgressToUi(latest);
            }, DispatcherPriority.Background);
        }
    }

    private void OnAiScanCompleted(LocalVault.Core.AI.AiScanProgress result)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ApplyAiProgressToUi(result);
            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                StatusText.Text = Strings.T($"Lỗi quét AI: {result.ErrorMessage}", $"AI scan error: {result.ErrorMessage}");
            }
            else if (result.StageName == "Cancelled")
            {
                StatusText.Text = Strings.T("Đã dừng quét AI (kết quả đã quét vẫn được lưu).", "AI scan stopped (progress saved).");
            }
            else
            {
                StatusText.Text = Strings.T(
                    $"Quét AI hoàn tất ({result.ProviderLabel}): phát hiện {result.FacesFound} khuôn mặt, {result.PetsFound} thú cưng.",
                    $"AI scan complete ({result.ProviderLabel}): {result.FacesFound} face(s), {result.PetsFound} pet(s).");
            }

            if (_currentSection is "people" or "pets")
                RefreshCurrentView();

            // Sau khi People/Pets quét xong -> tự tiếp nối OCR Tài liệu (chạy thuần CPU, không tốn VRAM!)
            if (string.IsNullOrWhiteSpace(result.ErrorMessage) && result.StageName == "Done" && _session.Config.AutoScanAiAfterImport && !_session.ImportQueue.GetSnapshot().IsBusy)
            {
                ScheduleProactiveAiAutoScan(delayMs: 1200);
            }
        });
    }

    private void UpdateAiBannerState()
    {
        ApplyAiProgressToUi(_session.AiScanner.LatestProgress);
    }

    private void ApplyAiProgressToUi(LocalVault.Core.AI.AiScanProgress p)
    {
        bool isRunning = _session.AiScanner.IsRunning || p.IsRunning;

        if (_currentSection is "people" or "pets")
        {
            bool hasModels = _currentSection == "people"
                ? _session.AiScanner.HasFaceModels
                : _session.AiScanner.HasPetModels;

            BtnAiScanNow.IsEnabled = hasModels || isRunning;
            BtnAiScanNow.Content = isRunning
                ? Strings.T("Dừng quét", "Stop scan")
                : Strings.T("Quét AI", "Scan AI");
            BtnAiScanNow.Icon = new SymbolIcon(isRunning ? SymbolRegular.Stop20 : SymbolRegular.Sparkle20);
            BtnAiScanNow.Appearance = isRunning ? ControlAppearance.Danger : ControlAppearance.Primary;
            BtnAiRescan.Visibility = (!isRunning && hasModels) ? Visibility.Visible : Visibility.Collapsed;

            if (isRunning)
            {
                AiPeoplePetsBanner.Visibility = Visibility.Visible;
                string stageLabel = p.StageName switch
                {
                    "Pets" => Strings.T("Đang nhận diện thú cưng (YOLOv8n)", "Detecting pets (YOLOv8n)"),
                    "People" => Strings.T("Đang nhận diện khuôn mặt (SCRFD + MobileFaceNet)", "Detecting faces (SCRFD + MobileFaceNet)"),
                    "Clustering" => Strings.T("Đang gom nhóm khuôn mặt...", "Clustering faces..."),
                    _ => Strings.T("Đang khởi chạy AI Local...", "Starting Local AI...")
                };
                AiBannerTitle.Text = $"{stageLabel} • {p.ProviderLabel}";
                AiBannerSubtitle.Text = p.Total > 0
                    ? $"{p.Processed}/{p.Total} ({p.ProgressPercent:F0}%) • {p.CurrentItemName}"
                    : p.CurrentItemName;
                AiScanProgressBar.Visibility = Visibility.Visible;
                AiScanProgressBar.IsIndeterminate = p.StageName == "Clustering" || p.Total <= 0;
                if (!AiScanProgressBar.IsIndeterminate)
                    AiScanProgressBar.Value = p.ProgressPercent;
            }
            else if (!hasModels)
            {
                AiPeoplePetsBanner.Visibility = Visibility.Visible;
                AiScanProgressBar.Visibility = Visibility.Collapsed;
                AiBannerTitle.Text = Strings.T("Chưa có file mô hình AI trong thư mục models/", "AI model files missing in models/");
                AiBannerSubtitle.Text = _currentSection == "people"
                    ? "Cần models/faces/det_500m.onnx và w600k_mbf.onnx (tổng ~16 MB)."
                    : "Cần models/pets/yolov8n.onnx (~12 MB).";
            }
            else
            {
                // Ẩn thanh tiến trình khi rảnh -> giao diện thoáng sạch y hệt Ảnh 1, nút Quét AI vẫn gọn đẹp trên thanh tiêu đề!
                AiPeoplePetsBanner.Visibility = Visibility.Collapsed;
                AiScanProgressBar.Visibility = Visibility.Collapsed;
            }
        }

        if (isRunning && !_session.ImportQueue.GetSnapshot().IsBusy && !_isTrashPurging)
        {
            StatusText.Text = $"[AI {p.StageName} • {p.ProviderLabel}] {p.Processed}/{Math.Max(1, p.Total)} — {p.CurrentItemName}";
        }
    }

    private void OnAiScanNowClick(object sender, RoutedEventArgs e)
    {
        if (_currentSection == "documents")
        {
            if (_session.DocumentScanner.IsRunning)
            {
                _session.DocumentScanner.CancelScan();
                return;
            }
            if (!_session.DocumentScanner.HasOcrModels)
            {
                MessageBox.Show(
                    Strings.T(
                        $"Không tìm thấy mô hình OCR trong:\n{_session.Paths.OcrModelsDirectory}\n\nCần vie.traineddata và/hoặc eng.traineddata.",
                        $"OCR models not found in:\n{_session.Paths.OcrModelsDirectory}"),
                    "Documents OCR — LocalVault", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (_session.DocumentScanner.TryStartScan(rescanAll: false))
            {
                UpdateDocOcrBannerState();
                StatusText.Text = Strings.T("Đang chạy OCR ngoại tuyến (Việt & Anh) để phân loại Tài liệu...", "Running offline OCR (VI & EN) for Documents...");
            }
            return;
        }

        if (_session.AiScanner.IsRunning)
        {
            _session.AiScanner.CancelScan();
            return;
        }

        if (!_session.AiScanner.HasFaceModels && !_session.AiScanner.HasPetModels)
        {
            MessageBox.Show(
                Strings.T(
                    $"Không tìm thấy mô hình AI trong:\n{_session.Paths.ModelsDirectory}\n\nVui lòng kiểm tra các tệp:\n• models\\faces\\det_500m.onnx\n• models\\faces\\w600k_mbf.onnx\n• models\\pets\\yolov8n.onnx",
                    $"AI models not found in:\n{_session.Paths.ModelsDirectory}"),
                "AI Local — LocalVault",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            return;
        }

        // Quét cả People + Pets tuần tự (từng model một để tiết kiệm VRAM!)
        bool started = _session.AiScanner.TryStartScan(scanFaces: true, scanPets: true, rescanAll: false);
        if (started)
        {
            UpdateAiBannerState();
            StatusText.Text = Strings.T("Đang chạy quét AI Local (People & Pets) ở nền...", "Running Local AI scan (People & Pets) in background...");
        }
    }

    private void OnAiRescanClick(object sender, RoutedEventArgs e)
    {
        if (_currentSection == "documents")
        {
            if (_session.DocumentScanner.IsRunning) return;
            var askDoc = MessageBox.Show(
                Strings.T(
                    "Quét lại OCR toàn bộ ảnh trong kho cho mục Tài liệu?\n(Các mục bạn đã đánh dấu hoặc gỡ thủ công vẫn được giữ nguyên.)",
                    "Rescan OCR for all images in library?\n(Manual Document overrides are preserved.)"),
                Strings.T("Quét lại OCR — LocalVault", "Rescan OCR — LocalVault"),
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (askDoc == MessageBoxResult.Yes && _session.DocumentScanner.TryStartScan(rescanAll: true))
            {
                UpdateDocOcrBannerState();
                StatusText.Text = Strings.T("Đang quét lại OCR toàn bộ ảnh...", "Rescanning OCR across library...");
            }
            return;
        }

        if (_session.AiScanner.IsRunning)
            return;

        var ask = MessageBox.Show(
            Strings.T(
                "Quét lại toàn bộ ảnh/video trong kho cho People & Pets?\n(Các nhóm đã đặt tên thủ công, người đã ẩn và ảnh thú cưng đã loại trừ vẫn được giữ nguyên.)",
                "Rescan entire library for People & Pets?\n(Manual names, hidden people, and dismissed items are preserved.)"),
            Strings.T("Quét lại AI — LocalVault", "Rescan AI — LocalVault"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (ask != MessageBoxResult.Yes)
            return;

        if (_session.AiScanner.TryStartScan(scanFaces: true, scanPets: true, rescanAll: true))
        {
            UpdateAiBannerState();
            StatusText.Text = Strings.T("Đang quét lại toàn bộ thư viện bằng AI Local...", "Rescanning entire library with Local AI...");
        }
    }

    private void OnShowHiddenPeopleChanged(object sender, RoutedEventArgs e)
    {
        _showHiddenPeople = ChkShowHiddenPeople.IsChecked == true;
        if (_currentSection == "people" && !_selectedPersonId.HasValue)
            RefreshCurrentView();
    }

    private PersonGroup? _popupContextPerson;

    private void OnPopupPersonRenameClick(object sender, RoutedEventArgs e)
    {
        PersonCardMenuPopup.IsOpen = false;
        if (_popupContextPerson is not null)
            OnPersonRenameClick(_popupContextPerson);
    }

    private void OnPopupPersonMergeClick(object sender, RoutedEventArgs e)
    {
        PersonCardMenuPopup.IsOpen = false;
        if (_popupContextPerson is not null)
            OnPersonMergeClick(_popupContextPerson);
    }

    private void OnPopupPersonToggleHideClick(object sender, RoutedEventArgs e)
    {
        PersonCardMenuPopup.IsOpen = false;
        if (_popupContextPerson is not null)
            OnPersonToggleHideClick(_popupContextPerson);
    }

    private void BuildPeopleCardsGrid()
    {
        PeopleCardsWrap.Children.Clear();
        bool isLight = string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase);

        foreach (var person in _peopleGroups)
        {
            var captured = person;

            // Thẻ trắng bo góc gọn gàng đồng đều (y hệt thiết kế Ảnh 1 -> 7-8 thẻ mỗi hàng!)
            var cardBorder = new Border
            {
                Width = 148,
                Padding = new Thickness(12, 14, 12, 12),
                Margin = new Thickness(0, 0, 12, 12),
                CornerRadius = new CornerRadius(12),
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                Opacity = person.IsHidden ? 0.52 : 1.0
            };
            cardBorder.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
            cardBorder.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");

            var cardRoot = new Grid();
            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };

            // Circular Avatar (106x106 gọn sắc nét)
            var avatarCircle = new Ellipse
            {
                Width = 104,
                Height = 104,
                Stroke = new SolidColorBrush(isLight ? Color.FromRgb(226, 232, 240) : Color.FromRgb(51, 65, 85)),
                StrokeThickness = 1.5,
                HorizontalAlignment = HorizontalAlignment.Center
            };

            var avatarBmp = !string.IsNullOrWhiteSpace(person.CoverAvatarRelativePath)
                ? LoadCachedThumbnailBitmap(person.CoverAvatarRelativePath)
                : null;

            avatarCircle.Fill = avatarBmp is not null
                ? new ImageBrush(avatarBmp) { Stretch = Stretch.UniformToFill }
                : new SolidColorBrush(Color.FromRgb(226, 232, 240));

            stack.Children.Add(avatarCircle);

            // Name & count centered below avatar
            string displayLabel = person.IsHidden ? $"{person.DisplayName} (Ẩn)" : person.DisplayName;
            stack.Children.Add(new TextBlock
            {
                Text = displayLabel,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 124,
                Margin = new Thickness(0, 10, 0, 2)
            });

            stack.Children.Add(new TextBlock
            {
                Text = Strings.T($"{person.MediaCount} mục", $"{person.MediaCount} items"),
                FontSize = 11.5,
                Opacity = 0.60,
                HorizontalAlignment = HorizontalAlignment.Center
            });

            cardRoot.Children.Add(stack);

            // Nút "..." mở Fluent Popup Menu hiện đại (giống Ảnh 2)
            var moreBtn = new Wpf.Ui.Controls.Button
            {
                Icon = new SymbolIcon(SymbolRegular.MoreHorizontal16),
                Padding = new Thickness(4),
                CornerRadius = new CornerRadius(12),
                Width = 26,
                Height = 26,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, -4, -4, 0),
                Opacity = 0.0,
                ToolTip = Strings.T("Đổi tên / Gộp / Ẩn", "Rename / Merge / Hide")
            };

            moreBtn.Click += (_, ev) =>
            {
                ev.Handled = true;
                _popupContextPerson = captured;
                PopupPersonHideText.Text = captured.IsHidden
                    ? Strings.T("Hiện lại khuôn mặt này", "Unhide person")
                    : Strings.T("Ẩn khuôn mặt này", "Hide person");
                PopupPersonHideIcon.Symbol = captured.IsHidden ? SymbolRegular.Eye20 : SymbolRegular.EyeOff20;
                PersonCardMenuPopup.PlacementTarget = moreBtn;
                PersonCardMenuPopup.IsOpen = true;
            };
            cardRoot.Children.Add(moreBtn);
            cardBorder.Child = cardRoot;

            cardBorder.MouseEnter += (_, _) =>
            {
                cardBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(147, 197, 253));
                moreBtn.Opacity = 0.95;
            };
            cardBorder.MouseLeave += (_, _) =>
            {
                cardBorder.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");
                moreBtn.Opacity = 0.0;
            };
            cardBorder.MouseLeftButtonUp += (_, _) =>
            {
                if (moreBtn.IsMouseOver)
                    return;
                _selectedPersonId = captured.Id;
                RefreshCurrentView();
            };

            PeopleCardsWrap.Children.Add(cardBorder);
        }
    }

    private void OnCurrentPersonRenameClick(object sender, RoutedEventArgs e)
    {
        if (!_selectedPersonId.HasValue) return;
        var person = _session.Repository.GetPeopleGroups(includeHidden: true).FirstOrDefault(p => p.Id == _selectedPersonId.Value);
        if (person is not null)
            OnPersonRenameClick(person);
    }

    private void OnCurrentPersonMergeClick(object sender, RoutedEventArgs e)
    {
        if (!_selectedPersonId.HasValue) return;
        var person = _session.Repository.GetPeopleGroups(includeHidden: true).FirstOrDefault(p => p.Id == _selectedPersonId.Value);
        if (person is not null)
            OnPersonMergeClick(person);
    }

    private void OnCurrentPersonToggleHideClick(object sender, RoutedEventArgs e)
    {
        if (!_selectedPersonId.HasValue) return;
        var person = _session.Repository.GetPeopleGroups(includeHidden: true).FirstOrDefault(p => p.Id == _selectedPersonId.Value);
        if (person is not null)
            OnPersonToggleHideClick(person);
    }

    private void OnPersonRenameClick(PersonGroup person)
    {
        var dlg = new ModernAlbumDialog(
            title: Strings.T("Đặt tên người", "Name this person"),
            prompt: Strings.T("Nhập tên để dễ tìm kiếm và quản lý (để trống để quay lại tên mặc định):", "Enter a name for this person:"),
            confirmButtonText: Strings.T("Lưu tên", "Save"),
            existingAlbums: Array.Empty<Album>(),
            initialName: person.Name ?? string.Empty,
            disallowDuplicate: false)
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true)
        {
            _session.Repository.RenamePerson(person.Id, dlg.AlbumName);
            RefreshCurrentView();
            StatusText.Text = Strings.T($"Đã cập nhật tên thành \"{dlg.AlbumName}\".", $"Renamed person to \"{dlg.AlbumName}\".");
        }
    }

    private void OnPersonToggleHideClick(PersonGroup person)
    {
        bool nextHidden = !person.IsHidden;
        _session.Repository.SetPersonHidden(person.Id, nextHidden);
        if (nextHidden && _selectedPersonId == person.Id)
            _selectedPersonId = null;
        RefreshCurrentView();
        StatusText.Text = nextHidden
            ? Strings.T($"Đã ẩn \"{person.DisplayName}\" khỏi danh sách Người.", $"Hidden \"{person.DisplayName}\".")
            : Strings.T($"Đã hiện lại \"{person.DisplayName}\".", $"Unhidden \"{person.DisplayName}\".");
    }

    private void OnPersonMergeClick(PersonGroup sourcePerson)
    {
        var others = _session.Repository.GetPeopleGroups(includeHidden: true)
            .Where(p => p.Id != sourcePerson.Id)
            .ToList();

        if (others.Count == 0)
        {
            MessageBox.Show(
                Strings.T("Chưa có nhóm người nào khác để gộp.", "No other people groups available to merge."),
                "LocalVault", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Hộp thoại Gộp Người hiện đại (đúng mẫu Ảnh 3: tìm kiếm live, radio tròn, avatar, pill số mục & xác nhận gộp)
        var dlg = new MergePersonDialog(sourcePerson, others, LoadCachedThumbnailBitmap) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.SelectedTarget is { } chosenTarget)
        {
            _session.Repository.MergePeople(sourcePerson.Id, chosenTarget.Id);
            if (_selectedPersonId == sourcePerson.Id)
                _selectedPersonId = chosenTarget.Id;
            RefreshCurrentView();
            StatusText.Text = Strings.T(
                $"Đã gộp \"{sourcePerson.DisplayName}\" vào \"{chosenTarget.DisplayName}\".",
                $"Merged \"{sourcePerson.DisplayName}\" into \"{chosenTarget.DisplayName}\".");
        }
    }

    private void BuildPetFilterChips()
    {
        PetsFilterChipsPanel.Children.Clear();
        var summaries = _session.Repository.GetPetCategorySummaries();
        if (summaries.Count == 0)
        {
            PetsFilterChipsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        PetsFilterChipsPanel.Visibility = Visibility.Visible;
        int totalAll = _session.Repository.QueryMediaByPets("all", limit: 10000).Count;

        AddPetFilterChip("all", Strings.T($"Tất cả ({totalAll})", $"All ({totalAll})"));
        foreach (var s in summaries)
        {
            string label = s.PetKind switch
            {
                "dog" => Strings.T($"Chó ({s.MediaCount})", $"Dogs ({s.MediaCount})"),
                "cat" => Strings.T($"Mèo ({s.MediaCount})", $"Cats ({s.MediaCount})"),
                "bird" => Strings.T($"Chim ({s.MediaCount})", $"Birds ({s.MediaCount})"),
                "horse" => Strings.T($"Ngựa ({s.MediaCount})", $"Horses ({s.MediaCount})"),
                _ => Strings.T($"Thú khác ({s.MediaCount})", $"Other pets ({s.MediaCount})")
            };
            AddPetFilterChip(s.PetKind, label);
        }
    }

    private void AddPetFilterChip(string kindKey, string label)
    {
        bool isActive = string.Equals(_selectedPetKind, kindKey, StringComparison.OrdinalIgnoreCase);
        var btn = new Wpf.Ui.Controls.Button
        {
            Content = label,
            Padding = new Thickness(12, 5, 12, 5),
            CornerRadius = new CornerRadius(14),
            Margin = new Thickness(0, 0, 7, 4),
            FontSize = 12,
            FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
            Appearance = isActive ? ControlAppearance.Primary : ControlAppearance.Secondary
        };
        btn.Click += (_, _) =>
        {
            _selectedPetKind = kindKey;
            ClearSelection();
            BuildPetFilterChips();
            LoadMediaGrid();
        };
        PetsFilterChipsPanel.Children.Add(btn);
    }

    private void OnBulkAiDismissClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedMediaItems();
        if (selected.Count == 0) return;

        if (_currentSection == "people" && _selectedPersonId.HasValue)
        {
            foreach (var item in selected)
                _session.Repository.RemoveMediaFromPerson(_selectedPersonId.Value, item.Id);
            ClearSelection();
            RefreshCurrentView();
            StatusText.Text = Strings.T(
                $"Đã gỡ {selected.Count} mục khỏi nhóm người này (ảnh gốc được giữ nguyên).",
                $"Removed {selected.Count} item(s) from this person.");
        }
        else if (_currentSection == "pets")
        {
            foreach (var item in selected)
                _session.Repository.DismissPetForMedia(item.Id);
            ClearSelection();
            RefreshCurrentView();
            StatusText.Text = Strings.T(
                $"Đã đánh dấu {selected.Count} mục không phải thú cưng (ảnh gốc được giữ nguyên).",
                $"Dismissed {selected.Count} item(s) from Pets.");
        }
        else if (_currentSection == "documents")
        {
            foreach (var item in selected)
                _session.Repository.SetMediaDocumentManualOverride(item.Id, isDocument: false);
            ClearSelection();
            RefreshCurrentView();
            StatusText.Text = Strings.T(
                $"Đã gỡ {selected.Count} mục khỏi Tài liệu (giữ nguyên ảnh gốc & văn bản OCR).",
                $"Removed {selected.Count} item(s) from Documents.");
        }
    }

    // ==================== DOCUMENTS & OFFLINE OCR (VI + EN) ====================

    private string _selectedDocFilter = "docs";
    private LocalVault.Core.AI.DocumentScanProgress? _latestDocProgress;
    private int _docUiDispatchScheduled;

    private void OnDocOcrProgressChanged(LocalVault.Core.AI.DocumentScanProgress progress)
    {
        Interlocked.Exchange(ref _latestDocProgress, progress);
        if (Interlocked.CompareExchange(ref _docUiDispatchScheduled, 1, 0) == 0)
        {
            Dispatcher.BeginInvoke(() =>
            {
                Interlocked.Exchange(ref _docUiDispatchScheduled, 0);
                var latest = Interlocked.Exchange(ref _latestDocProgress, null);
                if (latest is not null)
                    ApplyDocOcrProgressToUi(latest);
            }, DispatcherPriority.Background);
        }
    }

    private void OnDocOcrScanCompleted(LocalVault.Core.AI.DocumentScanProgress result)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ApplyDocOcrProgressToUi(result);
            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                StatusText.Text = Strings.T($"Lỗi quét OCR: {result.ErrorMessage}", $"OCR scan error: {result.ErrorMessage}");
            }
            else if (result.StageName == "Cancelled")
            {
                StatusText.Text = Strings.T("Đã dừng quét OCR (kết quả đã quét vẫn được lưu).", "OCR scan stopped (progress saved).");
            }
            else if (result.Total > 0)
            {
                StatusText.Text = Strings.T(
                    $"Quét OCR hoàn tất ({result.Total} ảnh): phát hiện {result.DocumentsFound} tài liệu mới.",
                    $"OCR scan complete ({result.Total} images): {result.DocumentsFound} document(s) detected.");
            }

            if (_currentSection == "documents")
                RefreshCurrentView();
        });
    }

    private void UpdateDocOcrBannerState()
    {
        ApplyDocOcrProgressToUi(_session.DocumentScanner.LatestProgress);
    }

    private void ApplyDocOcrProgressToUi(LocalVault.Core.AI.DocumentScanProgress p)
    {
        bool isRunning = _session.DocumentScanner.IsRunning || p.IsRunning;

        if (_currentSection == "documents")
        {
            bool hasModels = _session.DocumentScanner.HasOcrModels;
            BtnAiScanNow.IsEnabled = hasModels || isRunning;
            BtnAiScanNow.Content = isRunning
                ? Strings.T("Dừng OCR", "Stop OCR")
                : Strings.T("Quét OCR", "Scan OCR");
            BtnAiScanNow.Icon = new SymbolIcon(isRunning ? SymbolRegular.Stop20 : SymbolRegular.DocumentText20);
            BtnAiScanNow.Appearance = isRunning ? ControlAppearance.Danger : ControlAppearance.Primary;
            BtnAiRescan.Visibility = (!isRunning && hasModels) ? Visibility.Visible : Visibility.Collapsed;

            if (isRunning)
            {
                AiPeoplePetsBanner.Visibility = Visibility.Visible;
                AiBannerTitle.Text = Strings.T("Đang nhận diện chữ OCR (Việt & Anh • CPU 100% Offline)", "Scanning OCR text (VI & EN • Offline CPU)");
                AiBannerSubtitle.Text = p.Total > 0
                    ? $"{p.Processed}/{p.Total} ({p.ProgressPercent:F0}%) • {p.CurrentItemName}"
                    : p.CurrentItemName;
                AiScanProgressBar.Visibility = Visibility.Visible;
                AiScanProgressBar.IsIndeterminate = p.Total <= 0;
                if (!AiScanProgressBar.IsIndeterminate)
                    AiScanProgressBar.Value = p.ProgressPercent;
            }
            else if (!hasModels)
            {
                AiPeoplePetsBanner.Visibility = Visibility.Visible;
                AiScanProgressBar.Visibility = Visibility.Collapsed;
                AiBannerTitle.Text = Strings.T("Chưa có file mô hình OCR trong thư mục models/ocr/", "OCR model files missing in models/ocr/");
                AiBannerSubtitle.Text = "Cần models/ocr/vie.traineddata và eng.traineddata (~4.6 MB).";
            }
            else
            {
                AiPeoplePetsBanner.Visibility = Visibility.Collapsed;
                AiScanProgressBar.Visibility = Visibility.Collapsed;
            }
        }

        if (isRunning && !_session.ImportQueue.GetSnapshot().IsBusy && !_session.AiScanner.IsRunning && !_isTrashPurging)
        {
            StatusText.Text = $"[OCR {p.Processed}/{Math.Max(1, p.Total)}] {p.CurrentItemName}";
        }
    }

    private void BuildDocumentFilterChips()
    {
        PetsFilterChipsPanel.Children.Clear();
        int docCount = _session.Repository.QueryDocuments("docs", limit: 100000).Count;
        int hasTextCount = _session.Repository.QueryDocuments("has_text", limit: 100000).Count;
        if (docCount == 0 && hasTextCount == 0)
        {
            PetsFilterChipsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        PetsFilterChipsPanel.Visibility = Visibility.Visible;
        AddDocFilterChip("docs", Strings.T($"Tài liệu & Giấy tờ ({docCount})", $"Documents ({docCount})"));
        AddDocFilterChip("has_text", Strings.T($"Mọi ảnh có chữ OCR ({hasTextCount})", $"All OCR text ({hasTextCount})"));
    }

    private void AddDocFilterChip(string mode, string label)
    {
        bool isActive = string.Equals(_selectedDocFilter, mode, StringComparison.OrdinalIgnoreCase);
        var btn = new Wpf.Ui.Controls.Button
        {
            Content = label,
            Padding = new Thickness(12, 5, 12, 5),
            CornerRadius = new CornerRadius(14),
            Margin = new Thickness(0, 0, 7, 4),
            FontSize = 12,
            FontWeight = isActive ? FontWeights.SemiBold : FontWeights.Normal,
            Appearance = isActive ? ControlAppearance.Primary : ControlAppearance.Secondary
        };
        btn.Click += (_, _) =>
        {
            _selectedDocFilter = mode;
            ClearSelection();
            BuildDocumentFilterChips();
            LoadMediaGrid();
        };
        PetsFilterChipsPanel.Children.Add(btn);
    }

    private void OnViewerToggleDocumentClick(object sender, RoutedEventArgs e)
    {
        ViewerMorePopup.IsOpen = false;
        if (_viewingMedia is null) return;

        bool nextIsDoc = !_viewingMedia.IsDocument;
        _session.Repository.SetMediaDocumentManualOverride(_viewingMedia.Id, nextIsDoc);
        _viewingMedia.IsDocument = nextIsDoc;
        UpdateViewerTopBarStates(_viewingMedia);
        _needsGridRefreshOnViewerClose = true;
        ShowViewerToast(nextIsDoc
            ? Strings.T("Đã đánh dấu là Tài liệu", "Marked as Document")
            : Strings.T("Đã bỏ đánh dấu Tài liệu", "Removed Document mark"));
    }

    private void OnCopyOcrTextClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(InfoOcrTextBox.Text)) return;
        try
        {
            Clipboard.SetText(InfoOcrTextBox.Text);
            ShowViewerToast(Strings.T("Đã sao chép văn bản OCR", "OCR text copied"));
        }
        catch { }
    }

    // ==================== OFFLINE PLACES (GOOGLE PHOTOS STYLE GRID) ====================

    private string? _selectedPlaceKey;
    private List<PlaceGroup> _placeGroups = new();

    private void BuildPlacesCardsGrid()
    {
        PlacesCardsWrap.Children.Clear();

        foreach (var place in _placeGroups)
        {
            var captured = place;

            // Ô ảnh vuông sát nhau có tên địa danh trắng ở đáy trên nền gradient tối (chuẩn Google Photos Places Ảnh 2!)
            var tileBorder = new Border
            {
                Width = 172,
                Height = 172,
                Margin = new Thickness(0, 0, 6, 6),
                CornerRadius = new CornerRadius(4),
                ClipToBounds = true,
                Cursor = Cursors.Hand,
                Background = new SolidColorBrush(Color.FromRgb(30, 41, 59)),
                ToolTip = string.IsNullOrWhiteSpace(place.Country)
                    ? Strings.T($"{place.DisplayName} • {place.MediaCount} mục", $"{place.DisplayName} • {place.MediaCount} items")
                    : Strings.T($"{place.DisplayName}, {place.Country} • {place.MediaCount} mục", $"{place.DisplayName}, {place.Country} • {place.MediaCount} items")
            };

            var tileGrid = new Grid();

            // Ảnh bìa full-bleed
            var coverBmp = !string.IsNullOrWhiteSpace(place.CoverThumbnailRelativePath)
                ? LoadCachedThumbnailBitmap(place.CoverThumbnailRelativePath)
                : null;

            if (coverBmp is not null)
            {
                var imgScale = new ScaleTransform(1.0, 1.0);
                var coverImg = new System.Windows.Controls.Image
                {
                    Source = coverBmp,
                    Stretch = Stretch.UniformToFill,
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = imgScale
                };
                RenderOptions.SetBitmapScalingMode(coverImg, BitmapScalingMode.HighQuality);
                tileGrid.Children.Add(coverImg);

                tileBorder.MouseEnter += (_, _) => { imgScale.ScaleX = 1.04; imgScale.ScaleY = 1.04; };
                tileBorder.MouseLeave += (_, _) => { imgScale.ScaleX = 1.0; imgScale.ScaleY = 1.0; };
            }
            else
            {
                tileGrid.Children.Add(new SymbolIcon
                {
                    Symbol = SymbolRegular.Location24,
                    FontSize = 36,
                    Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            // Lớp phủ gradient tối mượt ở nửa dưới để chữ trắng luôn sắc nét dễ đọc trên mọi nền ảnh
            var bottomScrim = new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Height = 68,
                IsHitTestVisible = false,
                Background = new LinearGradientBrush(
                    Color.FromArgb(0, 0, 0, 0),
                    Color.FromArgb(205, 0, 0, 0),
                    new Point(0, 0),
                    new Point(0, 1))
            };
            tileGrid.Children.Add(bottomScrim);

            // Badge đếm nhỏ gọn góc trên phải khi hover (tinh tế không làm rối ảnh)
            var countPill = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 8, 8, 0),
                Padding = new Thickness(7, 2, 7, 2),
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(Color.FromArgb(165, 0, 0, 0)),
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = place.MediaCount.ToString(),
                    Foreground = Brushes.White,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold
                }
            };
            tileGrid.Children.Add(countPill);

            // Tên địa danh trắng căn giữa sát đáy (y hệt Google Photos Places!)
            var labelText = new TextBlock
            {
                Text = place.DisplayName,
                Foreground = Brushes.White,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                TextAlignment = TextAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(8, 0, 8, 9),
                IsHitTestVisible = false,
                Effect = new System.Windows.Media.Effects.DropShadowEffect
                {
                    BlurRadius = 6,
                    ShadowDepth = 1,
                    Opacity = 0.75,
                    Color = Colors.Black
                }
            };
            tileGrid.Children.Add(labelText);

            tileBorder.Child = tileGrid;
            tileBorder.MouseLeftButtonUp += (_, _) =>
            {
                _selectedPlaceKey = captured.PlaceKey;
                ClearSelection();
                RefreshCurrentView();
            };

            PlacesCardsWrap.Children.Add(tileBorder);
        }
    }
}
