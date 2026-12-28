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
using LocalVault.Core.Updates;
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

public sealed class ViewerPlaylistRowItem : INotifyPropertyChanged
{
    private static readonly Brush TransparentBrush = Brushes.Transparent;
    private static readonly Brush ActiveBlueBorderBrush = CreateFrozenBrush(255, 59, 130, 246);

    private BitmapImage? _thumbnail;
    private int _thumbRequested;
    private bool _isCurrent;

    public event PropertyChangedEventHandler? PropertyChanged;

    public MediaItem Item { get; }
    public string ToolTipText { get; }
    public string DateTimeText { get; }
    public string DurationText { get; }
    public Visibility VideoBadgeVisibility { get; }
    public Visibility LivePhotoBadgeVisibility { get; }

    public BitmapImage? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value))
                return;
            _thumbnail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }
    }

    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (_isCurrent == value)
                return;
            _isCurrent = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCurrent)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveBorderBrush)));
        }
    }

    public Brush ActiveBorderBrush => _isCurrent ? ActiveBlueBorderBrush : TransparentBrush;

    public bool TryMarkThumbRequested() => Interlocked.CompareExchange(ref _thumbRequested, 1, 0) == 0;

    public ViewerPlaylistRowItem(MediaItem item, BitmapImage? cachedThumb, bool isCurrent)
    {
        Item = item;
        _thumbnail = cachedThumb;
        if (cachedThumb is not null)
            _thumbRequested = 1;
        _isCurrent = isCurrent;

        var takenLocal = (item.DateTakenUtc ?? item.ImportedAtUtc).ToLocalTime();
        DateTimeText = takenLocal.ToString("dd/MM/yyyy HH:mm");
        ToolTipText = $"{item.OriginalFileName}\n{DateTimeText}";

        VideoBadgeVisibility = item.MediaType == MediaKind.Video ? Visibility.Visible : Visibility.Collapsed;
        LivePhotoBadgeVisibility = item.MediaType == MediaKind.LivePhoto ? Visibility.Visible : Visibility.Collapsed;

        if (item.MediaType == MediaKind.Video)
        {
            long ms = item.DurationMs ?? 0;
            if (ms > 0)
            {
                var ts = TimeSpan.FromMilliseconds(ms);
                DurationText = ts.Hours > 0 ? $"{ts.Hours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes}:{ts.Seconds:D2}";
            }
            else
            {
                DurationText = "0:00";
            }
        }
        else
        {
            DurationText = string.Empty;
        }
    }

    private static Brush CreateFrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed class DuplicateRowViewModel : INotifyPropertyChanged
{
    private static readonly Brush ExactBgBrush = CreateFrozenBrush(220, 252, 231);
    private static readonly Brush SimilarBgBrush = CreateFrozenBrush(254, 243, 199);
    private static readonly Brush ExactFgBrush = CreateFrozenBrush(21, 128, 61);
    private static readonly Brush SimilarFgBrush = CreateFrozenBrush(180, 83, 9);

    private BitmapImage? _thumbnail;
    private int _thumbRequested;

    public event PropertyChangedEventHandler? PropertyChanged;

    public DuplicateCandidate Candidate { get; }
    public BitmapImage? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (ReferenceEquals(_thumbnail, value))
                return;
            _thumbnail = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
        }
    }

    public bool TryMarkThumbRequested() => Interlocked.CompareExchange(ref _thumbRequested, 1, 0) == 0;

    public string IncomingOriginalName => Candidate.IncomingOriginalName;
    public string MatchBadgeText => Candidate.MatchType == DuplicateMatchType.ExactSha256
        ? "Trùng 100% • SHA-256"
        : $"Tương tự {Candidate.SimilarityPercent:F0}%";
    public Brush BadgeBackground => Candidate.MatchType == DuplicateMatchType.ExactSha256 ? ExactBgBrush : SimilarBgBrush;
    public Brush BadgeForeground => Candidate.MatchType == DuplicateMatchType.ExactSha256 ? ExactFgBrush : SimilarFgBrush;
    public string SizeText { get; }
    public Visibility VideoBadgeVisibility { get; }
    public string DurationText { get; }

    public DuplicateRowViewModel(DuplicateCandidate candidate, BitmapImage? thumbnail)
    {
        Candidate = candidate;
        _thumbnail = thumbnail;
        if (thumbnail is not null)
            _thumbRequested = 1;
        SizeText = FormatHumanFileSize(candidate.IncomingFileSize);

        bool isVideo = candidate.ExistingMedia?.MediaType == MediaKind.Video;
        VideoBadgeVisibility = isVideo ? Visibility.Visible : Visibility.Collapsed;
        DurationText = FormatShortDuration(candidate.ExistingMedia?.DurationMs);
    }

    private static Brush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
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
    public SymbolRegular StatusIconSymbol { get; private set; } = SymbolRegular.Clock16;
    public SymbolRegular SourceIconSymbol { get; private set; } = SymbolRegular.FolderZip24;
    public Brush SourceIconBackground { get; private set; } = Brushes.Transparent;
    public Brush SourceIconForeground { get; private set; } = Brushes.SteelBlue;
    public Brush BadgeBackground { get; private set; } = Brushes.Transparent;
    public Brush BadgeForeground { get; private set; } = Brushes.Gray;
    public string DetailLine { get; private set; } = string.Empty;
    public Visibility DetailLineVisibility { get; private set; } = Visibility.Visible;
    public Visibility ReportPillsVisibility { get; private set; } = Visibility.Collapsed;
    public string ReportImportedText { get; private set; } = string.Empty;
    public Visibility ReportImportedVisibility { get; private set; } = Visibility.Collapsed;
    public string ReportDuplicatesText { get; private set; } = string.Empty;
    public Visibility ReportDuplicatesVisibility { get; private set; } = Visibility.Collapsed;
    public string ReportRejectedText { get; private set; } = string.Empty;
    public Visibility ReportRejectedVisibility { get; private set; } = Visibility.Collapsed;
    public string ReportFailedText { get; private set; } = string.Empty;
    public Visibility ReportFailedVisibility { get; private set; } = Visibility.Collapsed;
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

        StatusIconSymbol = task.Status switch
        {
            QueueTaskStatus.Running => SymbolRegular.ArrowSync16,
            QueueTaskStatus.Validating => SymbolRegular.ShieldCheckmark20,
            QueueTaskStatus.Paused => SymbolRegular.Pause16,
            QueueTaskStatus.Completed => SymbolRegular.CheckmarkCircle16,
            QueueTaskStatus.CompletedWithWarnings => SymbolRegular.Warning16,
            QueueTaskStatus.Failed => SymbolRegular.DismissCircle16,
            QueueTaskStatus.Cancelled => SymbolRegular.Prohibited16,
            _ => SymbolRegular.Clock16
        };

        string titleLower = (task.Title ?? string.Empty).ToLowerInvariant();
        if (titleLower.EndsWith(".zip") || titleLower.EndsWith(".rar"))
        {
            SourceIconSymbol = SymbolRegular.FolderZip24;
            SourceIconBackground = new SolidColorBrush(Color.FromRgb(224, 242, 254));
            SourceIconForeground = new SolidColorBrush(Color.FromRgb(14, 116, 144));
        }
        else if (task.SourcePaths.Count == 1 && Directory.Exists(task.SourcePaths[0]))
        {
            SourceIconSymbol = SymbolRegular.Folder24;
            SourceIconBackground = new SolidColorBrush(Color.FromRgb(254, 249, 195));
            SourceIconForeground = new SolidColorBrush(Color.FromRgb(202, 138, 4));
        }
        else
        {
            SourceIconSymbol = SymbolRegular.ImageMultiple24;
            SourceIconBackground = new SolidColorBrush(Color.FromRgb(239, 246, 255));
            SourceIconForeground = new SolidColorBrush(Color.FromRgb(37, 99, 235));
        }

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
            ReportPillsVisibility = Visibility.Collapsed;
            DetailLineVisibility = Visibility.Visible;
            DetailLine = string.IsNullOrWhiteSpace(task.CurrentFileName)
                ? Strings.T("Đang chuẩn bị...", "Preparing...")
                : task.CurrentFileName;
        }
        else if (task.Report is { } r)
        {
            ReportImportedVisibility = r.ImportedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            ReportDuplicatesVisibility = r.DuplicatePendingCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            ReportRejectedVisibility = r.RejectedInvalidCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            ReportFailedVisibility = r.FailedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            bool anyPill = r.ImportedCount > 0 || r.DuplicatePendingCount > 0 || r.RejectedInvalidCount > 0 || r.FailedCount > 0;
            ReportPillsVisibility = anyPill ? Visibility.Visible : Visibility.Collapsed;
            DetailLineVisibility = Visibility.Collapsed;
            ReportImportedText = Strings.T($"Nhập mới: {r.ImportedCount:N0}", $"Imported: {r.ImportedCount:N0}");
            ReportDuplicatesText = Strings.T($"Trùng chờ duyệt: {r.DuplicatePendingCount:N0}", $"Duplicates: {r.DuplicatePendingCount:N0}");
            ReportRejectedText = Strings.T($"Bị loại: {r.RejectedInvalidCount:N0}", $"Rejected: {r.RejectedInvalidCount:N0}");
            ReportFailedText = Strings.T($"Lỗi: {r.FailedCount:N0}", $"Failed: {r.FailedCount:N0}");
            DetailLine = string.Empty;
        }
        else if (!string.IsNullOrWhiteSpace(task.ErrorMessage))
        {
            ReportPillsVisibility = Visibility.Collapsed;
            DetailLineVisibility = Visibility.Visible;
            DetailLine = task.ErrorMessage;
        }
        else
        {
            ReportPillsVisibility = Visibility.Collapsed;
            DetailLineVisibility = Visibility.Visible;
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

public sealed class ImportHistoryRowViewModel
{
    public ImportJob Job { get; }
    public string Title { get; }
    public string SourcePathTooltip { get; }
    public string[] ReimportPaths { get; }
    public Visibility ReimportVisibility => ReimportPaths.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string StatusBadge { get; }
    public SymbolRegular StatusIconSymbol { get; }
    public Brush BadgeBackground { get; }
    public Brush BadgeForeground { get; }
    public SymbolRegular SourceIconSymbol { get; }
    public Brush SourceIconBackground { get; }
    public Brush SourceIconForeground { get; }
    public string TimeSummary { get; }
    public string TotalText { get; }
    public Visibility TotalVisibility { get; }
    public string ImportedText { get; }
    public Visibility ImportedVisibility { get; }
    public string DuplicatesText { get; }
    public Visibility DuplicatesVisibility { get; }
    public string FailedText { get; }
    public Visibility FailedVisibility { get; }

    public ImportHistoryRowViewModel(ImportJob job)
    {
        Job = job;
        var rawPaths = (job.SourcePath ?? string.Empty)
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        SourcePathTooltip = rawPaths.Length > 0 ? string.Join(Environment.NewLine, rawPaths) : job.SourcePath ?? string.Empty;
        ReimportPaths = rawPaths.Where(p => File.Exists(p) || Directory.Exists(p)).ToArray();

        if (rawPaths.Length == 1)
        {
            string name = Path.GetFileName(rawPaths[0].TrimEnd('\\', '/'));
            Title = string.IsNullOrWhiteSpace(name) ? rawPaths[0] : name;
        }
        else if (rawPaths.Length > 1)
        {
            string first = Path.GetFileName(rawPaths[0].TrimEnd('\\', '/'));
            Title = Strings.T($"{first} (+{rawPaths.Length - 1} nguồn khác)", $"{first} (+{rawPaths.Length - 1} more)");
        }
        else
        {
            Title = Strings.T($"Đợt nhập #{job.Id}", $"Import batch #{job.Id}");
        }

        string st = (job.Status ?? string.Empty).ToLowerInvariant();
        if (st == "completed" && job.DuplicateCount > 0)
        {
            StatusBadge = Strings.T("Hoàn tất (lưu ý)", "Completed (warnings)");
            StatusIconSymbol = SymbolRegular.Warning16;
            BadgeBackground = new SolidColorBrush(Color.FromRgb(255, 237, 213));
            BadgeForeground = new SolidColorBrush(Color.FromRgb(194, 65, 12));
        }
        else if (st == "completed")
        {
            StatusBadge = Strings.T("Hoàn tất", "Completed");
            StatusIconSymbol = SymbolRegular.CheckmarkCircle16;
            BadgeBackground = new SolidColorBrush(Color.FromRgb(220, 252, 231));
            BadgeForeground = new SolidColorBrush(Color.FromRgb(21, 128, 61));
        }
        else if (st == "completed_with_errors")
        {
            StatusBadge = Strings.T("Hoàn tất (có lỗi)", "Completed (errors)");
            StatusIconSymbol = SymbolRegular.Warning16;
            BadgeBackground = new SolidColorBrush(Color.FromRgb(255, 237, 213));
            BadgeForeground = new SolidColorBrush(Color.FromRgb(194, 65, 12));
        }
        else if (st == "paused")
        {
            StatusBadge = Strings.T("Gián đoạn / Tạm dừng", "Interrupted / Paused");
            StatusIconSymbol = SymbolRegular.Pause16;
            BadgeBackground = new SolidColorBrush(Color.FromRgb(254, 243, 199));
            BadgeForeground = new SolidColorBrush(Color.FromRgb(180, 83, 9));
        }
        else if (st == "failed")
        {
            StatusBadge = Strings.T("Lỗi", "Failed");
            StatusIconSymbol = SymbolRegular.DismissCircle16;
            BadgeBackground = new SolidColorBrush(Color.FromRgb(254, 226, 226));
            BadgeForeground = new SolidColorBrush(Color.FromRgb(185, 28, 28));
        }
        else if (st == "running")
        {
            StatusBadge = Strings.T("Đang chạy", "Running");
            StatusIconSymbol = SymbolRegular.ArrowSync16;
            BadgeBackground = new SolidColorBrush(Color.FromRgb(219, 234, 254));
            BadgeForeground = new SolidColorBrush(Color.FromRgb(29, 78, 216));
        }
        else
        {
            StatusBadge = job.Status ?? string.Empty;
            StatusIconSymbol = SymbolRegular.Clock16;
            BadgeBackground = new SolidColorBrush(Color.FromRgb(241, 245, 249));
            BadgeForeground = new SolidColorBrush(Color.FromRgb(71, 85, 105));
        }

        string srcType = (job.SourceType ?? string.Empty).ToLowerInvariant();
        if (srcType.Contains("zip") || srcType.Contains("rar") || Title.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || Title.EndsWith(".rar", StringComparison.OrdinalIgnoreCase))
        {
            SourceIconSymbol = SymbolRegular.FolderZip24;
            SourceIconBackground = new SolidColorBrush(Color.FromRgb(224, 242, 254));
            SourceIconForeground = new SolidColorBrush(Color.FromRgb(14, 116, 144));
        }
        else if (srcType.Contains("drive"))
        {
            SourceIconSymbol = SymbolRegular.HardDrive20;
            SourceIconBackground = new SolidColorBrush(Color.FromRgb(240, 249, 255));
            SourceIconForeground = new SolidColorBrush(Color.FromRgb(3, 105, 161));
        }
        else if (srcType.Contains("folder"))
        {
            SourceIconSymbol = SymbolRegular.Folder24;
            SourceIconBackground = new SolidColorBrush(Color.FromRgb(254, 249, 195));
            SourceIconForeground = new SolidColorBrush(Color.FromRgb(202, 138, 4));
        }
        else
        {
            SourceIconSymbol = SymbolRegular.ImageMultiple24;
            SourceIconBackground = new SolidColorBrush(Color.FromRgb(239, 246, 255));
            SourceIconForeground = new SolidColorBrush(Color.FromRgb(37, 99, 235));
        }

        var localStart = job.StartedAtUtc.ToLocalTime();
        string durText = string.Empty;
        if (job.CompletedAtUtc is { } endUtc && endUtc >= job.StartedAtUtc)
        {
            var span = endUtc - job.StartedAtUtc;
            durText = span.TotalHours >= 1
                ? $" • {(int)span.TotalHours}g {span.Minutes}p"
                : span.TotalMinutes >= 1
                    ? $" • {span.Minutes}p {span.Seconds}s"
                    : $" • {Math.Max(1, (int)Math.Round(span.TotalSeconds))}s";
        }
        TimeSummary = $"{localStart:dd/MM/yyyy HH:mm}{durText}";

        TotalText = Strings.T($"Tổng: {job.TotalFiles:N0}", $"Total: {job.TotalFiles:N0}");
        TotalVisibility = job.TotalFiles > 0 ? Visibility.Visible : Visibility.Collapsed;
        ImportedText = Strings.T($"Nhập mới: {job.ImportedCount:N0}", $"Imported: {job.ImportedCount:N0}");
        ImportedVisibility = job.ImportedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        DuplicatesText = Strings.T($"Trùng chờ duyệt: {job.DuplicateCount:N0}", $"Duplicates: {job.DuplicateCount:N0}");
        DuplicatesVisibility = job.DuplicateCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        FailedText = Strings.T($"Lỗi: {job.FailedCount:N0}", $"Failed: {job.FailedCount:N0}");
        FailedVisibility = job.FailedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}

public partial class MainWindow : FluentWindow
{
    private readonly VaultSession _session;
    private List<TimelineRowViewModel> _timelineRows = new();
    private readonly ObservableCollection<DuplicateRowViewModel> _duplicates = new();
    private List<DuplicateRowViewModel> _allDuplicateRows = new();
    private string _dupSortMode = "size_desc";
    private string _dupFilterMode = "all"; // "all", "exact", "similar"
    private bool _isScanningSimilarPhotos;
    private readonly ObservableCollection<Album> _albums = new();
    private readonly ObservableCollection<QueueTaskRowViewModel> _queueRows = new();
    private bool _isViewingQueueHistory;
    private readonly LruThumbnailCache _thumbCache = CreateAdaptiveThumbnailCache();
    private readonly SemaphoreSlim _thumbLoadConcurrency; // Tự nhận diện SSD (5 luồng) vs HDD cơ (2 luồng an toàn)
    private readonly bool _isHddVault;

    private static LruThumbnailCache CreateAdaptiveThumbnailCache()
    {
        try
        {
            long totalRamBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            if (totalRamBytes >= 24L * 1024 * 1024 * 1024)
                return new LruThumbnailCache(capacity: 2400);
            if (totalRamBytes >= 12L * 1024 * 1024 * 1024)
                return new LruThumbnailCache(capacity: 1600);
        }
        catch { }
        return new LruThumbnailCache(capacity: 900);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StoragePropertyQuery
    {
        public uint PropertyId;
        public uint QueryType;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 1)]
        public byte[] AdditionalParameters;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceSeekPenaltyDescriptor
    {
        public uint Version;
        public uint Size;
        [MarshalAs(UnmanagedType.U1)]
        public bool IncursSeekPenalty;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice, uint dwIoControlCode,
        ref StoragePropertyQuery lpInBuffer, uint nInBufferSize,
        out DeviceSeekPenaltyDescriptor lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// v1.0.0: Tự nhận diện ổ đĩa chứa kho là SSD/NVMe (không seek penalty -> 5 luồng đọc song song)
    /// hay HDD cơ / USB rời (có seek penalty -> giữ 2 luồng tuần tự để êm và bền ổ cứng).
    /// </summary>
    private static int DetectOptimalThumbnailConcurrency(string vaultRoot)
    {
        try
        {
            string? root = Path.GetPathRoot(vaultRoot);
            if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':')
                return 2;

            var driveInfo = new DriveInfo(root);
            if (driveInfo.DriveType is DriveType.Removable or DriveType.Network)
                return 2;

            string volumePath = $@"\\.\{root[0]}:";
            IntPtr handle = CreateFileW(
                volumePath,
                0, // Metadata-only query (không cần quyền Admin)
                0x00000001 | 0x00000002, // FILE_SHARE_READ | FILE_SHARE_WRITE
                IntPtr.Zero,
                3, // OPEN_EXISTING
                0,
                IntPtr.Zero);

            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
                return 2;

            try
            {
                const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
                var query = new StoragePropertyQuery
                {
                    PropertyId = 7, // StorageDeviceSeekPenaltyProperty
                    QueryType = 0,  // PropertyStandardQuery
                    AdditionalParameters = new byte[1]
                };

                bool ok = DeviceIoControl(
                    handle,
                    IOCTL_STORAGE_QUERY_PROPERTY,
                    ref query,
                    (uint)Marshal.SizeOf<StoragePropertyQuery>(),
                    out var desc,
                    (uint)Marshal.SizeOf<DeviceSeekPenaltyDescriptor>(),
                    out _,
                    IntPtr.Zero);

                if (ok && !desc.IncursSeekPenalty)
                    return 5; // SSD / NVMe
            }
            finally
            {
                CloseHandle(handle);
            }
        }
        catch { }

        return 2; // Mặc định an toàn cho HDD cơ
    }
    private int _mediaLoadVersion;
    private int _timelineGeneration;
    private int _navVersion;
    private int _dupPreviewVersion;
    private int _dupBadgeVersion;
    private bool _isAnimatingGridRemoval;
    private bool _initializingFilterFacets;
    private int? _filterYear;
    private string? _filterCamera;
    private string? _filterPlace;
    private bool _filterFavOnly;
    private CancellationTokenSource? _integrityCts;
    private DateTime _lastDriveCardRefreshUtc = DateTime.MinValue;
    private VaultStorageStats? _cachedStorageStats;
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
    private long? _selectedLockedAlbumId;
    private int? _selectedMemoryYear;
    private DateTime _selectedMemoryDate = DateTime.Today;
    private bool _memoriesWholeMonthMode;
    private int _memoriesPickerMonth = DateTime.Today.Month;
    private int _memoriesPickerPendingMonth = DateTime.Today.Month;
    private int _memoriesPickerPendingDay = DateTime.Today.Day;
    private bool _memoriesPickerPendingWholeMonth;
    private Dictionary<int, int>? _memoriesPickerDayCounts;
    private LocalVault.Core.Data.VaultRepository.MemoriesDateSummary? _cachedMemoriesSummary;
    private int _memoriesSummaryVersion;
    private bool _updatingMemoriesReminderToggle;
    private List<MediaItem> _cachedTodayMemories = new();
    private List<MediaItem> _cachedCurrentMemoriesAllYears = new();
    private int _memoriesBadgeVersion;
    private bool _isMemoriesPulseRunning;
    private AppUpdateInfo? _availableUpdate;
    private bool _isUpdatePillPulseRunning;
    private string _albumSortMode = "newest";
    private MediaItem? _viewingMedia;
    private string? _viewingDirectPathOverride;
    private bool _initializingSettings = true;
    private bool _isTrashPurging;

    private LibVLC? _libVlc;
    private readonly SemaphoreSlim _libVlcInitLock = new(1, 1);
    private readonly SemaphoreSlim _vlcOpLock = new(1, 1);
    private MediaPlayer? _normalVlcPlayer;
    private LibVLC? _rotatedLibVlc;
    private MediaPlayer? _rotatedVlcPlayer;
    private int _rotatedLibVlcAngle;
    private MediaPlayer? _vlcPlayer;
    private volatile bool _isWindowClosing;
    private volatile int _vlcPlaybackVersion;
    private volatile bool _vlcIsLiveClip;
    private string? _activeLiveVideoPath;
    private string? _tempExtractedMotionMp4;
    private bool _isPlayingLiveClip;
    private int _viewerOpenVersion;
    private int _viewerRotationDegrees;
    private volatile bool _vlcPauseOnNextPlaying;
    private int _vlcStartupLoadHeld;
    private volatile bool _childMouseCaptureDisabledForCurrentPlay;
    private readonly ObservableCollection<ViewerPlaylistRowItem> _viewerPlaylistRows = new();
    private readonly SemaphoreSlim _playlistThumbLock = new(3, 3);
    private int _playlistSessionVersion;
    private bool _suppressPlaylistSelectionChanged;
    private long _lastViewedMediaId;

    // Bộ đệm LRU ảnh nét Lightbox (tối đa 8 ảnh đã giải mã trên RAM) + cache MP4 trích xuất từ Motion Photo
    private const int FullImageCacheCapacity = 8;
    private readonly object _fullImageCacheLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, BitmapSource Bitmap)>> _fullImageCacheMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, BitmapSource Bitmap)> _fullImageCacheLru = new();

    private const int MotionPhotoCacheCapacity = 4;
    private readonly object _motionPhotoCacheLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, string TempPath)>> _motionPhotoCacheMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<(string Key, string TempPath)> _motionPhotoCacheLru = new();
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
    private readonly HashSet<long> _viewerRemovedIds = new();
    private bool _isViewerTrueFullscreen;
    private WindowState _preFullscreenState = WindowState.Normal;
    private WindowStyle _preFullscreenWindowStyle = WindowStyle.SingleBorderWindow;
    private ResizeMode _preFullscreenResizeMode = ResizeMode.CanResize;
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
    private readonly DispatcherTimer _ramIdleTrimTimer;
    private DateTime _lastUserInteractionUtc = DateTime.UtcNow;
    private bool _didIdleRamTrimSinceLastActivity;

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
        int thumbWorkers = DetectOptimalThumbnailConcurrency(_session.Paths.VaultRoot);
        _isHddVault = thumbWorkers <= 2;
        _thumbLoadConcurrency = new SemaphoreSlim(thumbWorkers, thumbWorkers);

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
            if (!_isAnimatingGridRemoval && MediaGridPanel.IsVisible && _currentMediaItems.Count > 0)
            {
                var anchor = CaptureGridAnchor();
                // On a second resize, keep the original photo even if its row now starts earlier.
                if (_resizeAnchor is { } prior && _resizeTimelineVersion == _mediaLoadVersion &&
                    CollectViewportTimelineTiles().Any(t => t.Tile.Item.Id == prior.Id && Math.Abs(t.Position.Y - prior.Top) < 2))
                    anchor = prior;
                RebuildTimelineLayout(anchor);
                _resizeAnchor = anchor;
                _resizeTimelineVersion = _mediaLoadVersion;
            }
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

        _ramIdleTrimTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _ramIdleTrimTimer.Tick += (_, _) =>
        {
            if (_didIdleRamTrimSinceLastActivity || ViewerOverlay.Visibility == Visibility.Visible)
                return;
            if ((DateTime.UtcNow - _lastUserInteractionUtc) >= TimeSpan.FromMinutes(5))
            {
                _didIdleRamTrimSinceLastActivity = true;
                TrimMemoryForBackgroundOrIdle(clearTimelineCache: false, thumbKeepCount: -1);
            }
        };
        _ramIdleTrimTimer.Start();

        PreviewMouseDown += (_, e) =>
        {
            MarkUserInteraction();
            if (e.ChangedButton == MouseButton.XButton1 && TryNavigateBack())
                e.Handled = true;
        };
        PreviewMouseWheel += (_, _) => MarkUserInteraction();
        PreviewKeyDown += (_, _) => MarkUserInteraction();
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
                TrimMemoryForBackgroundOrIdle(clearTimelineCache: false, thumbKeepCount: 250);
        };

        NativeVideoHost.VideoClicked += OnNativeVideoHostClicked;

        TimelineListBox.ItemsSource = _timelineRows;
        DuplicatesListBox.ItemsSource = _duplicates;
        QueueListBox.ItemsSource = _queueRows;

        VaultRootLabel.Text = $"Vault: {_session.Paths.VaultRoot}";
        UpdateSidebarDriveCard();
        ApplySavedGridDensityFromConfig();
        InitSettingsControls();
        ApplyLocalization();

        _session.ImportQueue.QueueUpdated += OnImportQueueUpdated;
        _session.ImportQueue.TaskProgressDelta += OnImportTaskProgressDelta;
        _session.ImportQueue.TaskFinished += OnImportTaskFinished;
        _session.AiScanner.ProgressChanged += OnAiProgressChanged;
        _session.AiScanner.ScanCompleted += OnAiScanCompleted;
        _session.DocumentScanner.ProgressChanged += OnDocOcrProgressChanged;
        _session.DocumentScanner.ScanCompleted += OnDocOcrScanCompleted;
        _session.SemanticSearch.ProgressChanged += OnSemanticIndexProgressChanged;
        _session.SemanticSearch.IndexCompleted += OnSemanticIndexCompleted;
        _session.TakeoutInboxWatcher.StatusMessage += OnInboxWatcherStatusMessage;

        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        Loaded += StartPhoneSync;
        PreviewKeyDown += MainWindow_KeyDown;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        EnsureWindowChromeDragAndResize();

        // v1.0.0: Ưu tiên tuyệt đối I/O đĩa cho màn hình Thư viện (Vùng Đỏ) hiển thị tức thì.
        // Các tác vụ phụ (badge, watcher, update check, AI scan) được trì hoãn sau khi màn hình chính đã hiện.
        RefreshCurrentView();

        _ = Task.Run(async () =>
        {
            try { await Task.Delay(1800).ConfigureAwait(false); } catch { return; }
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!IsLoaded) return;
                UpdateDuplicateBadge();
                UpdateMemoriesButtonAsync();
                UpdateSidebarDriveCard(force: true);
                _session.TakeoutInboxWatcher.Start();
            }, DispatcherPriority.Background);

            try { await Task.Delay(1200).ConfigureAwait(false); } catch { return; }
            if (!_isWindowClosing)
                await PrewarmVlcInBackgroundAsync().ConfigureAwait(false);

            try { await Task.Delay(1300).ConfigureAwait(false); } catch { return; }
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!IsLoaded) return;
                if (_session.Config.AutoCheckUpdatesOnStartup)
                    _ = CheckForAppUpdateAsync(manual: false);
            }, DispatcherPriority.Background);
        });

        // Báo cáo nếu có Crash Recovery vừa chạy lúc mở kho (dữ liệu đã sẵn trên RAM)
        var rec = _session.StartupRecoveryReport;
        if (rec.DeletedTempPartFiles > 0 || rec.RecoveredOrphanedRecords > 0 || rec.InterruptedJobsMarked > 0)
        {
            StatusText.Text = Strings.T(
                $"Đã đối soát sau phiên gián đoạn: dọn {rec.DeletedTempPartFiles} tệp .part, khôi phục {rec.RecoveredOrphanedRecords} bản ghi.",
                $"Startup recovery completed: cleaned {rec.DeletedTempPartFiles} .part files, reconciled {rec.RecoveredOrphanedRecords} records.");
        }

        // Đẩy các kiểm tra I/O đĩa & SQLite phụ sang luồng nền để không chặn UI thread lúc mở app
        _ = Task.Run(() =>
        {
            string? statusMsg = null;
            try
            {
                string? lastUpdateError = _session.UpdateService.ConsumeLastUpdateError();
                if (!string.IsNullOrWhiteSpace(lastUpdateError))
                {
                    statusMsg = Strings.T(
                        "Cảnh báo: Bản cập nhật trước gặp sự cố và đã tự động giữ nguyên phiên bản cũ. Xem chi tiết trong logs/.",
                        "Warning: The previous app update failed and rolled back safely. See logs/ for details.");
                }
            }
            catch { }

            try
            {
                // Không bao giờ tự xóa rác! Nếu người dùng bật tùy chọn nhắc, chỉ báo nhẹ trên thanh trạng thái.
                if (_session.Config.AutoEmptyTrashAfter30Days)
                {
                    int expired = _session.TrashCleanup.CountExpiredItems(_session.Config.TrashRetentionDays);
                    if (expired > 0)
                    {
                        statusMsg = Strings.T(
                            $"Lưu ý: Có {expired} tệp trong Thùng rác đã quá {_session.Config.TrashRetentionDays} ngày (mở Thùng rác để kiểm tra & xác nhận nếu muốn xóa).",
                            $"Notice: {expired} item(s) in Trash are over {_session.Config.TrashRetentionDays} days old (open Trash to review).");
                    }
                }
            }
            catch { }

            if (!string.IsNullOrWhiteSpace(statusMsg))
            {
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (!_isWindowClosing && IsLoaded)
                        StatusText.Text = statusMsg;
                }, DispatcherPriority.Background);
            }
        });
        // Nếu phiên trước bị tắt ngang khi còn hàng đợi đang dở -> hỏi người dùng có muốn tiếp tục không!
        var recovered = _session.ImportQueue.RecoveredTasks;
        if (recovered.Count > 0)
        {
            var bullets = recovered.Take(4)
                .Select(r => new ModernDialogBullet(SymbolRegular.FolderOpen20, Color.FromRgb(37, 99, 235), r.Title))
                .ToList();
            if (recovered.Count > 4)
            {
                bullets.Add(new ModernDialogBullet(SymbolRegular.MoreVertical20, Color.FromRgb(100, 116, 139),
                    Strings.T($"... và {recovered.Count - 4} đợt khác", $"... and {recovered.Count - 4} more batch(es)")));
            }

            bool resume = ModernMessageDialog.ShowConfirm(
                owner: this,
                title: Strings.T("Khôi phục hàng đợi nhập — LocalVault", "Resume Import Queue — LocalVault"),
                headline: Strings.T(
                    $"Phát hiện {recovered.Count} đợt nhập chưa hoàn tất từ phiên trước. Tiếp tục ngay?",
                    $"Found {recovered.Count} unfinished import batch(es) from the previous session. Resume now?"),
                bullets: bullets,
                kind: ModernDialogKind.Question,
                confirmText: Strings.T("Tiếp tục nhập", "Resume"),
                cancelText: Strings.T("Bỏ qua", "Dismiss"));

            if (resume)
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
            // v1.0.0: Lùi quét AI tự động 15 giây lúc mở app để không cạnh tranh đầu từ đĩa với Thư viện
            ScheduleProactiveAiAutoScan(delayMs: 15_000);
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
        if (_session.Config.PhoneSyncTray && !_exitFromTray && IsVisible && _phoneHost != null)
        {
            ShowPhoneTray();
            e.Cancel = true;
            return;
        }
        var qSnap = _session.ImportQueue.GetSnapshot();
        RefreshPhoneQueue();
        int phones = _backups.Count(b => b.Busy || b.Waiting);
        if (qSnap.IsBusy || phones > 0)
        {
            int remaining = phones + qSnap.PendingCount + (qSnap.ActiveTask is not null ? 1 : 0);
            bool exitConfirmed = ModernMessageDialog.ShowConfirm(
                owner: this,
                title: Strings.T("Hàng đợi đang chạy — LocalVault", "Import Queue Active — LocalVault"),
                headline: Strings.T(
                    $"Hàng đợi còn {remaining} đợt, gồm {phones} đợt sao lưu điện thoại. Bạn có muốn thoát ngay không?",
                    $"Import queue is still active ({remaining} batch(es) left). Exit anyway?"),
                subtitle: Strings.T(
                    "Nếu thoát bây giờ, đợt đang chạy sẽ dừng an toàn (không hỏng tệp) và danh sách chờ được lưu lại để tiếp tục ở lần mở sau.",
                    "Unfinished batches will pause safely without corrupting files and can be resumed next time."),
                kind: ModernDialogKind.Warning,
                confirmText: Strings.T("Thoát ứng dụng", "Exit"),
                cancelText: Strings.T("Ở lại", "Stay"));

            if (!exitConfirmed)
            {
                e.Cancel = true;
                return;
            }
        }

        _phoneTray?.Dispose();
        _phoneHost?.Dispose();
        DisposeLanShareHost();
        _session.ImportQueue.QueueUpdated -= OnImportQueueUpdated;
        _session.ImportQueue.TaskProgressDelta -= OnImportTaskProgressDelta;
        _session.ImportQueue.TaskFinished -= OnImportTaskFinished;
        _session.AiScanner.ProgressChanged -= OnAiProgressChanged;
        _session.AiScanner.ScanCompleted -= OnAiScanCompleted;
        _session.DocumentScanner.ProgressChanged -= OnDocOcrProgressChanged;
        _session.DocumentScanner.ScanCompleted -= OnDocOcrScanCompleted;
        _session.SemanticSearch.ProgressChanged -= OnSemanticIndexProgressChanged;
        _session.SemanticSearch.IndexCompleted -= OnSemanticIndexCompleted;
        _session.TakeoutInboxWatcher.StatusMessage -= OnInboxWatcherStatusMessage;
        _session.TakeoutInboxWatcher.Stop();
        Interlocked.Increment(ref _viewerOpenVersion);
        _session.SetViewerVideoPlaying(false);
        DisposeVlcOnClosing();
        CleanupTempLivePreview();
        CleanupAllCachedMotionPhotos();
    }

    private void MainWindow_KeyDown(object sender, KeyEventArgs e)
    {
        if (ViewerOverlay.Visibility != Visibility.Visible)
        {
            if (e.Key == Key.Escape && MemoriesDatePickerPopup.IsOpen)
            {
                MemoriesDatePickerPopup.IsOpen = false;
                BtnMemoriesDatePicker.Focus();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.F5 && !SearchBox.IsFocused)
            {
                RefreshCurrentView(forceReload: true);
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
                else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
                {
                    OnBulkCopyClick(this, new RoutedEventArgs());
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
            if (ViewerMorePopup.IsOpen)
            {
                ViewerMorePopup.IsOpen = false;
                e.Handled = true;
                return;
            }
            if (VideoSpeedMenu.IsOpen)
            {
                VideoSpeedMenu.IsOpen = false;
                e.Handled = true;
                return;
            }
            if (_isImmersiveChromeHidden)
            {
                ExitImmersiveFullView();
                e.Handled = true;
                return;
            }
            if (_isViewerTrueFullscreen)
            {
                ExitViewerTrueFullscreen();
                e.Handled = true;
                return;
            }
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
        else if (e.Key == Key.I && Keyboard.Modifiers == ModifierKeys.None && !InfoDescriptionBox.IsFocused)
        {
            OnViewerInfoToggleClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.None && !InfoDescriptionBox.IsFocused)
        {
            OnViewerPlaylistToggleClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.R && Keyboard.Modifiers == ModifierKeys.None && !InfoDescriptionBox.IsFocused)
        {
            OnViewerRotateClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.Delete && !InfoDescriptionBox.IsFocused)
        {
            OnViewerTrashClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && !InfoDescriptionBox.IsFocused)
        {
            OnViewerCopyClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.D && (Keyboard.Modifiers == ModifierKeys.Control || Keyboard.Modifiers == ModifierKeys.Shift) && !InfoDescriptionBox.IsFocused)
        {
            OnViewerDownloadClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.D && Keyboard.Modifiers == ModifierKeys.None && !InfoDescriptionBox.IsFocused)
        {
            if (_viewingMedia?.MediaType == MediaKind.Video)
                SeekVideoBySeconds(5);
            else
                OnViewerDownloadClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.None && !InfoDescriptionBox.IsFocused && _viewingMedia?.MediaType == MediaKind.Video)
        {
            SeekVideoBySeconds(-5);
            e.Handled = true;
        }
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Shift && !InfoDescriptionBox.IsFocused)
        {
            OnViewerArchiveClick(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if ((e.Key == Key.Space || e.Key == Key.K) && !InfoDescriptionBox.IsFocused)
        {
            if (_viewingMedia?.MediaType == MediaKind.Video)
            {
                OnVideoPlayPauseClick(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (!string.IsNullOrEmpty(_activeLiveVideoPath))
            {
                OnPlayLivePhotoClick(this, new RoutedEventArgs());
                e.Handled = true;
            }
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
        UpdateSegmentedButtonsVisual();
        ProtectReadOnlyCheckBox.IsChecked = _session.Config.ProtectOriginalMediaReadOnly;
        AutoTrashCheckBox.IsChecked = _session.Config.AutoEmptyTrashAfter30Days;
        AutoScanAiCheckBox.IsChecked = _session.Config.AutoScanAiAfterImport;
        RoundThumbnailCornersSwitch.IsChecked = _session.Config.RoundThumbnailCorners;
        LanShareWithoutPinSwitch.IsChecked = _session.Config.LanShareWithoutPin;
        ApplyThumbnailCorners();
        AutoDeleteTakeoutZipCheckBox.IsChecked = _session.Config.AutoDeleteVerifiedTakeoutZip;
        AutoCheckUpdatesCheckBox.IsChecked = _session.Config.AutoCheckUpdatesOnStartup;
        SettingsCurrentVersionBadge.Text = $"v{_session.UpdateService.GetCurrentVersion().ToString(3)}";
        TakeoutInboxPathBox.Text = _session.TakeoutInboxWatcher.InboxDirectory;

        // Khôi phục trạng thái Đóng / Mở mục KHÁM PHÁ đã lưu cục bộ trong config/settings.json
        bool exploreExpanded = _session.Config.IsExploreExpanded;
        ExploreDropdownPanel.Visibility = exploreExpanded ? Visibility.Visible : Visibility.Collapsed;
        ExploreChevronIcon.Symbol = exploreExpanded ? SymbolRegular.ChevronDown20 : SymbolRegular.ChevronRight20;

        _initializingSettings = false;
    }

    private void UpdateSegmentedButtonsVisual()
    {
        bool isLight = string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase);
        bool isEn = string.Equals(_session.Config.Language, "en", StringComparison.OrdinalIgnoreCase);

        var activeBg = CreateFrozenBrush(isLight ? Color.FromRgb(255, 255, 255) : Color.FromRgb(51, 65, 85));
        var activeBorder = CreateFrozenBrush(isLight ? Color.FromRgb(203, 213, 225) : Color.FromRgb(100, 116, 139));
        var activeFg = CreateFrozenBrush(isLight ? Color.FromRgb(26, 115, 232) : Color.FromRgb(255, 255, 255));
        var inactiveFg = CreateFrozenBrush(isLight ? Color.FromRgb(71, 85, 105) : Color.FromRgb(148, 163, 184));

        void StyleSeg(Wpf.Ui.Controls.Button btn, bool active)
        {
            btn.Background = active ? activeBg : Brushes.Transparent;
            btn.BorderBrush = active ? activeBorder : Brushes.Transparent;
            btn.Foreground = active ? activeFg : inactiveFg;
        }

        StyleSeg(BtnThemeLight, isLight);
        StyleSeg(BtnThemeDark, !isLight);
        StyleSeg(BtnLangVi, !isEn);
        StyleSeg(BtnLangEn, isEn);
        StyleSeg(LockedFolderTab, _currentSection == "locked");
        StyleSeg(LockedAlbumsTab, _currentSection == "locked_albums");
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
        TxtNavScreenshots.Text = Strings.T("Ảnh chụp màn hình", "Screenshots");
        TxtNavPeople.Text = Strings.T("Người", "People");
        TxtNavPets.Text = Strings.T("Thú cưng", "Pets");
        TxtNavPlaces.Text = Strings.T("Địa điểm", "Places");
        TxtNavArchive.Text = Strings.T("Lưu trữ", "Archive");

        TxtNavQueue.Text = Strings.T("Hàng đợi", "Queue");
        TxtNavDuplicates.Text = Strings.T("Trùng lặp", "Duplicates");
        TxtNavLocked.Text = Strings.T("Thư mục khóa", "Locked");
        TxtLockedAlbumsTab.Text = Strings.T("Album", "Albums");
        TxtNavTrash.Text = Strings.T("Thùng rác", "Trash");
        TxtNavStorage.Text = Strings.T("Quản lý dung lượng", "Storage Management");
        TxtNavSettings.Text = Strings.T("Cài đặt", "Settings");
        TxtRoundThumbnailCorners.Text = Strings.T("Bo góc ảnh thu nhỏ", "Round thumbnail corners");
        TxtLanShareWithoutPin.Text = Strings.T("Chia sẻ LAN không cần mã PIN", "LAN share without PIN");

        BtnTopCreate.Content = Strings.T("Tạo", "Create");
        FolderMenuText.Text = Strings.T("Nhập thư mục", "Import Folder");
        BtnPhone.Content = Strings.T("Đồng bộ điện thoại", "Phone sync");
        TxtBtnMemories.Text = Strings.T("Kỷ niệm", "Memories");
        BtnMemories.ToolTip = Strings.T(
            "Kỷ niệm — Ảnh & video ngày này các năm trước",
            "Memories — Photos & videos from this day in past years");
        ApplyMemoriesButtonVisualState(_cachedTodayMemories);
        UpdatePlacesViewModeToggleUi();
        UpdateDensityButtonsVisualState();
        if (_placesMapReady && PlacesMapPanel.Visibility == Visibility.Visible)
            _ = PushPlacesMapDataAsync(fitBounds: false);
        DropOverlayTitle.Text = Strings.T(
            "Thả tệp hoặc thư mục vào đây để xếp vào hàng đợi nhập",
            "Drop files or folders here to add to import queue");
        DropOverlaySubtitle.Text = Strings.T(
            "Có thể kéo thả nhiều đợt liên tiếp • Tự động kiểm tra định dạng, SHA-256 & xử lý tuần tự bảo vệ HDD",
            "Multiple consecutive drops supported • Auto format & SHA-256 validation, sequential HDD-safe queue");
        SearchBox.PlaceholderText = Strings.T(
            "Tìm theo nội dung ảnh (biển, mèo, hóa đơn...), tên tệp, năm...",
            "Search by photo content (beach, cat, receipt...), filename, year...");

        UpdateDuplicateBadge();
        ApplyQueueSnapshot(_session.ImportQueue.GetSnapshot());
    }

    private void UpdateDuplicateBadge()
    {
        int ver = Interlocked.Increment(ref _dupBadgeVersion);
        _ = Task.Run(() =>
        {
            try { return _session.Repository.GetPendingDuplicateCount(); }
            catch { return -1; }
        }).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully || t.Result < 0 || ver != _dupBadgeVersion)
                return;

            int pending = t.Result;
            Dispatcher.BeginInvoke(() =>
            {
                if (ver != _dupBadgeVersion)
                    return;
                BadgeDupText.Text = pending.ToString();
                BadgeDupBorder.Visibility = pending > 0 ? Visibility.Visible : Visibility.Collapsed;
            }, DispatcherPriority.Background);
        }, TaskScheduler.Default);
    }

    private void UpdateSidebarDriveCard(bool force = false)
    {
        if (!force && (DateTime.UtcNow - _lastDriveCardRefreshUtc).TotalSeconds < 8)
            return;
        _lastDriveCardRefreshUtc = DateTime.UtcNow;

        string vaultRoot = _session.Paths.VaultRoot;
        _ = Task.Run(() =>
        {
            try
            {
                string? root = Path.GetPathRoot(vaultRoot);
                if (!string.IsNullOrEmpty(root))
                {
                    var d = new DriveInfo(root);
                    if (d.IsReady && d.TotalSize > 0)
                    {
                        double freeGb = d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                        double totalGb = d.TotalSize / (1024.0 * 1024.0 * 1024.0);
                        double usedPct = Math.Clamp((double)(d.TotalSize - d.AvailableFreeSpace) / d.TotalSize * 100.0, 2.0, 100.0);
                        return (Ok: true, FreeGb: freeGb, TotalGb: totalGb, UsedPct: usedPct);
                    }
                }
            }
            catch { }
            return (Ok: false, FreeGb: 0.0, TotalGb: 0.0, UsedPct: 0.0);
        }).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully || !t.Result.Ok)
                return;

            var r = t.Result;
            Dispatcher.BeginInvoke(() =>
            {
                VaultDriveFreeLabel.Text = Strings.T($"{r.FreeGb:F1} GB trống / {r.TotalGb:F1} GB", $"{r.FreeGb:F1} GB free / {r.TotalGb:F1} GB");
                SidebarDriveUsedCol.Width = new GridLength(r.UsedPct, GridUnitType.Star);
                SidebarDriveFreeCol.Width = new GridLength(Math.Max(0.1, 100.0 - r.UsedPct), GridUnitType.Star);
            }, DispatcherPriority.Background);
        }, TaskScheduler.Default);
    }

    private void UpdateActiveNavHighlight()
    {
        Wpf.Ui.Controls.Button[] navButtons =
        {
            BtnNavLibrary, BtnNavFavorites, BtnNavRecent,
            BtnNavPhotosOnly, BtnNavVideos, BtnNavLivePhotos,
            BtnNavAlbums, BtnNavDocuments, BtnNavScreenshots, BtnNavPeople, BtnNavPets, BtnNavPlaces, BtnNavArchive,
            BtnNavQueue, BtnNavShares, BtnNavDuplicates, BtnNavLocked, BtnNavTrash, BtnNavStorage, BtnNavSettings
        };

        bool isLight = string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase);
        var activeBg = new SolidColorBrush(isLight ? Color.FromArgb(26, 26, 115, 232) : Color.FromArgb(42, 56, 189, 248));
        var activeFg = new SolidColorBrush(isLight ? Color.FromRgb(26, 115, 232) : Color.FromRgb(125, 211, 252));
        activeBg.Freeze();
        activeFg.Freeze();

        foreach (var btn in navButtons)
        {
            bool selected = btn == BtnNavLocked && _currentSection == "locked_albums"
                || string.Equals(btn.Tag as string, _currentSection, StringComparison.OrdinalIgnoreCase);
            if (selected)
            {
                btn.Background = activeBg;
                btn.Foreground = activeFg;
                btn.BorderBrush = activeFg;
                btn.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                btn.ClearValue(BackgroundProperty);
                btn.ClearValue(ForegroundProperty);
                btn.ClearValue(BorderBrushProperty);
                btn.ClearValue(FontWeightProperty);
            }
        }

        // Nếu đang ở mục con của Khám phá mà dropdown đang đóng -> tô màu nhấn nhẹ cho nút KHÁM PHÁ
        bool isExploreChild = _currentSection is "albums" or "documents" or "screenshots" or "people" or "pets" or "places" or "archive";
        if (isExploreChild && ExploreDropdownPanel.Visibility != Visibility.Visible)
        {
            BtnToggleExplore.Background = activeBg;
            BtnToggleExplore.Foreground = activeFg;
            BtnToggleExplore.BorderBrush = activeFg;
        }
        else
        {
            BtnToggleExplore.ClearValue(BackgroundProperty);
            BtnToggleExplore.ClearValue(ForegroundProperty);
            BtnToggleExplore.ClearValue(BorderBrushProperty);
        }

        // Đánh dấu thẻ Vault ở góc dưới trái khi đang mở Quản lý dung lượng
        if (_currentSection == "storage")
            SidebarVaultCard.BorderBrush = activeFg;
        else
            SidebarVaultCard.ClearValue(Border.BorderBrushProperty);

        ApplyMemoriesButtonVisualState(_cachedTodayMemories);
        UpdatePlacesViewModeToggleUi();
        UpdateDensityButtonsVisualState();
        if (_placesMapReady && PlacesMapPanel.Visibility == Visibility.Visible)
            _ = PushPlacesMapDataAsync(fitBounds: false);
    }

    private int _cachedTodayMemoriesCount;
    private List<int> _cachedTodayMemoriesYears = new();

    private void UpdateMemoriesButtonAsync()
    {
        int ver = Interlocked.Increment(ref _memoriesBadgeVersion);
        _ = Task.Run(() => _session.Repository.QueryMemoriesOnThisDaySummary())
            .ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully || ver != _memoriesBadgeVersion)
                    return;

                var (count, years) = t.Result;
                Dispatcher.BeginInvoke(() =>
                {
                    if (ver != _memoriesBadgeVersion)
                        return;

                    _cachedTodayMemoriesCount = count;
                    _cachedTodayMemoriesYears = years;
                    ApplyMemoriesButtonVisualState(count, years);
                }, DispatcherPriority.Background);
            }, TaskScheduler.Default);
    }

    private void ApplyMemoriesButtonVisualState(List<MediaItem> memories)
    {
        var years = memories
            .Select(m => (m.DateTakenUtc ?? m.ImportedAtUtc).ToLocalTime().Year)
            .Distinct()
            .OrderByDescending(y => y)
            .ToList();
        _cachedTodayMemoriesCount = memories.Count;
        _cachedTodayMemoriesYears = years;
        ApplyMemoriesButtonVisualState(memories.Count, years);
    }

    private void ApplyMemoriesButtonVisualState(int count, IReadOnlyList<int> years)
    {
        bool isActive = _currentSection == "memories";
        bool isLight = string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase);

        if (count > 0 && _session.Config.EnableMemoriesReminder)
        {
            MemoriesCountBadge.Visibility = Visibility.Visible;
            MemoriesCountBadgeText.Text = count > 99 ? "99+" : count.ToString();

            string yearsText = string.Join(", ", years);
            BtnMemories.ToolTip = Strings.T(
                $"Có {count} kỷ niệm ngày {DateTime.Now:dd/MM} từ các năm {yearsText} — Bấm để xem lại!",
                $"{count} memories on {DateTime.Now:MMM dd} from {yearsText} — Click to view!");

            if (isActive)
            {
                var activeGrad = new LinearGradientBrush(
                    Color.FromRgb(217, 155, 56),
                    Color.FromRgb(180, 114, 24),
                    new Point(0, 0),
                    new Point(1, 1));
                activeGrad.Freeze();

                BtnMemories.Background = activeGrad;
                BtnMemories.BorderBrush = CreateFrozenBrush(161, 98, 7);
                BtnMemories.Foreground = Brushes.White;
                SetMemoriesVectorIconBrush(Brushes.White);
                TxtBtnMemories.Foreground = Brushes.White;

                StopMemoriesPulseAnimation();
                MemoriesGlowEffect.Opacity = 0.28;
            }
            else
            {
                var warmGrad = isLight
                    ? new LinearGradientBrush(Color.FromRgb(255, 253, 245), Color.FromRgb(245, 233, 206), new Point(0, 0), new Point(1, 1))
                    : new LinearGradientBrush(Color.FromRgb(63, 46, 24), Color.FromRgb(44, 31, 14), new Point(0, 0), new Point(1, 1));
                warmGrad.Freeze();

                var fgBrush = isLight ? CreateFrozenBrush(74, 44, 17) : CreateFrozenBrush(253, 230, 138);
                var iconBrush = isLight ? CreateFrozenBrush(184, 138, 62) : CreateFrozenBrush(217, 174, 95);
                var borderBrush = isLight ? CreateFrozenBrush(201, 167, 90) : CreateFrozenBrush(184, 147, 69);

                BtnMemories.Background = warmGrad;
                BtnMemories.BorderBrush = borderBrush;
                BtnMemories.Foreground = fgBrush;
                SetMemoriesVectorIconBrush(iconBrush);
                TxtBtnMemories.Foreground = fgBrush;

                StartMemoriesPulseAnimation();
            }
        }
        else
        {
            MemoriesCountBadge.Visibility = Visibility.Collapsed;
            StopMemoriesPulseAnimation();
            MemoriesGlowEffect.Opacity = 0;

            BtnMemories.ToolTip = Strings.T(
                $"Chưa có kỷ niệm cho ngày {DateTime.Now:dd/MM} các năm trước",
                $"No memories on {DateTime.Now:MMM dd} from past years yet");

            if (isActive)
            {
                var activeBg = CreateFrozenBrush(isLight ? Color.FromArgb(26, 201, 167, 90) : Color.FromArgb(42, 217, 174, 95));
                var activeFg = CreateFrozenBrush(isLight ? Color.FromRgb(120, 68, 16) : Color.FromRgb(253, 230, 138));
                BtnMemories.Background = activeBg;
                BtnMemories.BorderBrush = activeFg;
                BtnMemories.Foreground = activeFg;
                SetMemoriesVectorIconBrush(activeFg);
                TxtBtnMemories.Foreground = activeFg;
            }
            else
            {
                var subtleGrad = isLight
                    ? new LinearGradientBrush(Color.FromRgb(255, 253, 246), Color.FromRgb(248, 240, 222), new Point(0, 0), new Point(1, 1))
                    : new LinearGradientBrush(Color.FromRgb(48, 38, 26), Color.FromRgb(36, 28, 18), new Point(0, 0), new Point(1, 1));
                subtleGrad.Freeze();

                var fgBrush = isLight ? CreateFrozenBrush(74, 44, 17) : CreateFrozenBrush(253, 230, 138);
                var iconBrush = isLight ? CreateFrozenBrush(184, 138, 62) : CreateFrozenBrush(217, 174, 95);
                var borderBrush = isLight ? CreateFrozenBrush(212, 180, 106) : CreateFrozenBrush(160, 128, 62);

                BtnMemories.Background = subtleGrad;
                BtnMemories.BorderBrush = borderBrush;
                BtnMemories.Foreground = fgBrush;
                SetMemoriesVectorIconBrush(iconBrush);
                TxtBtnMemories.Foreground = fgBrush;
            }
        }
    }

    private void SetMemoriesVectorIconBrush(Brush brush)
    {
        MemoriesIconBackFrame.Stroke = brush;
        MemoriesIconFrontFrame.Stroke = brush;
        MemoriesIconLandscape.Stroke = brush;
        MemoriesIconSun.Fill = brush;
        MemoriesIconSparkle.Fill = brush;
    }

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b) => CreateFrozenBrush(Color.FromRgb(r, g, b));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private void StartMemoriesPulseAnimation()
    {
        if (_isMemoriesPulseRunning)
            return;

        _isMemoriesPulseRunning = true;
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        var duration = TimeSpan.FromMilliseconds(1150);

        var scaleAnim = new DoubleAnimation(1.0, 1.045, duration)
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = ease
        };
        var glowAnim = new DoubleAnimation(0.16, 0.58, duration)
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = ease
        };

        MemoriesPulseScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
        MemoriesPulseScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
        MemoriesGlowEffect.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, glowAnim);
    }

    private void StopMemoriesPulseAnimation()
    {
        if (!_isMemoriesPulseRunning)
            return;

        _isMemoriesPulseRunning = false;
        MemoriesPulseScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        MemoriesPulseScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        MemoriesPulseScale.ScaleX = 1.0;
        MemoriesPulseScale.ScaleY = 1.0;
        MemoriesGlowEffect.BeginAnimation(System.Windows.Media.Effects.DropShadowEffect.OpacityProperty, null);
    }

    private void OnMemoriesClick(object sender, RoutedEventArgs e)
    {
        ClearSelection();
        _currentSection = "memories";
        _selectedAlbumId = null;
        _selectedLockedAlbumId = null;
        _selectedPersonId = null;
        _selectedPlaceKey = null;
        _selectedPetKind = "all";
        _selectedMemoryYear = null;
        _selectedMemoryDate = DateTime.Today;
        _memoriesWholeMonthMode = false;
        _memoriesPickerMonth = DateTime.Today.Month;
        RefreshCurrentView();
    }

    private void UpdateMemoriesHeaderText()
    {
        TxtMemoriesDatePicker.Text = _memoriesWholeMonthMode
            ? Strings.T($"Thg {_selectedMemoryDate.Month}", $"{_selectedMemoryDate:MMM}")
            : _selectedMemoryDate.ToString("dd/MM");

        bool isOtherView = _memoriesWholeMonthMode || _selectedMemoryDate.Date != DateTime.Today;
        BtnMemoriesBackToday.Content = Strings.T($"← Về hôm nay ({DateTime.Today:dd/MM})", $"← Today ({DateTime.Today:MMM dd})");
        BtnMemoriesBackToday.Visibility = (_currentSection == "memories" && isOtherView)
            ? Visibility.Visible
            : Visibility.Collapsed;

        SectionTitle.Text = _memoriesWholeMonthMode
            ? Strings.T(
                $"Kỷ niệm — Tháng {_selectedMemoryDate.Month} các năm trước",
                $"Memories — {_selectedMemoryDate:MMMM} in past years")
            : Strings.T(
                $"Kỷ niệm — Ngày {_selectedMemoryDate.Day} tháng {_selectedMemoryDate.Month}",
                $"Memories — {_selectedMemoryDate:MMM dd}");
    }

    private void OnMemoriesBackTodayClick(object sender, RoutedEventArgs e)
    {
        JumpMemoriesToMonthDay(DateTime.Today.Month, DateTime.Today.Day);
    }

    private void RefreshMemoriesSummaryAsync()
    {
        int ver = Interlocked.Increment(ref _memoriesSummaryVersion);
        var selDate = _selectedMemoryDate;
        _ = Task.Run(() => _session.Repository.GetMemoriesSummaryForDate(selDate))
            .ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully || ver != _memoriesSummaryVersion)
                    return;

                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (ver != _memoriesSummaryVersion || _currentSection != "memories")
                        return;

                    _cachedMemoriesSummary = t.Result;
                    ApplyMemoriesEmptyStateContent();
                    if (MemoriesDatePickerPopup.IsOpen && _memoriesPickerMonth == selDate.Month)
                        RenderMemoriesPickerDaysGrid(_memoriesPickerMonth, t.Result.MonthDayCounts);
                });
            }, TaskScheduler.Default);
    }

    private void ApplyMemoriesEmptyStateContent()
    {
        if (_currentSection != "memories")
            return;

        int day = _selectedMemoryDate.Day;
        int month = _selectedMemoryDate.Month;
        var summary = _cachedMemoriesSummary;

        _updatingMemoriesReminderToggle = true;
        ToggleMemoriesReminder.IsChecked = _session.Config.EnableMemoriesReminder;
        _updatingMemoriesReminderToggle = false;

        if (_memoriesWholeMonthMode)
        {
            MemoriesEmptyTitle.Text = Strings.T(
                $"Chưa có kỷ niệm nào trong tháng {month}",
                $"No memories in {_selectedMemoryDate:MMMM} yet");
            MemoriesEmptySubtitle.Text = Strings.T(
                $"LocalVault chưa tìm thấy ảnh hoặc video chụp trong tháng {month} của các năm trước.",
                $"No photos or videos from {_selectedMemoryDate:MMMM} in past years were found.");
        }
        else
        {
            MemoriesEmptyTitle.Text = Strings.T(
                $"Chưa có kỷ niệm nào cho ngày {day} tháng {month}",
                $"No memories for {_selectedMemoryDate:MMM dd} yet");
            MemoriesEmptySubtitle.Text = Strings.T(
                $"LocalVault chưa tìm thấy ảnh hoặc video được chụp vào ngày {day:00}/{month:00} trong các năm trước.",
                $"No photos or videos taken on {day:00}/{month:00} in past years were found.");
        }

        int monthCount = summary?.MonthTotalCount ?? 0;
        bool hasNearest = summary is { NearestMonth: not null, NearestDay: not null, NearestCount: > 0 };

        // Primary CTA (no duplicate actions!)
        if (!_memoriesWholeMonthMode && monthCount > 0)
        {
            BtnMemEmptyPrimary.Content = Strings.T(
                $"Xem kỷ niệm tháng {month} ({monthCount})",
                $"View {_selectedMemoryDate:MMM} memories ({monthCount})");
            BtnMemEmptyPrimary.Icon = new SymbolIcon(SymbolRegular.CalendarMonth20);
        }
        else if (hasNearest)
        {
            BtnMemEmptyPrimary.Content = Strings.T(
                $"Xem ngày gần nhất ({summary!.NearestDay:00}/{summary.NearestMonth:00})",
                $"Jump to {summary!.NearestDay:00}/{summary.NearestMonth:00}");
            BtnMemEmptyPrimary.Icon = new SymbolIcon(SymbolRegular.History20);
        }
        else
        {
            BtnMemEmptyPrimary.Content = Strings.T("Khám phá ngày khác", "Explore another date");
            BtnMemEmptyPrimary.Icon = new SymbolIcon(SymbolRegular.CalendarLtr20);
        }

        BtnMemEmptyImport.Content = Strings.T("Nhập ảnh mới", "Import photos");

        // Card 1: Current Month
        LblMemCardMonthTag.Text = Strings.T("Trong tháng này", "This month");
        TxtMemCardMonthTitle.Text = Strings.T($"Kỷ niệm tháng {month}", $"{_selectedMemoryDate:MMMM} memories");
        TxtMemCardMonthDesc.Text = monthCount > 0
            ? Strings.T(
                $"Có {monthCount:N0} ảnh & video từ những năm trước. Bấm để xem toàn bộ.",
                $"{monthCount:N0} photos & videos from past years. Click to view all.")
            : Strings.T(
                $"Tháng {month} chưa có ảnh từ năm trước. Bấm để mở lịch chọn tháng khác.",
                $"No past-year memories in {_selectedMemoryDate:MMMM}. Click to pick another month.");

        // Card 2: Nearest Date
        LblMemCardNearestTag.Text = Strings.T("Ngày gần nhất", "Nearest day");
        if (hasNearest)
        {
            string yearsStr = summary!.NearestYears.Count > 0
                ? string.Join(", ", summary.NearestYears.Take(3))
                : string.Empty;
            TxtMemCardNearestTitle.Text = $"{summary.NearestDay:00}/{summary.NearestMonth:00} ({summary.NearestCount:N0})";
            TxtMemCardNearestDesc.Text = string.IsNullOrEmpty(yearsStr)
                ? Strings.T("Bấm để nhảy nhanh tới ngày có kỷ niệm gần nhất.", "Click to jump to the nearest day with memories.")
                : Strings.T($"Có ảnh năm {yearsStr}. Bấm để xem ngay.", $"From {yearsStr}. Click to view now.");
        }
        else
        {
            TxtMemCardNearestTitle.Text = Strings.T("Khám phá ngày khác", "Browse other dates");
            TxtMemCardNearestDesc.Text = Strings.T(
                "Khi kho có ảnh từ các năm trước, ngày gần nhất sẽ hiện ở đây.",
                "Once your vault has past-year photos, the nearest date appears here.");
        }

        // Card 3: Reminder toggle
        LblMemCardReminderTag.Text = Strings.T("Nhắc nhở", "Reminder");
        TxtMemCardReminderTitle.Text = Strings.T("Hôm nay năm xưa", "On this day");
        TxtMemCardReminderDesc.Text = Strings.T(
            "Tự làm sáng nút Kỷ niệm ở thanh trên khi hôm nay có ảnh cũ.",
            "Highlights the top Memories button whenever today has past-year photos.");
    }

    private void OnMemoriesEmptyPrimaryClick(object sender, RoutedEventArgs e)
    {
        var summary = _cachedMemoriesSummary;
        if (!_memoriesWholeMonthMode && summary is { MonthTotalCount: > 0 })
        {
            SwitchMemoriesToMonth(_selectedMemoryDate.Month);
            return;
        }
        if (summary is { NearestMonth: not null, NearestDay: not null, NearestCount: > 0 })
        {
            JumpMemoriesToMonthDay(summary.NearestMonth.Value, summary.NearestDay.Value);
            return;
        }
        OpenMemoriesDatePicker();
    }

    private void OnMemoriesCardMonthClick(object sender, MouseButtonEventArgs e)
    {
        if (_cachedMemoriesSummary is { MonthTotalCount: > 0 })
            SwitchMemoriesToMonth(_selectedMemoryDate.Month);
        else
            OpenMemoriesDatePicker();
    }

    private void OnMemoriesCardNearestClick(object sender, MouseButtonEventArgs e)
    {
        if (_cachedMemoriesSummary is { NearestMonth: not null, NearestDay: not null, NearestCount: > 0 })
            JumpMemoriesToMonthDay(_cachedMemoriesSummary.NearestMonth.Value, _cachedMemoriesSummary.NearestDay.Value);
        else
            OpenMemoriesDatePicker();
    }

    private void OnMemoriesReminderToggled(object sender, RoutedEventArgs e)
    {
        if (_updatingMemoriesReminderToggle || !IsLoaded)
            return;

        _session.Config.EnableMemoriesReminder = ToggleMemoriesReminder.IsChecked == true;
        ApplyMemoriesButtonVisualState(_cachedTodayMemories);
        _ = Task.Run(() => { try { _session.SaveConfig(); } catch { } });
    }

    private void SwitchMemoriesToMonth(int month)
    {
        _memoriesWholeMonthMode = true;
        _selectedMemoryYear = null;
        _selectedMemoryDate = new DateTime(DateTime.Today.Year, Math.Clamp(month, 1, 12), 1);
        _memoriesPickerMonth = _selectedMemoryDate.Month;
        MemoriesDatePickerPopup.IsOpen = false;
        ClearSelection();
        UpdateMemoriesHeaderText();
        RefreshMemoriesSummaryAsync();
        LoadMediaGrid();
    }

    private void JumpMemoriesToMonthDay(int month, int day)
    {
        int year = DateTime.Today.Year;
        int maxDay = DateTime.DaysInMonth(year, month);
        _selectedMemoryDate = new DateTime(year, Math.Clamp(month, 1, 12), Math.Clamp(day, 1, maxDay));
        _memoriesWholeMonthMode = false;
        _selectedMemoryYear = null;
        _memoriesPickerMonth = _selectedMemoryDate.Month;
        MemoriesDatePickerPopup.IsOpen = false;
        ClearSelection();
        UpdateMemoriesHeaderText();
        RefreshMemoriesSummaryAsync();
        LoadMediaGrid();
    }

    private void OnMemoriesDatePickerClick(object sender, RoutedEventArgs e) => OpenMemoriesDatePicker();

    private void OpenMemoriesDatePicker()
    {
        _memoriesPickerMonth = _selectedMemoryDate.Month;
        _memoriesPickerPendingMonth = _selectedMemoryDate.Month;
        _memoriesPickerPendingDay = _selectedMemoryDate.Day;
        _memoriesPickerPendingWholeMonth = _memoriesWholeMonthMode;
        BtnMemoriesPickerToday.Content = Strings.T("Hôm nay", "Today");
        BtnMemoriesPickerWholeMonth.Content = Strings.T($"Cả tháng {_memoriesPickerMonth}", $"All {new DateTime(2024, _memoriesPickerMonth, 1):MMM}");
        BtnMemoriesPickerConfirm.Content = Strings.T("Xác nhận", "Confirm");
        MemoriesPickerLegend.Text = Strings.T("Có ảnh", "Has memories");
        UpdateMemoriesPickerWholeMonthVisual();
        MemoriesDatePickerPopup.IsOpen = true;
        LoadMemoriesPickerMonth(_memoriesPickerMonth);
    }

    private void UpdateMemoriesPickerWholeMonthVisual()
    {
        bool wholeSelected = _memoriesPickerPendingWholeMonth && _memoriesPickerPendingMonth == _memoriesPickerMonth;
        BtnMemoriesPickerWholeMonth.Appearance = wholeSelected
            ? Wpf.Ui.Controls.ControlAppearance.Info
            : Wpf.Ui.Controls.ControlAppearance.Secondary;
    }

    private void OnMemoriesPickerPrevMonthClick(object sender, RoutedEventArgs e)
    {
        _memoriesPickerMonth = _memoriesPickerMonth == 1 ? 12 : _memoriesPickerMonth - 1;
        UpdateMemoriesPickerWholeMonthVisual();
        LoadMemoriesPickerMonth(_memoriesPickerMonth);
    }

    private void OnMemoriesPickerNextMonthClick(object sender, RoutedEventArgs e)
    {
        _memoriesPickerMonth = _memoriesPickerMonth == 12 ? 1 : _memoriesPickerMonth + 1;
        UpdateMemoriesPickerWholeMonthVisual();
        LoadMemoriesPickerMonth(_memoriesPickerMonth);
    }

    private void OnMemoriesPickerTodayClick(object sender, RoutedEventArgs e)
    {
        _memoriesPickerPendingWholeMonth = false;
        _memoriesPickerPendingMonth = DateTime.Today.Month;
        _memoriesPickerPendingDay = DateTime.Today.Day;
        UpdateMemoriesPickerWholeMonthVisual();
        if (_memoriesPickerMonth != DateTime.Today.Month)
        {
            _memoriesPickerMonth = DateTime.Today.Month;
            LoadMemoriesPickerMonth(_memoriesPickerMonth);
        }
        else
        {
            RenderMemoriesPickerDaysGrid(_memoriesPickerMonth, _memoriesPickerDayCounts);
        }
    }

    private void OnMemoriesPickerWholeMonthClick(object sender, RoutedEventArgs e)
    {
        _memoriesPickerPendingWholeMonth = true;
        _memoriesPickerPendingMonth = _memoriesPickerMonth;
        UpdateMemoriesPickerWholeMonthVisual();
        RenderMemoriesPickerDaysGrid(_memoriesPickerMonth, _memoriesPickerDayCounts);
    }

    private void OnMemoriesPickerConfirmClick(object sender, RoutedEventArgs e)
    {
        if (_memoriesPickerPendingWholeMonth)
            SwitchMemoriesToMonth(_memoriesPickerPendingMonth);
        else
            JumpMemoriesToMonthDay(_memoriesPickerPendingMonth, _memoriesPickerPendingDay);
    }

    private void LoadMemoriesPickerMonth(int month)
    {
        _memoriesPickerDayCounts = null;
        MemoriesPickerMonthTitle.Text = Strings.T($"Tháng {month}", new DateTime(2024, month, 1).ToString("MMMM"));
        BtnMemoriesPickerWholeMonth.Content = Strings.T($"Cả tháng {month}", $"All {new DateTime(2024, month, 1):MMM}");
        UpdateMemoriesPickerWholeMonthVisual();
        RenderMemoriesPickerDaysGrid(month, null);

        _ = Task.Run(() => _session.Repository.GetMemoriesSummaryForDate(new DateTime(2024, month, 1)))
            .ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully) return;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (MemoriesDatePickerPopup.IsOpen && _memoriesPickerMonth == month)
                    {
                        _memoriesPickerDayCounts = t.Result.MonthDayCounts;
                        RenderMemoriesPickerDaysGrid(month, _memoriesPickerDayCounts);
                    }
                });
            }, TaskScheduler.Default);
    }

    private void RenderMemoriesPickerDaysGrid(int month, Dictionary<int, int>? dayCounts)
    {
        MemoriesPickerDaysGrid.Children.Clear();
        int displayYear = DateTime.Today.Year;
        int daysInMonth = DateTime.DaysInMonth(displayYear, month);
        int startOffset = (int)new DateTime(displayYear, month, 1).DayOfWeek; // Sunday = 0

        for (int i = 0; i < startOffset; i++)
            MemoriesPickerDaysGrid.Children.Add(new System.Windows.Controls.Border());

        var selectedBrush = CreateFrozenBrush(26, 115, 232);
        var todayBrush = CreateFrozenBrush(Color.FromArgb(30, 26, 115, 232));
        var hoverBrush = CreateFrozenBrush(Color.FromArgb(20, 128, 128, 128));

        for (int day = 1; day <= daysInMonth; day++)
        {
            int d = day;
            int count = dayCounts is not null && dayCounts.TryGetValue(d, out int c) ? c : 0;
            bool isSelected = !_memoriesPickerPendingWholeMonth && _memoriesPickerPendingMonth == month && _memoriesPickerPendingDay == d;
            bool isToday = DateTime.Today.Month == month && DateTime.Today.Day == d;

            Brush baseBg = isSelected
                ? selectedBrush
                : isToday
                    ? todayBrush
                    : Brushes.Transparent;

            var cell = new System.Windows.Controls.Border
            {
                Height = 44,
                Margin = new Thickness(3),
                CornerRadius = new CornerRadius(10),
                Cursor = Cursors.Hand,
                Background = baseBg,
                ToolTip = count > 0
                    ? Strings.T($"{d:00}/{month:00}: {count} kỷ niệm", $"{d:00}/{month:00}: {count} memories")
                    : $"{d:00}/{month:00}"
            };

            if (!isSelected)
            {
                cell.MouseEnter += (_, _) => cell.Background = hoverBrush;
                cell.MouseLeave += (_, _) => cell.Background = baseBg;
            }

            var sp = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            sp.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = d.ToString(),
                FontSize = 14.5,
                FontWeight = (isSelected || count > 0 || isToday) ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = isSelected ? Brushes.White : Foreground,
                Opacity = (isSelected || count > 0 || isToday) ? 1.0 : 0.74,
                HorizontalAlignment = HorizontalAlignment.Center
            });

            if (count > 0)
            {
                sp.Children.Add(new System.Windows.Shapes.Ellipse
                {
                    Width = 6,
                    Height = 6,
                    Margin = new Thickness(0, 2, 0, 0),
                    Fill = isSelected ? Brushes.White : CreateFrozenBrush(245, 158, 11),
                    HorizontalAlignment = HorizontalAlignment.Center
                });
            }

            cell.Child = sp;
            cell.MouseLeftButtonUp += (_, _) =>
            {
                _memoriesPickerPendingWholeMonth = false;
                _memoriesPickerPendingMonth = month;
                _memoriesPickerPendingDay = d;
                UpdateMemoriesPickerWholeMonthVisual();
                RenderMemoriesPickerDaysGrid(month, _memoriesPickerDayCounts);
            };
            MemoriesPickerDaysGrid.Children.Add(cell);
        }
    }

    private void BuildMemoriesYearChips(List<MediaItem> allMemories)
    {
        PetsFilterChipsPanel.Children.Clear();
        if (allMemories.Count == 0)
        {
            PetsFilterChipsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        PetsFilterChipsPanel.Visibility = Visibility.Visible;

        int currentYear = DateTime.Now.Year;
        var yearGroups = allMemories
            .GroupBy(m => (m.DateTakenUtc ?? m.ImportedAtUtc).ToLocalTime().Year)
            .OrderByDescending(g => g.Key)
            .ToList();

        AddMemoryYearChip(
            null,
            Strings.T($"Tất cả các năm ({allMemories.Count})", $"All years ({allMemories.Count})"));

        foreach (var group in yearGroups)
        {
            int year = group.Key;
            int yearsAgo = Math.Max(1, currentYear - year);
            int count = group.Count();
            string label = Strings.T(
                $"{yearsAgo} năm trước • {year} ({count})",
                yearsAgo == 1 ? $"1 year ago • {year} ({count})" : $"{yearsAgo} years ago • {year} ({count})");
            AddMemoryYearChip(year, label);
        }
    }

    private void AddMemoryYearChip(int? year, string label)
    {
        bool isActive = _selectedMemoryYear == year;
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
            _selectedMemoryYear = year;
            ClearSelection();
            BuildMemoriesYearChips(_cachedCurrentMemoriesAllYears);
            LoadMediaGrid();
        };
        PetsFilterChipsPanel.Children.Add(btn);
    }

    private void OnToggleExploreClick(object sender, RoutedEventArgs e)
    {
        bool expanding = ExploreDropdownPanel.Visibility != Visibility.Visible;
        ExploreDropdownPanel.Visibility = expanding ? Visibility.Visible : Visibility.Collapsed;
        ExploreChevronIcon.Symbol = expanding ? SymbolRegular.ChevronDown20 : SymbolRegular.ChevronRight20;

        // Lưu cờ đóng/mở mục KHÁM PHÁ ở luồng nền để không chặn thao tác UI
        _session.Config.IsExploreExpanded = expanding;
        _ = Task.Run(() => { try { _session.SaveConfig(); } catch { } });

        UpdateActiveNavHighlight();
    }

    private void SidebarVaultCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_currentSection == "storage")
            return;
        _currentSection = "storage";
        RefreshCurrentView();
    }

    private string _currentDensityMode = "medium";

    private void UpdateDensityButtonsVisualState()
    {
        bool isLight = string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase);
        var activeBg = CreateFrozenBrush(isLight ? Color.FromArgb(36, 26, 115, 232) : Color.FromArgb(56, 56, 189, 248));
        var activeFg = CreateFrozenBrush(isLight ? Color.FromRgb(26, 115, 232) : Color.FromRgb(125, 211, 252));
        var activeBorder = CreateFrozenBrush(isLight ? Color.FromArgb(90, 26, 115, 232) : Color.FromArgb(110, 56, 189, 248));

        void ApplyState(Wpf.Ui.Controls.Button btn, bool active)
        {
            btn.Appearance = ControlAppearance.Transparent;
            if (active)
            {
                btn.Background = activeBg;
                btn.Foreground = activeFg;
                btn.BorderBrush = activeBorder;
                btn.BorderThickness = new Thickness(1);
                btn.Opacity = 1.0;
            }
            else
            {
                btn.ClearValue(BackgroundProperty);
                btn.ClearValue(ForegroundProperty);
                btn.ClearValue(BorderBrushProperty);
                btn.BorderThickness = new Thickness(0);
                btn.Opacity = 0.65;
            }
        }

        ApplyState(BtnDensityLarge, _currentDensityMode == "large");
        ApplyState(BtnDensityMedium, _currentDensityMode == "medium");
        ApplyState(BtnDensityCompact, _currentDensityMode == "compact");
    }

    private void ApplySavedGridDensityFromConfig()
    {
        string saved = (_session.Config.GridDensityMode ?? "medium").Trim().ToLowerInvariant();
        _currentDensityMode = saved is "large" or "compact" ? saved : "medium";
        _targetRowHeight = _currentDensityMode switch
        {
            "large" => 250.0,
            "compact" => 150.0,
            _ => 204.0
        };
        UpdateDensityButtonsVisualState();
    }

    private void OnDensityClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string mode)
            return;

        _currentDensityMode = mode is "large" or "compact" ? mode : "medium";
        _targetRowHeight = _currentDensityMode switch
        {
            "large" => 250.0,
            "compact" => 150.0,
            _ => 204.0
        };

        _session.Config.GridDensityMode = _currentDensityMode;
        _ = Task.Run(() => { try { _session.SaveConfig(); } catch { } });

        UpdateDensityButtonsVisualState();
        RebuildTimelineLayout(CaptureGridAnchor());
    }

    private void OnToggleQuickFilterClick(object sender, RoutedEventArgs e)
    {
        bool opening = QuickFilterBar.Visibility != Visibility.Visible;
        QuickFilterBar.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        if (opening)
            RefreshFilterFacetsAsync();
    }

    private void RefreshFilterFacetsAsync()
    {
        bool onlyLocked = _currentSection is "locked" or "locked_albums";
        _ = Task.Run(() => _session.Repository.GetFilterFacets(onlyLocked)).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully) return;
            var (years, cameras, places) = t.Result;

            Dispatcher.BeginInvoke(() =>
            {
                _initializingFilterFacets = true;
                try
                {
                    FilterYearCombo.Items.Clear();
                    FilterYearCombo.Items.Add(new ComboBoxItem { Content = Strings.T("Mọi năm", "All years"), Tag = null });
                    int selYearIdx = 0;
                    foreach (int y in years)
                    {
                        var item = new ComboBoxItem { Content = y.ToString(), Tag = y };
                        FilterYearCombo.Items.Add(item);
                        if (_filterYear == y) selYearIdx = FilterYearCombo.Items.Count - 1;
                    }
                    FilterYearCombo.SelectedIndex = selYearIdx;

                    FilterCameraCombo.Items.Clear();
                    FilterCameraCombo.Items.Add(new ComboBoxItem { Content = Strings.T("Mọi thiết bị", "All cameras"), Tag = null });
                    int selCamIdx = 0;
                    foreach (string cam in cameras)
                    {
                        var item = new ComboBoxItem { Content = cam, Tag = cam };
                        FilterCameraCombo.Items.Add(item);
                        if (string.Equals(_filterCamera, cam, StringComparison.OrdinalIgnoreCase)) selCamIdx = FilterCameraCombo.Items.Count - 1;
                    }
                    FilterCameraCombo.SelectedIndex = selCamIdx;

                    FilterPlaceCombo.Items.Clear();
                    FilterPlaceCombo.Items.Add(new ComboBoxItem { Content = Strings.T("Mọi địa điểm", "All places"), Tag = null });
                    int selPlaceIdx = 0;
                    foreach (string pl in places)
                    {
                        var item = new ComboBoxItem { Content = pl, Tag = pl };
                        FilterPlaceCombo.Items.Add(item);
                        if (string.Equals(_filterPlace, pl, StringComparison.OrdinalIgnoreCase)) selPlaceIdx = FilterPlaceCombo.Items.Count - 1;
                    }
                    FilterPlaceCombo.SelectedIndex = selPlaceIdx;
                }
                finally
                {
                    _initializingFilterFacets = false;
                }
            }, DispatcherPriority.Background);
        }, TaskScheduler.Default);
    }

    private void OnQuickFilterSelect(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string filter)
        {
            _quickFilter = filter;
            UpdateFilterUiState();
            LoadMediaGrid();
        }
    }

    private void OnStructuredFilterChanged(object sender, RoutedEventArgs e)
    {
        if (_initializingFilterFacets)
            return;

        _filterYear = (FilterYearCombo.SelectedItem as ComboBoxItem)?.Tag as int?;
        _filterCamera = (FilterCameraCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        _filterPlace = (FilterPlaceCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        _filterFavOnly = ChkFilterFavOnly.IsChecked == true;

        UpdateFilterUiState();
        LoadMediaGrid();
    }

    private void OnResetFiltersClick(object sender, RoutedEventArgs e)
    {
        _quickFilter = "all";
        _filterYear = null;
        _filterCamera = null;
        _filterPlace = null;
        _filterFavOnly = false;

        _initializingFilterFacets = true;
        try
        {
            if (FilterYearCombo.Items.Count > 0) FilterYearCombo.SelectedIndex = 0;
            if (FilterCameraCombo.Items.Count > 0) FilterCameraCombo.SelectedIndex = 0;
            if (FilterPlaceCombo.Items.Count > 0) FilterPlaceCombo.SelectedIndex = 0;
            ChkFilterFavOnly.IsChecked = false;
        }
        finally
        {
            _initializingFilterFacets = false;
        }

        UpdateFilterUiState();
        LoadMediaGrid();
    }

    private void UpdateFilterUiState()
    {
        BtnFilterKindAll.Appearance = _quickFilter == "all" ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnFilterKindImage.Appearance = _quickFilter == "image" ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnFilterKindVideo.Appearance = _quickFilter == "video" ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnFilterKindLive.Appearance = _quickFilter == "live" ? ControlAppearance.Primary : ControlAppearance.Secondary;

        int activeCount = 0;
        if (_quickFilter != "all") activeCount++;
        if (_filterYear.HasValue) activeCount++;
        if (!string.IsNullOrWhiteSpace(_filterCamera)) activeCount++;
        if (!string.IsNullOrWhiteSpace(_filterPlace)) activeCount++;
        if (_filterFavOnly) activeCount++;

        BtnResetFilters.Visibility = activeCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        ActiveFilterBadge.Visibility = activeCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        ActiveFilterBadgeText.Text = activeCount.ToString();
    }

    private void OnNavClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string tag)
        {
            bool hasSubSelection = _selectedAlbumId.HasValue || _selectedLockedAlbumId.HasValue
                || _selectedPersonId.HasValue || !string.IsNullOrEmpty(_selectedPlaceKey)
                || _selectedMapMediaIds is { Count: > 0 }
                || _selectedPetKind != "all";

            if (string.Equals(_currentSection, tag, StringComparison.OrdinalIgnoreCase) && !hasSubSelection)
                return;

            ClearSelection();
            _currentSection = tag;
            _selectedAlbumId = null;
            _selectedLockedAlbumId = null;
            _selectedPersonId = null;
            _selectedPlaceKey = null;
            _selectedMapMediaIds = null;
            _selectedMapAreaLabel = null;
            _selectedPetKind = "all";
            _selectedMemoryYear = null;
            RefreshCurrentView();
        }
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        UpdateSidebarDriveCard(force: true);
        RefreshCurrentView(forceReload: true);
    }

    private string _lastAppliedSearchQuery = string.Empty;
    private bool _emptyStateIsFilterMismatch;

    private bool HasActiveSearchOrFilters()
    {
        return !string.IsNullOrWhiteSpace(SearchBox.Text)
            || _quickFilter != "all"
            || _filterYear.HasValue
            || !string.IsNullOrWhiteSpace(_filterCamera)
            || !string.IsNullOrWhiteSpace(_filterPlace)
            || _filterFavOnly;
    }

    private void SearchBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _lastAppliedSearchQuery = SearchBox.Text?.Trim() ?? string.Empty;
            RefreshCurrentView();
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        string current = SearchBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(current) && !string.IsNullOrEmpty(_lastAppliedSearchQuery))
        {
            _lastAppliedSearchQuery = string.Empty;
            RefreshCurrentView();
        }
    }

    private int _pendingNewMediaCount;

    private void ShowSectionLoading(string message)
    {
        SectionLoadingText.Text = message;
        SectionLoadingOverlay.Visibility = Visibility.Visible;
        SectionCountLabel.Text = Strings.T("Đang tải...", "Loading...");
    }

    private void HideSectionLoading()
    {
        SectionLoadingOverlay.Visibility = Visibility.Collapsed;
    }

    // v1.0.0: Bộ nhớ đệm dữ liệu theo từng Tab (tự vô hiệu hóa ngay khi ConnectionFactory.WriteVersion thay đổi!)
    private sealed class TimelineViewCacheEntry
    {
        public long WriteVersion { get; init; }
        public string Language { get; init; } = string.Empty;
        public List<MediaItem> Items { get; set; } = new();
        public TimelineBuildResult Timeline { get; set; } = new();
        public double LayoutWidth { get; set; }
        public double RowHeight { get; set; }
        public int LoadedWindowStartOffset { get; set; }
        public bool HasMoreMediaItems { get; set; }
        public Func<int, int, List<MediaItem>>? PagedFetcher { get; set; }
        public List<LocalVault.Core.Data.VaultRepository.YearBucketInfo> ScrubberYearBuckets { get; set; } = new();
        public int ScrubberTotalCount { get; set; }
        public int ScrubberTotalPhotos { get; set; }
        public int ScrubberTotalLivePhotos { get; set; }
        public int ScrubberTotalVideos { get; set; }
        public double SavedScrollOffset { get; set; }
        public GridAnchor? SavedAnchor { get; set; }
        public long LastUsedTick { get; set; }
    }

    private readonly Dictionary<string, TimelineViewCacheEntry> _timelineViewCache = new(StringComparer.Ordinal);
    private string? _activeTimelineCacheKey;
    private long _albumsCacheWriteVersion = -1;
    private bool _albumsCacheIsLocked;
    private string _albumsCacheSortMode = string.Empty;
    private string _albumsCacheLanguage = string.Empty;
    private int _albumsGridGeneration;
    private long _peopleCacheWriteVersion = -1;
    private bool _peopleCacheIncludeHidden;
    private bool _peopleCacheIncludeSingletons;
    private string _peopleCacheLanguage = string.Empty;
    private bool _peopleCardsBuildComplete;
    private int _peopleGridGeneration;
    private long _placesCacheWriteVersion = -1;
    private string _placesCacheLanguage = string.Empty;
    private bool _placesCardsBuildComplete;
    private int _placesGridGeneration;

    private string BuildCurrentTimelineCacheKey()
    {
        string q = string.IsNullOrWhiteSpace(SearchBox.Text) ? string.Empty : SearchBox.Text.Trim();
        string mapKey = string.Empty;
        if (_selectedMapMediaIds is { Count: > 0 })
        {
            // LV-023: Hash actual selected IDs (order-independent) so distinct clusters with the same count never collide.
            ulong xorHash = 0;
            ulong sumHash = 0;
            long minId = long.MaxValue;
            long maxId = long.MinValue;
            foreach (long id in _selectedMapMediaIds)
            {
                ulong mix = (ulong)id * 0x9E3779B97F4A7C15UL;
                mix ^= mix >> 30;
                xorHash ^= mix;
                sumHash += mix;
                if (id < minId) minId = id;
                if (id > maxId) maxId = id;
            }
            mapKey = $"map:{_selectedMapMediaIds.Count}:{minId}:{maxId}:{xorHash:x16}:{sumHash:x16}";
        }
        string memKey = _currentSection == "memories"
            ? $"mem:{_selectedMemoryDate:yyyyMMdd}:{_memoriesWholeMonthMode}:{_selectedMemoryYear}"
            : string.Empty;
        return $"{_currentSection}|q:{q}|alb:{_selectedAlbumId}|lalb:{_selectedLockedAlbumId}|per:{_selectedPersonId}|pl:{_selectedPlaceKey}|{mapKey}|pet:{_selectedPetKind}|doc:{_selectedDocFilter}|{memKey}|qf:{_quickFilter}|y:{_filterYear}|cam:{_filterCamera}|fp:{_filterPlace}|fav:{_filterFavOnly}";
    }

    private void SaveCurrentTimelineViewToCache()
    {
        if (string.IsNullOrEmpty(_activeTimelineCacheKey) || _currentTimeline.Rows.Count == 0)
            return;

        var sv = FindDescendantScrollViewer(TimelineListBox);
        double scrollOffset = sv?.VerticalOffset ?? 0;
        var savedAnchor = CaptureGridAnchor();

        _timelineViewCache[_activeTimelineCacheKey] = new TimelineViewCacheEntry
        {
            WriteVersion = _session.ConnectionFactory.WriteVersion,
            Language = Strings.CurrentLanguage,
            Items = _currentMediaItems,
            Timeline = _currentTimeline,
            LayoutWidth = _lastLayoutWidth,
            RowHeight = _targetRowHeight,
            LoadedWindowStartOffset = _loadedWindowStartOffset,
            HasMoreMediaItems = _hasMoreMediaItems,
            PagedFetcher = _activePagedFetcher,
            ScrubberYearBuckets = _scrubberYearBuckets,
            ScrubberTotalCount = _scrubberTotalCount,
            ScrubberTotalPhotos = _scrubberTotalPhotos,
            ScrubberTotalLivePhotos = _scrubberTotalLivePhotos,
            ScrubberTotalVideos = _scrubberTotalVideos,
            SavedScrollOffset = scrollOffset,
            SavedAnchor = savedAnchor,
            LastUsedTick = Environment.TickCount64
        };

        if (_timelineViewCache.Count > 8)
        {
            string? oldestKey = _timelineViewCache
                .OrderBy(kv => kv.Value.LastUsedTick)
                .Select(kv => kv.Key)
                .FirstOrDefault();
            if (oldestKey is not null)
                _timelineViewCache.Remove(oldestKey);
        }
    }

    private void RefreshCurrentView(bool forceReload = false)
    {
        if (!forceReload && MediaGridPanel.Visibility == Visibility.Visible)
            SaveCurrentTimelineViewToCache();
        if (forceReload)
            _timelineViewCache.Clear();

        int navVer = Interlocked.Increment(ref _navVersion);
        _pendingNewMediaCount = 0;
        _scrubberJumpDebounceTimer?.Stop();
        _pendingScrubberRatio = -1;
        ScrubberFloatingPill.Visibility = Visibility.Collapsed;
        ScrubberActiveBlueIndicator.Visibility = Visibility.Collapsed;
        UpdateRefreshNewBadge();
        HideSectionLoading();

        // Cập nhật highlight menu & chuyển panel NGAY LẬP TỨC trên UI thread (<1ms) trước khi tải dữ liệu ở luồng nền!
        UpdateActiveNavHighlight();

        MediaGridPanel.Visibility = Visibility.Collapsed;
        AlbumsGridPanel.Visibility = Visibility.Collapsed;
        PeopleOverviewPanel.Visibility = Visibility.Collapsed;
        PlacesOverviewPanel.Visibility = Visibility.Collapsed;
        PlacesMapPanel.Visibility = Visibility.Collapsed;
        PlacesViewModeBar.Visibility = Visibility.Collapsed;
        DuplicatesPanel.Visibility = Visibility.Collapsed;
        StoragePanel.Visibility = Visibility.Collapsed;
        SettingsPanel.Visibility = Visibility.Collapsed;
        QueuePanel.Visibility = Visibility.Collapsed;
        LanSharesPanel.Visibility = Visibility.Collapsed;
        StopLanSharesRefreshTimer();

        // v1.0.0: Không gọi lại SQLite cho badge phụ ở mỗi lần chuyển tab (chỉ cập nhật visual từ cache)
        ApplyMemoriesButtonVisualState(_cachedTodayMemoriesCount, _cachedTodayMemoriesYears);

        bool isAlbumDetail = (_currentSection == "albums" && _selectedAlbumId.HasValue)
            || (_currentSection == "locked_albums" && _selectedLockedAlbumId.HasValue);
        bool isPersonDetail = _currentSection == "people" && _selectedPersonId.HasValue;
        bool isPlaceDetail = _currentSection == "places" && (!string.IsNullOrEmpty(_selectedPlaceKey) || _selectedMapMediaIds is { Count: > 0 });

        bool isTimelineView = _currentSection is "library" or "favorites" or "recent" or "memories"
            or "photos_only" or "videos" or "livephotos"
            or "documents" or "screenshots" or "pets" or "archive"
            or "locked" or "trash"
            || isAlbumDetail
            || isPersonDetail
            || isPlaceDetail;

        LockedTabs.Visibility = _currentSection is "locked" or "locked_albums" ? Visibility.Visible : Visibility.Collapsed;
        if (LockedTabs.Visibility == Visibility.Visible)
            UpdateSegmentedButtonsVisual();
        TimelineControlsBar.Visibility = isTimelineView ? Visibility.Visible : Visibility.Collapsed;
        SectionCountBadge.Visibility = _currentSection is "storage" or "settings" ? Visibility.Collapsed : Visibility.Visible;
        StoragePathBadge.Visibility = _currentSection == "storage" ? Visibility.Visible : Visibility.Collapsed;
        if (!isTimelineView)
            SectionBreakdownPanel.Visibility = Visibility.Collapsed;
        LockedNoticeBanner.Visibility = Visibility.Collapsed;
        TrashNoticeBanner.Visibility = Visibility.Collapsed;
        AiHeaderControls.Visibility = Visibility.Collapsed;
        AiPeoplePetsBanner.Visibility = Visibility.Collapsed;
        PetsFilterChipsPanel.Visibility = Visibility.Collapsed;
        ChkShowSingleFacePeople.Visibility = Visibility.Collapsed;
        ChkShowHiddenPeople.Visibility = Visibility.Collapsed;
        BtnPeopleRecluster.Visibility = Visibility.Collapsed;
        PersonDetailActionsBar.Visibility = Visibility.Collapsed;
        PersonSuggestionsBanner.Visibility = Visibility.Collapsed;
        PersonSuggestionsWrap.Children.Clear();
        BtnBackToAlbums.Visibility = (isAlbumDetail || isPersonDetail || isPlaceDetail) ? Visibility.Visible : Visibility.Collapsed;
        BtnBackToAlbums.ToolTip = isPersonDetail
            ? Strings.T("Quay lại danh sách Người", "Back to People")
            : isPlaceDetail
                ? Strings.T("Quay lại danh sách Địa điểm", "Back to Places")
                : _currentSection == "locked_albums"
                    ? Strings.T("Quay lại danh sách album khóa", "Back to Locked Albums")
                    : Strings.T("Quay lại danh sách Album", "Back to Albums");
        BtnAlbumSort.Visibility = Visibility.Collapsed;
        BtnAddFromLibrary.Visibility = Visibility.Collapsed;
        BtnShareAlbumLan.Visibility = Visibility.Collapsed;
        MemoriesDatePickerHost.Visibility = _currentSection == "memories" ? Visibility.Visible : Visibility.Collapsed;
        BtnMemoriesBackToday.Visibility = (_currentSection == "memories" && (_memoriesWholeMonthMode || _selectedMemoryDate.Date != DateTime.Today))
            ? Visibility.Visible
            : Visibility.Collapsed;
        MemoriesEmptyStatePanel.Visibility = Visibility.Collapsed;
        if (!isTimelineView)
            QuickFilterBar.Visibility = Visibility.Collapsed;

        switch (_currentSection)
        {
            case "shares":
                SectionTitle.Text = Strings.T("Chia sẻ LAN", "LAN Shares");
                LanSharesPanel.Visibility = Visibility.Visible;
                RefreshLanSharesPanel();
                StartLanSharesRefreshTimer();
                break;

            case "queue":
                SectionTitle.Text = Strings.T("Hàng đợi nhập và sao lưu", "Import and backup queue");
                QueuePanel.Visibility = Visibility.Visible;
                PopulateQueueTargetCombo();
                UpdateQueueSubTabsVisual();
                ApplyQueueSnapshot(_session.ImportQueue.GetSnapshot());
                LoadQueueHistoryAsync();
                break;

            case "duplicates":
                SectionTitle.Text = Strings.T("Trùng lặp chờ xác nhận", "Pending Duplicates");
                DuplicatesPanel.Visibility = Visibility.Visible;
                LoadDuplicates(navVer);
                break;

            case "storage":
                SectionTitle.Text = Strings.T("Quản lý dung lượng", "Storage Management");
                StoragePanel.Visibility = Visibility.Visible;
                LoadStorageStats(navVer);
                break;

            case "settings":
                SectionTitle.Text = Strings.T("Cài đặt ứng dụng", "Settings");
                SettingsPanel.Visibility = Visibility.Visible;
                SectionCountLabel.Text = string.Empty;
                RefreshSemanticSettingsCardAsync();
                break;

            case "albums":
            case "locked_albums":
            {
                bool isLockedAlbumsView = _currentSection == "locked_albums";
                long? currentActiveAlbumId = isLockedAlbumsView ? _selectedLockedAlbumId : _selectedAlbumId;
                string sortMode = _albumSortMode;
                long curWriteVer = _session.ConnectionFactory.WriteVersion;

                if (!forceReload
                    && !currentActiveAlbumId.HasValue
                    && _albumsCacheWriteVersion == curWriteVer
                    && _albumsCacheIsLocked == isLockedAlbumsView
                    && _albumsCacheSortMode == sortMode
                    && _albumsCacheLanguage == Strings.CurrentLanguage
                    && _albums.Count > 0
                    && AlbumsCardsWrap.Children.Count > 0)
                {
                    SectionTitle.Text = isLockedAlbumsView
                        ? "Locked"
                        : Strings.T("Album", "Albums");
                    SectionCountLabel.Text = isLockedAlbumsView
                        ? Strings.T($"{_albums.Count} album khóa", $"{_albums.Count} locked albums")
                        : Strings.T($"{_albums.Count} album", $"{_albums.Count} albums");
                    SectionBreakdownPanel.Visibility = Visibility.Collapsed;
                    BtnAlbumSort.Visibility = Visibility.Visible;
                    AlbumsGridPanel.Visibility = Visibility.Visible;
                    ResumePendingAlbumCovers(navVer);
                    break;
                }

                if (!currentActiveAlbumId.HasValue)
                {
                    SectionTitle.Text = isLockedAlbumsView
                        ? "Locked"
                        : Strings.T("Album", "Albums");
                    SectionBreakdownPanel.Visibility = Visibility.Collapsed;
                    ShowSectionLoading(GetLoadingMessageForSection(_currentSection));
                }

                _ = Task.Run(() =>
                {
                    var fetched = _session.Repository.GetAlbums(isLocked: isLockedAlbumsView);
                    IEnumerable<Album> sorted = sortMode switch
                    {
                        "name_asc" => fetched.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase),
                        "count_desc" => fetched.OrderByDescending(a => a.MediaCount).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase),
                        _ => fetched.OrderByDescending(a => a.CreatedAtUtc).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                    };
                    return sorted.ToList();
                }).ContinueWith(t =>
                {
                    if (!t.IsCompletedSuccessfully || navVer != _navVersion)
                    {
                        Dispatcher.BeginInvoke(() => { if (navVer == _navVersion) HideSectionLoading(); });
                        return;
                    }

                    Dispatcher.BeginInvoke(() =>
                    {
                        if (navVer != _navVersion)
                            return;

                        HideSectionLoading();

                        _albums.Clear();
                        foreach (var alb in t.Result)
                            _albums.Add(alb);

                        _albumsCacheWriteVersion = curWriteVer;
                        _albumsCacheIsLocked = isLockedAlbumsView;
                        _albumsCacheSortMode = sortMode;
                        _albumsCacheLanguage = Strings.CurrentLanguage;

                        if (currentActiveAlbumId.HasValue)
                        {
                            var selectedAlb = _albums.FirstOrDefault(a => a.Id == currentActiveAlbumId.Value);
                            if (selectedAlb is null)
                            {
                                if (isLockedAlbumsView) _selectedLockedAlbumId = null;
                                else _selectedAlbumId = null;
                                RefreshCurrentView();
                                return;
                            }
                            SectionTitle.Text = selectedAlb.Name;
                            BtnAddFromLibrary.Content = isLockedAlbumsView
                                ? Strings.T("Thêm từ Folder", "Add from Folder")
                                : Strings.T("Thêm từ thư viện", "Add from Library");
                            BtnAddFromLibrary.ToolTip = isLockedAlbumsView
                                ? Strings.T("Chọn ảnh/video từ Locked → Folder", "Choose media from Locked → Folder")
                                : Strings.T("Chọn ảnh/video đang có trong Thư viện để thêm vào album", "Pick existing library media to add to this album");
                            BtnAddFromLibrary.Visibility = Visibility.Visible;
                            UpdateLanShareButtonState();
                            MediaGridPanel.Visibility = Visibility.Visible;
                            LoadMediaGrid();
                        }
                        else
                        {
                            SectionCountLabel.Text = isLockedAlbumsView
                                ? Strings.T($"{_albums.Count} album khóa", $"{_albums.Count} locked albums")
                                : Strings.T($"{_albums.Count} album", $"{_albums.Count} albums");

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
                                BuildAlbumCardsGrid(navVer);
                            }
                        }
                    });
                }, TaskScheduler.Default);
                break;
            }

            case "people":
            {
                bool includeHidden = _showHiddenPeople;
                bool includeSingletons = _showSingleFacePeople;
                long? selectedPersonId = _selectedPersonId;
                long curWriteVer = _session.ConnectionFactory.WriteVersion;

                if (!forceReload
                    && !selectedPersonId.HasValue
                    && _peopleCacheWriteVersion == curWriteVer
                    && _peopleCacheIncludeHidden == includeHidden
                    && _peopleCacheIncludeSingletons == includeSingletons
                    && _peopleCacheLanguage == Strings.CurrentLanguage
                    && _peopleGroups.Count > 0)
                {
                    SectionTitle.Text = Strings.T("Người", "People");
                    SectionCountLabel.Text = Strings.T($"{_peopleGroups.Count} người", $"{_peopleGroups.Count} people");
                    SectionBreakdownPanel.Visibility = Visibility.Collapsed;
                    AiHeaderControls.Visibility = Visibility.Visible;
                    ChkShowSingleFacePeople.Content = Strings.T("Hiện nhóm 1 ảnh", "Show single-photo");
                    ChkShowHiddenPeople.Content = Strings.T("Hiện người ẩn", "Show hidden");
                    BtnPeopleRecluster.Content = Strings.T("Gom nhóm lại", "Re-cluster");
                    ChkShowSingleFacePeople.Visibility = Visibility.Visible;
                    ChkShowHiddenPeople.Visibility = Visibility.Visible;
                    BtnPeopleRecluster.Visibility = _session.AiScanner.IsRunning ? Visibility.Collapsed : Visibility.Visible;
                    UpdateAiBannerState();
                    PeopleOverviewPanel.Visibility = Visibility.Visible;
                    if (!_peopleCardsBuildComplete || PeopleCardsWrap.Children.Count != _peopleGroups.Count)
                    {
                        BuildPeopleCardsGrid(navVer);
                    }
                    else
                    {
                        LoadVisiblePeopleAvatars(navVer);
                        Dispatcher.BeginInvoke(() => LoadVisiblePeopleAvatars(navVer), DispatcherPriority.Loaded);
                    }
                    break;
                }

                if (!selectedPersonId.HasValue)
                {
                    SectionTitle.Text = Strings.T("Người", "People");
                    SectionBreakdownPanel.Visibility = Visibility.Collapsed;
                    AiHeaderControls.Visibility = Visibility.Visible;
                    ChkShowSingleFacePeople.Content = Strings.T("Hiện nhóm 1 ảnh", "Show single-photo");
                    ChkShowHiddenPeople.Content = Strings.T("Hiện người ẩn", "Show hidden");
                    BtnPeopleRecluster.Content = Strings.T("Gom nhóm lại", "Re-cluster");
                    ChkShowSingleFacePeople.Visibility = Visibility.Visible;
                    ChkShowHiddenPeople.Visibility = Visibility.Visible;
                    BtnPeopleRecluster.Visibility = _session.AiScanner.IsRunning ? Visibility.Collapsed : Visibility.Visible;
                    UpdateAiBannerState();
                    ShowSectionLoading(GetLoadingMessageForSection("people"));
                }

                _ = Task.Run(() =>
                {
                    var groups = _session.Repository.GetPeopleGroups(includeHidden: includeHidden, includeSingletons: includeSingletons);
                    PersonGroup? selected = null;
                    if (selectedPersonId.HasValue)
                    {
                        selected = groups.FirstOrDefault(p => p.Id == selectedPersonId.Value)
                            ?? _session.Repository.GetPeopleGroups(includeHidden: true, includeSingletons: true).FirstOrDefault(p => p.Id == selectedPersonId.Value);
                    }
                    return (Groups: groups, Selected: selected);
                }).ContinueWith(t =>
                {
                    if (!t.IsCompletedSuccessfully || navVer != _navVersion)
                    {
                        Dispatcher.BeginInvoke(() => { if (navVer == _navVersion) HideSectionLoading(); });
                        return;
                    }

                    Dispatcher.BeginInvoke(() =>
                    {
                        if (navVer != _navVersion)
                            return;

                        HideSectionLoading();

                        _peopleGroups = t.Result.Groups;
                        _peopleCacheWriteVersion = curWriteVer;
                        _peopleCacheIncludeHidden = includeHidden;
                        _peopleCacheIncludeSingletons = includeSingletons;
                        _peopleCacheLanguage = Strings.CurrentLanguage;
                        if (selectedPersonId.HasValue)
                        {
                            var selectedPerson = t.Result.Selected;
                            if (selectedPerson is null)
                            {
                                _selectedPersonId = null;
                                RefreshCurrentView();
                                return;
                            }

                            SectionTitle.Text = selectedPerson.DisplayName;
                            PersonDetailActionsBar.Visibility = Visibility.Visible;
                            BtnPersonChangeCover.Content = Strings.T("Đổi ảnh bìa", "Change cover");
                            BtnPersonMoveBottom.Content = selectedPerson.IsDemoted
                                ? Strings.T("Đưa lại vị trí cũ", "Restore order")
                                : Strings.T("Đưa xuống cuối", "Move to bottom");
                            BtnPersonMoveBottom.Icon = new SymbolIcon(selectedPerson.IsDemoted ? SymbolRegular.ArrowUp20 : SymbolRegular.ArrowDown20);
                            BtnPersonHide.Content = selectedPerson.IsHidden ? Strings.T("Hiện lại", "Unhide") : Strings.T("Ẩn", "Hide");
                            BtnPersonHide.Icon = new SymbolIcon(selectedPerson.IsHidden ? SymbolRegular.Eye20 : SymbolRegular.EyeOff20);
                            BtnPersonDismiss.Content = Strings.T("Loại bỏ", "Remove");
                            MediaGridPanel.Visibility = Visibility.Visible;
                            LoadMediaGrid();
                            LoadPersonMergeSuggestionsAsync(selectedPerson, navVer);
                        }
                        else
                        {
                            int singleCount = includeSingletons ? _peopleGroups.Count(p => p.MediaCount == 1) : 0;
                            int hiddenCount = includeHidden ? _peopleGroups.Count(p => p.IsHidden) : 0;

                            if (includeSingletons && singleCount > 0)
                            {
                                SectionCountLabel.Text = Strings.T(
                                    $"{_peopleGroups.Count:N0} người ({singleCount:N0} nhóm 1 ảnh)",
                                    $"{_peopleGroups.Count:N0} people ({singleCount:N0} single-photo)");
                            }
                            else
                            {
                                SectionCountLabel.Text = Strings.T($"{_peopleGroups.Count:N0} người", $"{_peopleGroups.Count:N0} people");
                            }

                            if (includeHidden)
                            {
                                StatusText.Text = hiddenCount > 0
                                    ? Strings.T($"Đang hiện {hiddenCount:N0} người ẩn ở đầu danh sách.", $"Showing {hiddenCount:N0} hidden person(s) at the top.")
                                    : Strings.T("Hiện chưa có người nào đang bị ẩn.", "No hidden people right now.");
                            }
                            else if (includeSingletons)
                            {
                                StatusText.Text = singleCount > 0
                                    ? Strings.T($"Đang hiện {_peopleGroups.Count:N0} người (gồm {singleCount:N0} nhóm 1 ảnh ở cuối danh sách).", $"Showing {_peopleGroups.Count:N0} people (including {singleCount:N0} single-photo groups at the bottom).")
                                    : Strings.T("Không có nhóm 1 ảnh nào thêm.", "No additional single-photo groups.");
                            }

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
                                BuildPeopleCardsGrid(navVer);
                            }
                        }
                    });
                }, TaskScheduler.Default);
                break;
            }

            case "memories":
                UpdateMemoriesHeaderText();
                MediaGridPanel.Visibility = Visibility.Visible;
                RefreshMemoriesSummaryAsync();
                BuildMemoriesYearChips(_selectedMemoryDate.Date == DateTime.Today && !_memoriesWholeMonthMode ? _cachedTodayMemories : new List<MediaItem>());
                LoadMediaGrid();
                break;

            case "pets":
                SectionTitle.Text = Strings.T("Thú cưng", "Pets");
                AiHeaderControls.Visibility = Visibility.Visible;
                UpdateAiBannerState();
                BuildPetFilterChips();
                MediaGridPanel.Visibility = Visibility.Visible;
                LoadMediaGrid(forceReload);
                break;

            case "documents":
                SectionTitle.Text = Strings.T("Tài liệu", "Documents");
                AiHeaderControls.Visibility = Visibility.Visible;
                UpdateDocOcrBannerState();
                BuildDocumentFilterChips();
                MediaGridPanel.Visibility = Visibility.Visible;
                LoadMediaGrid(forceReload);
                break;

            case "places":
            {
                string? selectedPlaceKey = _selectedPlaceKey;
                var selectedMapIds = _selectedMapMediaIds;
                long curWriteVer = _session.ConnectionFactory.WriteVersion;
                if (selectedMapIds is { Count: > 0 })
                {
                    SectionTitle.Text = _selectedMapAreaLabel ?? Strings.T("Khu vực trên bản đồ", "Map area");
                    MediaGridPanel.Visibility = Visibility.Visible;
                    LoadMediaGrid(forceReload);
                    break;
                }

                // Mở chi tiết 1 địa điểm NGAY LẬP TỨC từ _placeGroups đã có (không chạy lại Geocoder / GetPlaceGroups!)
                if (!string.IsNullOrEmpty(selectedPlaceKey))
                {
                    var cachedPlace = _placeGroups.FirstOrDefault(p => p.PlaceKey == selectedPlaceKey);
                    if (cachedPlace is not null)
                    {
                        SectionTitle.Text = string.IsNullOrWhiteSpace(cachedPlace.Country)
                            ? cachedPlace.DisplayName
                            : $"{cachedPlace.DisplayName}, {cachedPlace.Country}";
                        MediaGridPanel.Visibility = Visibility.Visible;
                        LoadMediaGrid(forceReload);
                        break;
                    }
                    ShowSectionLoading(GetLoadingMessageForSection("places"));
                }

                if (!forceReload
                    && string.IsNullOrEmpty(selectedPlaceKey)
                    && _placesCacheWriteVersion == curWriteVer
                    && _placesCacheLanguage == Strings.CurrentLanguage
                    && _placeGroups.Count > 0)
                {
                    SectionTitle.Text = Strings.T("Địa điểm", "Places");
                    SectionBreakdownPanel.Visibility = Visibility.Collapsed;
                    PlacesViewModeBar.Visibility = Visibility.Visible;
                    UpdatePlacesViewModeToggleUi();
                    if (string.Equals(_placesViewMode, "map", StringComparison.OrdinalIgnoreCase))
                    {
                        ShowPlacesMapAsync(navVer, forceReload: false);
                        break;
                    }
                    else
                    {
                        SectionCountLabel.Text = FormatPlacesCountLabel(_placeGroups);
                        PlacesOverviewPanel.Visibility = Visibility.Visible;
                        if (!_placesCardsBuildComplete || PlacesCardsWrap.Children.Count != _placeGroups.Count)
                        {
                            BuildPlacesCardsGrid(navVer);
                        }
                        else
                        {
                            LoadVisiblePlaceCovers(navVer);
                            Dispatcher.BeginInvoke(() => LoadVisiblePlaceCovers(navVer), DispatcherPriority.Loaded);
                        }
                        break;
                    }
                }

                if (string.IsNullOrEmpty(selectedPlaceKey))
                {
                    SectionTitle.Text = Strings.T("Địa điểm", "Places");
                    SectionBreakdownPanel.Visibility = Visibility.Collapsed;
                    ShowSectionLoading(GetLoadingMessageForSection("places"));
                }

                _ = Task.Run(() =>
                {
                    _session.Geocoder.EnsureUpToDate(_session.Repository, Path.Combine(_session.Paths.DataDirectory, ".geo_places_v2"));
                    return _session.Repository.GetPlaceGroups();
                }).ContinueWith(t =>
                {
                    if (!t.IsCompletedSuccessfully || navVer != _navVersion)
                    {
                        Dispatcher.BeginInvoke(() => { if (navVer == _navVersion) HideSectionLoading(); });
                        return;
                    }

                    Dispatcher.BeginInvoke(() =>
                    {
                        if (navVer != _navVersion)
                            return;

                        HideSectionLoading();

                        _placeGroups = t.Result;
                        _placesCacheWriteVersion = curWriteVer;
                        _placesCacheLanguage = Strings.CurrentLanguage;
                        if (!string.IsNullOrEmpty(selectedPlaceKey))
                        {
                            var selectedPlace = _placeGroups.FirstOrDefault(p => p.PlaceKey == selectedPlaceKey);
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
                            SectionCountLabel.Text = FormatPlacesCountLabel(_placeGroups);
                            if (_placeGroups.Count == 0 && _pendingMapFocus is null)
                            {
                                MediaGridPanel.Visibility = Visibility.Visible;
                                _currentMediaItems = new List<MediaItem>();
                                ConfigureEmptyStatePanel();
                                EmptyStatePanel.Visibility = Visibility.Visible;
                                RebuildTimelineLayout();
                            }
                            else
                            {
                                PlacesViewModeBar.Visibility = Visibility.Visible;
                                UpdatePlacesViewModeToggleUi();
        UpdateDensityButtonsVisualState();
                                if (string.Equals(_placesViewMode, "map", StringComparison.OrdinalIgnoreCase))
                                {
                                    ShowPlacesMapAsync(navVer);
                                }
                                else
                                {
                                    PlacesOverviewPanel.Visibility = Visibility.Visible;
                                    BuildPlacesCardsGrid(navVer);
                                }
                            }
                        }
                    });
                }, TaskScheduler.Default);
                break;
            }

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
                    "locked" => "Locked",
                    "trash" => Strings.T("Thùng rác", "Trash"),
                    _ => Strings.T("Thư viện", "Library")
                };
                if (_currentSection == "locked")
                {
                    BtnAddFromLibrary.Content = Strings.T("Thêm từ thư viện", "Add from Library");
                    BtnAddFromLibrary.ToolTip = Strings.T("Chọn ảnh/video đang có trong Thư viện để chuyển vào Locked Folder", "Pick existing library media to move into Locked Folder");
                    BtnAddFromLibrary.Visibility = Visibility.Visible;
                }
                MediaGridPanel.Visibility = Visibility.Visible;
                LoadMediaGrid(forceReload);
                TrashNoticeBanner.Visibility = (_currentSection == "trash" && _currentMediaItems.Count > 0)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                break;
        }
    }

    private void LoadAlbums(bool isLocked = false)
    {
        var fetched = _session.Repository.GetAlbums(isLocked: isLocked);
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

    private bool TryNavigateBack()
    {
        if (_isDraggingPersonCard)
        {
            EndPersonDragOverlay(commitDrop: false);
            return true;
        }

        if (ViewerOverlay.Visibility == Visibility.Visible)
        {
            CloseViewer();
            return true;
        }

        if (BtnBackToAlbums.Visibility == Visibility.Visible)
        {
            OnBackToAlbumsClick(this, new RoutedEventArgs());
            return true;
        }

        if (_selectedMediaIds.Count > 0)
        {
            ClearSelection();
            return true;
        }

        return false;
    }

    private void OnBackToAlbumsClick(object sender, RoutedEventArgs e)
    {
        ClearSelection();
        if (_currentSection == "people")
            _selectedPersonId = null;
        else if (_currentSection == "places")
        {
            _selectedPlaceKey = null;
            _selectedMapMediaIds = null;
            _selectedMapAreaLabel = null;
        }
        else if (_currentSection == "locked_albums")
            _selectedLockedAlbumId = null;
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

    private sealed class AlbumCardVisualEntry
    {
        private int _coverState; // 0 = NotLoaded, >0 = Loading for navVer, -1 = Loaded, -2 = Failed

        public Album Album { get; }
        public Border CardBorder { get; }
        public Border DropTargetBadge { get; }
        public ScaleTransform ScaleTransform { get; }
        public System.Windows.Controls.Image? CoverImage { get; }
        public string? CoverRelativePath { get; }

        public AlbumCardVisualEntry(
            Album album,
            Border cardBorder,
            Border dropTargetBadge,
            ScaleTransform scaleTransform,
            System.Windows.Controls.Image? coverImage,
            string? coverRelativePath,
            bool alreadyLoaded)
        {
            Album = album;
            CardBorder = cardBorder;
            DropTargetBadge = dropTargetBadge;
            ScaleTransform = scaleTransform;
            CoverImage = coverImage;
            CoverRelativePath = coverRelativePath;
            _coverState = alreadyLoaded ? -1 : 0;
        }

        public bool NeedsCoverLoadFor(int navVer)
        {
            if (CoverImage is null || string.IsNullOrWhiteSpace(CoverRelativePath))
                return false;
            int s = Volatile.Read(ref _coverState);
            return s >= 0 && s != navVer;
        }

        public bool TryBeginCoverLoad(int navVer)
        {
            while (true)
            {
                int cur = Volatile.Read(ref _coverState);
                if (cur < 0 || cur == navVer)
                    return false;
                if (Interlocked.CompareExchange(ref _coverState, navVer, cur) == cur)
                    return true;
            }
        }

        public void MarkCoverLoaded() => Volatile.Write(ref _coverState, -1);
        public void MarkCoverFailed(int navVer) => Interlocked.CompareExchange(ref _coverState, -2, navVer);
        public void ResetCoverLoading(int navVer) => Interlocked.CompareExchange(ref _coverState, 0, navVer);
    }

    private readonly List<AlbumCardVisualEntry> _albumCardVisuals = new();
    private Grid? _createAlbumCardVisual;
    private Album? _hoveredDropAlbum;
    private bool _isDraggingOverAlbumsOverview;

    private bool IsAlbumOverview =>
        (_currentSection == "albums" && !_selectedAlbumId.HasValue)
        || (_currentSection == "locked_albums" && !_selectedLockedAlbumId.HasValue);

    private void EnsureAlbumCardCoverLoaded(AlbumCardVisualEntry entry, int expectedNav, int expectedGen)
    {
        if (!entry.NeedsCoverLoadFor(expectedNav) || entry.CoverImage is null || string.IsNullOrWhiteSpace(entry.CoverRelativePath))
            return;

        string relCover = entry.CoverRelativePath;
        var cached = TryGetCachedThumbnailOnly(relCover);
        if (cached is not null)
        {
            entry.CoverImage.Source = cached;
            entry.MarkCoverLoaded();
            return;
        }

        if (!entry.TryBeginCoverLoad(expectedNav))
            return;

        _ = Task.Run(async () =>
        {
            if (expectedNav != _navVersion || expectedGen != _albumsGridGeneration)
            {
                entry.ResetCoverLoading(expectedNav);
                return;
            }

            await _thumbLoadConcurrency.WaitAsync();
            _session.BeginUiThumbnailLoad();
            try
            {
                if (expectedNav != _navVersion || expectedGen != _albumsGridGeneration)
                {
                    entry.ResetCoverLoading(expectedNav);
                    return;
                }

                var bmp = LoadThumbnailFromDiskFast(_session.Paths.ToFullPath(relCover), decodePixelHeight: 260);
                if (bmp is null)
                {
                    entry.MarkCoverFailed(expectedNav);
                    return;
                }

                _thumbCache.Set(relCover, bmp);
                if (expectedNav != _navVersion || expectedGen != _albumsGridGeneration)
                {
                    entry.ResetCoverLoading(expectedNav);
                    return;
                }

                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (!_isWindowClosing && expectedNav == _navVersion && expectedGen == _albumsGridGeneration)
                    {
                        entry.CoverImage.Source = bmp;
                        entry.MarkCoverLoaded();
                    }
                    else
                    {
                        entry.ResetCoverLoading(expectedNav);
                    }
                }, DispatcherPriority.Loaded);
            }
            catch
            {
                entry.ResetCoverLoading(expectedNav);
            }
            finally
            {
                _session.EndUiThumbnailLoad();
                _thumbLoadConcurrency.Release();
            }
        });
    }

    private void ResumePendingAlbumCovers(int expectedNav)
    {
        if (expectedNav != _navVersion || !IsAlbumOverview)
            return;

        int gen = _albumsGridGeneration;
        foreach (var entry in _albumCardVisuals)
        {
            if (entry.NeedsCoverLoadFor(expectedNav))
                EnsureAlbumCardCoverLoaded(entry, expectedNav, gen);
        }
    }

    private void BuildAlbumCardsGrid(int navVer = -1)
    {
        int expectedNav = navVer >= 0 ? navVer : _navVersion;
        int gridGen = Interlocked.Increment(ref _albumsGridGeneration);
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
            Foreground = new SolidColorBrush(isLight ? Color.FromRgb(26, 115, 232) : Color.FromRgb(96, 165, 250)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 12)
        });
        createStack.Children.Add(new TextBlock
        {
            Text = _currentSection == "locked_albums"
                ? Strings.T("Tạo album khóa", "Create locked album")
                : Strings.T("Tạo album mới", "Create new album"),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4)
        });
        createStack.Children.Add(new TextBlock
        {
            Text = _currentSection == "locked_albums"
                ? Strings.T("Ẩn riêng khỏi Thư viện & Tìm kiếm", "Hidden from Library & Search")
                : Strings.T("Gom ảnh & video theo chủ đề", "Group photos & videos by topic"),
            FontSize = 12,
            Opacity = isLight ? 0.72 : 0.80,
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
                ? TryGetCachedThumbnailOnly(alb.CoverThumbnailRelativePath)
                : null;

            System.Windows.Controls.Image? coverImg = null;
            if (!string.IsNullOrWhiteSpace(alb.CoverThumbnailRelativePath))
            {
                coverImg = new System.Windows.Controls.Image
                {
                    Source = coverThumb,
                    Stretch = Stretch.UniformToFill
                };
                coverBorder.Child = coverImg;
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

            var albMenu = new ContextMenu { Style = (Style)FindResource("AlbumMenuStyle") };
            var actionStyle = (Style)FindResource("AlbumActionStyle");
            System.Windows.Controls.MenuItem AddAction(string label, SymbolRegular symbol, Color color)
            {
                var item = new System.Windows.Controls.MenuItem
                {
                    Header = label,
                    Style = actionStyle,
                    Icon = new SymbolIcon(symbol) { FontSize = 19, Foreground = CreateFrozenBrush(color) }
                };
                albMenu.Items.Add(item);
                return item;
            }

            var amber = Color.FromRgb(202, 127, 27);
            var download = AddAction(Strings.T("Tải xuống", "Download"), SymbolRegular.ArrowDownload20, Color.FromRgb(14, 128, 177));
            download.IsEnabled = capturedAlbum.MediaCount > 0;
            download.Click += async (_, _) => await DownloadAlbumAsync(capturedAlbum);
            if (!capturedAlbum.IsLocked)
            {
                bool isSharing = _lanShareHost?.IsRunning == true &&
                                 _lanShareHost.Service.GetActiveShareForAlbum(capturedAlbum.Id) != null;
                var shareLan = AddAction(
                    isSharing ? Strings.T("Đang chia sẻ LAN", "Sharing LAN") : Strings.T("Chia sẻ LAN", "Share LAN"),
                    SymbolRegular.Share20,
                    Color.FromRgb(16, 185, 129));
                shareLan.Click += (_, _) => OpenLanShareDialogForAlbum(capturedAlbum);
            }
            var toggleLock = AddAction(
                capturedAlbum.IsLocked ? Strings.T("Bỏ khóa", "Unlock") : Strings.T("Khóa", "Lock"),
                capturedAlbum.IsLocked ? SymbolRegular.LockOpen20 : SymbolRegular.LockClosed20, amber);
            toggleLock.Click += async (_, _) => await ToggleAlbumLockAsync(capturedAlbum);
            albMenu.Items.Add(new Separator { Template = (ControlTemplate)FindResource("AlbumDivider") });
            var renameItem = AddAction(Strings.T("Đổi tên album", "Rename album"), SymbolRegular.Edit20, amber);
            renameItem.Click += (_, _) => OnRenameAlbumClick(capturedAlbum);
            var deleteItem = AddAction(Strings.T("Xóa album (giữ nguyên ảnh gốc)", "Delete album (keep photos)"),
                SymbolRegular.Delete20, Color.FromRgb(197, 51, 47));
            deleteItem.Click += (_, _) => OnDeleteAlbumClick(capturedAlbum);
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
                if (_currentSection == "locked_albums")
                    _selectedLockedAlbumId = capturedAlbum.Id;
                else
                    _selectedAlbumId = capturedAlbum.Id;
                RefreshCurrentView();
            };

            var albumEntry = new AlbumCardVisualEntry(
                capturedAlbum,
                cardBorder,
                dropBadge,
                cardScale,
                coverImg,
                alb.CoverThumbnailRelativePath,
                alreadyLoaded: coverThumb is not null);
            _albumCardVisuals.Add(albumEntry);
            AlbumsCardsWrap.Children.Add(cardBorder);
            if (albumEntry.NeedsCoverLoadFor(expectedNav))
                EnsureAlbumCardCoverLoaded(albumEntry, expectedNav, gridGen);
        }
    }

    private Album? FindAlbumCardUnderDragPoint(DragEventArgs e)
    {
        foreach (var entry in _albumCardVisuals)
        {
            if (entry.Album.IsLocked != (_currentSection == "locked_albums") || !entry.CardBorder.IsVisible)
                continue;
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

    private async Task DownloadAlbumAsync(Album album)
    {
        try
        {
            var items = await Task.Run(() => _session.Repository.QueryMedia(
                albumId: album.Id, onlyLocked: album.IsLocked, limit: int.MaxValue));
            await DownloadMediaAsync(items);
        }
        catch (Exception ex) { ModernMessageDialog.ShowError(this, ex.Message); }
    }

    private async Task ToggleAlbumLockAsync(Album album)
    {
        bool locked = !album.IsLocked;
        string action = locked ? Strings.T("Khóa", "Lock") : Strings.T("Bỏ khóa", "Unlock");
        if (!ModernMessageDialog.ShowConfirm(
            owner: this, title: "LocalVault", headline: $"{action} “{album.Name}”?",
            subtitle: locked
                ? Strings.T("Các tệp trong album sẽ vào Locked → Folder và ẩn khỏi Thư viện cùng các album thường khác.",
                    "Files will move to Locked → Folder and disappear from the library and other public albums.")
                : Strings.T("Các tệp sẽ hiển thị bên ngoài Locked, kể cả tệp dùng chung với album khóa khác.",
                    "Files will become visible outside Locked, including items shared with other locked albums."),
            kind: ModernDialogKind.Question, confirmText: action, cancelText: Strings.T("Hủy", "Cancel")))
            return;

        try
        {
            await Task.Run(() => _session.Repository.SetAlbumLocked(album.Id, locked));
            RefreshCurrentView(forceReload: true);
            PopulateQueueTargetCombo();
            StatusText.Text = locked
                ? Strings.T($"Đã khóa album “{album.Name}”.", $"Locked “{album.Name}”.")
                : Strings.T($"Đã bỏ khóa album “{album.Name}”.", $"Unlocked “{album.Name}”.");
        }
        catch (Exception ex) { ModernMessageDialog.ShowError(this, ex.Message); }
    }

    private void OnRenameAlbumClick(Album album)
    {
        var existingAlbums = _session.Repository.GetAlbums(isLocked: album.IsLocked);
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
                ModernMessageDialog.ShowError(this, ex.Message);
            }
        }
    }

    private async void OnDeleteAlbumClick(Album album)
    {
        bool confirmed = ModernMessageDialog.ShowConfirm(
            owner: this,
            title: Strings.T("Xác nhận xóa album — LocalVault", "Confirm delete album — LocalVault"),
            headline: Strings.T($"Bạn có chắc muốn xóa album \"{album.Name}\" không?", $"Delete album \"{album.Name}\"?"),
            subtitle: Strings.T(
                $"Chỉ xóa album phân loại, toàn bộ {album.MediaCount} ảnh/video gốc vẫn được giữ an toàn trong Thư viện.",
                $"Only the album grouping is removed; all {album.MediaCount} original photos/videos remain safe in your Library."),
            kind: ModernDialogKind.Question,
            confirmText: Strings.T("Xóa album", "Delete album"),
            cancelText: Strings.T("Hủy", "Cancel"));

        if (confirmed)
        {
            var visualEntry = _albumCardVisuals.FirstOrDefault(v => v.Album.Id == album.Id);
            var deleteTask = Task.Run(() => _session.Repository.DeleteAlbum(album.Id));

            if (visualEntry is not null && AlbumsGridPanel.Visibility == Visibility.Visible)
            {
                var card = visualEntry.CardBorder;
                card.IsHitTestVisible = false;
                var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
                card.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease });
                visualEntry.ScaleTransform.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.88, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease });
                visualEntry.ScaleTransform.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.88, TimeSpan.FromMilliseconds(300)) { EasingFunction = ease });
                await Task.WhenAll(deleteTask, Task.Delay(305));
            }
            else
            {
                await deleteTask;
            }

            if (_selectedAlbumId == album.Id)
                _selectedAlbumId = null;
            if (_selectedLockedAlbumId == album.Id)
                _selectedLockedAlbumId = null;
            RefreshCurrentView();
            StatusText.Text = Strings.T($"Đã xóa album \"{album.Name}\" (ảnh gốc được giữ nguyên).", $"Deleted album \"{album.Name}\".");
        }
    }

    // v1.0.0: Phân tầng tải dữ liệu ưu tiên Đỏ (Viewport ngay) -> Vàng (Đệm cuộn sẵn) -> Xanh (Tải khi kéo tới)
    private const int RedZonePageSize = 240;
    private const int YellowZonePageSize = 600;
    private const int BlueZoneChunkSize = 2500;
    private bool _hasMoreMediaItems;
    private bool _isLoadingMoreMedia;
    private int _loadedWindowStartOffset;
    private long _lastFastScrollTickMs;
    private List<LocalVault.Core.Data.VaultRepository.YearBucketInfo> _scrubberYearBuckets = new();
    private int _scrubberTotalCount;
    private int _scrubberTotalPhotos;
    private int _scrubberTotalLivePhotos;
    private int _scrubberTotalVideos;
    private DispatcherTimer? _scrubberJumpDebounceTimer;
    private double _pendingScrubberRatio = -1;
    private Func<int, int, List<MediaItem>>? _activePagedFetcher;

    private string GetLoadingMessageForSection(string section) => section switch
    {
        "library" => Strings.T("Đang tải Thư viện...", "Loading Library..."),
        "favorites" => Strings.T("Đang tải Yêu thích...", "Loading Favorites..."),
        "recent" => Strings.T("Đang tải Mới thêm gần đây...", "Loading Recently Added..."),
        "memories" => Strings.T("Đang tải Kỷ niệm...", "Loading Memories..."),
        "photos_only" => Strings.T("Đang tải Ảnh...", "Loading Photos..."),
        "videos" => Strings.T("Đang tải Video...", "Loading Videos..."),
        "livephotos" => Strings.T("Đang tải Live Photos...", "Loading Live Photos..."),
        "albums" => Strings.T("Đang tải Album...", "Loading Albums..."),
        "locked_albums" => Strings.T("Đang tải album khóa...", "Loading Locked Albums..."),
        "documents" => Strings.T("Đang tải Tài liệu...", "Loading Documents..."),
        "screenshots" => Strings.T("Đang tải Screenshots...", "Loading Screenshots..."),
        "people" => Strings.T("Đang tải Người...", "Loading People..."),
        "pets" => Strings.T("Đang tải Thú cưng...", "Loading Pets..."),
        "places" => Strings.T("Đang tải Địa điểm...", "Loading Places..."),
        "archive" => Strings.T("Đang tải Lưu trữ...", "Loading Archive..."),
        "locked" => Strings.T("Đang tải Locked Folder...", "Loading Locked Folder..."),
        "trash" => Strings.T("Đang tải Thùng rác...", "Loading Trash..."),
        _ => Strings.T("Đang tải dữ liệu...", "Loading data...")
    };

    private void LoadMediaGrid(bool forceReload = false)
    {
        string section = _currentSection;
        string cacheKey = BuildCurrentTimelineCacheKey();
        _activeTimelineCacheKey = cacheKey;

        double gridWidth = TimelineListBox.ActualWidth;
        if (gridWidth < 200)
            gridWidth = Math.Max(700, ActualWidth - 330);

        // v1.0.0: Cache Hit — quay lại tab vừa xem (A -> B -> A) khi DB không đổi -> hiển thị tức thì (<2ms), không tải lại!
        if (!forceReload
            && _timelineViewCache.TryGetValue(cacheKey, out var cached)
            && cached.WriteVersion == _session.ConnectionFactory.WriteVersion
            && cached.Language == Strings.CurrentLanguage)
        {
            cached.LastUsedTick = Environment.TickCount64;
            Interlocked.Increment(ref _mediaLoadVersion);
            _isLoadingMoreMedia = false;
            MediaLoadingOverlay.Visibility = Visibility.Collapsed;
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            MemoriesEmptyStatePanel.Visibility = Visibility.Collapsed;

            _currentMediaItems = cached.Items;
            _loadedWindowStartOffset = cached.LoadedWindowStartOffset;
            _hasMoreMediaItems = cached.HasMoreMediaItems;
            _activePagedFetcher = cached.PagedFetcher;
            _scrubberYearBuckets = cached.ScrubberYearBuckets;
            _scrubberTotalCount = cached.ScrubberTotalCount;
            _scrubberTotalPhotos = cached.ScrubberTotalPhotos;
            _scrubberTotalLivePhotos = cached.ScrubberTotalLivePhotos;
            _scrubberTotalVideos = cached.ScrubberTotalVideos;

            UpdateSectionCountAndBreakdownLabels();
            if (_currentSection == "trash")
                TrashNoticeBanner.Visibility = _currentMediaItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            Interlocked.Increment(ref _timelineGeneration);
            GridAnchor? restoreAnchor = cached.SavedAnchor;
            double restoreOffset = Math.Max(0, cached.SavedScrollOffset);
            if (Math.Abs(cached.LayoutWidth - gridWidth) >= 24 || Math.Abs(cached.RowHeight - _targetRowHeight) >= 1)
            {
                RebuildTimelineLayout(restoreAnchor);
            }
            else
            {
                _lastLayoutWidth = cached.LayoutWidth;
                _currentTimeline = cached.Timeline;
                if (restoreAnchor is not null)
                {
                    ApplyGridRows(restoreAnchor);
                    RenderScrubberMarkers();
                }
                else
                {
                    _timelineRows = cached.Timeline.Rows;
                    TimelineListBox.ItemsSource = _timelineRows;
                    SyncTimelineSelectionVisuals();
                    RenderScrubberMarkers();
                    var svImmediate = FindDescendantScrollViewer(TimelineListBox);
                    svImmediate?.ScrollToVerticalOffset(restoreOffset);
                }
            }

            if (restoreAnchor is null && restoreOffset <= 0 && cached.LoadedWindowStartOffset == 0)
                UpdateScrubberThumbPosition(0);

            Dispatcher.BeginInvoke(() =>
            {
                if (restoreAnchor is { } anchorVal)
                {
                    RestoreTimelineScrollToAnchor(anchorVal);
                }
                else
                {
                    var sv = FindDescendantScrollViewer(TimelineListBox);
                    sv?.ScrollToVerticalOffset(restoreOffset);
                    if (restoreOffset <= 0 && _loadedWindowStartOffset == 0)
                        UpdateScrubberThumbPosition(0);
                }
            }, DispatcherPriority.Loaded);
            return;
        }

        string? query = string.IsNullOrWhiteSpace(SearchBox.Text) ? null : SearchBox.Text.Trim();
        long? albumId = _selectedAlbumId;
        long? lockedAlbumId = _selectedLockedAlbumId;
        long? personId = _selectedPersonId;
        string? placeKey = _selectedPlaceKey;
        HashSet<long>? mapMediaIds = _selectedMapMediaIds is { Count: > 0 } ? new HashSet<long>(_selectedMapMediaIds) : null;
        string petKind = _selectedPetKind;
        string docFilterMode = _selectedDocFilter;
        int? selectedMemoryYear = _selectedMemoryYear;
        DateTime selectedMemoryDate = _selectedMemoryDate;
        bool memoriesWholeMonthMode = _memoriesWholeMonthMode;
        string quickFilter = _quickFilter;
        int? filterYear = _filterYear;
        string? filterCamera = _filterCamera;
        string? filterPlace = _filterPlace;
        bool filterFavOnly = _filterFavOnly;
        int loadVersion = Interlocked.Increment(ref _mediaLoadVersion);

        _hasMoreMediaItems = false;
        _isLoadingMoreMedia = false;
        _loadedWindowStartOffset = 0;
        _scrubberYearBuckets = new List<LocalVault.Core.Data.VaultRepository.YearBucketInfo>();
        _scrubberTotalCount = 0;
        _scrubberTotalPhotos = 0;
        _scrubberTotalLivePhotos = 0;
        _scrubberTotalVideos = 0;
        _activePagedFetcher = null;

        bool isVietnamese = Strings.IsVietnamese;
        double targetRowHeight = _targetRowHeight;

        // v1.0.0: Luôn hiện màn hình Loading ngay lập tức khi gọi data mới để người dùng thấy rõ trạng thái tải
        TimelineListBox.ItemsSource = null;
        _timelineRows = new List<TimelineRowViewModel>();
        _currentTimeline = new TimelineBuildResult();
        EmptyStatePanel.Visibility = Visibility.Collapsed;
        MemoriesEmptyStatePanel.Visibility = Visibility.Collapsed;
        MediaLoadingText.Text = GetLoadingMessageForSection(section);
        MediaLoadingOverlay.Visibility = Visibility.Visible;
        SectionCountLabel.Text = Strings.T("Đang tải...", "Loading...");
        SectionBreakdownPanel.Visibility = Visibility.Collapsed;

        // Chịu tải tới 100.000+ mục, truy vấn SQLite + dựng layout trên luồng nền (không đơ UI!)
        const int maxItems = 100_000;

        bool canUseSemantic = !string.IsNullOrWhiteSpace(query)
            && _session.SemanticSearch.HasModels
            && !(query.Length == 4 && int.TryParse(query, out _))
            && section is "library" or "favorites" or "recent" or "photos_only" or "videos" or "livephotos" or "locked";

        MediaKind? qKind = quickFilter switch
        {
            "image" => MediaKind.Image,
            "video" => MediaKind.Video,
            "live" => MediaKind.LivePhoto,
            _ => null
        };
        bool qFav = filterFavOnly || quickFilter == "fav";

        // Xây dựng pagedFetcher (SQL LIMIT/OFFSET) cho các tab Timeline lớn -> Vùng Đỏ tải 240 mục tức thì!
        Func<int, int, List<MediaItem>>? pagedFetcher = null;
        if (!canUseSemantic)
        {
            pagedFetcher = section switch
            {
                "library" => (lim, off) => _session.Repository.QueryMedia(searchQuery: query, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: lim, offset: off, lightweightForGrid: true),
                "favorites" => (lim, off) => _session.Repository.QueryMedia(searchQuery: query, onlyFavorites: true, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: lim, offset: off, lightweightForGrid: true),
                "recent" => (lim, off) => _session.Repository.QueryMedia(searchQuery: query, sortByImportedAt: true, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: lim, offset: off, lightweightForGrid: true),
                "photos_only" => (lim, off) => _session.Repository.QueryMedia(searchQuery: query, onlyFavorites: qFav, kindFilter: MediaKind.Image, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: lim, offset: off, lightweightForGrid: true),
                "videos" => (lim, off) => _session.Repository.QueryMedia(searchQuery: query, onlyFavorites: qFav, kindFilter: MediaKind.Video, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: lim, offset: off, lightweightForGrid: true),
                "livephotos" => (lim, off) => _session.Repository.QueryMedia(searchQuery: query, onlyFavorites: qFav, kindFilter: MediaKind.LivePhoto, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: lim, offset: off, lightweightForGrid: true),
                "screenshots" => (lim, off) => _session.Repository.QueryMedia(searchQuery: query, onlyScreenshotsHeuristic: true, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: lim, offset: off, lightweightForGrid: true),
                "archive" => (lim, off) => _session.Repository.QueryMedia(searchQuery: query, onlyArchived: true, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: lim, offset: off, lightweightForGrid: true),
                "locked" => (lim, off) => _session.Repository.QueryMedia(searchQuery: query, onlyLocked: true, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: lim, offset: off, lightweightForGrid: true),
                "trash" => (lim, off) => _session.Repository.QueryMedia(searchQuery: query, onlyTrashed: true, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: lim, offset: off, lightweightForGrid: true),
                "albums" when albumId.HasValue => (lim, off) => _session.Repository.QueryMedia(searchQuery: query, albumId: albumId, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: lim, offset: off, lightweightForGrid: true),
                "locked_albums" when lockedAlbumId.HasValue => (lim, off) => _session.Repository.QueryMedia(searchQuery: query, onlyLocked: true, albumId: lockedAlbumId, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: lim, offset: off, lightweightForGrid: true),
                _ => null
            };
        }

        _ = Task.Run(() =>
        {
            List<MediaItem> items;
            bool hasMore = false;

            if (pagedFetcher is not null)
            {
                // VÙNG ĐỎ (Priority 0): chỉ đọc trước RedZonePageSize mục đầu tiên để vẽ màn hình tức thì!
                var firstBatch = pagedFetcher(RedZonePageSize + 1, 0);
                if (firstBatch.Count > RedZonePageSize)
                {
                    hasMore = true;
                    firstBatch.RemoveRange(RedZonePageSize, firstBatch.Count - RedZonePageSize);
                }
                items = firstBatch;
            }
            else
            {
                items = section switch
                {
                    "memories" => memoriesWholeMonthMode
                        ? _session.Repository.QueryMemoriesInMonth(selectedMemoryDate.Month, filterYear: selectedMemoryYear)
                        : _session.Repository.QueryMemoriesOnThisDay(localNowOverride: selectedMemoryDate, filterYear: selectedMemoryYear),
                    "favorites" => _session.Repository.QueryMedia(searchQuery: query, onlyFavorites: true, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: maxItems, lightweightForGrid: true),
                    "recent" => _session.Repository.QueryMedia(searchQuery: query, sortByImportedAt: true, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: maxItems, lightweightForGrid: true),
                    "photos_only" => _session.Repository.QueryMedia(searchQuery: query, onlyFavorites: qFav, kindFilter: MediaKind.Image, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: maxItems, lightweightForGrid: true),
                    "videos" => _session.Repository.QueryMedia(searchQuery: query, onlyFavorites: qFav, kindFilter: MediaKind.Video, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: maxItems, lightweightForGrid: true),
                    "livephotos" => _session.Repository.QueryMedia(searchQuery: query, onlyFavorites: qFav, kindFilter: MediaKind.LivePhoto, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: maxItems, lightweightForGrid: true),
                    "screenshots" => _session.Repository.QueryMedia(searchQuery: query, onlyScreenshotsHeuristic: true, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: maxItems, lightweightForGrid: true),
                    "places" => mapMediaIds is { Count: > 0 }
                        ? _session.Repository.QueryMedia(searchQuery: query, onlyWithGps: true, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: maxItems, lightweightForGrid: true)
                            .Where(m => mapMediaIds.Contains(m.Id))
                            .ToList()
                        : !string.IsNullOrEmpty(placeKey)
                            ? _session.Repository.QueryMediaByPlace(placeKey, searchQuery: query, limit: maxItems)
                            : _session.Repository.QueryMedia(searchQuery: query, onlyWithGps: true, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: maxItems, lightweightForGrid: true),
                    "people" => personId.HasValue
                        ? _session.Repository.QueryMediaByPerson(personId.Value, searchQuery: query, limit: maxItems)
                        : new List<MediaItem>(),
                    "pets" => _session.Repository.QueryMediaByPets(petKind, searchQuery: query, limit: maxItems),
                    "documents" => _session.Repository.QueryDocuments(docFilterMode, searchQuery: query, limit: maxItems),
                    "archive" => _session.Repository.QueryMedia(searchQuery: query, onlyArchived: true, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: maxItems, lightweightForGrid: true),
                    "locked" => _session.Repository.QueryMedia(searchQuery: query, onlyLocked: true, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: maxItems, lightweightForGrid: true),
                    "trash" => _session.Repository.QueryMedia(searchQuery: query, onlyTrashed: true, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: maxItems, lightweightForGrid: true),
                    "albums" => albumId.HasValue
                        ? _session.Repository.QueryMedia(searchQuery: query, albumId: albumId, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: maxItems, lightweightForGrid: true)
                        : new List<MediaItem>(),
                    "locked_albums" => lockedAlbumId.HasValue
                        ? _session.Repository.QueryMedia(searchQuery: query, onlyLocked: true, albumId: lockedAlbumId, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: maxItems, lightweightForGrid: true)
                        : new List<MediaItem>(),
                    _ => _session.Repository.QueryMedia(searchQuery: query, onlyFavorites: qFav, kindFilter: qKind, yearFilter: filterYear, cameraFilter: filterCamera, placeFilter: filterPlace, limit: maxItems, lightweightForGrid: true)
                };

                // Lớp 3 — Tìm kiếm ngữ nghĩa song ngữ Việt–Anh (SigLIP 2) kết hợp mượt với Metadata + OCR!
                if (canUseSemantic && !string.IsNullOrWhiteSpace(query))
                {
                    bool lockedScope = section == "locked";
                    var semanticHits = _session.SemanticSearch.Search(query, onlyLocked: lockedScope, topK: 80, minScore: 0.085f);
                    if (semanticHits.Count > 0)
                    {
                        var existingIds = new HashSet<long>(items.Select(m => m.Id));
                        var semanticAdded = new List<MediaItem>();

                        foreach (var hit in semanticHits)
                        {
                            if (existingIds.Contains(hit.MediaId))
                                continue;

                            var m = _session.Repository.GetMediaById(hit.MediaId);
                            if (m is null || m.TrashedAtUtc.HasValue || m.IsLocked != lockedScope)
                                continue;
                            if (!lockedScope && m.IsArchived && section != "favorites")
                                continue;
                            if (section == "favorites" && !m.IsFavorite)
                                continue;
                            if (section == "photos_only" && m.MediaType != MediaKind.Image)
                                continue;
                            if (section == "videos" && m.MediaType != MediaKind.Video)
                                continue;
                            if (section == "livephotos" && m.MediaType != MediaKind.LivePhoto)
                                continue;

                            semanticAdded.Add(m);
                            existingIds.Add(m.Id);
                        }

                        if (semanticAdded.Count > 0)
                            items.AddRange(semanticAdded);
                    }
                }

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

                if (filterFavOnly)
                    items = items.Where(m => m.IsFavorite).ToList();

                if (filterYear.HasValue)
                    items = items.Where(m => (m.DateTakenUtc ?? m.ImportedAtUtc).ToLocalTime().Year == filterYear.Value).ToList();

                if (!string.IsNullOrWhiteSpace(filterCamera))
                    items = items.Where(m => string.Equals(m.CameraModel, filterCamera, StringComparison.OrdinalIgnoreCase)).ToList();

                if (!string.IsNullOrWhiteSpace(filterPlace))
                    items = items.Where(m => string.Equals(m.PlaceCity, filterPlace, StringComparison.OrdinalIgnoreCase)).ToList();
            }

            // Dựng layout ngay trên luồng nền (không bao giờ đóng băng UI thread!)
            var builtTimeline = TimelineLayoutEngine.Build(
                items,
                TryGetCachedThumbnailOnly,
                gridWidth,
                isVietnamese,
                targetRowHeight);

            return (Items: items, Timeline: builtTimeline, HasMore: hasMore);
        }).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (loadVersion == _mediaLoadVersion)
                        MediaLoadingOverlay.Visibility = Visibility.Collapsed;
                });
                return;
            }

            Dispatcher.BeginInvoke(() =>
            {
                if (loadVersion != _mediaLoadVersion || _currentSection != section)
                    return;

                var (items, builtTimeline, hasMore) = t.Result;
                MediaLoadingOverlay.Visibility = Visibility.Collapsed;
                _currentMediaItems = items;
                _hasMoreMediaItems = hasMore;
                _activePagedFetcher = hasMore ? pagedFetcher : null;

                if (section == "memories"
                    && !selectedMemoryYear.HasValue
                    && string.IsNullOrWhiteSpace(query)
                    && quickFilter == "all"
                    && !filterFavOnly
                    && !filterYear.HasValue
                    && string.IsNullOrWhiteSpace(filterCamera)
                    && string.IsNullOrWhiteSpace(filterPlace))
                {
                    _cachedCurrentMemoriesAllYears = _currentMediaItems;
                    if (selectedMemoryDate.Date == DateTime.Today && !memoriesWholeMonthMode)
                    {
                        _cachedTodayMemories = _currentMediaItems;
                        ApplyMemoriesButtonVisualState(_cachedTodayMemories);
                    }
                    BuildMemoriesYearChips(_cachedCurrentMemoriesAllYears);
                }

                UpdateSectionCountAndBreakdownLabels();

                if (_currentSection == "trash")
                {
                    TrashNoticeBanner.Visibility = _currentMediaItems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                }

                if (_currentSection == "memories")
                {
                    bool hasMemItems = _currentMediaItems.Count > 0;
                    TimelineControlsBar.Visibility = hasMemItems ? Visibility.Visible : Visibility.Collapsed;
                    EmptyStatePanel.Visibility = Visibility.Collapsed;
                    MemoriesEmptyStatePanel.Visibility = hasMemItems ? Visibility.Collapsed : Visibility.Visible;
                    if (!hasMemItems)
                        ApplyMemoriesEmptyStateContent();
                }
                else
                {
                    MemoriesEmptyStatePanel.Visibility = Visibility.Collapsed;
                    ConfigureEmptyStatePanel();
                    EmptyStatePanel.Visibility = _currentMediaItems.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                }

                Interlocked.Increment(ref _timelineGeneration);
                _lastLayoutWidth = gridWidth;
                _currentTimeline = builtTimeline;
                _timelineRows = builtTimeline.Rows;
                TimelineListBox.ItemsSource = _timelineRows;
                FindDescendantScrollViewer(TimelineListBox)?.ScrollToTop();
                UpdateScrubberThumbPosition(0);
                SyncTimelineSelectionVisuals();
                RenderScrubberMarkers();

                // VÙNG VÀNG (Priority 1): Sau khi Vùng Đỏ đã hiển thị xong, âm thầm chuẩn bị sẵn vùng đệm cuộn kế tiếp
                if (hasMore && _activePagedFetcher is not null)
                {
                    ScheduleYellowZonePrefetch(loadVersion, section);

                    // Tải Khung xương Năm siêu nhẹ (<5ms) để thanh Scrubber hiện đủ mọi năm (2026 -> 2017) cho phép nhảy cóc!
                    if (string.IsNullOrWhiteSpace(query)
                        && !filterYear.HasValue
                        && string.IsNullOrWhiteSpace(filterCamera)
                        && string.IsNullOrWhiteSpace(filterPlace)
                        && section is "library" or "favorites" or "photos_only" or "videos" or "livephotos" or "archive" or "locked" or "trash" or "albums" or "locked_albums")
                    {
                        LoadYearBucketsForScrubberAsync(loadVersion, section, qKind, qFav, albumId, lockedAlbumId);
                    }
                }
            });
        }, TaskScheduler.Default);
    }

    private void LoadYearBucketsForScrubberAsync(
        int expectedLoadVersion,
        string section,
        MediaKind? qKind,
        bool qFav,
        long? albumId,
        long? lockedAlbumId)
    {
        _ = Task.Run(() =>
        {
            MediaKind? effKind = section switch
            {
                "photos_only" => MediaKind.Image,
                "videos" => MediaKind.Video,
                "livephotos" => MediaKind.LivePhoto,
                _ => qKind
            };
            bool effFav = section == "favorites" || qFav;
            bool effArch = section == "archive";
            bool effTrash = section == "trash";
            bool effLock = section is "locked" or "locked_albums";
            long? effAlbum = section == "albums" ? albumId : (section == "locked_albums" ? lockedAlbumId : null);
            return _session.Repository.GetYearBuckets(effKind, effFav, effArch, effTrash, effLock, effAlbum);
        }).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully)
                return;

            Dispatcher.BeginInvoke(() =>
            {
                if (expectedLoadVersion != _mediaLoadVersion || _currentSection != section)
                    return;

                _scrubberYearBuckets = t.Result;
                _scrubberTotalCount = _scrubberYearBuckets.Sum(b => b.Count);
                _scrubberTotalPhotos = _scrubberYearBuckets.Sum(b => b.PhotoCount);
                _scrubberTotalLivePhotos = _scrubberYearBuckets.Sum(b => b.LivePhotoCount);
                _scrubberTotalVideos = _scrubberYearBuckets.Sum(b => b.VideoCount);
                RenderScrubberMarkers();
                UpdateSectionCountAndBreakdownLabels();
                if (ViewerPlaylistPanel.Visibility == Visibility.Visible)
                    AppendNewItemsToViewerPlaylist();
            }, DispatcherPriority.Background);
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// v1.0.0: Nhảy cóc trực tiếp tới vị trí targetOffset (ví dụ năm 2017 hoặc 2019) bằng SQL OFFSET/LIMIT
    /// kèm sẵn vùng đệm phía trên (~120 mục) để người dùng lướt lên hay lướt xuống đều mượt ngay lập tức!
    /// </summary>
    private void JumpTimelineToOffsetAsync(int targetOffset)
    {
        var fetcher = _activePagedFetcher;
        if (fetcher is null)
            return;

        int clampedOffset = Math.Max(0, targetOffset);
        if (_scrubberTotalCount > 0)
            clampedOffset = Math.Min(clampedOffset, Math.Max(0, _scrubberTotalCount - 1));

        // Nếu vị trí mục tiêu đã nằm trong cửa sổ hiện tại -> chỉ cuộn tới đúng hàng đó, 0 query DB!
        if (clampedOffset >= _loadedWindowStartOffset &&
            clampedOffset < _loadedWindowStartOffset + _currentMediaItems.Count &&
            _currentMediaItems.Count > 0)
        {
            long targetId = _currentMediaItems[clampedOffset - _loadedWindowStartOffset].Id;
            ScrollTimelineToMediaId(targetId);
            return;
        }

        string section = _currentSection;
        int loadVersion = Interlocked.Increment(ref _mediaLoadVersion);
        _isLoadingMoreMedia = false;

        double gridWidth = TimelineListBox.ActualWidth;
        if (gridWidth < 200)
            gridWidth = Math.Max(700, ActualWidth - 330);
        bool isVietnamese = Strings.IsVietnamese;
        double targetRowHeight = _targetRowHeight;

        // Nạp kèm 120 mục đệm phía trên targetOffset để khi vừa nhảy tới 2017 vẫn lướt chuột lên được ngay lập tức
        const int topLeadBuffer = 120;
        int windowStart = Math.Max(0, clampedOffset - topLeadBuffer);
        int localTargetIndex = clampedOffset - windowStart;
        int fetchCount = localTargetIndex + RedZonePageSize;

        MediaLoadingText.Text = Strings.T("Đang nhảy tới mốc thời gian...", "Jumping to timeline position...");
        MediaLoadingOverlay.Visibility = Visibility.Visible;

        _ = Task.Run(() =>
        {
            var batch = fetcher(fetchCount + 1, windowStart);
            bool hasMore = false;
            if (batch.Count > fetchCount)
            {
                hasMore = true;
                batch.RemoveRange(fetchCount, batch.Count - fetchCount);
            }

            var builtTimeline = TimelineLayoutEngine.Build(
                batch,
                TryGetCachedThumbnailOnly,
                gridWidth,
                isVietnamese,
                targetRowHeight);

            long anchorMediaId = (localTargetIndex >= 0 && localTargetIndex < batch.Count)
                ? batch[localTargetIndex].Id
                : (batch.Count > 0 ? batch[0].Id : 0);

            return (Items: batch, Timeline: builtTimeline, HasMore: hasMore, WindowStart: windowStart, AnchorId: anchorMediaId);
        }).ContinueWith(t =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (loadVersion != _mediaLoadVersion || _currentSection != section)
                    return;

                MediaLoadingOverlay.Visibility = Visibility.Collapsed;
                if (!t.IsCompletedSuccessfully)
                    return;

                var (items, builtTimeline, hasMore, winStart, anchorId) = t.Result;
                _loadedWindowStartOffset = winStart;
                _currentMediaItems = items;
                _hasMoreMediaItems = hasMore;

                Interlocked.Increment(ref _timelineGeneration);
                _lastLayoutWidth = gridWidth;
                _currentTimeline = builtTimeline;
                _timelineRows = builtTimeline.Rows;
                TimelineListBox.ItemsSource = _timelineRows;

                SyncTimelineSelectionVisuals();
                RenderScrubberMarkers();
                UpdateSectionCountAndBreakdownLabels();

                // Cuộn chính xác tới hàng chứa ảnh của mốc năm vừa nhảy (có sẵn vùng đệm phía trên để lướt lên!)
                if (winStart == 0 && localTargetIndex == 0)
                {
                    FindDescendantScrollViewer(TimelineListBox)?.ScrollToTop();
                }
                else
                {
                    ScrollTimelineToMediaId(anchorId);
                }

                if (_scrubberTotalCount > 0)
                    UpdateScrubberThumbPosition(Math.Clamp((double)clampedOffset / Math.Max(1, _scrubberTotalCount - 1), 0.0, 1.0));

                // Chuẩn bị sẵn Vùng Vàng ngay dưới năm vừa nhảy tới
                if (hasMore && _activePagedFetcher is not null)
                    ScheduleYellowZonePrefetch(loadVersion, section);
            });
        }, TaskScheduler.Default);
    }

    private double FindRowTopOffsetForMediaId(TimelineBuildResult timeline, long mediaId)
    {
        if (mediaId <= 0 || timeline.Rows.Count == 0)
            return 0;

        for (int i = 0; i < timeline.Rows.Count; i++)
        {
            var row = timeline.Rows[i];
            if (row.Kind != TimelineRowKind.MediaRow) continue;
            for (int j = 0; j < row.Tiles.Count; j++)
            {
                if (row.Tiles[j].Item.Id == mediaId)
                {
                    // Lùi lên tiêu đề Ngày / Năm ngay phía trên hàng ảnh đó nếu có để hiển thị đẹp
                    double top = row.CumulativeTopOffset;
                    if (i > 0 && timeline.Rows[i - 1].Kind == TimelineRowKind.DateHeader)
                        top = timeline.Rows[i - 1].CumulativeTopOffset;
                    if (i > 1 && timeline.Rows[i - 2].Kind == TimelineRowKind.YearHeader)
                        top = timeline.Rows[i - 2].CumulativeTopOffset;
                    return top;
                }
            }
        }
        return 0;
    }

    private void ScrollTimelineToMediaId(long mediaId)
    {
        double targetY = FindRowTopOffsetForMediaId(_currentTimeline, mediaId);
        var sv = FindDescendantScrollViewer(TimelineListBox);
        if (sv is not null)
        {
            sv.ScrollToVerticalOffset(targetY);
            // Đảm bảo sau khi WPF đo lại ExtentHeight của ItemsSource mới thì vị trí cuộn vẫn chuẩn xác
            Dispatcher.BeginInvoke(() =>
            {
                var sv2 = FindDescendantScrollViewer(TimelineListBox);
                sv2?.ScrollToVerticalOffset(targetY);
            }, DispatcherPriority.Loaded);
        }
    }

    /// <summary>
    /// v1.0.0: Nạp nối thêm ảnh ở PHÍA TRÊN khi người dùng lướt ngược lên (sau khi nhảy cóc xuống năm cũ),
    /// giữ nguyên toàn bộ ảnh đang xem và bù chính xác độ lệch cuộn để không bị giật hay mất ảnh!
    /// </summary>
    private void PrependPreviousMediaZoneAsync(int expectedLoadVersion, string expectedSection, int chunkSize)
    {
        var fetcher = _activePagedFetcher;
        if (fetcher is null || _loadedWindowStartOffset <= 0 || _isLoadingMoreMedia)
            return;

        if (_isAnimatingGridRemoval || _viewerRemovedIds.Count > 0) return;
        int mutation = _gridMutation;
        _isLoadingMoreMedia = true;
        int prevStart = Math.Max(0, _loadedWindowStartOffset - chunkSize);
        int countToFetch = _loadedWindowStartOffset - prevStart;
        if (countToFetch <= 0)
        {
            _isLoadingMoreMedia = false;
            return;
        }

        var currentSnapshot = new List<MediaItem>(_currentMediaItems);
        double gridWidth = TimelineListBox.ActualWidth;
        if (gridWidth < 200)
            gridWidth = Math.Max(700, ActualWidth - 330);
        bool isVietnamese = Strings.IsVietnamese;
        double targetRowHeight = _targetRowHeight;

        _ = Task.Run(() =>
        {
            var prevBatch = fetcher(countToFetch, prevStart);
            if (prevBatch.Count == 0)
                return (Combined: currentSnapshot, Timeline: (TimelineBuildResult?)null, NewStart: _loadedWindowStartOffset, Added: 0);

            var combined = new List<MediaItem>(prevBatch.Count + currentSnapshot.Count);
            combined.AddRange(prevBatch);
            combined.AddRange(currentSnapshot);

            var builtTimeline = TimelineLayoutEngine.Build(
                combined,
                TryGetCachedThumbnailOnly,
                gridWidth,
                isVietnamese,
                targetRowHeight);

            return (Combined: combined, Timeline: (TimelineBuildResult?)builtTimeline, NewStart: prevStart, Added: prevBatch.Count);
        }).ContinueWith(t =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _isLoadingMoreMedia = false;
                if (mutation != _gridMutation || !t.IsCompletedSuccessfully || expectedLoadVersion != _mediaLoadVersion || _currentSection != expectedSection)
                    return;

                var (combined, builtTimeline, newStart, added) = t.Result;
                if (added == 0 || builtTimeline is null)
                    return;

                var anchor = CaptureGridAnchor(keepTop: true);
                _loadedWindowStartOffset = newStart;
                _currentMediaItems = combined;
                Interlocked.Increment(ref _timelineGeneration);
                _lastLayoutWidth = gridWidth;
                _currentTimeline = builtTimeline;
                if (Math.Abs(TimelineListBox.ActualWidth - gridWidth) >= 2 || _targetRowHeight != targetRowHeight)
                    RebuildTimelineLayout(anchor);
                else
                {
                    ApplyGridRows(anchor);
                    RenderScrubberMarkers();
                }
                UpdateSectionCountAndBreakdownLabels();
            }, DispatcherPriority.Loaded);
        }, TaskScheduler.Default);
    }

    private void UpdateSectionCountAndBreakdownLabels()
    {
        bool hasExactTotals = _scrubberTotalCount > 0;
        if (hasExactTotals)
        {
            SectionCountLabel.Text = Strings.T($"{_scrubberTotalCount:N0} mục", $"{_scrubberTotalCount:N0} items");
        }
        else
        {
            string suffix = _hasMoreMediaItems ? "+" : string.Empty;
            SectionCountLabel.Text = Strings.T($"{_currentMediaItems.Count:N0}{suffix} mục", $"{_currentMediaItems.Count:N0}{suffix} items");
        }

        bool showBreakdown = _currentSection is not ("photos_only" or "videos" or "livephotos")
            && (hasExactTotals || _currentMediaItems.Count > 0);
        SectionBreakdownPanel.Visibility = showBreakdown ? Visibility.Visible : Visibility.Collapsed;
        if (showBreakdown)
        {
            int imgCount = hasExactTotals ? _scrubberTotalPhotos : _currentMediaItems.Count(m => m.MediaType == MediaKind.Image);
            int liveCount = hasExactTotals ? _scrubberTotalLivePhotos : _currentMediaItems.Count(m => m.MediaType == MediaKind.LivePhoto);
            int vidCount = hasExactTotals ? _scrubberTotalVideos : _currentMediaItems.Count(m => m.MediaType == MediaKind.Video);
            string bdSuffix = (!hasExactTotals && _hasMoreMediaItems) ? "+" : string.Empty;

            CountPhotosText.Text = Strings.T($"{imgCount:N0}{bdSuffix} ảnh", $"{imgCount:N0}{bdSuffix} photos");
            CountLiveText.Text = $"{liveCount:N0}{bdSuffix} Live Photos";
            CountVideosText.Text = Strings.T($"{vidCount:N0}{bdSuffix} video", $"{vidCount:N0}{bdSuffix} videos");
        }
    }

    private void ScheduleYellowZonePrefetch(int expectedLoadVersion, string expectedSection)
    {
        _ = Task.Run(async () =>
        {
            // Nhường 400ms đầu tiên cho thumbnail của Vùng Đỏ nạp xong trước
            try { await Task.Delay(400).ConfigureAwait(false); } catch { return; }
            _ = Dispatcher.BeginInvoke(() =>
            {
                if (expectedLoadVersion != _mediaLoadVersion || _currentSection != expectedSection)
                    return;
                if (_hasMoreMediaItems && !_isLoadingMoreMedia)
                    LoadMoreMediaZoneAsync(expectedLoadVersion, expectedSection, YellowZonePageSize);
            }, DispatcherPriority.Background);
        });
    }

    /// <summary>
    /// Nạp thêm dữ liệu Vùng Vàng (prefetch) hoặc Vùng Xanh (khi người dùng chủ động kéo xuống dưới),
    /// dựng layout ngoài UI thread và giữ nguyên vị trí cuộn hiện tại.
    /// </summary>
    private void LoadMoreMediaZoneAsync(int expectedLoadVersion, string expectedSection, int chunkSize)
    {
        var fetcher = _activePagedFetcher;
        if (fetcher is null || !_hasMoreMediaItems || _isLoadingMoreMedia)
            return;

        if (_isAnimatingGridRemoval || _viewerRemovedIds.Count > 0) return;
        int mutation = _gridMutation;
        _isLoadingMoreMedia = true;
        int currentOffset = _loadedWindowStartOffset + _currentMediaItems.Count;
        var baseSnapshot = new List<MediaItem>(_currentMediaItems);
        double gridWidth = TimelineListBox.ActualWidth;
        if (gridWidth < 200)
            gridWidth = Math.Max(700, ActualWidth - 330);
        bool isVietnamese = Strings.IsVietnamese;
        double targetRowHeight = _targetRowHeight;

        _ = Task.Run(() =>
        {
            var nextBatch = fetcher(chunkSize + 1, currentOffset);
            bool stillHasMore = false;
            if (nextBatch.Count > chunkSize)
            {
                stillHasMore = true;
                nextBatch.RemoveRange(chunkSize, nextBatch.Count - chunkSize);
            }

            if (nextBatch.Count == 0)
                return (Combined: baseSnapshot, Timeline: (TimelineBuildResult?)null, HasMore: false, Added: 0);

            var combined = new List<MediaItem>(baseSnapshot.Count + nextBatch.Count);
            combined.AddRange(baseSnapshot);
            combined.AddRange(nextBatch);

            var builtTimeline = TimelineLayoutEngine.Build(
                combined,
                TryGetCachedThumbnailOnly,
                gridWidth,
                isVietnamese,
                targetRowHeight);

            return (Combined: combined, Timeline: (TimelineBuildResult?)builtTimeline, HasMore: stillHasMore, Added: nextBatch.Count);
        }).ContinueWith(t =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _isLoadingMoreMedia = false;
                if (mutation != _gridMutation || !t.IsCompletedSuccessfully || expectedLoadVersion != _mediaLoadVersion || _currentSection != expectedSection)
                    return;

                var (combined, builtTimeline, stillHasMore, added) = t.Result;
                _hasMoreMediaItems = stillHasMore;
                if (!stillHasMore)
                    _activePagedFetcher = null;

                if (added == 0 || builtTimeline is null)
                {
                    UpdateSectionCountAndBreakdownLabels();
                    return;
                }

                var anchor = CaptureGridAnchor();
                _currentMediaItems = combined;
                Interlocked.Increment(ref _timelineGeneration);
                _lastLayoutWidth = gridWidth;
                _currentTimeline = builtTimeline;
                if (Math.Abs(TimelineListBox.ActualWidth - gridWidth) >= 2 || _targetRowHeight != targetRowHeight)
                    RebuildTimelineLayout(anchor);
                else
                {
                    ApplyGridRows(anchor);
                    RenderScrubberMarkers();
                }
                UpdateSectionCountAndBreakdownLabels();
                if (ViewerPlaylistPanel.Visibility == Visibility.Visible)
                    AppendNewItemsToViewerPlaylist();
            }, DispatcherPriority.Background);
        }, TaskScheduler.Default);
    }

    private static string FormatPlacesCountLabel(IReadOnlyList<PlaceGroup> groups)
    {
        int namedPlaces = groups.Count(g => g.PlaceKey != "__unknown_gps__");
        bool hasOtherGps = groups.Any(g => g.PlaceKey == "__unknown_gps__");
        if (namedPlaces > 0 && hasOtherGps)
            return Strings.T($"{namedPlaces} địa điểm • 1 nhóm GPS khác", $"{namedPlaces} place(s) • 1 other GPS group");
        if (namedPlaces > 0)
            return Strings.T($"{namedPlaces} địa điểm", $"{namedPlaces} place(s)");
        if (hasOtherGps)
            return Strings.T("1 nhóm tọa độ GPS khác", "1 other GPS group");
        return Strings.T("0 địa điểm", "0 places");
    }

    private void ConfigureEmptyStatePanel()
    {
        if (_currentMediaItems.Count > 0)
            return;

        _emptyStateIsFilterMismatch = false;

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

        bool isMediaListView = _currentSection is not ("albums" or "locked_albums")
            || _selectedAlbumId.HasValue
            || _selectedLockedAlbumId.HasValue;

        if (isMediaListView && HasActiveSearchOrFilters())
        {
            _emptyStateIsFilterMismatch = true;
            mainIcon = SymbolRegular.Filter24;
            secondaryIcon = SymbolRegular.Search24;
            badgeIcon = SymbolRegular.Dismiss16;
            accent = Color.FromRgb(100, 116, 139);
            title = Strings.T("Không tìm thấy mục nào phù hợp", "No matching items found");
            subtitle = Strings.T(
                "Bộ lọc hoặc từ khóa tìm kiếm hiện tại không khớp với ảnh/video nào trong danh sách này. Hãy thử đổi hoặc xóa bộ lọc.",
                "Your current search or filters don't match any photos or videos in this view. Try changing or clearing the filters.");
            primaryButtonText = Strings.T("Xóa bộ lọc & tìm kiếm", "Clear search & filters");
            primaryButtonIcon = SymbolRegular.Dismiss20;
            hint = string.Empty;
        }
        else switch (_currentSection)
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

            case "memories":
                mainIcon = SymbolRegular.Sparkle24;
                secondaryIcon = SymbolRegular.CalendarLtr24;
                badgeIcon = SymbolRegular.Heart16;
                accent = Color.FromRgb(245, 158, 11);
                title = Strings.T(
                    $"Chưa có kỷ niệm nào cho ngày {DateTime.Now:dd/MM}",
                    $"No memories for {DateTime.Now:MMM dd} yet");
                subtitle = string.Empty;
                hint = string.Empty;
                break;

            case "documents":
                mainIcon = SymbolRegular.Document24;
                secondaryIcon = SymbolRegular.DocumentText24;
                badgeIcon = _session.DocumentScanner.HasOcrModels ? SymbolRegular.Sparkle16 : SymbolRegular.Warning16;
                accent = _session.DocumentScanner.HasOcrModels ? Color.FromRgb(14, 165, 233) : Color.FromRgb(245, 158, 11);
                title = _session.DocumentScanner.HasOcrModels
                    ? Strings.T("Chưa có tài liệu nào", "No documents yet")
                    : Strings.T("Chưa có mô hình nhận diện văn bản (OCR)", "OCR models not installed");
                subtitle = _session.DocumentScanner.HasOcrModels
                    ? Strings.T(
                        "Bấm \"Quét OCR\" để tự động nhận diện giấy tờ, hóa đơn, CCCD, ghi chú và tìm kiếm chữ (Việt & Anh cả có dấu lẫn không dấu) — 100% Offline.",
                        "Click \"Scan OCR\" to detect receipts, IDs, and notes with offline Vietnamese & English full-text search.")
                    : Strings.T(
                        "Chưa thể quét tài liệu vì thiếu gói ngôn ngữ OCR. Hãy tải và đặt tệp vie.traineddata và eng.traineddata vào thư mục models/ocr/ trong kho, sau đó bấm Quét OCR.",
                        "Cannot scan documents yet because OCR language packs are missing. Place vie.traineddata and eng.traineddata into the vault's models/ocr/ folder, then run Scan OCR.");
                primaryButtonText = _session.DocumentScanner.HasOcrModels ? Strings.T("Quét OCR ngay", "Scan OCR now") : null;
                primaryButtonIcon = SymbolRegular.DocumentText20;
                if (!_session.DocumentScanner.HasOcrModels)
                    hint = string.Empty;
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
                primaryButtonText = Strings.T("Nhập thư mục", "Import Folder");
                primaryButtonIcon = SymbolRegular.FolderOpen20;
                break;

            case "people":
                mainIcon = SymbolRegular.People24;
                secondaryIcon = SymbolRegular.Person24;
                badgeIcon = _session.AiScanner.HasFaceModels ? SymbolRegular.Sparkle16 : SymbolRegular.Warning16;
                accent = _session.AiScanner.HasFaceModels ? Color.FromRgb(139, 92, 246) : Color.FromRgb(245, 158, 11);
                title = _session.AiScanner.HasFaceModels
                    ? Strings.T("Chưa có khuôn mặt nào được nhóm", "No people grouped yet")
                    : Strings.T("Chưa có mô hình nhận diện khuôn mặt", "Face AI models not installed");
                subtitle = _session.AiScanner.HasFaceModels
                    ? Strings.T(
                        "Bấm \"Quét AI ngay\" để nhận diện và gom nhóm khuôn mặt từ toàn bộ ảnh/video trong kho — xử lý 100% cục bộ bằng ONNX Runtime (DirectML/CPU).",
                        "Click \"Scan AI now\" to detect and group faces locally via ONNX Runtime (DirectML/CPU).")
                    : Strings.T(
                        "Chưa thể nhận diện khuôn mặt vì thiếu mô hình AI. Hãy đặt tệp det_500m.onnx và w600k_mbf.onnx (~16 MB) vào thư mục models/faces/ trong kho để bật Quét AI.",
                        "Cannot group people yet because face AI models are missing. Place det_500m.onnx and w600k_mbf.onnx (~16 MB) into models/faces/ to enable AI Scan.");
                primaryButtonText = _session.AiScanner.HasFaceModels ? Strings.T("Quét AI ngay", "Scan AI now") : null;
                primaryButtonIcon = SymbolRegular.Sparkle20;
                if (!_session.AiScanner.HasFaceModels)
                    hint = string.Empty;
                break;

            case "pets":
                mainIcon = SymbolRegular.AnimalCat24;
                secondaryIcon = SymbolRegular.Heart24;
                badgeIcon = _session.AiScanner.HasPetModels ? SymbolRegular.Sparkle16 : SymbolRegular.Warning16;
                accent = Color.FromRgb(245, 158, 11);
                title = _session.AiScanner.HasPetModels
                    ? Strings.T("Chưa tìm thấy ảnh thú cưng nào", "No pets found yet")
                    : Strings.T("Chưa có mô hình nhận diện thú cưng", "Pet detection model not installed");
                subtitle = _session.AiScanner.HasPetModels
                    ? Strings.T(
                        "Bấm \"Quét AI ngay\" để tự động phát hiện chó, mèo, chim và thú cưng trong ảnh/video bằng YOLOv8 Nano — 100% Offline, không gửi ảnh ra ngoài.",
                        "Click \"Scan AI now\" to detect dogs, cats, birds, and pets locally via YOLOv8 Nano — 100% offline.")
                    : Strings.T(
                        "Chưa thể quét ảnh thú cưng vì thiếu mô hình AI. Hãy đặt tệp yolov8n.onnx vào thư mục models/pets/ trong kho để bật tính năng Quét AI.",
                        "Cannot scan for pets yet because the AI model is missing. Place yolov8n.onnx into the vault's models/pets/ folder to enable AI Scan.");
                primaryButtonText = _session.AiScanner.HasPetModels ? Strings.T("Quét AI ngay", "Scan AI now") : null;
                primaryButtonIcon = SymbolRegular.Sparkle20;
                if (!_session.AiScanner.HasPetModels)
                    hint = string.Empty;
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
                mainIcon = SymbolRegular.Heart24;
                secondaryIcon = SymbolRegular.Image24;
                badgeIcon = SymbolRegular.Heart16;
                accent = Color.FromRgb(225, 29, 72);
                title = Strings.T("Chưa có mục yêu thích nào", "No favorites yet");
                subtitle = Strings.T(
                    "Nhấn biểu tượng trái tim khi xem ảnh/video, hoặc kéo thả tệp, thư mục, .zip, .rar trực tiếp vào đây để tự động đánh dấu Yêu thích.",
                    "Click the heart while viewing media, or drag & drop files, folders, .zip, or .rar directly here to auto-mark as Favorite.");
                hint = Strings.T("Tệp kéo thả vào đây vẫn được phân loại Năm/Quý bình thường và tự gắn nhãn Yêu thích (♥).", "Items dropped here are organized normally and automatically marked as favorites (♥).");
                break;

            case "locked_albums":
                mainIcon = SymbolRegular.LockClosed24;
                secondaryIcon = SymbolRegular.Book24;
                badgeIcon = SymbolRegular.LockClosed16;
                accent = Color.FromRgb(71, 85, 105);
                hint = Strings.T("Thả tệp lên thẻ album để nhập vào Folder và thêm vào album đó.", "Drop files on an album card to import into Folder and add to that album.");
                if (!_selectedLockedAlbumId.HasValue)
                {
                    title = Strings.T("Chưa có album khóa nào", "No locked albums yet");
                    subtitle = Strings.T(
                        "Tạo album để sắp xếp ảnh và video đã có trong Locked → Folder.",
                        "Create an album to organize media already in Locked → Folder.");
                    primaryButtonText = Strings.T("Tạo album khóa", "Create locked album");
                    primaryButtonIcon = SymbolRegular.Add20;
                }
                else
                {
                    var selectedLockedAlb = _albums.FirstOrDefault(a => a.Id == _selectedLockedAlbumId);
                    string albName = selectedLockedAlb?.Name ?? "Album Locked";
                    title = Strings.T($"Album khóa \"{albName}\" chưa có mục nào", $"Locked album \"{albName}\" is empty");
                    subtitle = Strings.T("Chọn ảnh và video có sẵn từ Locked → Folder hoặc kéo thả tệp mới vào đây.",
                        "Choose existing media from Locked → Folder or drop new files here.");
                    hint = Strings.T("Tệp mới sẽ vào Folder và tự động được thêm vào album này.",
                        "New files will be imported into Folder and added to this album.");
                    primaryButtonText = Strings.T("Thêm từ Folder", "Add from Folder");
                    primaryButtonIcon = SymbolRegular.LockClosed20;
                }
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
                    "Nhập ảnh, video từ thư mục máy tính, điện thoại hoặc gói Google Takeout (.zip) vào kho lưu trữ trên ổ cứng.",
                    "Import photos and videos from your PC, phone, or Google Takeout (.zip) into your vault.");
                primaryButtonText = Strings.T("Nhập thư mục", "Import Folder");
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
        EmptyStateSubtitle.Visibility = string.IsNullOrWhiteSpace(subtitle) ? Visibility.Collapsed : Visibility.Visible;
        EmptyStateHint.Text = hint;
        EmptyStateHint.Visibility = string.IsNullOrWhiteSpace(hint) ? Visibility.Collapsed : Visibility.Visible;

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

        // Tránh lặp cảnh báo thiếu mô hình AI/OCR giữa banner trên cùng và trạng thái rỗng ở giữa
        if (_currentSection == "people" && !_session.AiScanner.IsRunning && !_session.AiScanner.HasFaceModels)
            AiPeoplePetsBanner.Visibility = Visibility.Collapsed;
        else if (_currentSection == "pets" && !_session.AiScanner.IsRunning && !_session.AiScanner.HasPetModels)
            AiPeoplePetsBanner.Visibility = Visibility.Collapsed;
        else if (_currentSection == "documents" && !_session.DocumentScanner.IsRunning && !_session.DocumentScanner.HasOcrModels)
            AiPeoplePetsBanner.Visibility = Visibility.Collapsed;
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
            new("favorites", Strings.T("Yêu thích (Tự gắn dấu ♥)", "Favorites (Auto-favorite ♥)"), new ImportTargetContext(MarkAsFavorite: true)),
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

        if (_currentSection == "favorites")
            return new ImportTargetContext(MarkAsFavorite: true);

        bool locked = _currentSection is "locked" or "locked_albums";
        long? albumId = ActiveAlbumId;
        if (locked || albumId.HasValue)
            return new ImportTargetContext(albumId, _albums.FirstOrDefault(a => a.Id == albumId)?.Name, MarkAsLocked: locked);

        return null;
    }

    private void OnAddFromLibraryClick(object sender, RoutedEventArgs e)
    {
        if (_currentSection == "locked")
            OpenInAppPickerForLockedFolder();
        else if (_currentSection == "locked_albums" && _selectedLockedAlbumId.HasValue)
            OpenInAppPickerForCurrentLockedAlbum();
        else if (_currentSection == "albums" && _selectedAlbumId.HasValue)
            OpenInAppPickerForCurrentAlbum();
    }

    private void OnEmptyStatePrimaryClick(object sender, RoutedEventArgs e)
    {
        if (_emptyStateIsFilterMismatch)
        {
            _lastAppliedSearchQuery = string.Empty;
            SearchBox.Text = string.Empty;
            OnResetFiltersClick(sender, e);
            return;
        }

        switch (_currentSection)
        {
            case "albums" when _selectedAlbumId.HasValue:
                OpenInAppPickerForCurrentAlbum();
                break;
            case "locked_albums" when _selectedLockedAlbumId.HasValue:
                OpenInAppPickerForCurrentLockedAlbum();
                break;
            case "locked":
                OpenInAppPickerForLockedFolder();
                break;
            case "albums":
            case "locked_albums":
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

    private void OpenInAppPickerForLockedFolder()
    {
        var libraryItems = _session.Repository.QueryMedia(limit: 100_000);
        if (libraryItems.Count == 0)
        {
            StatusText.Text = Strings.T("Thư viện hiện chưa có ảnh/video nào để chuyển vào Locked Folder.", "Library has no media to move into Locked Folder.");
            return;
        }

        var dlg = new PickLibraryMediaDialog(
            title: Strings.T("Thêm ảnh/video vào Locked Folder", "Add media to Locked Folder"),
            subtitle: Strings.T("Chọn ảnh/video đang có trong Thư viện để ẩn riêng vào Locked Folder (không sao chép file)", "Pick existing library items to move into Locked Folder"),
            confirmLabelFormat: Strings.T("Chuyển vào Locked ({0})", "Move to Locked ({0})"),
            iconSymbol: SymbolRegular.LockClosed20,
            libraryItems: libraryItems,
            thumbLoader: LoadCachedThumbnailBitmap)
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true && dlg.SelectedMediaIds.Count > 0)
        {
            foreach (long id in dlg.SelectedMediaIds)
                _session.Repository.SetLocked(id, true);

            RefreshCurrentView();
            StatusText.Text = Strings.T(
                $"Đã chuyển {dlg.SelectedMediaIds.Count} mục từ Thư viện vào Locked Folder.",
                $"Moved {dlg.SelectedMediaIds.Count} item(s) to Locked Folder.");
        }
    }

    private void OpenInAppPickerForCurrentAlbum()
    {
        if (!_selectedAlbumId.HasValue) return;
        var alb = _albums.FirstOrDefault(a => a.Id == _selectedAlbumId.Value);
        string albName = alb?.Name ?? "Album";

        var existingInAlbum = _session.Repository.QueryMedia(albumId: _selectedAlbumId.Value, limit: 100_000)
            .Select(m => m.Id)
            .ToHashSet();
        var candidates = _session.Repository.QueryMedia(limit: 100_000)
            .Where(m => !existingInAlbum.Contains(m.Id))
            .ToList();

        if (candidates.Count == 0)
        {
            StatusText.Text = Strings.T($"Không còn ảnh/video mới nào trong Thư viện để thêm vào \"{albName}\".", $"No remaining items in Library to add to \"{albName}\".");
            return;
        }

        var dlg = new PickLibraryMediaDialog(
            title: Strings.T($"Thêm ảnh/video vào album \"{albName}\"", $"Add media to \"{albName}\""),
            subtitle: Strings.T("Chọn ảnh/video đang có trong Thư viện để gắn vào album (không tạo bản sao tốn dung lượng)", "Pick existing library items to link into this album"),
            confirmLabelFormat: Strings.T("Thêm vào album ({0})", "Add to album ({0})"),
            iconSymbol: SymbolRegular.ImageAdd20,
            libraryItems: candidates,
            thumbLoader: LoadCachedThumbnailBitmap)
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true && dlg.SelectedMediaIds.Count > 0)
        {
            foreach (long id in dlg.SelectedMediaIds)
                _session.Repository.AddMediaToAlbum(_selectedAlbumId.Value, id);

            RefreshCurrentView();
            StatusText.Text = Strings.T(
                $"Đã thêm {dlg.SelectedMediaIds.Count} mục từ Thư viện vào album \"{albName}\".",
                $"Added {dlg.SelectedMediaIds.Count} item(s) to \"{albName}\".");
        }
    }

    private void OpenInAppPickerForCurrentLockedAlbum()
    {
        if (!_selectedLockedAlbumId.HasValue) return;
        var alb = _albums.FirstOrDefault(a => a.Id == _selectedLockedAlbumId.Value);
        string albName = alb?.Name ?? "Album Locked";

        var existingInAlbum = _session.Repository.QueryMedia(onlyLocked: true, albumId: _selectedLockedAlbumId.Value, limit: int.MaxValue)
            .Select(m => m.Id)
            .ToHashSet();

        var candidates = _session.Repository.QueryMedia(onlyLocked: true, limit: int.MaxValue)
            .Where(m => !existingInAlbum.Contains(m.Id))
            .ToList();

        if (candidates.Count == 0)
        {
            StatusText.Text = Strings.T($"Không còn ảnh/video phù hợp để thêm vào album khóa \"{albName}\".", $"No remaining items to add to locked album \"{albName}\".");
            return;
        }

        var dlg = new PickLibraryMediaDialog(
            title: Strings.T($"Thêm ảnh/video vào album khóa \"{albName}\"", $"Add media to locked album \"{albName}\""),
            subtitle: Strings.T("Chọn ảnh/video từ Locked → Folder", "Pick media from Locked → Folder"),
            confirmLabelFormat: Strings.T("Thêm vào album ({0})", "Add to album ({0})"),
            iconSymbol: SymbolRegular.LockClosed20,
            libraryItems: candidates,
            thumbLoader: LoadCachedThumbnailBitmap)
        {
            Owner = this
        };

        if (dlg.ShowDialog() == true && dlg.SelectedMediaIds.Count > 0)
        {
            foreach (long id in dlg.SelectedMediaIds)
            {
                _session.Repository.AddMediaToAlbum(_selectedLockedAlbumId.Value, id);
            }

            RefreshCurrentView();
            StatusText.Text = Strings.T(
                $"Đã thêm {dlg.SelectedMediaIds.Count} mục vào album khóa \"{albName}\".",
                $"Added {dlg.SelectedMediaIds.Count} item(s) to \"{albName}\".");
        }
    }

    private void ImportFilesIntoCurrentContext()
    {
        var ctx = BuildCurrentImportTargetContext();
        string title = ctx switch
        {
            { MarkAsLocked: true, TargetAlbumName: not null } => Strings.T($"Nhập vào album khóa “{ctx.TargetAlbumName}”", $"Import into locked album “{ctx.TargetAlbumName}”"),
            { MarkAsLocked: true } => Strings.T("Chọn ảnh/video để nhập trực tiếp vào Locked Folder", "Select media to import into Locked Folder"),
            { MarkAsFavorite: true } => Strings.T("Chọn ảnh/video để nhập & đánh dấu Yêu thích (♥)", "Select media to import as Favorite (♥)"),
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
        bool createLocked = _currentSection == "locked_albums";

        var existingAlbums = _session.Repository.GetAlbums(isLocked: createLocked);
        var dlg = new ModernAlbumDialog(
            title: createLocked
                ? Strings.T("Tạo album khóa mới", "Create new locked album")
                : Strings.T("Tạo album mới", "Create new album"),
            prompt: createLocked
                ? Strings.T("Nhập tên album riêng tư (toàn bộ ảnh sẽ ẩn khỏi Thư viện & Tìm kiếm):", "Enter a private album name (all media stays hidden):")
                : Strings.T("Nhập tên album mới hoặc chọn nhanh gợi ý bên dưới:", "Enter a new album name or pick a suggestion:"),
            confirmButtonText: createLocked
                ? Strings.T("Tạo album khóa", "Create locked album")
                : Strings.T("Tạo album", "Create"),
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
                _session.Repository.CreateAlbumStrict(name, isLocked: createLocked);
                if (createLocked)
                {
                    _currentSection = "locked_albums";
                    _selectedLockedAlbumId = null;
                }
                else
                {
                    _currentSection = "albums";
                    _selectedAlbumId = null;
                }
                RefreshCurrentView();
                StatusText.Text = createLocked
                    ? Strings.T($"Đã tạo album khóa \"{name}\".", $"Created locked album \"{name}\".")
                    : Strings.T($"Đã tạo album \"{name}\".", $"Created album \"{name}\".");
            }
            catch (Exception ex)
            {
                ModernMessageDialog.ShowError(this, ex.Message);
            }
        }
    }

    private readonly record struct GridAnchor(long Id, double Top);
    private GridAnchor? _resizeAnchor;
    private int _resizeTimelineVersion;
    private bool _restoringGrid;
    private int _gridMutation;

    private GridAnchor? CaptureGridAnchor(HashSet<long>? removed = null, bool keepTop = false)
    {
        var scroll = FindDescendantScrollViewer(TimelineListBox);
        if (scroll == null || (!keepTop && scroll.VerticalOffset < 1)) return null;
        var visible = CollectViewportTimelineTiles()
            .Where(t => t.Position.Y + t.Border.ActualHeight > 0 && t.Position.Y < TimelineListBox.ActualHeight)
            .OrderBy(t => t.Position.Y).ThenBy(t => t.Position.X).ToList();
        foreach (var t in visible)
            if (removed?.Contains(t.Tile.Item.Id) != true)
                return new(t.Tile.Item.Id, t.Position.Y);

        // The entire viewport was selected. Prefer the next surviving item.
        if (visible.Count == 0 || removed == null) return null;
        var tiles = _currentTimeline.AllTilesInOrder;
        int index = tiles.FindIndex(t => t.Item.Id == visible[0].Tile.Item.Id);
        if (index < 0) return null;
        var neighbor = tiles.Skip(index).FirstOrDefault(t => !removed.Contains(t.Item.Id))
            ?? tiles.Take(index).LastOrDefault(t => !removed.Contains(t.Item.Id));
        return neighbor == null ? null : new(neighbor.Item.Id, 0);
    }

    // Pixel offsets alone drift because the virtualizing panel estimates unrealized rows.
    private void ApplyGridRows(GridAnchor? anchor)
    {
        _restoringGrid = true;
        try
        {
            _timelineRows = _currentTimeline.Rows;
            TimelineListBox.ItemsSource = _timelineRows;
            SyncTimelineSelectionVisuals();
            if (anchor is not { } point) return;
            var row = _timelineRows.FirstOrDefault(r => r.Tiles.Any(t => t.Item.Id == point.Id));
            var scroll = FindDescendantScrollViewer(TimelineListBox);
            if (row == null || scroll == null) return;
            TimelineListBox.UpdateLayout();
            TimelineListBox.ScrollIntoView(row);
            TimelineListBox.UpdateLayout();
            for (int pass = 0; pass < 3; pass++)
            {
                if (TimelineListBox.ItemContainerGenerator.ContainerFromItem(row) is not FrameworkElement container) break;
                double target = Math.Clamp(point.Top, 1 - container.ActualHeight, Math.Max(0, scroll.ViewportHeight - 1));
                double delta = container.TranslatePoint(new Point(), TimelineListBox).Y - target;
                if (Math.Abs(delta) < 0.75) break;
                scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset + delta, 0, scroll.ScrollableHeight));
                TimelineListBox.UpdateLayout();
            }
        }
        finally { _restoringGrid = false; }
    }

    private void RestoreTimelineScrollToAnchor(GridAnchor point)
    {
        var row = _timelineRows.FirstOrDefault(r => r.Tiles.Any(t => t.Item.Id == point.Id));
        var scroll = FindDescendantScrollViewer(TimelineListBox);
        if (row is null || scroll is null) return;
        _restoringGrid = true;
        try
        {
            TimelineListBox.UpdateLayout();
            TimelineListBox.ScrollIntoView(row);
            TimelineListBox.UpdateLayout();
            for (int pass = 0; pass < 3; pass++)
            {
                if (TimelineListBox.ItemContainerGenerator.ContainerFromItem(row) is not FrameworkElement container) break;
                double target = Math.Clamp(point.Top, 1 - container.ActualHeight, Math.Max(0, scroll.ViewportHeight - 1));
                double delta = container.TranslatePoint(new Point(), TimelineListBox).Y - target;
                if (Math.Abs(delta) < 0.75) break;
                scroll.ScrollToVerticalOffset(Math.Clamp(scroll.VerticalOffset + delta, 0, scroll.ScrollableHeight));
                TimelineListBox.UpdateLayout();
            }
        }
        finally { _restoringGrid = false; }
    }

    private void RebuildTimelineLayout(GridAnchor? anchor = null)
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

        ApplyGridRows(anchor);
        RenderScrubberMarkers();
    }

    private void MediaGridPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (MediaGridPanel.Visibility != Visibility.Visible || _currentMediaItems.Count == 0)
            return;

        if (Math.Abs(TimelineListBox.ActualWidth - _lastLayoutWidth) >= 2)
        {
            _resizeRebuildTimer.Stop();
            _resizeRebuildTimer.Start();
        }
    }

    private void TimelineTile_Loaded(object sender, RoutedEventArgs e)
    {
        // Loaded can arrive after the new tiles have already started sliding.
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

            // v1.0.0: Chống hại ổ đĩa khi cuộn chuột một mạch hoặc kéo Scrubber nhanh!
            // Nếu người dùng đang kéo Scrubber hoặc vừa cuộn tốc độ cao -> hoãn 120ms trước khi mở file đĩa;
            // ảnh nào bị lướt vút qua sẽ rời viewport (!tile.IsInViewport) và bị hủy hoàn toàn (0 lượt đọc đĩa thừa!).
            while (_isDraggingScrubber || (Environment.TickCount64 - Volatile.Read(ref _lastFastScrollTickMs)) < 120)
            {
                await Task.Delay(120).ConfigureAwait(false);
                if (gen != _timelineGeneration || !tile.IsInViewport)
                {
                    tile.ClearPendingRequestFlag();
                    return;
                }
            }

            await _thumbLoadConcurrency.WaitAsync();
            _session.BeginUiThumbnailLoad();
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
                        }, DispatcherPriority.Loaded);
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
                _session.EndUiThumbnailLoad();
                _thumbLoadConcurrency.Release();
            }
        });
    }

    private void TimelineTile_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border tileBorder)
            ResetTileVisualTransform(tileBorder);

        if (sender is FrameworkElement fe && fe.DataContext is TimelineTileViewModel tile)
        {
            tile.ReleaseThumbnail();
        }
    }

    // --- Smooth Viewport-Only Dissolve + FLIP Slide Animation Engine ---

    private static (ScaleTransform Scale, TranslateTransform Translate) EnsureTileTransforms(Border tileBorder)
    {
        if (tileBorder.RenderTransform is TransformGroup tg &&
            tg.Children.Count >= 2 &&
            tg.Children[0] is ScaleTransform sc &&
            tg.Children[1] is TranslateTransform tr &&
            !sc.IsFrozen && !tr.IsFrozen)
        {
            return (sc, tr);
        }

        var scale = new ScaleTransform(1.0, 1.0);
        var translate = new TranslateTransform(0.0, 0.0);
        var group = new TransformGroup();
        group.Children.Add(scale);
        group.Children.Add(translate);
        tileBorder.RenderTransformOrigin = new Point(0.5, 0.5);
        tileBorder.RenderTransform = group;
        return (scale, translate);
    }

    private static void ResetTileVisualTransform(Border tileBorder)
    {
        tileBorder.BeginAnimation(OpacityProperty, null);
        tileBorder.Opacity = 1.0;
        tileBorder.IsHitTestVisible = true;

        if (tileBorder.RenderTransform is TransformGroup tg &&
            tg.Children.Count >= 2 &&
            tg.Children[0] is ScaleTransform sc &&
            tg.Children[1] is TranslateTransform tr &&
            !sc.IsFrozen && !tr.IsFrozen)
        {
            sc.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            sc.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            sc.ScaleX = 1.0;
            sc.ScaleY = 1.0;

            tr.BeginAnimation(TranslateTransform.XProperty, null);
            tr.BeginAnimation(TranslateTransform.YProperty, null);
            tr.X = 0.0;
            tr.Y = 0.0;
        }
    }

    private List<(Border Border, TimelineTileViewModel Tile, Point Position)> CollectViewportTimelineTiles(
        bool includeRealized = false,
        Dictionary<(int Year, DateOnly? Date), ListBoxItem>? headers = null)
    {
        var result = new List<(Border, TimelineTileViewModel, Point)>();
        if (MediaGridPanel.Visibility != Visibility.Visible || TimelineListBox.ActualHeight <= 1)
            return result;

        double viewportH = TimelineListBox.ActualHeight;


        void Walk(DependencyObject parent)
        {
            int count = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is ListBoxItem { DataContext: TimelineRowViewModel row } item &&
                    row.Kind != TimelineRowKind.MediaRow)
                {
                    if (headers != null && item.IsVisible && item.ActualHeight > 0)
                    {
                        double y = item.TranslatePoint(new Point(), TimelineListBox).Y;
                        if (includeRealized || (y + item.ActualHeight > 0 && y < viewportH))
                            headers[(row.Year, row.DateKey)] = item;
                    }
                    continue;
                }
                if (child is Border b && b.Name == "TileOuterBorder" && b.DataContext is TimelineTileViewModel tile)
                {
                    if (b.IsVisible && b.ActualWidth > 1 && b.ActualHeight > 1)
                    {
                        try
                        {
                            Point pos = b.TranslatePoint(new Point(0, 0), TimelineListBox);
                            if (includeRealized || (pos.Y + b.ActualHeight > 0 && pos.Y < viewportH))
                            {
                                result.Add((b, tile, pos));
                            }
                        }
                        catch { }
                    }
                    continue; // Không cần duyệt sâu vào trong nội dung của ô ảnh
                }
                Walk(child);
            }
        }

        Walk(TimelineListBox);
        return result;
    }

    private void UpdateTimelineHeaderStatsInPlace()
    {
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
    }

    private static void ClearRecycledHeaderMotion(object sender, DependencyPropertyChangedEventArgs args)
    {
        var item = (ListBoxItem)sender;
        item.DataContextChanged -= ClearRecycledHeaderMotion;
        item.ClearValue(RenderTransformProperty);
    }

    private async Task AnimateRemoveFromCurrentTimelineAsync(
        IReadOnlyList<MediaItem> itemsToRemove,
        Func<Task> mutationWorkAsync,
        string completedStatusText,
        bool refreshDuplicateBadge = false,
        bool refreshDriveCard = false)
    {
        if (itemsToRemove.Count == 0 || _isAnimatingGridRemoval)
            return;

        _isAnimatingGridRemoval = true;
        var exitingBorders = new List<Border>();
        try
        {
            var removeIds = new HashSet<long>(itemsToRemove.Select(m => m.Id));
            int nav = _navVersion;
            int version = _mediaLoadVersion;
            _gridMutation++;
            _resizeRebuildTimer.Stop();
            foreach (var (border, tile, _) in CollectViewportTimelineTiles())
                if (removeIds.Contains(tile.Item.Id))
                    exitingBorders.Add(border);

            Task dbTask = Task.Run(mutationWorkAsync);

            if (exitingBorders.Count > 0)
            {
                var fadeEase = new SineEase { EasingMode = EasingMode.EaseInOut };
                var fadeDur = TimeSpan.FromMilliseconds(170);

                foreach (var b in exitingBorders)
                {
                    b.IsHitTestVisible = false;
                    var (scale, translate) = EnsureTileTransforms(b);

                    b.BeginAnimation(OpacityProperty, new DoubleAnimation(1.0, 0.0, fadeDur) { EasingFunction = fadeEase });
                    scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.94, fadeDur) { EasingFunction = fadeEase });
                    scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.94, fadeDur) { EasingFunction = fadeEase });
                    translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0.0, 8.0, fadeDur) { EasingFunction = fadeEase });
                }

                await Task.WhenAll(dbTask, Task.Delay(fadeDur));
            }
            else
            {
                await dbTask;
            }

            _timelineViewCache.Clear();
            if (nav != _navVersion || version != _mediaLoadVersion) return;
            // Recycled borders must be neutral before measuring the new layout.
            foreach (var border in exitingBorders) ResetTileVisualTransform(border);
            exitingBorders.Clear();
            // Sample after the disk operation so a scroll during the fade is respected.
            // Read the existing virtualization cache without realizing additional rows.
            var oldHeaders = new Dictionary<(int Year, DateOnly? Date), ListBoxItem>();
            var before = CollectViewportTimelineTiles(includeRealized: true, headers: oldHeaders);
            var headerTops = oldHeaders.ToDictionary(pair => pair.Key,
                pair => pair.Value.TranslatePoint(new Point(), TimelineListBox).Y);
            var beforePositions = new Dictionary<long, Rect>();
            foreach (var (border, tile, pos) in before)
                if (!removeIds.Contains(tile.Item.Id))
                    beforePositions[tile.Item.Id] = new Rect(pos, border.RenderSize);

            var anchor = CaptureGridAnchor(removeIds);
            // If the first visible row disappears, its replacement must fill that slot.
            if (anchor is { } survivor)
            {
                var firstTop = before.Where(t => t.Position.Y + t.Border.ActualHeight > 0 &&
                        t.Position.Y < TimelineListBox.ActualHeight)
                    .Select(t => t.Position.Y).DefaultIfEmpty(survivor.Top).Min();
                anchor = survivor with { Top = Math.Min(firstTop, survivor.Top) };
            }
            _currentMediaItems.RemoveAll(m => removeIds.Contains(m.Id));
            _selectedMediaIds.Clear();
            _lastSelectedMediaId = null;
            UpdateTimelineHeaderStatsInPlace();
            RebuildTimelineLayout(anchor);
            TimelineListBox.UpdateLayout();

            if (before.Count > 0 && _currentMediaItems.Count > 0)
            {
                var headers = new Dictionary<(int Year, DateOnly? Date), ListBoxItem>();
                var visibleAfter = CollectViewportTimelineTiles(headers: headers);
                var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
                var duration = TimeSpan.FromMilliseconds(340);
                DoubleAnimation Slide(double from, double to = 0) =>
                    new(from, to, duration) { EasingFunction = ease, FillBehavior = FillBehavior.Stop };

                // Keep rows beyond the cache together as they enter through the bottom edge.
                double incomingOffset = 0;
                foreach (var (border, tile, pos) in visibleAfter)
                {
                    if (!beforePositions.ContainsKey(tile.Item.Id))
                        incomingOffset = Math.Max(incomingOffset, TimelineListBox.ActualHeight - pos.Y);
                }
                foreach (var (key, header) in headers)
                {
                    if (!headerTops.ContainsKey(key))
                        incomingOffset = Math.Max(incomingOffset, TimelineListBox.ActualHeight -
                            header.TranslatePoint(new Point(), TimelineListBox).Y);
                }
                foreach (var (key, header) in headers)
                {
                    double dy = headerTops.TryGetValue(key, out double oldY)
                        ? oldY - header.TranslatePoint(new Point(), TimelineListBox).Y : incomingOffset;
                    if (Math.Abs(dy) < .5) continue;
                    var motion = new TranslateTransform();
                    header.DataContextChanged -= ClearRecycledHeaderMotion;
                    header.DataContextChanged += ClearRecycledHeaderMotion;
                    header.RenderTransform = motion;
                    motion.BeginAnimation(TranslateTransform.YProperty, Slide(dy));
                }
                foreach (var (border, tile, pos) in visibleAfter)
                {
                    var old = beforePositions.TryGetValue(tile.Item.Id, out var bounds)
                        ? bounds : new Rect(pos.X, pos.Y + incomingOffset, border.ActualWidth, border.ActualHeight);
                    // The tile scales about its centre. Preserve its full displacement even
                    // when an entire row or a wide contiguous selection disappears.
                    double dx = old.X - pos.X + (old.Width - border.ActualWidth) / 2;
                    double dy = old.Y - pos.Y + (old.Height - border.ActualHeight) / 2;
                    var (scale, translate) = EnsureTileTransforms(border);
                    if (Math.Abs(old.Width - border.ActualWidth) >= .5)
                        scale.BeginAnimation(ScaleTransform.ScaleXProperty, Slide(old.Width / border.ActualWidth, 1));
                    if (Math.Abs(old.Height - border.ActualHeight) >= .5)
                        scale.BeginAnimation(ScaleTransform.ScaleYProperty, Slide(old.Height / border.ActualHeight, 1));
                    if (Math.Abs(dx) >= .5) translate.BeginAnimation(TranslateTransform.XProperty, Slide(dx));
                    if (Math.Abs(dy) >= .5) translate.BeginAnimation(TranslateTransform.YProperty, Slide(dy));
                }
            }

            StatusText.Text = completedStatusText;
            if (refreshDuplicateBadge)
                UpdateDuplicateBadge();
            if (refreshDriveCard)
                UpdateSidebarDriveCard(force: true);
        }
        finally
        {
            foreach (var b in exitingBorders)
                if (!b.IsHitTestVisible) ResetTileVisualTransform(b);
            _isAnimatingGridRemoval = false;
            if (MediaGridPanel.IsVisible && Math.Abs(TimelineListBox.ActualWidth - _lastLayoutWidth) >= 2)
                _resizeRebuildTimer.Start();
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

            if (ActiveAlbumId.HasValue)
            {
                BtnBulkDismiss.Content = Strings.T("Loại khỏi album", "Remove from album");
                BtnBulkDismiss.ToolTip = Strings.T("Giữ nguyên tệp gốc và các album khác", "Keep originals and other albums unchanged");
                BtnBulkDismiss.Visibility = Visibility.Visible;
            }
            else if (_currentSection == "screenshots")
            {
                BtnBulkDismiss.Content = Strings.T("Không phải ảnh chụp màn hình", "Not a screenshot");
                BtnBulkDismiss.ToolTip = Strings.T("Gỡ khỏi Screenshots và giữ ảnh trong Thư viện", "Remove from Screenshots and keep in Library");
                BtnBulkDismiss.Visibility = Visibility.Visible;
            }
            else if (_currentSection == "people" && _selectedPersonId.HasValue)
            {
                BtnBulkDismiss.Content = Strings.T("Gỡ khỏi người", "Remove from person");
                BtnBulkDismiss.ToolTip = Strings.T("Gỡ ảnh nhận nhầm khỏi nhóm người này (không xóa ảnh gốc)", "Unlink misclassified photo(s) from this person");
                BtnBulkDismiss.Visibility = Visibility.Visible;
            }
            else if (_currentSection == "pets")
            {
                BtnBulkDismiss.Content = Strings.T("Không phải thú cưng", "Not a pet");
                BtnBulkDismiss.ToolTip = Strings.T("Ẩn ảnh nhận nhầm khỏi mục Thú cưng (không xóa ảnh gốc)", "Dismiss false positive from Pets");
                BtnBulkDismiss.Visibility = Visibility.Visible;
            }
            else if (_currentSection == "documents")
            {
                BtnBulkDismiss.Content = Strings.T("Không phải tài liệu", "Not a document");
                BtnBulkDismiss.ToolTip = Strings.T("Gỡ ảnh khỏi mục Tài liệu (giữ nguyên văn bản OCR & ảnh gốc)", "Remove from Documents (keeps original & OCR text)");
                BtnBulkDismiss.Visibility = Visibility.Visible;
            }
            else
            {
                BtnBulkDismiss.Visibility = Visibility.Collapsed;
            }

            bool inTrash = _currentSection == "trash";
            bool inLocked = _currentSection is "locked" or "locked_albums";

            // Trong Thùng rác chỉ để lại đúng 3 nút: Tải xuống, Khôi phục, Xóa vĩnh viễn
            UpdateBulkSendToPhoneVisibility();
            BtnBulkAddAlbum.Content = inLocked ? LockedAlbumActionText : Strings.T("Thêm album", "Add to album");
            BtnBulkShareLan.Visibility = (inTrash || inLocked) ? Visibility.Collapsed : Visibility.Visible;
            BtnBulkShareLan.Visibility = (inTrash || inLocked) ? Visibility.Collapsed : Visibility.Visible;
            BtnBulkAddAlbum.Visibility = inTrash ? Visibility.Collapsed : Visibility.Visible;
            BtnBulkFav.Visibility = (inTrash || inLocked) ? Visibility.Collapsed : Visibility.Visible;
            BtnBulkArchive.Visibility = (inTrash || inLocked) ? Visibility.Collapsed : Visibility.Visible;
            BtnBulkLock.Visibility = inTrash ? Visibility.Collapsed : Visibility.Visible;
            BtnBulkDeletePermanent.Visibility = inTrash ? Visibility.Visible : Visibility.Collapsed;


            BtnBulkTrash.Content = inTrash ? Strings.T("Khôi phục", "Restore") : Strings.T("Xóa", "Delete");
            BtnBulkTrash.Icon = new SymbolIcon(inTrash ? SymbolRegular.ArrowUndo20 : SymbolRegular.Delete20);
            BtnBulkTrash.Foreground = new SolidColorBrush(inTrash ? Color.FromRgb(21, 128, 61) : Color.FromRgb(220, 38, 38));
            BtnBulkTrash.Background = new SolidColorBrush(inTrash ? Color.FromRgb(240, 253, 244) : Color.FromRgb(254, 242, 242));
            BtnBulkTrash.BorderBrush = new SolidColorBrush(inTrash ? Color.FromRgb(187, 247, 208) : Color.FromRgb(254, 202, 202));
            BtnBulkTrash.ToolTip = inTrash
                ? Strings.T("Khôi phục các mục đã chọn về Thư viện", "Restore selected items to Library")
                : Strings.T("Chuyển vào Thùng rác (Delete)", "Move to Trash (Delete)");

            BtnBulkArchive.Content = _currentSection == "archive"
                ? Strings.T("Bỏ lưu trữ", "Unarchive")
                : Strings.T("Lưu trữ", "Archive");

            BtnBulkLock.Content = _currentSection is "locked" or "locked_albums"
                ? Strings.T("Bỏ khóa", "Unlock")
                : Strings.T("Khóa", "Lock");

            BtnBulkLock.ToolTip = BtnBulkLock.Content;
            BtnBulkLock.Icon = new SymbolIcon(inLocked ? SymbolRegular.LockOpen20 : SymbolRegular.LockClosed20);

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

    private static string LockedAlbumActionText => Strings.T("Thêm vào album khóa", "Add to locked album");

    private void OnBulkAddToAlbumClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedMediaItems();
        if (selected.Count == 0) return;

        bool locked = _currentSection is "locked" or "locked_albums";
        var existingAlbums = _session.Repository.GetAlbums(isLocked: locked);
        var dlg = new ModernAlbumDialog(
            title: locked ? LockedAlbumActionText : Strings.T($"Thêm {selected.Count} mục vào album", $"Add {selected.Count} items to album"),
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
            long albumId;
            try { albumId = _session.Repository.GetOrCreateAlbum(albumName, isLocked: locked); }
            catch (InvalidOperationException ex)
            {
                ModernMessageDialog.ShowError(this, ex.Message);
                return;
            }
            foreach (var item in selected)
                _session.Repository.AddMediaToAlbum(albumId, item.Id);

            ClearSelection();
            StatusText.Text = Strings.T(
                $"Đã thêm {selected.Count} mục vào album \"{albumName}\".",
                $"Added {selected.Count} items to album \"{albumName}\".");
        }
    }

    private int _bulkCopyFlashVersion;

    private async void OnBulkCopyClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedMediaItems();
        if (selected.Count == 0)
            return;

        try
        {
            var files = new System.Collections.Specialized.StringCollection();
            foreach (var item in selected)
            {
                string full = _session.Paths.ToFullPath(item.RelativePath);
                if (File.Exists(full))
                    files.Add(full);
            }

            if (files.Count == 0)
            {
                StatusText.Text = Strings.T("Không tìm thấy tệp gốc để sao chép.", "No original files found to copy.");
                return;
            }

            var data = new DataObject();
            data.SetFileDropList(files);

            // Nếu chỉ chọn 1 ảnh duy nhất, đính kèm thêm Bitmap để dán được cả vào Paint/Word/v.v.
            if (selected.Count == 1 && selected[0].MediaType != MediaKind.Video)
            {
                string singlePath = files[0]!;
                var bmp = await Task.Run(() => DecodeHighResImageFast(singlePath));
                if (_isWindowClosing) return;
                if (bmp is not null)
                    data.SetImage(bmp);
            }

            Exception? lastErr = null;
            bool copied = false;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    Clipboard.SetDataObject(data, true);
                    copied = true;
                    break;
                }
                catch (Exception ex)
                {
                    lastErr = ex;
                    await Task.Delay(45);
                }
            }

            if (!copied)
            {
                StatusText.Text = Strings.T($"Không thể truy cập khay nhớ tạm: {lastErr?.Message}", $"Clipboard busy: {lastErr?.Message}");
                return;
            }

            StatusText.Text = Strings.T(
                $"Đã sao chép {files.Count:N0} mục vào khay nhớ tạm — nhấn Ctrl+V để dán vào Zalo, Messenger, Explorer...",
                $"Copied {files.Count:N0} item(s) to clipboard — press Ctrl+V to paste anywhere.");

            int flashVer = Interlocked.Increment(ref _bulkCopyFlashVersion);
            IconBulkCopy.Symbol = SymbolRegular.Checkmark20;
            IconBulkCopy.Foreground = new SolidColorBrush(Color.FromRgb(22, 163, 74));
            await Task.Delay(1300);
            if (!_isWindowClosing && flashVer == _bulkCopyFlashVersion)
            {
                IconBulkCopy.Symbol = SymbolRegular.Copy20;
                IconBulkCopy.Foreground = new SolidColorBrush(Color.FromRgb(37, 99, 235));
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = Strings.T($"Lỗi sao chép: {ex.Message}", $"Copy failed: {ex.Message}");
        }
    }

    private async void OnBulkDownloadClick(object sender, RoutedEventArgs e)
        => await DownloadMediaAsync(GetSelectedMediaItems(), clearSelection: true);

    private async Task DownloadMediaAsync(List<MediaItem> selected, bool clearSelection = false)
    {
        if (selected.Count == 0) return;

        var dlg = new OpenFolderDialog
        {
            Title = Strings.T($"Chọn thư mục trên máy tính để tải {selected.Count} tệp gốc về", $"Choose folder to export {selected.Count} original files")
        };

        if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FolderName))
            return;

        string targetFolder = dlg.FolderName;
        int copied = 0;
        int liveCompanionCount = 0;
        int failed = 0;

        StatusText.Text = Strings.T($"Đang tải {selected.Count} tệp gốc về máy...", $"Exporting {selected.Count} original files...");
        await Task.Run(() =>
        {
            foreach (var item in selected)
            {
                try
                {
                    string baseName = Path.GetFileNameWithoutExtension(item.OriginalFileName);
                    string ext = Path.GetExtension(item.OriginalFileName);
                    string? liveExt = !string.IsNullOrWhiteSpace(item.LiveVideoRelativePath)
                        ? Path.GetExtension(item.LiveVideoRelativePath)
                        : null;

                    string dest = Path.Combine(targetFolder, item.OriginalFileName);
                    int suffix = 1;
                    while (File.Exists(dest)
                           || (!string.IsNullOrEmpty(liveExt) && File.Exists(Path.Combine(targetFolder, $"{Path.GetFileNameWithoutExtension(dest)}{liveExt}"))))
                    {
                        dest = Path.Combine(targetFolder, $"{baseName}_{suffix++}{ext}");
                    }

                    var (_, liveDest) = _session.ExportMediaItem(item, dest, overwrite: false);
                    copied++;
                    if (liveDest is not null)
                        liveCompanionCount++;
                }
                catch
                {
                    failed++;
                }
            }
        });

        if (clearSelection) ClearSelection();
        string liveNote = liveCompanionCount > 0
            ? Strings.T($" (kèm {liveCompanionCount} video Live Photo)", $" (including {liveCompanionCount} Live Photo video(s))")
            : string.Empty;
        StatusText.Text = failed == 0
            ? Strings.T($"Đã tải xuống thành công {copied} mục{liveNote} vào {targetFolder}.", $"Exported {copied} item(s){liveNote} to {targetFolder}.")
            : Strings.T($"Đã tải xuống {copied} mục{liveNote} ({failed} lỗi).", $"Exported {copied} item(s){liveNote} ({failed} failed).");

        ModernMessageDialog.ShowInfo(
            owner: this,
            title: Strings.T("Tải xuống — LocalVault", "Export — LocalVault"),
            headline: Strings.T(
                $"Đã tải thành công {copied}/{selected.Count} tệp nguyên bản!",
                $"Successfully exported {copied}/{selected.Count} original file(s)!"),
            bullets: new[]
            {
                new ModernDialogBullet(SymbolRegular.FolderOpen20, Color.FromRgb(37, 99, 235), targetFolder)
            },
            kind: failed == 0 ? ModernDialogKind.Success : ModernDialogKind.Warning,
            okText: Strings.T("Đóng", "Close"));
    }

    private async void OnBulkFavoriteClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedMediaItems();
        if (selected.Count == 0) return;

        bool targetFav = !selected.All(m => m.IsFavorite);
        string statusMsg = targetFav
            ? Strings.T($"Đã đánh dấu yêu thích {selected.Count} mục.", $"Marked {selected.Count} items as favorite.")
            : Strings.T($"Đã bỏ yêu thích {selected.Count} mục.", $"Removed {selected.Count} items from favorites.");

        // Nếu đang ở tab Yêu thích và bấm bỏ yêu thích -> làm mờ & trượt mượt khỏi danh sách
        if (_currentSection == "favorites" && !targetFav)
        {
            await AnimateRemoveFromCurrentTimelineAsync(
                selected,
                () =>
                {
                    foreach (var item in selected)
                        _session.Repository.SetFavorite(item.Id, false);
                    return Task.CompletedTask;
                },
                statusMsg);
            return;
        }

        // Ở các màn khác: cập nhật trực tiếp biểu tượng ♥ tại chỗ, không giật lưới!
        var selectedIds = new HashSet<long>(selected.Select(m => m.Id));
        foreach (var item in selected)
            item.IsFavorite = targetFav;

        foreach (var row in _timelineRows)
        {
            foreach (var tile in row.Tiles)
            {
                if (selectedIds.Contains(tile.Item.Id))
                    tile.NotifyFavoriteChanged();
            }
        }

        ClearSelection();
        StatusText.Text = statusMsg;
        _ = Task.Run(() =>
        {
            foreach (var item in selected)
                _session.Repository.SetFavorite(item.Id, targetFav);
        });
    }

    private async void OnBulkArchiveClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedMediaItems();
        if (selected.Count == 0) return;

        bool targetArchive = _currentSection != "archive";
        string statusMsg = targetArchive
            ? Strings.T($"Đã lưu trữ {selected.Count} mục.", $"Archived {selected.Count} items.")
            : Strings.T($"Đã bỏ lưu trữ {selected.Count} mục.", $"Unarchived {selected.Count} items.");

        await AnimateRemoveFromCurrentTimelineAsync(
            selected,
            () =>
            {
                foreach (var item in selected)
                    _session.Repository.SetArchived(item.Id, targetArchive);
                return Task.CompletedTask;
            },
            statusMsg);
    }

    private async void OnBulkLockClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedMediaItems();
        if (selected.Count == 0) return;

        bool targetLock = _currentSection is not ("locked" or "locked_albums");
        string statusMsg = targetLock
            ? Strings.T($"Đã chuyển {selected.Count} mục vào Locked Folder.", $"Moved {selected.Count} items to Locked Folder.")
            : Strings.T($"Đã đưa {selected.Count} mục ra khỏi Locked Folder.", $"Removed {selected.Count} items from Locked Folder.");

        await AnimateRemoveFromCurrentTimelineAsync(
            selected,
            () =>
            {
                foreach (var item in selected)
                    _session.Repository.SetLocked(item.Id, targetLock);
                _session.SemanticSearch.InvalidateCache();
                return Task.CompletedTask;
            },
            statusMsg,
            refreshDuplicateBadge: true);
    }

    private async void OnBulkTrashClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedMediaItems();
        if (selected.Count == 0) return;

        bool restore = _currentSection == "trash";
        string statusMsg = restore
            ? Strings.T($"Đã khôi phục {selected.Count} mục khỏi Thùng rác.", $"Restored {selected.Count} items from Trash.")
            : Strings.T($"Đã chuyển {selected.Count} mục vào Thùng rác.", $"Moved {selected.Count} items to Trash.");

        await AnimateRemoveFromCurrentTimelineAsync(
            selected,
            () =>
            {
                foreach (var item in selected)
                {
                    if (restore)
                        _session.Repository.RestoreFromTrash(item.Id);
                    else
                        _session.Repository.MoveToTrash(item.Id);
                }
                _session.SemanticSearch.InvalidateCache();
                return Task.CompletedTask;
            },
            statusMsg,
            refreshDuplicateBadge: true);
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

        // Vẽ các nhãn Năm (2026, 2025, 2024... 2017) — ưu tiên Khung xương Năm đầy đủ để nhảy cóc không cần tải dữ liệu trung gian!
        double lastLabelY = -100;
        if (_scrubberYearBuckets.Count > 0 && _scrubberTotalCount > 0)
        {
            int lastEmittedYear = -1;
            for (int i = 0; i < _scrubberYearBuckets.Count; i++)
            {
                var bucket = _scrubberYearBuckets[i];
                if (bucket.Year <= 0 || bucket.Year == lastEmittedYear) continue;
                lastEmittedYear = bucket.Year;
                double normY = Math.Clamp((double)bucket.StartOffset / Math.Max(1, _scrubberTotalCount), 0.0, 0.96);
                double y = 12 + normY * Math.Max(10, trackHeight - 36);
                if (y - lastLabelY < 24)
                    continue;

                var yearText = new TextBlock
                {
                    Text = bucket.Year.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    FontSize = 11,
                    FontWeight = i == 0 ? FontWeights.Bold : FontWeights.Medium,
                    Opacity = i == 0 ? 0.92 : 0.72,
                    Foreground = Foreground
                };
                Canvas.SetLeft(yearText, 6);
                Canvas.SetTop(yearText, y - 4);
                ScrubberMarkersCanvas.Children.Add(yearText);
                lastLabelY = y;
            }
        }
        else
        {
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
    }

    private void TimelineListBox_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_restoringGrid || _isAnimatingGridRemoval || _currentTimeline.Rows.Count == 0)
            return;

        // Ghi nhận tốc độ cuộn nhanh để tạm hoãn đọc thumbnail từ ổ đĩa cho các ảnh đang lướt vút qua
        if (Math.Abs(e.VerticalChange) >= 120)
            Volatile.Write(ref _lastFastScrollTickMs, Environment.TickCount64);

        double maxScroll = Math.Max(1.0, e.ExtentHeight - e.ViewportHeight);
        double localRatio = Math.Clamp(e.VerticalOffset / maxScroll, 0.0, 1.0);
        double displayRatio = localRatio;
        if (_scrubberTotalCount > 0 && _currentMediaItems.Count > 0)
        {
            double approxGlobalIdx = _loadedWindowStartOffset + localRatio * Math.Max(0, _currentMediaItems.Count - 1);
            displayRatio = Math.Clamp(approxGlobalIdx / Math.Max(1, _scrubberTotalCount - 1), 0.0, 1.0);
        }
        UpdateScrubberThumbPosition(displayRatio);

        // Nếu đang ở giữa kho (sau khi nhảy cóc xuống năm cũ) và người dùng lướt ngược lên gần mép trên ->
        // NỐI THÊM ảnh phía trên (Prepend) và giữ nguyên khung hình hiện tại (không giật, không mất ảnh!)
        if (_loadedWindowStartOffset > 0 && e.VerticalChange < 0 && !_isLoadingMoreMedia)
        {
            if (e.VerticalOffset <= Math.Max(650.0, e.ViewportHeight * 1.6))
            {
                PrependPreviousMediaZoneAsync(_mediaLoadVersion, _currentSection, YellowZonePageSize);
            }
        }

        // VÙNG XANH (Priority 2 - On-demand): Khi người dùng chủ động kéo xuống gần cuối vùng đã tải -> nạp tiếp lô kế tiếp
        if (_hasMoreMediaItems && !_isLoadingMoreMedia)
        {
            double remaining = e.ExtentHeight - (e.VerticalOffset + e.ViewportHeight);
            if (remaining <= Math.Max(700.0, e.ViewportHeight * 2.5))
            {
                LoadMoreMediaZoneAsync(_mediaLoadVersion, _currentSection, BlueZoneChunkSize);
            }
        }

        if (_isDraggingScrubber || Math.Abs(e.VerticalChange) < 1)
            return;

        ShowScrubberPillAtRatio(displayRatio, autoHide: true);
    }

    private void TimelineListBox_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
            return;

        var sv = FindDescendantScrollViewer(TimelineListBox);
        if (sv is null)
            return;

        // Phòng trường hợp đang chạm kịch trần (VerticalOffset == 0) mà vẫn còn ảnh phía trên -> lăn chuột lên vẫn nạp tiếp mượt!
        if (e.Delta > 0 && _loadedWindowStartOffset > 0 && !_isLoadingMoreMedia && sv.VerticalOffset <= 40)
        {
            PrependPreviousMediaZoneAsync(_mediaLoadVersion, _currentSection, YellowZonePageSize);
        }

        // v1.0.0: Tăng tốc độ cuộn chuột x2 (~110px / nấc thay vì 48px mặc định của WPF) cho lưới xem ảnh
        double deltaPx = -(e.Delta / 120.0) * 110.0;
        double targetOffset = Math.Clamp(sv.VerticalOffset + deltaPx, 0.0, sv.ScrollableHeight);
        sv.ScrollToVerticalOffset(targetOffset);
        e.Handled = true;
    }

    private void CardGridScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is not ScrollViewer sv || (Keyboard.Modifiers & ModifierKeys.Control) != 0)
            return;

        double deltaPx = -(e.Delta / 120.0) * 110.0;
        double targetOffset = Math.Clamp(sv.VerticalOffset + deltaPx, 0.0, sv.ScrollableHeight);
        sv.ScrollToVerticalOffset(targetOffset);
        e.Handled = true;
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

    private void ScheduleDebouncedScrubberJump(double ratio)
    {
        _pendingScrubberRatio = ratio;
        if (_scrubberJumpDebounceTimer is null)
        {
            _scrubberJumpDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            _scrubberJumpDebounceTimer.Tick += (_, _) =>
            {
                _scrubberJumpDebounceTimer.Stop();
                if (_pendingScrubberRatio >= 0)
                {
                    CommitScrubberNavigation(_pendingScrubberRatio);
                    _pendingScrubberRatio = -1;
                }
            };
        }
        _scrubberJumpDebounceTimer.Stop();
        _scrubberJumpDebounceTimer.Start();
    }

    private void CommitScrubberNavigation(double ratio)
    {
        if (_scrubberYearBuckets.Count > 0 && _scrubberTotalCount > 0 && _activePagedFetcher is not null)
        {
            int targetIdx = (int)Math.Round(ratio * Math.Max(0, _scrubberTotalCount - 1));
            JumpTimelineToOffsetAsync(targetIdx);
        }
        else
        {
            ScrollTimelineToRatio(ratio);
        }
    }

    private void ScrubberTrack_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_currentTimeline.Rows.Count == 0) return;
        _isDraggingScrubber = true;
        ScrubberTrack.CaptureMouse();
        double ratio = GetScrubberRatioFromPoint(e.GetPosition(ScrubberTrack));
        UpdateScrubberThumbPosition(ratio);
        ShowScrubberPillAtRatio(ratio, autoHide: false);
        ScheduleDebouncedScrubberJump(ratio);
    }

    private void ScrubberTrack_MouseMove(object sender, MouseEventArgs e)
    {
        if (_currentTimeline.Rows.Count == 0) return;
        double ratio = GetScrubberRatioFromPoint(e.GetPosition(ScrubberTrack));
        if (_isDraggingScrubber)
        {
            // Khi đang kéo nhanh qua các năm: chỉ cập nhật bong bóng năm, không gọi DB/đĩa thừa;
            // chỉ khi dừng nghỉ >= 180ms (ví dụ nghỉ ở 2019) mới tải đúng vùng đó!
            UpdateScrubberThumbPosition(ratio);
            ShowScrubberPillAtRatio(ratio, autoHide: false);
            ScheduleDebouncedScrubberJump(ratio);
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

        _scrubberJumpDebounceTimer?.Stop();
        double finalRatio = _pendingScrubberRatio >= 0
            ? _pendingScrubberRatio
            : GetScrubberRatioFromPoint(e.GetPosition(ScrubberTrack));
        _pendingScrubberRatio = -1;
        CommitScrubberNavigation(finalRatio);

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

        string label;
        if (_scrubberYearBuckets.Count > 0 && _scrubberTotalCount > 0)
        {
            int targetIdx = (int)Math.Round(ratio * Math.Max(0, _scrubberTotalCount - 1));
            int localIdx = targetIdx - _loadedWindowStartOffset;
            if (localIdx >= 0 && localIdx < _currentMediaItems.Count)
            {
                var item = _currentMediaItems[localIdx];
                var dt = (item.DateTakenUtc ?? item.ImportedAtUtc).ToLocalTime();
                if (Strings.IsVietnamese)
                {
                    label = $"{dt.Day} thg {dt.Month}, {dt.Year}";
                }
                else
                {
                    var en = System.Globalization.CultureInfo.GetCultureInfo("en-US");
                    label = dt.ToString("MMM d, yyyy", en);
                }
            }
            else
            {
                var matchedBucket = _scrubberYearBuckets[0];
                foreach (var b in _scrubberYearBuckets)
                {
                    if (b.StartOffset <= targetIdx)
                        matchedBucket = b;
                    else
                        break;
                }
                if (matchedBucket.Year > 0 && matchedBucket.Month is >= 1 and <= 12)
                {
                    int daysInMonth = DateTime.DaysInMonth(matchedBucket.Year, matchedBucket.Month);
                    var today = DateTime.Now;
                    int maxDay = (matchedBucket.Year == today.Year && matchedBucket.Month == today.Month)
                        ? Math.Min(daysInMonth, today.Day)
                        : daysInMonth;
                    double frac = matchedBucket.Count > 1
                        ? Math.Clamp((double)(targetIdx - matchedBucket.StartOffset) / (matchedBucket.Count - 1), 0.0, 1.0)
                        : 0.0;
                    int day = Math.Clamp((int)Math.Round(maxDay - frac * (maxDay - 1)), 1, maxDay);

                    if (Strings.IsVietnamese)
                    {
                        label = $"{day} thg {matchedBucket.Month}, {matchedBucket.Year}";
                    }
                    else
                    {
                        var en = System.Globalization.CultureInfo.GetCultureInfo("en-US");
                        label = new DateTime(matchedBucket.Year, matchedBucket.Month, day).ToString("MMM d, yyyy", en);
                    }
                }
                else if (matchedBucket.Year > 0)
                {
                    label = Strings.T($"Năm {matchedBucket.Year}", $"{matchedBucket.Year}");
                }
                else
                {
                    label = Strings.T("Chưa rõ", "Unknown");
                }
            }
        }
        else
        {
            double targetOffset = ratio * _currentTimeline.TotalEstimatedHeight;
            TimelineRowViewModel matchedRow = _currentTimeline.Rows[0];
            foreach (var row in _currentTimeline.Rows)
            {
                if (row.CumulativeTopOffset <= targetOffset)
                    matchedRow = row;
                else
                    break;
            }
            label = matchedRow.ScrubberLabel;
        }

        if (!string.Equals(_lastScrubberLabelText, label, StringComparison.Ordinal))
        {
            _lastScrubberLabelText = label;
            ScrubberPillText.Text = label;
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

    private void LoadDuplicates(int navVer = -1)
    {
        int expectedNav = navVer >= 0 ? navVer : _navVersion;
        _ = Task.Run(() => _session.Repository.GetPendingDuplicates()).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully || expectedNav != _navVersion)
                return;

            var pending = t.Result;
            Dispatcher.BeginInvoke(() =>
            {
                if (expectedNav != _navVersion || _currentSection != "duplicates")
                    return;

                _allDuplicateRows = pending
                    .Select(d =>
                    {
                        BitmapImage? thumb = TryGetCachedThumbnailOnly(d.ExistingMedia?.ThumbnailRelativePath);
                        return new DuplicateRowViewModel(d, thumb);
                    })
                    .ToList();

                SectionCountLabel.Text = Strings.T($"{pending.Count} cặp chờ xác nhận", $"{pending.Count} pending");
                DupListTitleText.Text = Strings.T($"Danh sách tệp trùng lặp ({pending.Count})", $"Duplicate files ({pending.Count})");
                ApplyDuplicateListFilterAndSort();
            });
        }, TaskScheduler.Default);
    }

    private void DupRowCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not DuplicateRowViewModel row)
            return;

        if (!row.TryMarkThumbRequested())
            return;

        string? relPath = row.Candidate.ExistingMedia?.ThumbnailRelativePath;
        if (string.IsNullOrWhiteSpace(relPath))
            return;

        if (_thumbCache.TryGet(relPath, out var cached) && cached is not null)
        {
            row.Thumbnail = cached;
            return;
        }

        int expectedNav = _navVersion;
        string fullPath = _session.Paths.ToFullPath(relPath);
        _ = Task.Run(async () =>
        {
            if (expectedNav != _navVersion)
                return;

            await _thumbLoadConcurrency.WaitAsync();
            try
            {
                if (expectedNav != _navVersion)
                    return;

                var bmp = LoadThumbnailFromDiskFast(fullPath, decodePixelHeight: 120);
                if (bmp is not null)
                {
                    _thumbCache.Set(relPath, bmp);
                    if (expectedNav == _navVersion)
                    {
                        await Dispatcher.BeginInvoke(() =>
                        {
                            if (expectedNav == _navVersion)
                                row.Thumbnail = bmp;
                        }, DispatcherPriority.Background);
                    }
                }
            }
            finally
            {
                _thumbLoadConcurrency.Release();
            }
        });
    }

    private void ApplyDuplicateListFilterAndSort()
    {
        int totalAll = _allDuplicateRows.Count;
        int totalExact = _allDuplicateRows.Count(r => r.Candidate.MatchType == DuplicateMatchType.ExactSha256);
        int totalSimilar = totalAll - totalExact;

        BtnDupFilterAll.Content = Strings.T($"Tất cả ({totalAll})", $"All ({totalAll})");
        BtnDupFilterExact.Content = Strings.T($"Trùng 100% ({totalExact})", $"Exact 100% ({totalExact})");
        BtnDupFilterSimilar.Content = Strings.T($"Ảnh tương tự ({totalSimilar})", $"Similar ({totalSimilar})");

        BtnDupFilterAll.Appearance = _dupFilterMode == "all" ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnDupFilterExact.Appearance = _dupFilterMode == "exact" ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnDupFilterSimilar.Appearance = _dupFilterMode == "similar" ? ControlAppearance.Primary : ControlAppearance.Secondary;

        if (totalExact > 0)
        {
            BtnDupResolveAllExact.Content = Strings.T(
                $"Giữ bản gốc (tất cả {totalExact} trùng 100%)",
                $"Keep originals (all {totalExact} exact)");
            BtnDupResolveAllExact.Visibility = Visibility.Visible;
        }
        else
        {
            BtnDupResolveAllExact.Visibility = Visibility.Collapsed;
        }

        string search = DupSearchBox?.Text?.Trim() ?? string.Empty;
        IEnumerable<DuplicateRowViewModel> filtered = _allDuplicateRows;

        if (_dupFilterMode == "exact")
            filtered = filtered.Where(r => r.Candidate.MatchType == DuplicateMatchType.ExactSha256);
        else if (_dupFilterMode == "similar")
            filtered = filtered.Where(r => r.Candidate.MatchType == DuplicateMatchType.SimilarPerceptual);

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
        DupScanningPanel.Visibility = (!hasItems && _isScanningSimilarPhotos) ? Visibility.Visible : Visibility.Collapsed;
        DupEmptyPanel.Visibility = (!hasItems && !_isScanningSimilarPhotos) ? Visibility.Visible : Visibility.Collapsed;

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

    private void OnDupFilterClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string mode)
        {
            _dupFilterMode = mode;
            ApplyDuplicateListFilterAndSort();
        }
    }

    private async void OnDupScanSimilarClick(object sender, RoutedEventArgs e)
    {
        if (_isScanningSimilarPhotos)
            return;

        _isScanningSimilarPhotos = true;
        BtnDupScanSimilar.IsEnabled = false;
        DupScanningTitle.Text = Strings.T("Đang quét ảnh tương tự...", "Scanning for similar photos...");
        DupScanningProgressText.Text = Strings.T("Đang phân tích hình ảnh trong kho, vui lòng chờ...", "Analyzing photos in your vault, please wait...");
        DupScanningProgressBar.Value = 0;
        DupScanningProgressBar.Maximum = 100;
        if (_duplicates.Count == 0)
        {
            DupEmptyPanel.Visibility = Visibility.Collapsed;
            DuplicateCompareGrid.Visibility = Visibility.Collapsed;
            DupScanningPanel.Visibility = Visibility.Visible;
        }
        SetBusy(true, Strings.T("Đang quét ảnh tương tự trong thư viện...", "Scanning library for similar photos..."));

        try
        {
            var progress = new Progress<SimilarScanProgress>(p =>
            {
                MainProgressBar.Maximum = Math.Max(1, p.Total);
                MainProgressBar.Value = p.Processed;
                DupScanningProgressBar.Maximum = Math.Max(1, p.Total);
                DupScanningProgressBar.Value = p.Processed;
                string progressText = $"{p.Phase} ({p.Processed}/{p.Total}) — phát hiện {p.FoundPairs} cặp mới";
                DupScanningProgressText.Text = progressText;
                StatusText.Text = progressText;
            });

            var result = await _session.DuplicateManager.ScanLibraryForSimilarPhotosAsync(
                maxHammingDistance: PerceptualHasher.DefaultMaxHammingDistance,
                progress: progress);

            UpdateDuplicateBadge();
            if (result.NewPairsFound > 0)
            {
                _dupFilterMode = "similar";
                LoadDuplicates();
                StatusText.Text = Strings.T(
                    $"Đã tìm thấy {result.NewPairsFound} cặp ảnh tương tự mới (kiểm tra {result.TotalImagesChecked} ảnh).",
                    $"Found {result.NewPairsFound} new similar photo pair(s) across {result.TotalImagesChecked} photos.");
            }
            else
            {
                StatusText.Text = Strings.T(
                    $"Hoàn tất quét {result.TotalImagesChecked} ảnh — chưa phát hiện cặp ảnh tương tự mới.",
                    $"Scanned {result.TotalImagesChecked} photos — no new similar pairs found.");
                ModernMessageDialog.ShowInfo(
                    owner: this,
                    title: Strings.T("Quét ảnh tương tự", "Similar Photo Scan"),
                    headline: Strings.T(
                        $"Đã quét xong {result.TotalImagesChecked:N0} ảnh trong thư viện",
                        $"Finished scanning {result.TotalImagesChecked:N0} photos"),
                    subtitle: Strings.T(
                        "Không tìm thấy cặp ảnh tương tự mới nào cần xử lý.",
                        "No new similar photo pairs were found."),
                    kind: ModernDialogKind.Success,
                    okText: Strings.T("Đóng", "Close"));
            }
        }
        catch (Exception ex)
        {
            ModernMessageDialog.ShowError(this, ex.Message);
        }
        finally
        {
            _isScanningSimilarPhotos = false;
            BtnDupScanSimilar.IsEnabled = true;
            DupScanningPanel.Visibility = Visibility.Collapsed;
            ApplyDuplicateListFilterAndSort();
            SetBusy(false, StatusText.Text);
        }
    }

    private async void OnDupResolveAllExactClick(object sender, RoutedEventArgs e)
    {
        var exactCandidates = _allDuplicateRows
            .Where(r => r.Candidate.MatchType == DuplicateMatchType.ExactSha256)
            .Select(r => r.Candidate)
            .ToList();

        if (exactCandidates.Count == 0)
            return;

        long totalDupBytes = exactCandidates.Sum(c => c.IncomingFileSize);
        bool confirmed = ModernMessageDialog.ShowConfirm(
            owner: this,
            title: Strings.T("Xử lý hàng loạt ảnh trùng 100%", "Bulk Resolve Exact Duplicates"),
            headline: Strings.T(
                $"Xác nhận giữ bản gốc cho toàn bộ {exactCandidates.Count:N0} tệp trùng tuyệt đối 100% ({DuplicateRowViewModel.FormatHumanFileSize(totalDupBytes)})?",
                $"Confirm keeping originals for all {exactCandidates.Count:N0} exact 100% duplicates ({DuplicateRowViewModel.FormatHumanFileSize(totalDupBytes)})?"),
            bullets: new[]
            {
                new ModernDialogBullet(
                    SymbolRegular.Checkmark16,
                    Color.FromRgb(22, 163, 74),
                    Strings.T("Bản ảnh/video gốc đang có trong kho được giữ nguyên vẹn.", "Original photos and videos in your vault stay completely untouched.")),
                new ModernDialogBullet(
                    SymbolRegular.FolderOpen20,
                    Color.FromRgb(71, 85, 105),
                    Strings.T("Nếu tệp trùng có kèm tên Album mới, ảnh gốc sẽ tự động được gắn thêm vào Album đó.", "If a duplicate carries a new album name, the original is automatically added to that album.")),
                new ModernDialogBullet(
                    SymbolRegular.Search20,
                    Color.FromRgb(71, 85, 105),
                    Strings.T("Các cặp ảnh tương tự (không trùng 100%) vẫn giữ lại để bạn tự so sánh.", "Similar (non-exact) photo pairs remain pending for your manual comparison."))
            },
            kind: ModernDialogKind.Question,
            confirmText: Strings.T("Xác nhận", "Confirm"),
            cancelText: Strings.T("Hủy", "Cancel"));

        if (!confirmed)
            return;

        BtnDupResolveAllExact.IsEnabled = false;
        SetBusy(true, Strings.T($"Đang xử lý {exactCandidates.Count} tệp trùng 100%...", $"Resolving {exactCandidates.Count} exact duplicates..."));

        try
        {
            var progress = new Progress<(int Done, int Total)>(p =>
            {
                MainProgressBar.Maximum = Math.Max(1, p.Total);
                MainProgressBar.Value = p.Done;
                StatusText.Text = Strings.T(
                    $"Đang xử lý trùng 100%: {p.Done}/{p.Total}...",
                    $"Resolving exact duplicates: {p.Done}/{p.Total}...");
            });

            int resolved = await Task.Run(() => _session.DuplicateManager.ResolveBulkAsync(
                exactCandidates,
                DuplicateDecisionAction.KeepExisting,
                note: "Xác nhận hàng loạt: giữ bản gốc (trùng tuyệt đối 100%)",
                progress: progress));

            StatusText.Text = Strings.T(
                $"Đã xử lý xong {resolved:N0} tệp trùng tuyệt đối 100%.",
                $"Resolved {resolved:N0} exact 100% duplicate(s).");

            LoadDuplicates();
            UpdateDuplicateBadge();
        }
        catch (Exception ex)
        {
            ModernMessageDialog.ShowError(this, ex.Message);
        }
        finally
        {
            BtnDupResolveAllExact.IsEnabled = true;
            SetBusy(false, StatusText.Text);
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
            ModernMessageDialog.ShowInfo(
                owner: this,
                title: "LocalVault",
                headline: Strings.T("Không tìm thấy tệp gốc để phát xem trước", "Original preview file not found"),
                subtitle: Strings.T("Tệp nguồn có thể đã bị di chuyển hoặc nằm trong tệp nén ZIP.", "The source file may have been moved or is inside a ZIP archive."),
                kind: ModernDialogKind.Info);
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
        bool isLibraryPair = DuplicateManagerService.TryParseVaultMediaSourceId(c.IncomingSourceDisplay, out _);

        DupCompareHeader.Text = isExact
            ? Strings.T("So sánh tệp trùng lặp (Trùng tuyệt đối 100%)", "Compare duplicates (Exact 100% match)")
            : Strings.T($"So sánh ảnh tương tự (Giống nhau {c.SimilarityPercent:F1}%)", $"Compare similar photos ({c.SimilarityPercent:F1}% similar)");

        long oldPixels = (long)(old?.Width ?? 0) * (old?.Height ?? 0);
        long newPixels = (long)c.IncomingWidth * c.IncomingHeight;
        if (isLibraryPair)
        {
            if (oldPixels > 0 && newPixels > 0 && oldPixels != newPixels)
            {
                DupOldCardHeader.Text = oldPixels > newPixels
                    ? Strings.T("BẢN 1 (ĐỘ PHÂN GIẢI TỐT HƠN)", "PHOTO 1 (HIGHER RESOLUTION)")
                    : Strings.T("BẢN 1 (ĐỘ PHÂN GIẢI THẤP HƠN)", "PHOTO 1 (LOWER RESOLUTION)");
                DupNewCardHeader.Text = newPixels > oldPixels
                    ? Strings.T("BẢN 2 (ĐỘ PHÂN GIẢI TỐT HƠN)", "PHOTO 2 (HIGHER RESOLUTION)")
                    : Strings.T("BẢN 2 (ĐỘ PHÂN GIẢI THẤP HƠN)", "PHOTO 2 (LOWER RESOLUTION)");
            }
            else if (oldPixels > 0 && oldPixels == newPixels)
            {
                DupOldCardHeader.Text = Strings.T("BẢN 1 (CÙNG ĐỘ PHÂN GIẢI)", "PHOTO 1 (SAME RESOLUTION)");
                DupNewCardHeader.Text = Strings.T("BẢN 2 (CÙNG ĐỘ PHÂN GIẢI)", "PHOTO 2 (SAME RESOLUTION)");
            }
            else
            {
                DupOldCardHeader.Text = Strings.T("BẢN 1 (TRONG KHO)", "PHOTO 1 (IN VAULT)");
                DupNewCardHeader.Text = Strings.T("BẢN 2 (ẢNH TƯƠNG TỰ TRONG KHO)", "PHOTO 2 (SIMILAR IN VAULT)");
            }
        }
        else
        {
            DupOldCardHeader.Text = Strings.T("BẢN HIỆN CÓ TRONG KHO", "EXISTING IN VAULT");
            DupNewCardHeader.Text = Strings.T("BẢN MỚI NHẬP VÀO", "INCOMING FILE");
        }

        DupNewBadgeText.Text = isLibraryPair
            ? Strings.T("Ảnh tương tự", "Similar photo")
            : Strings.T("Bản mới nhập", "Incoming");

        BtnDupKeepExisting.Content = isLibraryPair
            ? Strings.T("Giữ bản 1 (bản 2 vào Thùng rác)", "Keep Photo 1 (trash Photo 2)")
            : Strings.T("Giữ bản hiện có", "Keep existing");

        BtnDupReplace.Content = isLibraryPair
            ? Strings.T("Giữ bản 2 (bản 1 vào Thùng rác)", "Keep Photo 2 (trash Photo 1)")
            : Strings.T("Thay thế bản cũ (cũ vào Thùng rác)", "Replace existing (old to Trash)");

        DupHintText.Text = isExact
            ? Strings.T("Gợi ý: Trùng tuyệt đối 100%. Bạn nên giữ bản hiện có để tránh trùng lặp.", "Tip: 100% identical copy. Keeping the existing original is recommended.")
            : Strings.T("Gợi ý: Hai ảnh rất giống nhau. Hãy so sánh độ phân giải & dung lượng trước khi chọn.", "Tip: These two photos look very similar. Compare resolution and size before deciding.");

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
            var cachedOld = TryGetCachedThumbnailOnly(old.ThumbnailRelativePath);
            DupOldImage.Source = cachedOld;
            DupOldNameVal.Text = old.OriginalFileName;
            DupOldPathVal.Text = old.RelativePath;
            DupOldPathVal.ToolTip = old.RelativePath;
            DupOldSizeVal.Text = $"{DuplicateRowViewModel.FormatHumanFileSize(old.FileSize)}{FormatResolutionTag(old.Width, old.Height)}";
            DupOldTakenVal.Text = (old.DateTakenUtc ?? old.ImportedAtUtc).ToLocalTime().ToString("dd/MM/yyyy HH:mm");
            DupOldImportedVal.Text = old.ImportedAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm");

            DupNewImage.Source = string.IsNullOrWhiteSpace(c.StagingRelativePath) ? cachedOld : null;

            int previewVer = Interlocked.Increment(ref _dupPreviewVersion);
            string? oldRel = old.ThumbnailRelativePath;
            string? stagingRel = c.StagingRelativePath;
            _ = Task.Run(() =>
            {
                BitmapImage? loadedOld = cachedOld;
                if (loadedOld is null && !string.IsNullOrWhiteSpace(oldRel))
                {
                    loadedOld = LoadThumbnailFromDiskFast(_session.Paths.ToFullPath(oldRel), decodePixelHeight: 420);
                    if (loadedOld is not null)
                        _thumbCache.Set(oldRel, loadedOld);
                }

                BitmapImage? loadedNew = !string.IsNullOrWhiteSpace(stagingRel)
                    ? LoadThumbnailFromDiskFast(_session.Paths.ToFullPath(stagingRel), decodePixelHeight: 420)
                    : loadedOld;

                return (OldImg: loadedOld, NewImg: loadedNew ?? loadedOld);
            }).ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully || previewVer != _dupPreviewVersion)
                    return;

                Dispatcher.BeginInvoke(() =>
                {
                    if (previewVer != _dupPreviewVersion)
                        return;
                    DupOldImage.Source = t.Result.OldImg;
                    DupNewImage.Source = t.Result.NewImg;
                }, DispatcherPriority.Background);
            }, TaskScheduler.Default);
        }

        string readableNewSource = isLibraryPair
            ? (c.StagingRelativePath ?? c.IncomingSourceDisplay)
            : c.IncomingSourceDisplay;
        DupNewNameVal.Text = c.IncomingOriginalName;
        DupNewSourceVal.Text = readableNewSource;
        DupNewSourceVal.ToolTip = readableNewSource;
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
            ModernMessageDialog.ShowError(this, ex.Message);
        }
    }

    private void LoadStorageStats(int navVer = -1, bool forceDiskRescan = false)
    {
        // Hiển thị tức thì (<20 ms) số liệu từ SQLite + DriveInfo (không bao giờ hiện chữ mẫu K:\LocalVault / 0.00 GB)
        try
        {
            var fastStats = _session.GetStorageStatsFast();
            _cachedStorageStats = fastStats;
            RenderStorageStats(fastStats);
        }
        catch
        {
            if (_cachedStorageStats is not null)
                RenderStorageStats(_cachedStorageStats);
        }

        // Chỉ quét đĩa nền 1 lần duy nhất (hoặc khi vừa có thay đổi/bấm làm mới) để tránh ép đầu từ HDD nhảy mỗi lần chuyển tab
        if (!forceDiskRescan && _session.HasCachedDiskStorageSizes)
            return;

        int expectedNav = navVer >= 0 ? navVer : _navVersion;
        _ = Task.Run(() => _session.GetStorageStats(forceDiskRescan)).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully)
                return;

            var fresh = t.Result;
            _cachedStorageStats = fresh;

            Dispatcher.BeginInvoke(() =>
            {
                if (expectedNav == _navVersion && _currentSection == "storage")
                    RenderStorageStats(fresh);
            }, DispatcherPriority.Background);
        }, TaskScheduler.Default);
    }

    private void RenderStorageStats(VaultStorageStats s)
    {
        bool isLight = string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase);

        const double gbDiv = 1024.0 * 1024.0 * 1024.0;
        double totalDrive = Math.Max(1.0, s.DriveTotalBytes);
        long usedBytes = Math.Max(0, s.DriveTotalBytes - s.DriveFreeBytes);

        double totalGb = s.DriveTotalBytes / gbDiv;
        double freeGb = s.DriveFreeBytes / gbDiv;
        double usedGb = usedBytes / gbDiv;

        double freePct = s.DriveTotalBytes > 0 ? Math.Clamp(s.DriveFreeBytes * 100.0 / totalDrive, 0.0, 100.0) : 0.0;
        double usedPct = s.DriveTotalBytes > 0 ? Math.Clamp(usedBytes * 100.0 / totalDrive, 0.0, 100.0) : 0.0;

        double videoPct = s.VideoBytes * 100.0 / totalDrive;
        double photoPct = s.PhotoBytes * 100.0 / totalDrive;
        double livePct = s.LivePhotoBytes * 100.0 / totalDrive;
        double appPct = s.AppBytes * 100.0 / totalDrive;
        double otherPct = s.OtherDriveBytes * 100.0 / totalDrive;
        bool showOther = s.OtherDriveBytes >= 10L * 1024 * 1024; // Hiện mục "Khác" khi >= 10 MB

        string driveRoot = string.IsNullOrWhiteSpace(s.DriveRoot)
            ? (Path.GetPathRoot(_session.Paths.VaultRoot) ?? string.Empty)
            : s.DriveRoot;

        StoragePathBadgeText.Text = _session.Paths.VaultRoot;
        StoragePathBadgeText.ToolTip = _session.Paths.VaultRoot;

        // Top Card Texts
        StorageDriveHeaderText.Text = string.IsNullOrWhiteSpace(driveRoot)
            ? Strings.T("Dung lượng ổ đĩa", "Drive storage")
            : Strings.T($"Ổ đĩa {driveRoot}", $"Drive {driveRoot}");

        StorageDriveCapacityHeadline.Text = Strings.T(
            $"Còn trống {freeGb:F2} GB / {totalGb:F2} GB",
            $"Free {freeGb:F2} GB / {totalGb:F2} GB");
        StorageDriveFreePercentText.Text = Strings.T(
            $"Đã dùng {usedPct:F1}% • Còn trống {freePct:F1}%",
            $"Used {usedPct:F1}% • Free {freePct:F1}%");

        // Segmented Horizontal Bar (tỷ lệ thực + chiều rộng tối thiểu dễ nhìn cho nhóm nhỏ > 0)
        double videoW = s.VideoBytes > 0 ? Math.Max(videoPct, 2.5) : 0.0;
        double photoW = s.PhotoBytes > 0 ? Math.Max(photoPct, 2.5) : 0.0;
        double liveW = s.LivePhotoBytes > 0 ? Math.Max(livePct, 2.0) : 0.0;
        double appW = s.AppBytes > 0 ? Math.Max(appPct, 2.5) : 0.0;
        double otherW = showOther ? Math.Max(otherPct, 1.8) : 0.0;
        double freeW = s.DriveFreeBytes > 0 ? Math.Max(freePct, 6.0) : 0.0;

        if (videoW + photoW + liveW + appW + otherW + freeW <= 0.0)
            freeW = 100.0;

        StorageBarVideoCol.Width = videoW > 0 ? new GridLength(videoW, GridUnitType.Star) : new GridLength(0);
        StorageBarPhotoCol.Width = photoW > 0 ? new GridLength(photoW, GridUnitType.Star) : new GridLength(0);
        StorageBarLiveCol.Width = liveW > 0 ? new GridLength(liveW, GridUnitType.Star) : new GridLength(0);
        StorageBarAppCol.Width = appW > 0 ? new GridLength(appW, GridUnitType.Star) : new GridLength(0);
        StorageBarOtherCol.Width = otherW > 0 ? new GridLength(otherW, GridUnitType.Star) : new GridLength(0);
        StorageBarFreeCol.Width = freeW > 0 ? new GridLength(freeW, GridUnitType.Star) : new GridLength(0);

        string videoPctStr = FormatStoragePercent(s.VideoBytes, videoPct);
        string photoPctStr = FormatStoragePercent(s.PhotoBytes, photoPct);
        string livePctStr = FormatStoragePercent(s.LivePhotoBytes, livePct);
        string appPctStr = FormatStoragePercent(s.AppBytes, appPct);
        string otherPctStr = FormatStoragePercent(s.OtherDriveBytes, otherPct);
        string freePctStr = $"{freePct:F1}%";

        var segments = new (Border Border, double Weight, string Tooltip)[]
        {
            (StorageBarVideoSegment, videoW, $"Video: {FormatStorageHuman(s.VideoBytes)} ({videoPctStr})"),
            (StorageBarPhotoSegment, photoW, $"{Strings.T("Ảnh", "Photos")}: {FormatStorageHuman(s.PhotoBytes)} ({photoPctStr})"),
            (StorageBarLiveSegment, liveW, $"{Strings.T("Ảnh động (Live)", "Live Photos")}: {FormatStorageHuman(s.LivePhotoBytes)} ({livePctStr})"),
            (StorageBarAppSegment, appW, $"{Strings.T("Ứng dụng", "App")}: {FormatStorageHuman(s.AppBytes)} ({appPctStr})"),
            (StorageBarOtherSegment, otherW, $"{Strings.T("Khác", "Other")}: {FormatStorageHuman(s.OtherDriveBytes)} ({otherPctStr})"),
            (StorageBarFreeSegment, freeW, $"{Strings.T("Còn trống", "Free")}: {freeGb:F2} GB ({freePctStr})")
        };

        var visibleSegments = segments.Where(x => x.Weight > 0).ToList();
        foreach (var seg in segments)
        {
            seg.Border.Visibility = seg.Weight > 0 ? Visibility.Visible : Visibility.Collapsed;
            seg.Border.ToolTip = seg.Tooltip;
        }

        for (int i = 0; i < visibleSegments.Count; i++)
        {
            bool isFirst = i == 0;
            bool isLast = i == visibleSegments.Count - 1;
            double leftR = isFirst ? 7 : 2;
            double rightR = isLast ? 7 : 2;
            visibleSegments[i].Border.CornerRadius = new CornerRadius(leftR, rightR, rightR, leftR);
            visibleSegments[i].Border.Margin = isLast ? new Thickness(0) : new Thickness(0, 0, 3, 0);
        }

        // Theme-aware Free track color
        StorageBarFreeSegment.Background = new SolidColorBrush(isLight ? Color.FromRgb(229, 231, 235) : Color.FromRgb(51, 65, 85));
        StorageLegendFreeDot.Fill = new SolidColorBrush(isLight ? Color.FromRgb(209, 213, 219) : Color.FromRgb(100, 116, 139));

        // Breakdown Legend with clear Size + %
        StorageLegendVideoTitle.Text = "Video";
        StorageLegendVideoSub.Text = $"{FormatStorageHuman(s.VideoBytes)} ({videoPctStr})";

        StorageLegendPhotoTitle.Text = Strings.T("Ảnh", "Photos");
        StorageLegendPhotoSub.Text = $"{FormatStorageHuman(s.PhotoBytes)} ({photoPctStr})";

        StorageLegendLiveTitle.Text = Strings.T("Ảnh động (Live)", "Live Photos");
        StorageLegendLiveSub.Text = $"{FormatStorageHuman(s.LivePhotoBytes)} ({livePctStr})";

        StorageLegendAppTitle.Text = Strings.T("Ứng dụng", "App");
        StorageLegendAppSub.Text = $"{FormatStorageHuman(s.AppBytes)} ({appPctStr})";

        StorageLegendOtherItem.Visibility = showOther ? Visibility.Visible : Visibility.Collapsed;
        StorageLegendOtherTitle.Text = Strings.T("Khác", "Other");
        StorageLegendOtherSub.Text = $"{FormatStorageHuman(s.OtherDriveBytes)} ({otherPctStr})";

        StorageLegendFreeTitle.Text = Strings.T("Còn trống", "Free");
        StorageLegendFreeSub.Text = $"{freeGb:F2} GB ({freePctStr})";

        // Card 1: Drive Info
        StorageCardOverviewTitle.Text = Strings.T("Thông tin ổ đĩa", "Drive info");
        StorageLblVaultRoot.Text = Strings.T("Vị trí lưu:", "Location:");
        StorageValVaultRoot.Text = _session.Paths.VaultRoot;
        StorageValVaultRoot.ToolTip = _session.Paths.VaultRoot;

        StorageLblDriveType.Text = Strings.T("Ổ đĩa:", "Drive:");
        string driveTypeLabel = s.DriveType switch
        {
            DriveType.Removable => Strings.T("Ổ di động", "Removable"),
            DriveType.Fixed => Strings.T("Ổ cứng", "Disk"),
            DriveType.Network => Strings.T("Ổ mạng", "Network"),
            _ => Strings.T("Ổ đĩa", "Drive")
        };
        string formatPart = string.IsNullOrWhiteSpace(s.DriveFormat) ? driveTypeLabel : $"{driveTypeLabel} • {s.DriveFormat}";
        StorageValDriveType.Text = string.IsNullOrWhiteSpace(driveRoot) ? formatPart : $"{driveRoot} ({formatPart})";

        StorageLblDriveCapacity.Text = Strings.T("Đã sử dụng:", "Used:");
        StorageValDriveCapacity.Text = $"{usedGb:F2} GB / {totalGb:F2} GB ({usedPct:F1}%)";
        double clampedUsed = Math.Clamp(usedPct, 0, 100);
        StorageDriveUsedBarCol.Width = new GridLength(Math.Max(clampedUsed, clampedUsed > 0 ? 1.5 : 0), GridUnitType.Star);
        StorageDriveFreeBarCol.Width = new GridLength(Math.Max(0, 100 - clampedUsed), GridUnitType.Star);
        StorageDriveUsedTrack.Background = CreateFrozenBrush(isLight ? Color.FromRgb(226, 232, 240) : Color.FromRgb(51, 65, 85));
        StorageDriveUsedBarFill.Background = CreateFrozenBrush(
            freePct < 5.0 ? Color.FromRgb(239, 68, 68)
            : freePct < 10.0 ? Color.FromRgb(245, 158, 11)
            : Color.FromRgb(59, 130, 246));

        StorageLblHealth.Text = Strings.T("Tình trạng:", "Status:");
        if (!s.IsDriveReady)
        {
            StorageValHealth.Text = Strings.T("✕ Không kết nối được", "✕ Unavailable");
            StorageValHealth.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(185, 28, 28) : Color.FromRgb(252, 165, 165));
            StorageValHealthBadge.Background = CreateFrozenBrush(isLight ? Color.FromRgb(254, 226, 226) : Color.FromRgb(127, 29, 29));
            StorageHealthIcon.Foreground = CreateFrozenBrush(239, 68, 68);
        }
        else if (freePct < 5.0)
        {
            StorageValHealth.Text = Strings.T($"! Sắp đầy (còn {freePct:F1}%)", $"! Almost full ({freePct:F1}% free)");
            StorageValHealth.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(185, 28, 28) : Color.FromRgb(252, 165, 165));
            StorageValHealthBadge.Background = CreateFrozenBrush(isLight ? Color.FromRgb(254, 226, 226) : Color.FromRgb(127, 29, 29));
            StorageHealthIcon.Foreground = CreateFrozenBrush(239, 68, 68);
        }
        else if (freePct < 10.0)
        {
            StorageValHealth.Text = Strings.T($"! Còn ít chỗ ({freePct:F1}%)", $"! Low space ({freePct:F1}% free)");
            StorageValHealth.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(180, 83, 9) : Color.FromRgb(253, 230, 138));
            StorageValHealthBadge.Background = CreateFrozenBrush(isLight ? Color.FromRgb(254, 243, 199) : Color.FromRgb(120, 53, 15));
            StorageHealthIcon.Foreground = CreateFrozenBrush(245, 158, 11);
        }
        else
        {
            StorageValHealth.Text = Strings.T("✓ Bình thường", "✓ Normal");
            StorageValHealth.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(21, 128, 61) : Color.FromRgb(134, 239, 172));
            StorageValHealthBadge.Background = CreateFrozenBrush(isLight ? Color.FromRgb(220, 252, 231) : Color.FromRgb(20, 83, 45));
            StorageHealthIcon.Foreground = CreateFrozenBrush(16, 185, 129);
        }

        // Card 2: Usage Breakdown by Type + Mini Stacked Bar (proportional widths; only render inline % when wide enough)
        StorageCardFoldersTitle.Text = Strings.T("Chi tiết dung lượng", "Storage breakdown");
        double miniVideoW = s.VideoBytes > 0 ? Math.Max(videoPct, 0.8) : 0;
        double miniPhotoW = s.PhotoBytes > 0 ? Math.Max(photoPct, 0.8) : 0;
        double miniLiveW = s.LivePhotoBytes > 0 ? Math.Max(livePct, 0.8) : 0;
        double miniAppW = s.AppBytes > 0 ? Math.Max(appPct, 0.8) : 0;
        double miniOtherW = showOther ? Math.Max(otherPct, 0.8) : 0;
        double miniFreeW = s.DriveFreeBytes > 0 ? Math.Max(freePct, 2.0) : 0;

        StorageMiniVideoCol.Width = miniVideoW > 0 ? new GridLength(miniVideoW, GridUnitType.Star) : new GridLength(0);
        StorageMiniPhotoCol.Width = miniPhotoW > 0 ? new GridLength(miniPhotoW, GridUnitType.Star) : new GridLength(0);
        StorageMiniLiveCol.Width = miniLiveW > 0 ? new GridLength(miniLiveW, GridUnitType.Star) : new GridLength(0);
        StorageMiniAppCol.Width = miniAppW > 0 ? new GridLength(miniAppW, GridUnitType.Star) : new GridLength(0);
        StorageMiniOtherCol.Width = miniOtherW > 0 ? new GridLength(miniOtherW, GridUnitType.Star) : new GridLength(0);
        StorageMiniFreeCol.Width = miniFreeW > 0 ? new GridLength(miniFreeW, GridUnitType.Star) : new GridLength(0);

        StorageMiniVideoSeg.Visibility = miniVideoW > 0 ? Visibility.Visible : Visibility.Collapsed;
        StorageMiniPhotoSeg.Visibility = miniPhotoW > 0 ? Visibility.Visible : Visibility.Collapsed;
        StorageMiniLiveSeg.Visibility = miniLiveW > 0 ? Visibility.Visible : Visibility.Collapsed;
        StorageMiniAppSeg.Visibility = miniAppW > 0 ? Visibility.Visible : Visibility.Collapsed;
        StorageMiniOtherSeg.Visibility = miniOtherW > 0 ? Visibility.Visible : Visibility.Collapsed;
        StorageMiniFreeSeg.Visibility = miniFreeW > 0 ? Visibility.Visible : Visibility.Collapsed;

        StorageMiniVideoSeg.ToolTip = $"Video: {FormatStorageHuman(s.VideoBytes)} ({videoPctStr})";
        StorageMiniPhotoSeg.ToolTip = $"{Strings.T("Ảnh", "Photos")}: {FormatStorageHuman(s.PhotoBytes)} ({photoPctStr})";
        StorageMiniLiveSeg.ToolTip = $"{Strings.T("Ảnh động (Live)", "Live Photos")}: {FormatStorageHuman(s.LivePhotoBytes)} ({livePctStr})";
        StorageMiniAppSeg.ToolTip = $"{Strings.T("Ứng dụng", "App")}: {FormatStorageHuman(s.AppBytes)} ({appPctStr})";
        StorageMiniOtherSeg.ToolTip = $"{Strings.T("Khác", "Other")}: {FormatStorageHuman(s.OtherDriveBytes)} ({otherPctStr})";
        StorageMiniFreeSeg.ToolTip = $"{Strings.T("Còn trống", "Free")}: {freeGb:F2} GB ({freePctStr})";

        // Chỉ vẽ nhãn % bên trong đoạn khi đủ rộng (>= 12%), tránh nhồi chữ bị cắt/đè nhau
        StorageMiniVideoPct.Text = videoPct >= 12.0 ? $"{videoPct:F1}%" : "";
        StorageMiniPhotoPct.Text = photoPct >= 12.0 ? $"{photoPct:F1}%" : "";
        StorageMiniLivePct.Text = livePct >= 12.0 ? $"{livePct:F1}%" : "";
        StorageMiniAppPct.Text = appPct >= 12.0 ? $"{appPct:F1}%" : "";
        StorageMiniOtherPct.Text = otherPct >= 12.0 ? $"{otherPct:F1}%" : "";
        StorageMiniFreePct.Text = freePct >= 12.0 ? $"{freePct:F0}%" : "";
        StorageMiniFreeSeg.Background = CreateFrozenBrush(isLight ? Color.FromRgb(229, 231, 235) : Color.FromRgb(51, 65, 85));
        StorageMiniFreePct.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(71, 85, 105) : Color.FromRgb(203, 213, 225));

        StorageLblVideoSize.Text = "Video:";
        StorageValVideoSize.Text = $"{FormatStorageHuman(s.VideoBytes)} ({videoPctStr})";

        StorageLblPhotoSize.Text = Strings.T("Ảnh:", "Photos:");
        StorageValPhotoSize.Text = $"{FormatStorageHuman(s.PhotoBytes)} ({photoPctStr})";

        StorageLblLiveSize.Text = Strings.T("Ảnh động (Live):", "Live Photos:");
        StorageValLiveSize.Text = $"{FormatStorageHuman(s.LivePhotoBytes)} ({livePctStr})";

        StorageLblAppSize.Text = Strings.T("Ứng dụng & hệ thống:", "App & system:");
        StorageValAppSize.Text = $"{FormatStorageHuman(s.AppBytes)} ({appPctStr})";
        StorageValAppSize.ToolTip = Strings.T(
            $"Bao gồm ứng dụng, mô hình AI, ảnh xem trước ({FormatStorageHuman(s.ThumbnailBytes)}), tệp tạm ({FormatStorageHuman(s.StagingBytes)}) và dữ liệu ({FormatStorageHuman(s.DatabaseBytes)})",
            $"Includes app, AI models, previews ({FormatStorageHuman(s.ThumbnailBytes)}), temp ({FormatStorageHuman(s.StagingBytes)}) and index ({FormatStorageHuman(s.DatabaseBytes)})");

        // Card 3: Library Summary + Color Pill Badges
        StorageCardStatsTitle.Text = Strings.T("Thư viện", "Library");
        StorageLblTotalMedia.Text = Strings.T("Tổng số mục:", "Total items:");
        StorageValTotalMedia.Text = Strings.T($"{s.TotalActiveMediaCount} mục", $"{s.TotalActiveMediaCount} items");

        StoragePillPhotosText.Text = Strings.T($"{s.ImageCount} ảnh", $"{s.ImageCount} photos");
        StoragePillPhotos.Background = CreateFrozenBrush(isLight ? Color.FromRgb(220, 252, 231) : Color.FromRgb(20, 83, 45));
        StoragePillPhotosText.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(21, 128, 61) : Color.FromRgb(134, 239, 172));

        StoragePillVideosText.Text = Strings.T($"{s.VideoCount} video", $"{s.VideoCount} videos");
        StoragePillVideos.Background = CreateFrozenBrush(isLight ? Color.FromRgb(219, 234, 254) : Color.FromRgb(30, 58, 138));
        StoragePillVideosText.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(29, 78, 216) : Color.FromRgb(147, 197, 253));

        StoragePillLive.Visibility = s.LivePhotoCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        StoragePillLiveText.Text = $"{s.LivePhotoCount} Live";
        StoragePillLive.Background = CreateFrozenBrush(isLight ? Color.FromRgb(243, 232, 255) : Color.FromRgb(88, 28, 135));
        StoragePillLiveText.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(126, 34, 206) : Color.FromRgb(216, 180, 254));

        StorageLblAlbums.Text = "Album:";
        StorageValAlbums.Text = Strings.T($"{s.AlbumCount} album", $"{s.AlbumCount}");

        StorageLblDuplicates.Text = Strings.T("Ảnh trùng chờ duyệt:", "Pending duplicates:");
        if (s.PendingDuplicateCount > 0)
        {
            StorageValDuplicates.Text = Strings.T(
                $"{s.PendingDuplicateCount} mục ({s.PendingDuplicateGroupCount} cặp)",
                $"{s.PendingDuplicateCount} items ({s.PendingDuplicateGroupCount} pairs)");
            StorageValDuplicatesBadge.Background = CreateFrozenBrush(isLight ? Color.FromRgb(254, 243, 199) : Color.FromRgb(120, 53, 15));
            StorageValDuplicates.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(180, 83, 9) : Color.FromRgb(253, 230, 138));
        }
        else
        {
            StorageValDuplicates.Text = Strings.T("Không có", "None");
            StorageValDuplicatesBadge.Background = CreateFrozenBrush(isLight ? Color.FromRgb(241, 245, 249) : Color.FromRgb(51, 65, 85));
            StorageValDuplicates.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(71, 85, 105) : Color.FromRgb(203, 213, 225));
        }

        StorageLblTrash.Text = Strings.T("Thùng rác:", "Trash:");
        StorageValTrash.Text = s.TrashCount > 0
            ? Strings.T(
                $"{s.TrashCount} mục ({FormatStorageHuman(s.TrashBytes)})",
                $"{s.TrashCount} items ({FormatStorageHuman(s.TrashBytes)})")
            : Strings.T("Trống", "Empty");
        StorageValTrashBadge.Background = CreateFrozenBrush(isLight ? Color.FromRgb(241, 245, 249) : Color.FromRgb(51, 65, 85));
        StorageValTrash.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(71, 85, 105) : Color.FromRgb(203, 213, 225));

        // Bottom Card: Compact Plain-Language Utilities (Theme-aware pastel styling)
        StorageCardToolsTitle.Text = Strings.T("Tiện ích", "Utilities");
        BtnFullVaultBackup.Content = Strings.T("Sao lưu", "Back up");
        BtnRestoreFromZip.Content = Strings.T("Khôi phục sao lưu", "Restore backup");
        TxtBtnStorageDuplicates.Text = Strings.T("Xem ảnh trùng", "Duplicates");
        TxtBtnStorageDuplicatesCount.Text = Strings.T($"{s.PendingDuplicateCount} tệp", $"{s.PendingDuplicateCount} files");
        BtnIntegrityCheck.Content = _integrityCts is not null
            ? Strings.T("Dừng kiểm tra", "Stop check")
            : Strings.T("Kiểm tra toàn vẹn", "Verify integrity");
        BtnVacuumDatabase.Content = Strings.T("Tối ưu dữ liệu", "Optimize data");
        BtnVacuumDatabase.ToolTip = Strings.T(
            "Tối ưu cơ sở dữ liệu và xóa các bản sao trước cập nhật, chỉ giữ 2 bản mới nhất.",
            "Optimize the database and delete all but the two newest pre-upgrade backups.");

        ApplyStorageUtilityButtonsTheme(isLight);

        SectionCountLabel.Text = string.Empty;
    }

    private void ApplyStorageUtilityButtonsTheme(bool isLight)
    {
        BtnRestoreFromZip.Background = CreateFrozenBrush(isLight ? Color.FromRgb(240, 253, 250) : Color.FromRgb(19, 78, 74));
        BtnRestoreFromZip.BorderBrush = CreateFrozenBrush(isLight ? Color.FromRgb(153, 246, 228) : Color.FromRgb(13, 148, 136));
        BtnRestoreFromZip.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(15, 118, 110) : Color.FromRgb(153, 246, 228));

        BtnStorageOpenDuplicates.Background = CreateFrozenBrush(isLight ? Color.FromRgb(255, 247, 237) : Color.FromRgb(67, 20, 7));
        BtnStorageOpenDuplicates.BorderBrush = CreateFrozenBrush(isLight ? Color.FromRgb(254, 215, 170) : Color.FromRgb(194, 65, 12));
        BtnStorageOpenDuplicates.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(154, 52, 18) : Color.FromRgb(253, 186, 116));
        BadgeBtnStorageDuplicates.Background = CreateFrozenBrush(isLight ? Color.FromRgb(255, 237, 213) : Color.FromRgb(124, 45, 18));
        TxtBtnStorageDuplicatesCount.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(154, 52, 18) : Color.FromRgb(254, 215, 170));

        BtnIntegrityCheck.Background = CreateFrozenBrush(isLight ? Color.FromRgb(240, 253, 244) : Color.FromRgb(20, 83, 45));
        BtnIntegrityCheck.BorderBrush = CreateFrozenBrush(isLight ? Color.FromRgb(187, 247, 208) : Color.FromRgb(22, 163, 74));
        BtnIntegrityCheck.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(21, 128, 61) : Color.FromRgb(134, 239, 172));

        BtnVacuumDatabase.Background = CreateFrozenBrush(isLight ? Color.FromRgb(245, 243, 255) : Color.FromRgb(59, 7, 100));
        BtnVacuumDatabase.BorderBrush = CreateFrozenBrush(isLight ? Color.FromRgb(221, 214, 254) : Color.FromRgb(124, 58, 237));
        BtnVacuumDatabase.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(109, 40, 217) : Color.FromRgb(221, 214, 254));
    }

    private static string FormatStorageHuman(long bytes)
    {
        if (bytes >= 1024L * 1024L * 1024L)
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        if (bytes >= 1024L * 1024L)
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        if (bytes >= 1024L)
            return $"{bytes / 1024.0:F0} KB";
        return "0 MB";
    }

    private static string FormatStoragePercent(long bytes, double pct)
    {
        if (bytes <= 0)
            return "0%";
        if (pct < 0.1)
            return "<0.1%";
        return $"{pct:F1}%";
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

    private void OnOpenDriveScannerClick(object sender, RoutedEventArgs e)
    {
        TopCreatePopup.IsOpen = false;
        var dlg = new DriveScannerDialog(_session) { Owner = this };
        if (dlg.ShowDialog() != true || dlg.SelectedFilePaths.Count == 0)
            return;

        var baseCtx = BuildCurrentImportTargetContext();
        var ctx = baseCtx is not null
            ? baseCtx with { MoveSourceOnSameVolume = dlg.MoveSourceOnSameVolume }
            : (dlg.MoveSourceOnSameVolume ? new ImportTargetContext(MoveSourceOnSameVolume: true) : null);

        _session.ImportQueue.EnqueuePaths(dlg.SelectedFilePaths, dlg.SelectedBatchTitle, targetContext: ctx);
        _currentSection = "queue";
        RefreshCurrentView();
        StatusText.Text = Strings.T(
            $"Đã đưa '{dlg.SelectedBatchTitle}' ({dlg.SelectedFilePaths.Count:N0} tệp) vào hàng đợi.",
            $"Queued '{dlg.SelectedBatchTitle}' ({dlg.SelectedFilePaths.Count:N0} files).");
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
                    ModernMessageDialog.ShowInfo(
                        owner: this,
                        title: Strings.T("Kiểm duyệt tệp — LocalVault", "File Validation — LocalVault"),
                        headline: title,
                        subtitle: detail,
                        kind: ModernDialogKind.Warning);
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

    private void OnQueueTabCurrentClick(object sender, RoutedEventArgs e)
    {
        if (!_isViewingQueueHistory) return;
        _isViewingQueueHistory = false;
        UpdateQueueSubTabsVisual();
    }

    private void OnQueueTabHistoryClick(object sender, RoutedEventArgs e)
    {
        if (_isViewingQueueHistory) return;
        _isViewingQueueHistory = true;
        UpdateQueueSubTabsVisual();
        LoadQueueHistoryAsync();
    }

    private void UpdateQueueSubTabsVisual()
    {
        bool isLight = string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase);

        QueueCurrentTabHost.Visibility = _isViewingQueueHistory ? Visibility.Collapsed : Visibility.Visible;
        QueueHistoryTabHost.Visibility = _isViewingQueueHistory ? Visibility.Visible : Visibility.Collapsed;
        QueueHistoryHeaderActions.Visibility = _isViewingQueueHistory ? Visibility.Visible : Visibility.Collapsed;

        TxtQueueTabCurrent.Text = Strings.T("Hàng đợi hiện tại", "Current Queue");
        TxtQueueTabHistory.Text = Strings.T("Lịch sử nhập", "Import History");
        BtnQueueHistoryRefresh.Content = Strings.T("Làm mới", "Refresh");
        BtnQueueHistoryClear.Content = Strings.T("Xóa lịch sử", "Clear history");
        TxtQueueHistoryEmptyTitle.Text = Strings.T("Chưa có lịch sử nhập nào", "No import history yet");
        TxtQueueHistoryEmptySub.Text = Strings.T(
            "Mọi đợt nhập ảnh, video, thư mục hoặc gói Google Takeout sẽ được lưu lại tại đây để bạn tiện tra cứu.",
            "Every folder, file, or Google Takeout import batch will be recorded here for reference.");

        var activeBg = CreateFrozenBrush(isLight ? Color.FromRgb(255, 255, 255) : Color.FromRgb(51, 65, 85));
        var activeBorder = CreateFrozenBrush(isLight ? Color.FromRgb(203, 213, 225) : Color.FromRgb(100, 116, 139));
        var activeFg = CreateFrozenBrush(isLight ? Color.FromRgb(29, 78, 216) : Color.FromRgb(147, 197, 253));
        var inactiveFg = CreateFrozenBrush(isLight ? Color.FromRgb(71, 85, 105) : Color.FromRgb(148, 163, 184));

        BtnQueueTabCurrent.Background = !_isViewingQueueHistory ? activeBg : Brushes.Transparent;
        BtnQueueTabCurrent.BorderBrush = !_isViewingQueueHistory ? activeBorder : Brushes.Transparent;
        BtnQueueTabCurrent.Foreground = !_isViewingQueueHistory ? activeFg : inactiveFg;

        BtnQueueTabHistory.Background = _isViewingQueueHistory ? activeBg : Brushes.Transparent;
        BtnQueueTabHistory.BorderBrush = _isViewingQueueHistory ? activeBorder : Brushes.Transparent;
        BtnQueueTabHistory.Foreground = _isViewingQueueHistory ? activeFg : inactiveFg;
    }

    private void LoadQueueHistoryAsync()
    {
        _ = Task.Run(() =>
        {
            var jobs = _session.Repository.GetImportJobHistory(200);
            return jobs;
        }).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully) return;
            var jobs = t.Result;
            Dispatcher.BeginInvoke(() =>
            {
                var rows = jobs.Select(j => new ImportHistoryRowViewModel(j)).ToList();
                QueueTabHistoryBadgeText.Text = rows.Count.ToString();
                QueueHistoryListBox.ItemsSource = rows;
                QueueHistoryEmptyState.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                QueueHistoryListBox.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }, DispatcherPriority.Background);
        }, TaskScheduler.Default);
    }

    private void OnQueueHistoryRefreshClick(object sender, RoutedEventArgs e)
    {
        LoadQueueHistoryAsync();
    }

    private void OnQueueHistoryClearClick(object sender, RoutedEventArgs e)
    {
        bool confirmed = ModernMessageDialog.ShowConfirm(
            owner: this,
            title: Strings.T("Xóa lịch sử nhập — LocalVault", "Clear import history — LocalVault"),
            headline: Strings.T("Bạn muốn xóa toàn bộ lịch sử các đợt nhập đã hoàn tất?", "Clear all completed import history records?"),
            subtitle: Strings.T(
                "Thao tác này chỉ xóa nhật ký hiển thị trong tab Lịch sử nhập. Toàn bộ ảnh, video và album đã nhập vào kho hoàn toàn không bị ảnh hưởng.",
                "This only removes log entries from Import History. All imported photos, videos, and albums remain untouched."),
            warningFootnote: null,
            kind: ModernDialogKind.Warning,
            confirmText: Strings.T("Xóa lịch sử", "Clear history"),
            cancelText: Strings.T("Hủy", "Cancel"));

        if (!confirmed) return;

        int removed = _session.Repository.ClearCompletedImportJobHistory();
        LoadQueueHistoryAsync();
        StatusText.Text = Strings.T(
            $"Đã xóa {removed} mục trong lịch sử nhập hàng đợi.",
            $"Cleared {removed} import history record(s).");
    }

    private void OnQueueHistoryReimportClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not ImportHistoryRowViewModel row || row.ReimportPaths.Length == 0)
            return;

        _isViewingQueueHistory = false;
        UpdateQueueSubTabsVisual();
        EnqueueWithPreValidation(row.ReimportPaths, null);
    }

    private void OnQueueHistoryReportClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not ImportHistoryRowViewModel row)
            return;

        var dlg = new ImportReportDialog(row.Job, row.Title) { Owner = this };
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
        // Bảo vệ đầu từ HDD: hễ có đợt import đang chạy thì AI, OCR & Semantic tự tạm nhường đường ngay, nhập xong sẽ tự quét tiếp!
        if (snapshot.IsBusy && (_session.AiScanner.IsRunning || _session.DocumentScanner.IsRunning || _session.SemanticSearch.IsIndexing))
        {
            _aiYieldedToImport = true;
            _session.AiScanner.CancelScan();
            _session.DocumentScanner.CancelScan();
            _session.SemanticSearch.CancelIndex();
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
            return _currentSection is "locked" or "storage"
                || (_currentSection == "locked_albums" && task.TargetContext?.TargetAlbumId is long targetId
                    && (!_selectedLockedAlbumId.HasValue || _selectedLockedAlbumId == targetId));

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
            bool importedToFolder = task.TargetContext?.MarkAsLocked == true && task.Report?.ImportedCount > 0;
            if (importedToFolder && _currentSection is ("locked" or "locked_albums")
                && DoesTaskAffectCurrentView(task) && _selectedMediaIds.Count == 0
                && ViewerOverlay.Visibility != Visibility.Visible)
                RefreshCurrentView(forceReload: true);

            if (task.Status == QueueTaskStatus.Failed && !string.IsNullOrWhiteSpace(task.ErrorMessage))
            {
                StatusText.Text = Strings.T($"Lỗi đợt '{task.Title}': {task.ErrorMessage}", $"Failed '{task.Title}': {task.ErrorMessage}");
            }
            else if (task.Report is { } r)
            {
                string refreshHint = _pendingNewMediaCount > 0
                    ? Strings.T(" — Bấm nút Làm mới (↻) hoặc F5 để hiển thị.", " — Click Refresh (↻) or F5 to view.")
                    : string.Empty;
                if (importedToFolder && _currentSection == "locked_albums" && task.TargetContext?.TargetAlbumId is null)
                    refreshHint = Strings.T(" — Đã nhập vào Locked → Folder. Chọn Thêm từ Folder để thêm vào album.",
                        " — Imported into Locked → Folder. Choose Add from Folder to add to an album.");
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

            if (_currentSection == "queue")
                LoadQueueHistoryAsync();
        }, DispatcherPriority.Background);
    }

    private void OnStripeLoaded(object sender,RoutedEventArgs e) => SyncStripe.Start(sender,e);

    private void ApplyQueueSnapshot(ImportQueueSnapshot snapshot)
    {
        int phoneCount = _backups.Count(b => b.Busy || b.Waiting);
        int activeAndWaiting = snapshot.PendingCount + (snapshot.ActiveTask is not null ? 1 : 0) + phoneCount;
        var backup = _backups.FirstOrDefault(b => b.Busy) ?? _backups.FirstOrDefault(b => b.Waiting);
        BadgeQueueText.Text = activeAndWaiting.ToString();
        BadgeQueueBorder.Visibility = activeAndWaiting > 0 ? Visibility.Visible : Visibility.Collapsed;

        BtnStatusOpenQueue.Content = Strings.T($"Hàng đợi ({activeAndWaiting})", $"Queue ({activeAndWaiting})");

        string pauseText = snapshot.IsPaused
            ? Strings.T("Tiếp tục", "Resume")
            : Strings.T("Tạm dừng", "Pause");
        BtnQueuePauseResume.Content = _backups.Length == 0 ? pauseText : pauseText + Strings.T(" nhập", " imports");
        BtnQueuePauseResume.IsEnabled = _backups.Length == 0 || snapshot.IsBusy || snapshot.IsPaused;
        BtnStatusPauseResume.Content = pauseText;
        BtnStatusPauseResume.Icon = new SymbolIcon(snapshot.IsPaused ? SymbolRegular.Play16 : SymbolRegular.Pause16);
        BtnStatusPauseResume.Visibility = snapshot.IsBusy ? Visibility.Visible : Visibility.Collapsed;

        bool isLight = string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase);

        if (!_isTrashPurging)
        {
            var active = snapshot.ActiveTask;
            var phone = backup ?? _backups.FirstOrDefault(b => b.Paused);
            if (active != null || phone != null && !(snapshot.IsPaused && snapshot.PendingCount > 0))
            {
                bool usePhone = active == null;
                bool paused = usePhone ? phone!.Paused : snapshot.IsPaused;
                bool waiting = usePhone && phone!.Waiting;
                double speed = active?.BytesPerSecond ?? phone!.Speed;
                double percent = active?.ProgressPercent ?? phone!.Percent;
                StatusIdlePanel.Visibility = Visibility.Collapsed;
                StatusActiveImportPanel.Visibility = Visibility.Visible;

                if(usePhone && MainProgressBar.Foreground is not DrawingBrush)MainProgressBar.Foreground=SyncStripe.Create();
                else if(!usePhone && MainProgressBar.Foreground is DrawingBrush)MainProgressBar.Foreground=Brushes.DodgerBlue;
                MainProgressBar.Visibility = usePhone && !phone!.Busy ? Visibility.Collapsed : Visibility.Visible;
                MainProgressBar.IsIndeterminate = usePhone ? phone!.Indeterminate :
                    active!.Status == QueueTaskStatus.Validating || (active.TotalFiles <= 0 && active.TotalBytes <= 0);
                if (!MainProgressBar.IsIndeterminate)
                {
                    MainProgressBar.Maximum = 100.0;
                    MainProgressBar.Value = percent;
                }

                StatusActiveIcon.Symbol = paused ? SymbolRegular.PauseCircle20 : usePhone ? SymbolRegular.Phone20 : SymbolRegular.ArrowSyncCircle20;
                StatusActiveIcon.Foreground = CreateFrozenBrush(paused || waiting ? Color.FromRgb(245, 158, 11) : Color.FromRgb(34, 197, 94));

                StatusPercentBadge.Background = CreateFrozenBrush(isLight ? Color.FromRgb(239, 246, 255) : Color.FromRgb(30, 58, 138));
                StatusPercentBadge.BorderBrush = CreateFrozenBrush(isLight ? Color.FromRgb(191, 219, 254) : Color.FromRgb(37, 99, 235));
                StatusPercentText.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(2, 132, 199) : Color.FromRgb(147, 197, 253));
                StatusPercentText.Text = paused ? Strings.T("Tạm dừng", "Paused")
                    : waiting ? Strings.T("Đang chờ", "Waiting")
                    : usePhone && phone!.Indeterminate ? Strings.T("Sao lưu", "Backup")
                    : active?.Status == QueueTaskStatus.Validating ? Strings.T("Kiểm tra", "Check")
                    : $"{percent:F0}%";

                string? detail;
                if (active != null)
                {
                    StatusFileCountText.Text = Strings.T(
                        $"{active.ProcessedFiles} / {Math.Max(1, active.TotalFiles)} tệp",
                        $"{active.ProcessedFiles} / {Math.Max(1, active.TotalFiles)} files");
                    StatusTaskTitleText.Text = active.Title;
                    detail = active.CurrentFileName;
                }
                else
                {
                    var progress = phone!.Progress;
                    StatusFileCountText.Text = progress is { Count: > 0 }
                        ? Strings.T($"{progress.Done:N0} / {progress.Count:N0} tệp", $"{progress.Done:N0} / {progress.Count:N0} files")
                        : Strings.T("Điện thoại", "Phone");
                    StatusTaskTitleText.Text = phone.Name;
                    detail = progress is { Total: > 0 }
                        ? $"{progress.Sent / 1048576d:N1} / {progress.Total / 1048576d:N1} MB"
                        : paused ? null : phone.Status;
                }
                bool hasCurrentFile = !string.IsNullOrWhiteSpace(detail);
                StatusBreadcrumbChevron.Visibility = hasCurrentFile ? Visibility.Visible : Visibility.Collapsed;
                StatusCurrentFileText.Text = detail ?? string.Empty;
                StatusBackingUpPanel.Visibility = usePhone && phone!.Busy ? Visibility.Visible : Visibility.Collapsed;
                if (usePhone && phone!.Busy)
                    StatusBackingUpText.Text = phone.IsDownload
                        ? Strings.T("Đang tải về điện thoại...", "Downloading to phone...")
                        : Strings.T("Đang sao lưu...", "Backing up...");

                if (speed > 1024 && !paused)
                {
                    StatusSpeedBadge.Visibility = Visibility.Visible;
                    StatusSpeedBadge.Background = CreateFrozenBrush(isLight ? Color.FromRgb(239, 246, 255) : Color.FromRgb(30, 58, 138));
                    StatusSpeedBadge.BorderBrush = CreateFrozenBrush(isLight ? Color.FromRgb(191, 219, 254) : Color.FromRgb(37, 99, 235));
                    StatusSpeedText.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(2, 132, 199) : Color.FromRgb(147, 197, 253));
                    StatusSpeedText.Text = $"{speed / (1024.0 * 1024.0):F1} MB/s";
                }
                else
                {
                    StatusSpeedBadge.Visibility = Visibility.Collapsed;
                }
            }
            else if (snapshot.PendingCount > 0 && snapshot.IsPaused)
            {
                StatusActiveImportPanel.Visibility = Visibility.Collapsed;
                StatusIdlePanel.Visibility = Visibility.Visible;
                StatusSpeedBadge.Visibility = Visibility.Collapsed;
                MainProgressBar.Visibility = Visibility.Collapsed;
                StatusText.Text = Strings.T(
                    $"Hàng đợi đang tạm dừng ({snapshot.PendingCount} đợt đang chờ).",
                    $"Queue paused ({snapshot.PendingCount} waiting).");
            }
            else
            {
                StatusActiveImportPanel.Visibility = Visibility.Collapsed;
                StatusIdlePanel.Visibility = Visibility.Visible;
                StatusSpeedBadge.Visibility = Visibility.Collapsed;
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

            int rows = snapshot.Tasks.Count + _backups.Length;
            SectionCountLabel.Text = Strings.T($"{rows} đợt", $"{rows} batch(es)");
            QueueTabCurrentBadgeText.Text = rows.ToString();
            PhoneQueueScroll.Visibility = _backups.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            QueueListContainer.RowDefinitions[0].Height = snapshot.Tasks.Count > 0 || _backups.Length == 0
                ? GridLength.Auto : new GridLength(1, GridUnitType.Star);
            QueueListContainer.RowDefinitions[1].Height = snapshot.Tasks.Count > 0
                ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            PhoneQueueScroll.MaxHeight = snapshot.Tasks.Count > 0 ? 160 : double.PositiveInfinity;
            bool hasTasks = rows > 0;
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
            else if (backup != null)
            {
                QueueStatSpeedText.Text = backup.Speed > 0 ? $"{backup.Speed / 1048576d:F1} MB/s"
                    : backup.Busy ? Strings.T("Đang xử lý", "Working") : Strings.T("Đang chờ", "Waiting");
                QueueStatEtaText.Text = backup.Status;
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

            QueueStatImportedText.Text = Strings.T($"+{totalImportedSession:N0} mục", $"+{totalImportedSession:N0} items");
            QueueStatReviewText.Text = Strings.T($"{totalDuplicatesSession:N0} trùng • {totalRejectedSession:N0} loại", $"{totalDuplicatesSession:N0} dup • {totalRejectedSession:N0} skip");
            ApplyQueueThemeColors();
        }
    }

    private void ApplyQueueThemeColors()
    {
        bool isLight = string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase);

        QueueKpiIconActive.Background = CreateFrozenBrush(isLight ? Color.FromRgb(239, 246, 255) : Color.FromRgb(30, 58, 138));
        QueueKpiIconSpeed.Background = CreateFrozenBrush(isLight ? Color.FromRgb(240, 253, 244) : Color.FromRgb(20, 83, 45));
        QueueKpiIconImported.Background = CreateFrozenBrush(isLight ? Color.FromRgb(240, 253, 250) : Color.FromRgb(19, 78, 74));
        QueueKpiIconReview.Background = CreateFrozenBrush(isLight ? Color.FromRgb(255, 251, 235) : Color.FromRgb(120, 53, 15));

        BtnQueueAddFiles.Background = CreateFrozenBrush(isLight ? Color.FromRgb(239, 246, 255) : Color.FromRgb(30, 58, 138));
        BtnQueueAddFiles.BorderBrush = CreateFrozenBrush(isLight ? Color.FromRgb(191, 219, 254) : Color.FromRgb(37, 99, 235));
        BtnQueueAddFiles.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(29, 78, 216) : Color.FromRgb(147, 197, 253));

        BtnQueueAddFolder.Background = CreateFrozenBrush(isLight ? Color.FromRgb(254, 252, 232) : Color.FromRgb(113, 63, 18));
        BtnQueueAddFolder.BorderBrush = CreateFrozenBrush(isLight ? Color.FromRgb(253, 224, 71) : Color.FromRgb(202, 138, 4));
        BtnQueueAddFolder.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(161, 98, 7) : Color.FromRgb(254, 240, 138));

        BtnQueueAddArchive.Background = CreateFrozenBrush(isLight ? Color.FromRgb(250, 245, 255) : Color.FromRgb(88, 28, 135));
        BtnQueueAddArchive.BorderBrush = CreateFrozenBrush(isLight ? Color.FromRgb(233, 213, 255) : Color.FromRgb(147, 51, 234));
        BtnQueueAddArchive.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(126, 34, 206) : Color.FromRgb(233, 213, 255));

        BtnQueueDriveScan.Background = CreateFrozenBrush(isLight ? Color.FromRgb(240, 249, 255) : Color.FromRgb(12, 74, 110));
        BtnQueueDriveScan.BorderBrush = CreateFrozenBrush(isLight ? Color.FromRgb(186, 230, 253) : Color.FromRgb(2, 132, 199));
        BtnQueueDriveScan.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(3, 105, 161) : Color.FromRgb(186, 230, 253));

        BtnQueueClearDone.Background = CreateFrozenBrush(isLight ? Color.FromRgb(240, 253, 244) : Color.FromRgb(20, 83, 45));
        BtnQueueClearDone.BorderBrush = CreateFrozenBrush(isLight ? Color.FromRgb(187, 247, 208) : Color.FromRgb(22, 163, 74));
        BtnQueueClearDone.Foreground = CreateFrozenBrush(isLight ? Color.FromRgb(21, 128, 61) : Color.FromRgb(134, 239, 172));

        UpdateQueueSubTabsVisual();
    }

    // --- Drag & Drop Handlers (Hỗ trợ kéo thả nhiều đợt liên tiếp, không chặn UI) ---

    private void MainWindow_PreviewDragEnter(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(PersonDragFormat))
            return;

        if (IsAlbumOverview && ViewerOverlay.Visibility != Visibility.Visible && e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            DropOverlay.Visibility = Visibility.Collapsed;
            var targetAlbum = FindAlbumCardUnderDragPoint(e);
            UpdateAlbumOverviewDragSpotlight(targetAlbum, isDraggingOnAlbums: true);
            e.Effects = targetAlbum is not null || _currentSection == "locked_albums" ? DragDropEffects.Copy : DragDropEffects.None;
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
                DropOverlaySubtitle.Text = ctx.TargetAlbumId.HasValue
                    ? Strings.T($"Tệp sẽ được tự động thêm vào album khóa “{ctx.TargetAlbumName}”.",
                        $"Files will also be added to the locked album “{ctx.TargetAlbumName}”.")
                    : Strings.T("Tệp sẽ chỉ hiển thị trong Locked → Folder.", "Files will appear only in Locked → Folder.");
            }
            else if (ctx is { MarkAsFavorite: true })
            {
                DropOverlayTitle.Text = Strings.T(
                    "Thả vào đây để nhập & tự đánh dấu Yêu thích (♥)",
                    "Drop here to import & mark as Favorite (♥)");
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
        if (e.Data.GetDataPresent(PersonDragFormat))
            return;

        if (IsAlbumOverview && ViewerOverlay.Visibility != Visibility.Visible && e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            DropOverlay.Visibility = Visibility.Collapsed;
            var targetAlbum = FindAlbumCardUnderDragPoint(e);
            UpdateAlbumOverviewDragSpotlight(targetAlbum, isDraggingOnAlbums: true);
            e.Effects = targetAlbum is not null || _currentSection == "locked_albums" ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
            return;
        }

        e.Effects = CanAcceptFileDrop(e) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void MainWindow_PreviewDragLeave(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(PersonDragFormat))
            return;

        var pos = e.GetPosition(this);
        if (pos.X <= 0 || pos.Y <= 0 || pos.X >= ActualWidth || pos.Y >= ActualHeight)
        {
            DropOverlay.Visibility = Visibility.Collapsed;
            UpdateAlbumOverviewDragSpotlight(null, isDraggingOnAlbums: false);
        }
    }

    private void MainWindow_PreviewDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(PersonDragFormat))
            return;

        DropOverlay.Visibility = Visibility.Collapsed;

        if (IsAlbumOverview && ViewerOverlay.Visibility != Visibility.Visible)
        {
            var targetAlbum = FindAlbumCardUnderDragPoint(e);
            UpdateAlbumOverviewDragSpotlight(null, isDraggingOnAlbums: false);

            if (targetAlbum is null && _currentSection != "locked_albums")
                return;

            if (e.Data.GetData(DataFormats.FileDrop) is not string[] albumDroppedPaths || albumDroppedPaths.Length == 0)
                return;

            e.Handled = true;
            var albumCtx = new ImportTargetContext(targetAlbum?.Id, targetAlbum?.Name,
                MarkAsLocked: _currentSection == "locked_albums");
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
        || _currentSection is "locked" or "locked_albums"
        || _currentSection == "queue"
        || (_currentSection == "albums" && _selectedAlbumId.HasValue);

    private bool CanAcceptFileDrop(DragEventArgs e)
    {
        if (ViewerOverlay.Visibility == Visibility.Visible)
            return false;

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

    private string GetVlcFileCachingOption() => _isHddVault ? "--file-caching=900" : "--file-caching=350";

    private void BeginVlcStartupDiskPriority(int expectedVersion)
    {
        if (Interlocked.Exchange(ref _vlcStartupLoadHeld, 1) == 0)
            _session.BeginViewerMediaLoad();

        // Safety net: tự nhả cờ ưu tiên sau 2.5s nếu video không phát được hoặc bị dừng sớm
        _ = Task.Delay(2500).ContinueWith(_ =>
        {
            if (_viewerOpenVersion == expectedVersion)
                EndVlcStartupDiskPriority();
        }, TaskScheduler.Default);
    }

    private void EndVlcStartupDiskPriority()
    {
        if (Interlocked.Exchange(ref _vlcStartupLoadHeld, 0) == 1)
            _session.EndViewerMediaLoad();
    }

    private async Task<LibVLC?> EnsureLibVlcAsync()
    {
        if (_isWindowClosing)
            return null;

        if (_libVlc is not null)
            return _libVlc;

        await _libVlcInitLock.WaitAsync();
        try
        {
            if (_isWindowClosing)
                return null;

            if (_libVlc is null)
            {
                string fileCachingArg = GetVlcFileCachingOption();
                // Khởi tạo LibVLC native core (được làm ấm nền sau khi Thư viện hiện xong, hoặc chạy ngay khi mở video)
                var created = await Task.Run(() =>
                {
                    LibVLCSharp.Shared.Core.Initialize();
                    return new LibVLC("--no-video-title-show", fileCachingArg);
                });

                if (_isWindowClosing)
                {
                    try { created.Dispose(); } catch { }
                    return null;
                }

                _libVlc = created;
            }
            return _libVlc;
        }
        catch (Exception ex)
        {
            _ = Dispatcher.BeginInvoke(() =>
                StatusText.Text = $"Không thể khởi tạo trình phát video LibVLC: {ex.Message}");
            return null;
        }
        finally
        {
            _libVlcInitLock.Release();
        }
    }

    private async Task PrewarmVlcInBackgroundAsync()
    {
        try
        {
            if (_isWindowClosing)
                return;

            var vlc = await EnsureLibVlcAsync().ConfigureAwait(false);
            if (vlc is null || _isWindowClosing)
                return;

            await _vlcOpLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_isWindowClosing && _libVlc is not null && _vlcPlayer is null)
                {
                    EnsureSingleVlcPlayerLocked(vlc, IntPtr.Zero);
                }
            }
            finally
            {
                _vlcOpLock.Release();
            }
        }
        catch { }
    }

    private async Task OpenViewerAsync(MediaItem item, string? directFullPathOverride = null)
    {
        int openVersion = Interlocked.Increment(ref _viewerOpenVersion);

        _viewingMedia = item;
        _viewingDirectPathOverride = directFullPathOverride;
        _viewerZoom = 1.0;
        ResetViewerRotation();
        _videoSpeed = 1.0f;
        UpdateVideoSpeedBadge();
        _videoProgressTimer.Stop();
        _viewerIdleTimer.Stop();
        _viewerToastTimer.Stop();
        HideSeekHoverPreview();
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
        SetPlacesMapAirspaceHidden(true);
        ViewerOverlay.Visibility = Visibility.Visible;
        ApplyViewerZoomLayout();
        if (ViewerPlaylistPanel.Visibility == Visibility.Visible)
            SyncViewerPlaylistActiveItem(item);

        if (item.MediaType == MediaKind.Video)
        {
            _session.SetViewerVideoPlaying(true);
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
            _session.SetViewerVideoPlaying(false);
            StopVlcInBackgroundSerialized(openVersion);
            VideoHostContainer.Visibility = Visibility.Collapsed;
            VideoControlsPanel.Visibility = Visibility.Collapsed;
            ViewerTopLoadingPill.Visibility = Visibility.Collapsed;
            ImageViewerScroll.Visibility = Visibility.Visible;
            BtnViewerZoomToggle.Visibility = Visibility.Visible;
            BtnViewerPrev.Visibility = Visibility.Visible;
            BtnViewerNext.Visibility = Visibility.Visible;
            StartViewerIdleMonitor();

            // 1. Nếu ảnh nét đã có trong LRU RAM Cache (vừa xem hoặc đã prefetch kế bên) -> hiện tức thì < 5ms, không hiện loading!
            var cachedFull = TryGetCachedFullImage(fullPath);
            Task fullImageTask;
            if (cachedFull is not null)
            {
                FullViewerImage.Source = cachedFull;
                ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
                ApplyViewerZoomLayout();
                fullImageTask = Task.CompletedTask;
            }
            else
            {
                // Chỉ lấy từ RAM cache (0ms, tuyệt đối không đọc đĩa đồng bộ trên UI thread!)
                var cachedThumb = TryGetCachedThumbnailOnly(item.ThumbnailRelativePath);
                if (cachedThumb is not null)
                    FullViewerImage.Source = cachedThumb;

                ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
                ApplyViewerZoomLayout();

                // Chỉ hiện "Đang tải ảnh nét..." nếu thực sự giải mã lâu hơn 180ms (tránh nháy hộp đen giữa màn hình)
                bool decodeCompleted = false;
                _ = Task.Delay(180).ContinueWith(_ =>
                {
                    if (!decodeCompleted && _viewerOpenVersion == openVersion && ViewerOverlay.Visibility == Visibility.Visible)
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (!decodeCompleted && _viewerOpenVersion == openVersion && ViewerOverlay.Visibility == Visibility.Visible)
                            {
                                ViewerLoadingText.Text = "Đang tải ảnh nét...";
                                ViewerLoadingOverlay.Visibility = Visibility.Visible;
                            }
                        });
                    }
                }, TaskScheduler.Default);

                fullImageTask = Task.Run(() =>
                {
                    _session.BeginViewerMediaLoad();
                    try
                    {
                        var bmp = DecodeHighResImageFast(fullPath);
                        if (bmp is not null)
                            PutCachedFullImage(fullPath, bmp);
                        return bmp;
                    }
                    finally
                    {
                        _session.EndViewerMediaLoad();
                    }
                }).ContinueWith(t =>
                {
                    decodeCompleted = true;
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
            }

            // Chờ ảnh nét hiện xong trước khi đọc thêm Live Photo / Prefetch để KHÔNG tranh đầu từ HDD với ảnh đang xem!
            await fullImageTask;
            if (_viewerOpenVersion != openVersion || ViewerOverlay.Visibility != Visibility.Visible)
                return;

            // Tải trước (prefetch) ảnh kế tiếp (+1) và ảnh trước (-1) ở nền khi rảnh
            PrefetchAdjacentViewerItems(item, openVersion);

            // Nếu là Live Photo, kiểm tra & trích xuất luồng video (có cache MP4) + làm ấm sẵn LibVLC
            if (item.MediaType == MediaKind.LivePhoto)
            {
                _ = EnsureLibVlcAsync();
                var liveResult = await Task.Run(() =>
                {
                    _session.BeginViewerMediaLoad();
                    try
                    {
                        string? videoPath = ResolveLivePhotoVideoPath(item, fullPath, out string desc, out string? tempExtracted);
                        return (videoPath, desc, tempExtracted);
                    }
                    finally
                    {
                        _session.EndViewerMediaLoad();
                    }
                });

                if (_viewerOpenVersion != openVersion || ViewerOverlay.Visibility != Visibility.Visible)
                {
                    return;
                }

                _activeLiveVideoPath = liveResult.videoPath;
                _tempExtractedMotionMp4 = null; // Quản lý tập trung qua _motionPhotoCacheLru để tái sử dụng tức thì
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
        UpdateInfoQualityBadge(item.Width, item.Height);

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
            BtnOpenGoogleMaps.Visibility = Visibility.Visible;
            InfoMiniMapCard.Visibility = Visibility.Visible;
            if (ViewerInfoPanel.Visibility == Visibility.Visible)
                LoadInfoMiniMapAsync(item.Latitude.Value, item.Longitude.Value);
        }
        else
        {
            InfoLocationTitle.Text = "Chưa có vị trí GPS";
            InfoLocationSub.Text = "Không tìm thấy tọa độ trong metadata";
            BtnOpenGoogleMaps.Visibility = Visibility.Collapsed;
            InfoMiniMapCard.Visibility = Visibility.Collapsed;
            InfoMiniMapImage.Source = null;
            CancelInfoMiniMapLoad();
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

    private void UpdateInfoQualityBadge(int width, int height)
    {
        var badge = ResolveQualityBadge(width, height);
        if (badge is null)
        {
            InfoQualityBadge.Visibility = Visibility.Collapsed;
            return;
        }

        InfoQualityTopText.Text = badge.Value.Top;
        InfoQualityBottomText.Text = badge.Value.Bottom;
        InfoQualityBadge.ToolTip = $"{badge.Value.Top} {badge.Value.Bottom} ({width} × {height})";
        InfoQualityBadge.Visibility = Visibility.Visible;
    }

    private static (string Top, string Bottom)? ResolveQualityBadge(int width, int height)
    {
        if (width <= 0 || height <= 0)
            return null;

        int shortSide = Math.Min(width, height);
        int longSide = Math.Max(width, height);

        if (shortSide >= 8640 && longSide >= 14000) return ("16K", "ULTRA HD");
        if (shortSide >= 4320 && longSide >= 7000) return ("8K", "ULTRA HD");
        if (shortSide >= 3160 && longSide >= 5800) return ("6K", "ULTRA HD");
        if (shortSide >= 2880 && longSide >= 5000) return ("5K", "ULTRA HD");
        if (shortSide >= 2160) return ("4K", "ULTRA HD");
        if (shortSide >= 1440) return ("1440p", "QUAD HD");
        if (shortSide >= 1080) return ("1080p", "FULL HD");
        if (shortSide >= 720) return ("720p", "HD");
        if (shortSide >= 480) return ("480p", "SD");
        if (shortSide >= 360) return ("360p", "SD");
        if (shortSide >= 240) return ("240p", "SD");
        if (shortSide >= 144) return ("144p", "SD");
        return null;
    }

    private void UpdateViewerTopBarStates(MediaItem item)
    {
        IconViewerFav.Filled = item.IsFavorite;
        IconViewerFav.Foreground = item.IsFavorite
            ? new SolidColorBrush(Color.FromRgb(239, 51, 75))
            : Brushes.White;

        IconViewerTrash.Symbol = item.TrashedAtUtc.HasValue ? SymbolRegular.ArrowUndo20 : SymbolRegular.Delete20;
        BtnViewerTrash.ToolTip = item.TrashedAtUtc.HasValue ? "Khôi phục từ Thùng rác" : "Đưa vào Thùng rác";

        TxtMenuArchive.Text = item.IsArchived ? "Bỏ lưu trữ (Unarchive)" : "Lưu trữ (Archive)";
        TxtMenuAddToAlbum.Text = item.IsLocked ? LockedAlbumActionText : Strings.T("Thêm vào album", "Add to album");
        TxtMenuLock.Text = item.IsLocked ? Strings.T("Bỏ khóa", "Unlock") : Strings.T("Khóa", "Lock");
        TxtMenuDocument.Text = item.IsDocument ? "Bỏ đánh dấu Tài liệu" : "Đánh dấu là Tài liệu";
        TxtMenuShareLan.Text = Strings.T("Chia sẻ qua LAN", "Share over LAN");
        BtnViewerShareLan.Visibility = (item.IsLocked || item.TrashedAtUtc.HasValue)
            ? Visibility.Collapsed
            : Visibility.Visible;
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
            bool rotated90 = (_viewerRotationDegrees % 180) != 0;
            FullViewerImage.MaxWidth = rotated90 ? stageH : stageW;
            FullViewerImage.MaxHeight = rotated90 ? stageW : stageH;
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
            bool rotated90 = (_viewerRotationDegrees % 180) != 0;
            double effW = rotated90 ? _activeVideoAspectHeight : _activeVideoAspectWidth;
            double effH = rotated90 ? _activeVideoAspectWidth : _activeVideoAspectHeight;
            double scale = Math.Min(stageW / effW, stageH / effH);
            double newW = Math.Max(64, Math.Floor(effW * scale));
            double newH = Math.Max(64, Math.Floor(effH * scale));
            // Tránh gán lại Width/Height nếu không đổi -> ngăn Direct3D11 SwapChain reset/khựng ở khung hình đầu tiên!
            if (double.IsNaN(NativeVideoHost.Width) || Math.Abs(NativeVideoHost.Width - newW) >= 1.0)
                NativeVideoHost.Width = newW;
            if (double.IsNaN(NativeVideoHost.Height) || Math.Abs(NativeVideoHost.Height - newH) >= 1.0)
                NativeVideoHost.Height = newH;
        }
        else
        {
            if (double.IsNaN(NativeVideoHost.Width) || Math.Abs(NativeVideoHost.Width - stageW) >= 1.0)
                NativeVideoHost.Width = stageW;
            if (double.IsNaN(NativeVideoHost.Height) || Math.Abs(NativeVideoHost.Height - stageH) >= 1.0)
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
        bool opening = ViewerInfoPanel.Visibility != Visibility.Visible;
        if (opening && ViewerPlaylistPanel.Visibility == Visibility.Visible)
            SetViewerPlaylistPanelVisible(false);
        ViewerInfoPanel.Visibility = opening ? Visibility.Visible : Visibility.Collapsed;
        if (opening && _viewingMedia is { Latitude: not null, Longitude: not null })
            LoadInfoMiniMapAsync(_viewingMedia.Latitude.Value, _viewingMedia.Longitude.Value);
        else if (!opening)
            CancelInfoMiniMapLoad();
    }

    private void ResetViewerRotation()
    {
        _viewerRotationDegrees = 0;
        _vlcPauseOnNextPlaying = false;
        if (FullViewerImage is not null)
            FullViewerImage.LayoutTransform = Transform.Identity;
        if (BtnViewerRotate is not null)
            BtnViewerRotate.ClearValue(BackgroundProperty);
        if (IconViewerRotate is not null)
            IconViewerRotate.Foreground = Brushes.White;
    }

    private void OnViewerRotateClick(object sender, RoutedEventArgs e)
    {
        if (_viewingMedia is null || ViewerOverlay.Visibility != Visibility.Visible)
            return;

        WakeViewerChrome();
        _viewerRotationDegrees = (_viewerRotationDegrees + 90) % 360;

        if (_viewerRotationDegrees != 0)
        {
            BtnViewerRotate.Background = new SolidColorBrush(Color.FromArgb(46, 59, 130, 246));
            IconViewerRotate.Foreground = new SolidColorBrush(Color.FromRgb(96, 165, 250));
        }
        else
        {
            BtnViewerRotate.ClearValue(BackgroundProperty);
            IconViewerRotate.Foreground = Brushes.White;
        }

        if (_viewingMedia.MediaType == MediaKind.Video)
        {
            long resumeMs = 0;
            bool wasPaused = false;
            try
            {
                var p = _vlcPlayer;
                if (p is not null)
                {
                    resumeMs = Math.Max(0, p.Time);
                    wasPaused = p.State == VLCState.Paused;
                }
            }
            catch { }

            string full = !string.IsNullOrWhiteSpace(_viewingDirectPathOverride)
                ? _viewingDirectPathOverride
                : _session.Paths.ToFullPath(_viewingMedia.RelativePath);

            ApplyVideoHostAspectLayout();
            ViewerTopLoadingText.Text = _viewerRotationDegrees == 0
                ? "Đang đặt lại hướng video..."
                : $"Đang xoay {_viewerRotationDegrees}°...";
            ViewerTopLoadingPill.Visibility = Visibility.Visible;

            int ver = _viewerOpenVersion;
            _ = StartVlcPlaybackAsync(full, ver, isLiveClip: false, resumeMs: resumeMs, startPaused: wasPaused, rateOverride: _videoSpeed);
        }
        else
        {
            FullViewerImage.LayoutTransform = _viewerRotationDegrees == 0
                ? Transform.Identity
                : new RotateTransform(_viewerRotationDegrees);
            _viewerZoom = 1.0;
            ApplyViewerZoomLayout();
        }
    }

    private void OnViewerPlaylistToggleClick(object sender, RoutedEventArgs e)
    {
        WakeViewerChrome();
        bool opening = ViewerPlaylistPanel.Visibility != Visibility.Visible;
        SetViewerPlaylistPanelVisible(opening);
    }

    private void SetViewerPlaylistPanelVisible(bool visible)
    {
        if (visible)
        {
            if (ViewerInfoPanel.Visibility == Visibility.Visible)
            {
                ViewerInfoPanel.Visibility = Visibility.Collapsed;
                CancelInfoMiniMapLoad();
            }
            ViewerPlaylistPanel.Visibility = Visibility.Visible;
            BtnViewerPlaylistToggle.Background = new SolidColorBrush(Color.FromArgb(46, 59, 130, 246));
            IconViewerPlaylist.Foreground = new SolidColorBrush(Color.FromRgb(96, 165, 250));
            PopulateViewerPlaylist();
        }
        else
        {
            ViewerPlaylistPanel.Visibility = Visibility.Collapsed;
            BtnViewerPlaylistToggle.ClearValue(BackgroundProperty);
            IconViewerPlaylist.Foreground = Brushes.White;
            Interlocked.Increment(ref _playlistSessionVersion);
        }
    }

    private void PopulateViewerPlaylist()
    {
        int sessionVer = Interlocked.Increment(ref _playlistSessionVersion);
        _suppressPlaylistSelectionChanged = true;
        try
        {
            _viewerPlaylistRows.Clear();
            long activeId = _viewingMedia?.Id ?? -1;
            ViewerPlaylistRowItem? activeRow = null;
            int activeIdx = -1;

            for (int i = 0; i < _currentMediaItems.Count; i++)
            {
                var m = _currentMediaItems[i];
                bool isCur = m.Id == activeId;
                var cached = TryGetCachedThumbnailOnly(m.ThumbnailRelativePath);
                var row = new ViewerPlaylistRowItem(m, cached, isCur);
                _viewerPlaylistRows.Add(row);
                if (isCur)
                {
                    activeRow = row;
                    activeIdx = i;
                }
            }

            if (ViewerPlaylistList.ItemsSource != _viewerPlaylistRows)
                ViewerPlaylistList.ItemsSource = _viewerPlaylistRows;

            ViewerPlaylistTitle.Text = Strings.T("Danh sách", "Playlist");
            UpdateViewerPlaylistSubtitle(activeIdx);

            if (activeRow is not null)
            {
                ViewerPlaylistList.SelectedItem = activeRow;
                Dispatcher.BeginInvoke(() =>
                {
                    if (_playlistSessionVersion == sessionVer && ViewerPlaylistPanel.Visibility == Visibility.Visible)
                        ViewerPlaylistList.ScrollIntoView(activeRow);
                }, DispatcherPriority.Loaded);
            }
        }
        finally
        {
            _suppressPlaylistSelectionChanged = false;
        }
    }

    private void SyncViewerPlaylistActiveItem(MediaItem activeItem)
    {
        if (_viewerPlaylistRows.Count != _currentMediaItems.Count)
        {
            PopulateViewerPlaylist();
            return;
        }

        _suppressPlaylistSelectionChanged = true;
        try
        {
            ViewerPlaylistRowItem? activeRow = null;
            int activeIdx = -1;
            for (int i = 0; i < _viewerPlaylistRows.Count; i++)
            {
                var row = _viewerPlaylistRows[i];
                bool isCur = row.Item.Id == activeItem.Id;
                row.IsCurrent = isCur;
                if (isCur)
                {
                    activeRow = row;
                    activeIdx = i;
                }
            }

            UpdateViewerPlaylistSubtitle(activeIdx);

            if (activeRow is not null)
            {
                ViewerPlaylistList.SelectedItem = activeRow;
                ViewerPlaylistList.ScrollIntoView(activeRow);
            }
        }
        finally
        {
            _suppressPlaylistSelectionChanged = false;
        }
    }

    private void UpdateViewerPlaylistSubtitle(int activeIdx)
    {
        bool hasExactTotal = _scrubberTotalCount > 0;
        int totalCount = hasExactTotal ? _scrubberTotalCount : _currentMediaItems.Count;
        string suffix = (!hasExactTotal && _hasMoreMediaItems) ? "+" : string.Empty;

        if (activeIdx >= 0)
        {
            int globalPos = _loadedWindowStartOffset + activeIdx + 1;
            if (totalCount < globalPos) totalCount = globalPos;
            ViewerPlaylistSubtitle.Text = $"{globalPos:N0} / {totalCount:N0}{suffix}";
        }
        else
        {
            ViewerPlaylistSubtitle.Text = Strings.T($"{totalCount:N0}{suffix} mục", $"{totalCount:N0}{suffix} items");
        }
    }

    private void AppendNewItemsToViewerPlaylist()
    {
        if (_currentMediaItems.Count <= _viewerPlaylistRows.Count)
        {
            int idx = _viewingMedia is not null ? _currentMediaItems.FindIndex(m => m.Id == _viewingMedia.Id) : -1;
            UpdateViewerPlaylistSubtitle(idx);
            return;
        }

        long activeId = _viewingMedia?.Id ?? -1;
        for (int i = _viewerPlaylistRows.Count; i < _currentMediaItems.Count; i++)
        {
            var m = _currentMediaItems[i];
            var cached = TryGetCachedThumbnailOnly(m.ThumbnailRelativePath);
            _viewerPlaylistRows.Add(new ViewerPlaylistRowItem(m, cached, m.Id == activeId));
        }

        int activeIdx = activeId > 0 ? _currentMediaItems.FindIndex(m => m.Id == activeId) : -1;
        UpdateViewerPlaylistSubtitle(activeIdx);
    }

    private void ViewerPlaylistList_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (ViewerPlaylistPanel.Visibility != Visibility.Visible || !_hasMoreMediaItems || _isLoadingMoreMedia)
            return;

        if (e.ExtentHeight > 0 && (e.VerticalOffset + e.ViewportHeight) >= e.ExtentHeight - 450)
        {
            LoadMoreMediaZoneAsync(_mediaLoadVersion, _currentSection, BlueZoneChunkSize);
        }
    }

    private void ViewerPlaylistList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressPlaylistSelectionChanged)
            return;
        if (ViewerPlaylistList.SelectedItem is ViewerPlaylistRowItem row && row.Item.Id != _viewingMedia?.Id)
        {
            _ = OpenViewerAsync(row.Item);
        }
    }

    private void ViewerPlaylistRow_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is ViewerPlaylistRowItem row && row.Item.Id != _viewingMedia?.Id)
        {
            _ = OpenViewerAsync(row.Item);
        }
    }

    private void ViewerPlaylistRow_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is ViewerPlaylistRowItem row)
            QueuePlaylistRowThumbnail(row);
    }

    private void ViewerPlaylistRow_DataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is ViewerPlaylistRowItem row)
            QueuePlaylistRowThumbnail(row);
    }

    private void QueuePlaylistRowThumbnail(ViewerPlaylistRowItem row)
    {
        if (row.Thumbnail is not null || !row.TryMarkThumbRequested())
            return;

        string? relThumb = row.Item.ThumbnailRelativePath;
        if (string.IsNullOrWhiteSpace(relThumb))
            return;

        var cached = TryGetCachedThumbnailOnly(relThumb);
        if (cached is not null)
        {
            row.Thumbnail = cached;
            return;
        }

        int sessionVer = _playlistSessionVersion;
        string fullThumb = _session.Paths.ToFullPath(relThumb);
        _ = Task.Run(async () =>
        {
            await _playlistThumbLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_playlistSessionVersion != sessionVer || _isWindowClosing)
                    return;

                var bmp = LoadBitmapFromFile(fullThumb);
                if (bmp is not null)
                {
                    _thumbCache.Set(relThumb, bmp);
                    if (_playlistSessionVersion == sessionVer)
                    {
                        _ = Dispatcher.BeginInvoke(() =>
                        {
                            if (_playlistSessionVersion == sessionVer)
                                row.Thumbnail = bmp;
                        }, DispatcherPriority.Background);
                    }
                }
            }
            catch { }
            finally
            {
                _playlistThumbLock.Release();
            }
        });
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

    private int _viewerCopyFlashVersion;

    private async void OnViewerCopyClick(object sender, RoutedEventArgs e)
    {
        if (_viewingMedia is null) return;

        string srcFull = !string.IsNullOrWhiteSpace(_viewingDirectPathOverride)
            ? _viewingDirectPathOverride
            : _session.Paths.ToFullPath(_viewingMedia.RelativePath);

        bool isVideo = _viewingMedia.MediaType == MediaKind.Video;
        bool fileExists = File.Exists(srcFull);

        try
        {
            var data = new DataObject();

            if (isVideo)
            {
                if (!fileExists)
                {
                    ShowViewerToast(Strings.T("Không tìm thấy tệp video gốc.", "Original video file not found."));
                    return;
                }
                var files = new System.Collections.Specialized.StringCollection { srcFull };
                data.SetFileDropList(files);
            }
            else
            {
                BitmapSource? bmp = FullViewerImage.Source as BitmapSource;
                if (bmp is null && fileExists)
                {
                    bmp = await Task.Run(() => DecodeHighResImageFast(srcFull));
                    if (_isWindowClosing) return;
                }

                if (bmp is not null)
                {
                    int angle = ((_viewerRotationDegrees % 360) + 360) % 360;
                    if (angle != 0)
                    {
                        var rotated = new TransformedBitmap(bmp, new RotateTransform(angle));
                        rotated.Freeze();
                        bmp = rotated;
                    }
                    data.SetImage(bmp);
                }

                if (fileExists)
                {
                    var files = new System.Collections.Specialized.StringCollection { srcFull };
                    data.SetFileDropList(files);
                }

                if (bmp is null && !fileExists)
                {
                    ShowViewerToast(Strings.T("Không thể sao chép ảnh này.", "Unable to copy this photo."));
                    return;
                }
            }

            // Thử tối đa 4 lần phòng trường hợp Clipboard Windows bị ứng dụng khác khóa tạm thời
            Exception? lastErr = null;
            bool copied = false;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    Clipboard.SetDataObject(data, true);
                    copied = true;
                    break;
                }
                catch (Exception ex)
                {
                    lastErr = ex;
                    await Task.Delay(45);
                }
            }

            if (!copied)
            {
                ShowViewerToast(Strings.T($"Không thể truy cập khay nhớ tạm: {lastErr?.Message}", $"Clipboard busy: {lastErr?.Message}"));
                return;
            }

            ShowViewerToast(isVideo
                ? Strings.T("Đã sao chép video (nhấn Ctrl+V để dán)", "Video copied (press Ctrl+V to paste)")
                : Strings.T("Đã sao chép ảnh (nhấn Ctrl+V để dán)", "Photo copied (press Ctrl+V to paste)"));

            int flashVer = Interlocked.Increment(ref _viewerCopyFlashVersion);
            IconViewerCopy.Symbol = SymbolRegular.Checkmark20;
            IconViewerCopy.Foreground = new SolidColorBrush(Color.FromRgb(74, 222, 128));
            await Task.Delay(1300);
            if (!_isWindowClosing && flashVer == _viewerCopyFlashVersion)
            {
                IconViewerCopy.Symbol = SymbolRegular.Copy20;
                IconViewerCopy.Foreground = Brushes.White;
            }
        }
        catch (Exception ex)
        {
            ShowViewerToast(Strings.T($"Lỗi sao chép: {ex.Message}", $"Copy failed: {ex.Message}"));
        }
    }

    private void OnViewerDownloadClick(object sender, RoutedEventArgs e)
    {
        if (_viewingMedia is null) return;
        string srcFull = _session.Paths.ToFullPath(_viewingMedia.RelativePath);
        if (!File.Exists(srcFull))
        {
            ModernMessageDialog.ShowError(this, Strings.T("Không tìm thấy tệp gốc trong kho.", "Original file not found in vault."));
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
                var (primaryDest, liveDest) = _session.ExportMediaItem(_viewingMedia, dlg.FileName, overwrite: true);
                StatusText.Text = liveDest is not null
                    ? Strings.T($"Đã tải về kèm video Live Photo: {primaryDest}", $"Exported with Live Photo video: {primaryDest}")
                    : Strings.T($"Đã tải về: {primaryDest}", $"Exported: {primaryDest}");
                var bullets = new List<ModernDialogBullet>
                {
                    new(SymbolRegular.FolderOpen20, Color.FromRgb(37, 99, 235), primaryDest)
                };
                if (liveDest is not null)
                    bullets.Add(new(SymbolRegular.Record20, Color.FromRgb(124, 58, 237), Strings.T($"Kèm video Live Photo: {Path.GetFileName(liveDest)}", $"Includes Live Photo video: {Path.GetFileName(liveDest)}")));

                ModernMessageDialog.ShowInfo(
                    owner: this,
                    title: Strings.T("Tải về — LocalVault", "Download — LocalVault"),
                    headline: Strings.T("Đã lưu bản gốc thành công!", "Original file saved!"),
                    bullets: bullets,
                    kind: ModernDialogKind.Success);
            }
            catch (Exception ex)
            {
                ModernMessageDialog.ShowError(this, Strings.T($"Không thể lưu tệp: {ex.Message}", $"Could not save file: {ex.Message}"));
            }
        }
    }

    private void OnViewerAddToAlbumClick(object sender, RoutedEventArgs e)
    {
        ViewerMorePopup.IsOpen = false;
        if (_viewingMedia is null || _viewingMedia.TrashedAtUtc.HasValue) return;

        bool locked = _viewingMedia.IsLocked;
        var existingAlbums = _session.Repository.GetAlbums(isLocked: locked);
        var dlg = new ModernAlbumDialog(
            title: locked ? LockedAlbumActionText : Strings.T("Thêm vào album", "Add to album"),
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
            long albumId;
            try { albumId = _session.Repository.GetOrCreateAlbum(albumName, isLocked: locked); }
            catch (InvalidOperationException ex)
            {
                ModernMessageDialog.ShowError(this, ex.Message);
                return;
            }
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
            RevealFileInExplorer(full);
        }
    }

    private static void RevealFileInExplorer(string fullPath)
    {
        IntPtr pidl = IntPtr.Zero;
        try
        {
            int hr = SHParseDisplayName(fullPath, IntPtr.Zero, out pidl, 0, out _);
            if (hr == 0 && pidl != IntPtr.Zero)
            {
                int openHr = SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0);
                if (openHr == 0)
                    return;
            }
        }
        catch { }
        finally
        {
            if (pidl != IntPtr.Zero)
                CoTaskMemFree(pidl);
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{fullPath}\"",
                UseShellExecute = false
            });
        }
        catch { }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string pszName, IntPtr pbc, out IntPtr ppidl, uint sfgaoIn, out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(IntPtr pidlFolder, uint cidl, IntPtr apidl, uint dwFlags);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);

    private void ViewerMorePopup_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            ViewerMorePopup.IsOpen = false;
            e.Handled = true;
        }
    }

    private void MemoriesDatePickerPopup_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            MemoriesDatePickerPopup.IsOpen = false;
            BtnMemoriesDatePicker.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            OnMemoriesPickerConfirmClick(sender, e);
            e.Handled = true;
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
                using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, FileOptions.SequentialScan);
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
            var raw = ThumbnailService.DecodeOriginalBgraPixels(fullPath, maxDimension: 3840);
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
            // Khi LibVLC đã chạy hết (Ended), p.Time thường dừng sớm hơn p.Length vài trăm ms
            // (do timestamp khung hình cuối). Giữ nguyên thanh tiến trình ở 100% thay vì kéo lùi lại.
            if (p.State == VLCState.Ended)
            {
                if (_seekRatio < 1.0)
                    SetSeekBarVisualRatio(1.0);
                long totalMs = GetActiveVideoDurationMs();
                if (totalMs > 0)
                {
                    string totalText = FormatShortTime(totalMs);
                    VideoTimeText.Text = $"{totalText} / {totalText}";
                }
                IconVideoPlayPause.Symbol = SymbolRegular.Play20;
                return;
            }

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
                // Chỉ gọi DisableChildMouseCapture() đúng 1 lần sau khi cửa sổ con Direct3D11 đã sẵn sàng (không lặp 5 lần/giây)
                if (!_childMouseCaptureDisabledForCurrentPlay)
                {
                    _childMouseCaptureDisabledForCurrentPlay = true;
                    NativeVideoHost.DisableChildMouseCapture();
                }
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
        var pt = e.GetPosition(CustomSeekBarTrack);
        double ratio = ComputeSeekRatioFromPoint(pt);
        SetSeekBarVisualRatio(ratio);
        UpdateSeekHoverPreview(pt, ratio);
        SeekVlcToRatio(ratio);
        e.Handled = true;
    }

    private void CustomSeekBar_MouseMove(object sender, MouseEventArgs e)
    {
        var pt = e.GetPosition(CustomSeekBarTrack);
        double ratio = ComputeSeekRatioFromPoint(pt);
        UpdateSeekHoverPreview(pt, ratio);

        if (!_isSeekingVideo) return;
        SetSeekBarVisualRatio(ratio);
        SeekVlcToRatio(ratio);
    }

    private void CustomSeekBar_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isSeekingVideo) return;
        _isSeekingVideo = false;
        CustomSeekBarTrack.ReleaseMouseCapture();
        var pt = e.GetPosition(CustomSeekBarTrack);
        double ratio = ComputeSeekRatioFromPoint(pt);
        SetSeekBarVisualRatio(ratio);
        SeekVlcToRatio(ratio);

        if (!CustomSeekBarTrack.IsMouseOver)
            HideSeekHoverPreview();
        else
            UpdateSeekHoverPreview(pt, ratio);

        e.Handled = true;
    }

    private void CustomSeekBar_MouseLeave(object sender, MouseEventArgs e)
    {
        if (!_isSeekingVideo)
            HideSeekHoverPreview();
    }

    private long GetActiveVideoDurationMs()
    {
        try
        {
            long len = _vlcPlayer?.Length ?? 0;
            if (len > 0) return len;
        }
        catch { }

        return _viewingMedia?.DurationMs ?? 0;
    }

    private static string FormatHoverTime(long ms)
    {
        if (ms <= 0) return "00:00";
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.Hours > 0 ? $"{ts.Hours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private void UpdateSeekHoverPreview(Point pt, double ratio)
    {
        double w = CustomSeekBarTrack.ActualWidth;
        long totalMs = GetActiveVideoDurationMs();
        if (w <= 1 || totalMs <= 0 || VideoControlsPanel.Visibility != Visibility.Visible || _isImmersiveChromeHidden)
        {
            HideSeekHoverPreview();
            return;
        }

        double x = Math.Clamp(ratio * w, 0, w);
        CustomSeekHoverIndicatorTranslate.X = x - (CustomSeekHoverIndicator.Width / 2.0);
        CustomSeekHoverIndicator.Visibility = Visibility.Visible;

        long hoverMs = (long)Math.Round(ratio * totalMs);
        SeekHoverTimeText.Text = FormatHoverTime(hoverMs);

        if (!SeekHoverTimePopup.IsOpen)
            SeekHoverTimePopup.IsOpen = true;

        SeekHoverTooltipContent.UpdateLayout();
        double popupW = SeekHoverTooltipContent.ActualWidth > 1 ? SeekHoverTooltipContent.ActualWidth : 48.0;
        double popupH = SeekHoverTooltipContent.ActualHeight > 1 ? SeekHoverTooltipContent.ActualHeight : 30.0;

        double clampedX = Math.Clamp(x - popupW / 2.0, 0, Math.Max(0, w - popupW));
        SeekHoverTimePopup.HorizontalOffset = clampedX;
        SeekHoverTimePopup.VerticalOffset = -popupH - 4.0;
    }

    private void HideSeekHoverPreview()
    {
        if (CustomSeekHoverIndicator is not null)
            CustomSeekHoverIndicator.Visibility = Visibility.Collapsed;
        if (SeekHoverTimePopup is not null && SeekHoverTimePopup.IsOpen)
            SeekHoverTimePopup.IsOpen = false;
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
            || ViewerPlaylistPanel.IsMouseOver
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
            return;
        }

        // Nhấn trực tiếp vào vùng video (hoặc vùng đen 2 bên) để Phát / Tạm dừng ngay
        if (_viewingMedia?.MediaType == MediaKind.Video)
        {
            WakeViewerChrome();
            OnVideoPlayPauseClick(this, new RoutedEventArgs());
        }
    }

    private void EnterImmersiveFullView()
    {
        HideSeekHoverPreview();
        _isImmersiveChromeHidden = true;
        int transVer = ++_immersiveTransitionVersion;

        ViewerInfoPanel.Visibility = Visibility.Collapsed;
        SetViewerPlaylistPanelVisible(false);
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
        if (faded)
            HideSeekHoverPreview();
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
        if (_isViewerTrueFullscreen)
            ExitViewerTrueFullscreen();
        else
            EnterViewerTrueFullscreen();
    }

    private void EnterViewerTrueFullscreen()
    {
        if (_isViewerTrueFullscreen)
            return;

        _preFullscreenState = WindowState;
        _preFullscreenWindowStyle = WindowStyle;
        _preFullscreenResizeMode = ResizeMode;
        _isViewerTrueFullscreen = true;

        // Phủ kín toàn bộ cửa sổ kể cả thanh tiêu đề ứng dụng và thanh tác vụ Windows
        Grid.SetRow(ViewerOverlay, 0);
        Grid.SetRowSpan(ViewerOverlay, 3);

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        if (WindowState == WindowState.Maximized)
            WindowState = WindowState.Normal;
        WindowState = WindowState.Maximized;

        Dispatcher.BeginInvoke(() =>
        {
            if (VideoHostContainer.Visibility == Visibility.Visible)
                ApplyVideoHostAspectLayout();
            if (ImageViewerScroll.Visibility == Visibility.Visible)
                ApplyViewerZoomLayout();
        }, DispatcherPriority.Render);
    }

    private void ExitViewerTrueFullscreen()
    {
        if (!_isViewerTrueFullscreen)
            return;

        _isViewerTrueFullscreen = false;
        ResizeMode = _preFullscreenResizeMode;
        WindowStyle = _preFullscreenWindowStyle;
        WindowState = _preFullscreenState;

        if (!_isImmersiveChromeHidden)
        {
            Grid.SetRow(ViewerOverlay, 1);
            Grid.SetRowSpan(ViewerOverlay, 2);
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (VideoHostContainer.Visibility == Visibility.Visible)
                ApplyVideoHostAspectLayout();
            if (ImageViewerScroll.Visibility == Visibility.Visible)
                ApplyViewerZoomLayout();
        }, DispatcherPriority.Render);
    }

    private static string FormatShortTime(long ms)
    {
        if (ms <= 0) return "0:00";
        var ts = TimeSpan.FromMilliseconds(ms);
        return ts.Hours > 0 ? $"{ts.Hours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes}:{ts.Seconds:D2}";
    }

    private MediaPlayer CreateVlcPlayerWithEvents(LibVLC vlc, IntPtr hwnd)
    {
        var player = new MediaPlayer(vlc)
        {
            EnableMouseInput = false,
            EnableKeyInput = false
        };
        if (hwnd != IntPtr.Zero)
            player.Hwnd = hwnd;

        player.Playing += (_, _) =>
        {
            int playVer = _vlcPlaybackVersion;
            EndVlcStartupDiskPriority();

            // Không đọc player.Size / player.Media.Tracks trực tiếp trên native callback thread của LibVLC (tránh khựng khung đầu)
            _ = Task.Run(() =>
            {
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
                        if (_viewerRotationDegrees == 0 && vw > 0 && vh > 0)
                        {
                            _activeVideoAspectWidth = vw;
                            _activeVideoAspectHeight = vh;
                        }
                        ApplyVideoHostAspectLayout();
                        NativeVideoHost.DisableChildMouseCapture();
                        ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
                        ViewerTopLoadingPill.Visibility = Visibility.Collapsed;

                        if (_vlcPauseOnNextPlaying)
                        {
                            _vlcPauseOnNextPlaying = false;
                            IconVideoPlayPause.Symbol = SymbolRegular.Play20;
                            _ = Task.Run(() => { try { player.SetPause(true); } catch { } });
                        }
                        else
                        {
                            IconVideoPlayPause.Symbol = SymbolRegular.Pause20;
                        }

                        if (_vlcIsLiveClip && _isPlayingLiveClip)
                        {
                            // Chỉ ẩn ảnh tĩnh và mở rộng khung video khi LibVLC đã sẵn sàng phát, tránh chớp trắng
                            ApplyVideoHostAspectLayout();
                            ImageViewerScroll.Visibility = Visibility.Collapsed;
                            BtnViewerPrev.Visibility = Visibility.Collapsed;
                            BtnViewerNext.Visibility = Visibility.Collapsed;
                            GoogleLiveMotionIcon.State = MotionPhotoIconState.Playing;
                            BtnPlayLivePhoto.ToolTip = "Tắt chuyển động";
                        }
                    }
                });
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
                    long totalMs = GetActiveVideoDurationMs();
                    if (totalMs > 0)
                    {
                        string totalText = FormatShortTime(totalMs);
                        VideoTimeText.Text = $"{totalText} / {totalText}";
                    }
                    IconVideoPlayPause.Symbol = SymbolRegular.Play20;
                }
            });
        };

        return player;
    }

    private MediaPlayer EnsureSingleVlcPlayerLocked(LibVLC vlc, IntPtr hwnd)
    {
        if (_normalVlcPlayer is null)
        {
            _normalVlcPlayer = CreateVlcPlayerWithEvents(vlc, hwnd);
            _vlcPlayer ??= _normalVlcPlayer;
        }
        return _normalVlcPlayer;
    }

    private (LibVLC Vlc, MediaPlayer Player) EnsureRotatedVlcPlayerLocked(int angle, IntPtr hwnd)
    {
        if (_rotatedLibVlc is not null && _rotatedVlcPlayer is not null && _rotatedLibVlcAngle == angle)
            return (_rotatedLibVlc, _rotatedVlcPlayer);

        if (_rotatedVlcPlayer is not null)
        {
            try { _rotatedVlcPlayer.Stop(); } catch { }
            try { _rotatedVlcPlayer.Hwnd = IntPtr.Zero; } catch { }
            try { _rotatedVlcPlayer.Dispose(); } catch { }
            _rotatedVlcPlayer = null;
        }
        if (_rotatedLibVlc is not null)
        {
            try { _rotatedLibVlc.Dispose(); } catch { }
            _rotatedLibVlc = null;
        }

        // LibVLC 3.x: --video-filter=transform và --transform-type CHỈ có hiệu lực khi truyền qua constructor LibVLC
        // (Media.AddOption bỏ qua vì không phải safe per-media option), kèm --avcodec-hw=none để bộ lọc chạy thật trên mọi video.
        var rotVlc = new LibVLC(
            "--no-video-title-show",
            GetVlcFileCachingOption(),
            "--avcodec-hw=none",
            "--video-filter=transform",
            $"--transform-type={angle}");
        var rotPlayer = CreateVlcPlayerWithEvents(rotVlc, hwnd);
        _rotatedLibVlc = rotVlc;
        _rotatedVlcPlayer = rotPlayer;
        _rotatedLibVlcAngle = angle;
        return (rotVlc, rotPlayer);
    }

    private async Task StartVlcPlaybackAsync(string videoFullPath, int expectedVersion, bool isLiveClip, long resumeMs = 0, bool startPaused = false, float? rateOverride = null)
    {
        if (!File.Exists(videoFullPath))
        {
            ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
            ViewerTopLoadingPill.Visibility = Visibility.Collapsed;
            StatusText.Text = $"Không tìm thấy tệp video: {videoFullPath}";
            return;
        }

        // Khởi chạy nạp LibVLC song song trong lúc chờ Win32VideoHost tạo xong child HWND
        var vlcTask = EnsureLibVlcAsync();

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

        var vlc = await vlcTask;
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
            // Giữ cờ ưu tiên đầu từ đĩa cho đến khi player.Playing thực sự bật (hoặc tối đa 2.5s) để HDD USB không bị nghẽn giây đầu.
            _childMouseCaptureDisabledForCurrentPlay = false;
            BeginVlcStartupDiskPriority(expectedVersion);
            await Task.Run(async () =>
            {
                await _vlcOpLock.WaitAsync();
                try
                {
                    if (_viewerOpenVersion != expectedVersion)
                    {
                        EndVlcStartupDiskPriority();
                        return;
                    }

                    // Dừng dứt điểm luồng cũ trước khi nạp luồng mới vào cùng HWND
                    var prevPlayer = _vlcPlayer;
                    if (prevPlayer is not null && prevPlayer.State is VLCState.Playing or VLCState.Paused or VLCState.Opening or VLCState.Buffering or VLCState.Ended)
                    {
                        prevPlayer.Stop();
                    }

                    if (_viewerOpenVersion != expectedVersion)
                    {
                        EndVlcStartupDiskPriority();
                        return;
                    }

                    int rot = _viewerRotationDegrees;
                    LibVLC targetVlc;
                    MediaPlayer player;
                    if (!isLiveClip && rot is 90 or 180 or 270)
                    {
                        if (prevPlayer is not null && !ReferenceEquals(prevPlayer, _rotatedVlcPlayer))
                            try { prevPlayer.Hwnd = IntPtr.Zero; } catch { }
                        (targetVlc, player) = EnsureRotatedVlcPlayerLocked(rot, hwnd);
                    }
                    else
                    {
                        if (prevPlayer is not null && ReferenceEquals(prevPlayer, _rotatedVlcPlayer))
                            try { prevPlayer.Hwnd = IntPtr.Zero; } catch { }
                        targetVlc = vlc;
                        player = EnsureSingleVlcPlayerLocked(vlc, hwnd);
                    }

                    _vlcPlayer = player;
                    if (player.Hwnd != hwnd)
                        player.Hwnd = hwnd;

                    _vlcPlaybackVersion = expectedVersion;
                    _vlcIsLiveClip = isLiveClip;
                    _vlcPauseOnNextPlaying = startPaused;

                    player.Volume = targetVolume;
                    player.Mute = targetMuted;
                    player.SetRate(rateOverride ?? 1.0f);

                    using var vlcMedia = new LibVLCSharp.Shared.Media(targetVlc, new Uri(videoFullPath));
                    if (!isLiveClip && resumeMs > 250)
                    {
                        vlcMedia.AddOption($":start-time={(resumeMs / 1000.0).ToString("F2", CultureInfo.InvariantCulture)}");
                    }
                    player.Play(vlcMedia);
                }
                catch
                {
                    EndVlcStartupDiskPriority();
                    throw;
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

        // 2. Android / Pixel / Samsung Motion Photo (video MP4 nhúng bên trong file .JPG — có cache LRU để mở lại tức thì)
        string cacheKey = !string.IsNullOrWhiteSpace(item.Sha256) ? item.Sha256 : fullImagePath;
        string? cachedMp4 = TryGetCachedMotionPhotoPath(cacheKey);
        if (!string.IsNullOrEmpty(cachedMp4) && File.Exists(cachedMp4))
        {
            sourceDescription = "Motion Photo (MP4 nhúng trong ảnh)";
            return cachedMp4;
        }

        string tempPreview = Path.Combine(_session.Paths.StagingTempDirectory, $"live_preview_{cacheKey[..Math.Min(12, cacheKey.Length)]}_{Guid.NewGuid():N}.mp4");
        string? extracted = MotionPhotoExtractor.ExtractEmbeddedMp4ToFile(fullImagePath, tempPreview);
        if (!string.IsNullOrEmpty(extracted) && File.Exists(extracted))
        {
            PutCachedMotionPhotoPath(cacheKey, extracted);
            tempExtractedPath = extracted;
            sourceDescription = "Motion Photo (MP4 nhúng trong ảnh)";
            return extracted;
        }

        sourceDescription = "Live Photo (chưa có luồng video đi kèm)";
        return null;
    }

    private BitmapSource? TryGetCachedFullImage(string fullPath)
    {
        lock (_fullImageCacheLock)
        {
            if (_fullImageCacheMap.TryGetValue(fullPath, out var node))
            {
                _fullImageCacheLru.Remove(node);
                _fullImageCacheLru.AddFirst(node);
                return node.Value.Bitmap;
            }
            return null;
        }
    }

    private void PutCachedFullImage(string fullPath, BitmapSource bitmap)
    {
        lock (_fullImageCacheLock)
        {
            if (_fullImageCacheMap.TryGetValue(fullPath, out var existing))
            {
                _fullImageCacheLru.Remove(existing);
                existing.Value = (fullPath, bitmap);
                _fullImageCacheLru.AddFirst(existing);
                return;
            }

            var node = new LinkedListNode<(string Key, BitmapSource Bitmap)>((fullPath, bitmap));
            _fullImageCacheLru.AddFirst(node);
            _fullImageCacheMap[fullPath] = node;

            while (_fullImageCacheLru.Count > FullImageCacheCapacity)
            {
                var last = _fullImageCacheLru.Last;
                if (last is null) break;
                _fullImageCacheLru.RemoveLast();
                _fullImageCacheMap.Remove(last.Value.Key);
            }
        }
    }

    private void PrefetchAdjacentViewerItems(MediaItem currentItem, int openVersion)
    {
        if (_currentMediaItems.Count <= 1 || !string.IsNullOrWhiteSpace(_viewingDirectPathOverride))
            return;

        int idx = _currentMediaItems.FindIndex(m => m.Id == currentItem.Id);
        if (idx < 0) return;

        var candidates = new List<string>(2);
        foreach (int delta in new[] { 1, -1 })
        {
            int adj = idx + delta;
            if (adj >= 0 && adj < _currentMediaItems.Count)
            {
                var neighbor = _currentMediaItems[adj];
                if (neighbor.MediaType != MediaKind.Video)
                {
                    string path = _session.Paths.ToFullPath(neighbor.RelativePath);
                    if (TryGetCachedFullImage(path) is null)
                        candidates.Add(path);
                }
            }
        }

        if (candidates.Count == 0) return;

        _ = Task.Run(() =>
        {
            foreach (string path in candidates)
            {
                if (_viewerOpenVersion != openVersion)
                    return;
                if (TryGetCachedFullImage(path) is not null)
                    continue;

                var bmp = DecodeHighResImageFast(path);
                if (bmp is not null)
                    PutCachedFullImage(path, bmp);
            }
        });
    }

    private string? TryGetCachedMotionPhotoPath(string key)
    {
        lock (_motionPhotoCacheLock)
        {
            if (_motionPhotoCacheMap.TryGetValue(key, out var node))
            {
                _motionPhotoCacheLru.Remove(node);
                _motionPhotoCacheLru.AddFirst(node);
                return node.Value.TempPath;
            }
            return null;
        }
    }

    private void PutCachedMotionPhotoPath(string key, string tempPath)
    {
        List<string>? evicted = null;
        lock (_motionPhotoCacheLock)
        {
            if (_motionPhotoCacheMap.TryGetValue(key, out var existing))
            {
                _motionPhotoCacheLru.Remove(existing);
                existing.Value = (key, tempPath);
                _motionPhotoCacheLru.AddFirst(existing);
                return;
            }

            var node = new LinkedListNode<(string Key, string TempPath)>((key, tempPath));
            _motionPhotoCacheLru.AddFirst(node);
            _motionPhotoCacheMap[key] = node;

            while (_motionPhotoCacheLru.Count > MotionPhotoCacheCapacity)
            {
                var last = _motionPhotoCacheLru.Last;
                if (last is null) break;
                _motionPhotoCacheLru.RemoveLast();
                _motionPhotoCacheMap.Remove(last.Value.Key);
                evicted ??= new List<string>();
                evicted.Add(last.Value.TempPath);
            }
        }

        if (evicted is not null)
        {
            _ = Task.Run(() =>
            {
                foreach (string p in evicted)
                {
                    try { if (File.Exists(p)) File.Delete(p); } catch { }
                }
            });
        }
    }

    private void CleanupAllCachedMotionPhotos()
    {
        List<string> paths;
        lock (_motionPhotoCacheLock)
        {
            paths = _motionPhotoCacheLru.Select(x => x.TempPath).ToList();
            _motionPhotoCacheLru.Clear();
            _motionPhotoCacheMap.Clear();
        }

        foreach (string p in paths)
        {
            try { if (File.Exists(p)) File.Delete(p); } catch { }
        }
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
        _session.SetViewerVideoPlaying(true);
        GoogleLiveMotionIcon.State = MotionPhotoIconState.Loading;
        BtnPlayLivePhoto.ToolTip = "Đang tải chuyển động...";
        _activeVideoAspectWidth = (_viewingMedia?.Width ?? 0) > 0 ? _viewingMedia!.Width : 16;
        _activeVideoAspectHeight = (_viewingMedia?.Height ?? 0) > 0 ? _viewingMedia!.Height : 9;
        // Giữ nguyên ảnh tĩnh cho đến khi khung hình video đầu tiên sẵn sàng; khởi tạo HWND ở 1x1 để tránh chớp trắng
        NativeVideoHost.Width = 1;
        NativeVideoHost.Height = 1;
        VideoHostContainer.Visibility = Visibility.Visible;
        ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
        ViewerTopLoadingPill.Visibility = Visibility.Collapsed;

        await StartVlcPlaybackAsync(_activeLiveVideoPath, currentVersion, isLiveClip: true);
    }

    private void StopLivePhotoClip()
    {
        _isPlayingLiveClip = false;
        _session.SetViewerVideoPlaying(false);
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
        HideSeekHoverPreview();
        if (_isViewerTrueFullscreen)
            ExitViewerTrueFullscreen();
        int closeVersion = Interlocked.Increment(ref _viewerOpenVersion);
        _videoProgressTimer.Stop();
        _viewerIdleTimer.Stop();
        _viewerToastTimer.Stop();
        HideSeekHoverPreview();
        ViewerTopToastPill.Visibility = Visibility.Collapsed;
        ResetImmersiveStateImmediate();
        SetViewerChromeFaded(false, immediate: true);
        _isPlayingLiveClip = false;
        _session.SetViewerVideoPlaying(false);
        _viewerZoom = 1.0;
        ResetViewerRotation();
        EndVlcStartupDiskPriority();
        StopVlcInBackgroundSerialized(closeVersion);
        ReleaseViewerHeavyMemory();
        CleanupTempLivePreview();
        _activeLiveVideoPath = null;
        BtnPlayLivePhoto.Visibility = Visibility.Collapsed;
        BtnPlayLivePhoto.ToolTip = "Bật chuyển động";
        GoogleLiveMotionIcon.ResetImmediate();
        ViewerLoadingOverlay.Visibility = Visibility.Collapsed;
        ViewerTopLoadingPill.Visibility = Visibility.Collapsed;
        VideoHostContainer.Visibility = Visibility.Collapsed;
        ViewerInfoPanel.Visibility = Visibility.Collapsed;
        SetViewerPlaylistPanelVisible(false);
        FullViewerImage.Source = null;
        ViewerOverlay.Visibility = Visibility.Collapsed;
        SetPlacesMapAirspaceHidden(false);
        long lastViewedId = _viewingMedia?.Id ?? 0;
        _viewingMedia = null;

        if (_viewerRemovedIds.Count > 0)
        {
            var anchor = CaptureGridAnchor(_viewerRemovedIds);
            _viewerRemovedIds.Clear();
            _needsGridRefreshOnViewerClose = false;
            _timelineViewCache.Clear();
            UpdateTimelineHeaderStatsInPlace();
            RebuildTimelineLayout(anchor);
        }
        else if (_needsGridRefreshOnViewerClose)
        {
            _needsGridRefreshOnViewerClose = false;
            RefreshCurrentView();
        }

        if (lastViewedId > 0)
        {
            HighlightAndScrollToLastViewedMedia(lastViewedId);
        }
    }

    private void HighlightAndScrollToLastViewedMedia(long mediaId)
    {
        _lastViewedMediaId = mediaId;
        foreach (var tile in _currentTimeline.AllTilesInOrder)
            tile.IsLastViewed = tile.Item.Id == mediaId;

        var targetRow = _timelineRows.FirstOrDefault(r => r.Tiles.Any(t => t.Item.Id == mediaId));
        if (targetRow is null)
            return;

        Dispatcher.BeginInvoke(() =>
        {
            var scroll = FindDescendantScrollViewer(TimelineListBox);
            if (scroll is null)
                return;

            TimelineListBox.UpdateLayout();
            TimelineListBox.ScrollIntoView(targetRow);
            TimelineListBox.UpdateLayout();

            // Căn hàng chứa tệp vừa xem vào gần giữa khung nhìn để dễ thấy ngay lập tức
            for (int pass = 0; pass < 3; pass++)
            {
                if (TimelineListBox.ItemContainerGenerator.ContainerFromItem(targetRow) is not FrameworkElement container)
                    break;

                double currentY = container.TranslatePoint(new Point(), TimelineListBox).Y;
                double desiredY = Math.Max(12, (scroll.ViewportHeight - container.ActualHeight) * 0.42);
                double delta = currentY - desiredY;
                if (Math.Abs(delta) < 1.5)
                    break;

                double nextOffset = Math.Clamp(scroll.VerticalOffset + delta, 0, scroll.ScrollableHeight);
                if (Math.Abs(nextOffset - scroll.VerticalOffset) < 0.5)
                    break;

                scroll.ScrollToVerticalOffset(nextOffset);
                TimelineListBox.UpdateLayout();
            }
        }, DispatcherPriority.Loaded);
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

    private void MarkUserInteraction()
    {
        _lastUserInteractionUtc = DateTime.UtcNow;
        _didIdleRamTrimSinceLastActivity = false;
    }

    private void ClearFullImageCache()
    {
        lock (_fullImageCacheLock)
        {
            _fullImageCacheMap.Clear();
            _fullImageCacheLru.Clear();
        }
    }

    private void ReleaseRotatedVlcInBackground()
    {
        if (_rotatedLibVlc is null && _rotatedVlcPlayer is null)
            return;

        _ = Task.Run(async () =>
        {
            await _vlcOpLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_viewerRotationDegrees != 0 && ViewerOverlay.Visibility == Visibility.Visible)
                    return;

                var rotPlayer = _rotatedVlcPlayer;
                _rotatedVlcPlayer = null;
                if (ReferenceEquals(_vlcPlayer, rotPlayer))
                    _vlcPlayer = _normalVlcPlayer;

                var rotVlc = _rotatedLibVlc;
                _rotatedLibVlc = null;
                _rotatedLibVlcAngle = 0;

                if (rotPlayer is not null)
                {
                    try { rotPlayer.Stop(); } catch { }
                    try { rotPlayer.Hwnd = IntPtr.Zero; } catch { }
                    try { rotPlayer.Dispose(); } catch { }
                }
                if (rotVlc is not null)
                {
                    try { rotVlc.Dispose(); } catch { }
                }
            }
            finally
            {
                _vlcOpLock.Release();
            }
        });
    }

    private void ReleaseViewerHeavyMemory()
    {
        ClearFullImageCache();
        ReleaseRotatedVlcInBackground();
    }

    internal void TrimMemoryForBackgroundOrIdle(bool clearTimelineCache, int thumbKeepCount)
    {
        ClearFullImageCache();
        ReleaseRotatedVlcInBackground();
        if (clearTimelineCache)
            _timelineViewCache.Clear();
        if (thumbKeepCount >= 0)
            _thumbCache.TrimTo(thumbKeepCount);

        _ = Task.Run(() =>
        {
            try
            {
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
            }
            catch { }
        });
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

    private void DisposeVlcOnClosing()
    {
        _isWindowClosing = true;
        // LV-023: Synchronize with _libVlcInitLock & _vlcOpLock (bounded wait) so background Prewarm/Stop/Play tasks cannot race native Dispose().
        bool initAcquired = false;
        bool opAcquired = false;
        try { initAcquired = _libVlcInitLock.Wait(TimeSpan.FromSeconds(2)); } catch (ObjectDisposedException) { }
        try { opAcquired = _vlcOpLock.Wait(TimeSpan.FromSeconds(2)); } catch (ObjectDisposedException) { }
        try
        {
            var pNormal = _normalVlcPlayer;
            _normalVlcPlayer = null;
            var pRot = _rotatedVlcPlayer;
            _rotatedVlcPlayer = null;
            _vlcPlayer = null;
            var vlc = _libVlc;
            _libVlc = null;
            var rotVlc = _rotatedLibVlc;
            _rotatedLibVlc = null;

            foreach (var p in new[] { pNormal, pRot })
            {
                if (p is not null)
                {
                    try { p.Stop(); } catch { }
                    try { p.Hwnd = IntPtr.Zero; } catch { }
                    try { p.Dispose(); } catch { }
                }
            }
            if (rotVlc is not null)
            {
                try { rotVlc.Dispose(); } catch { }
            }
            if (vlc is not null)
            {
                try { vlc.Dispose(); } catch { }
            }
        }
        finally
        {
            if (opAcquired)
            {
                try { _vlcOpLock.Release(); } catch (ObjectDisposedException) { }
            }
            if (initAcquired)
            {
                try { _libVlcInitLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void OnCloseViewerClick(object sender, RoutedEventArgs e) => CloseViewer();
    private void OnVideoSeekBack5Click(object sender, RoutedEventArgs e) => SeekVideoBySeconds(-5);
    private void OnVideoSeekForward5Click(object sender, RoutedEventArgs e) => SeekVideoBySeconds(5);

    private void SeekVideoBySeconds(int deltaSeconds)
    {
        var p = _vlcPlayer;
        if (p is null || _viewingMedia?.MediaType != MediaKind.Video)
            return;

        try
        {
            long len = p.Length;
            if (len <= 0)
                len = _viewingMedia.DurationMs ?? 0;
            if (len <= 0)
                return;

            long cur = Math.Max(0, p.Time);
            long target = Math.Clamp(cur + (deltaSeconds * 1000L), 0, len);
            double ratio = Math.Clamp((double)target / len, 0.0, 1.0);
            SetSeekBarVisualRatio(ratio);
            VideoTimeText.Text = $"{FormatShortTime(target)} / {FormatShortTime(len)}";
            ShowViewerToast(deltaSeconds < 0 ? $"{deltaSeconds}s" : $"+{deltaSeconds}s");

            _ = Task.Run(() =>
            {
                try { p.Time = target; } catch { }
            });
        }
        catch { }
    }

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
        if (_currentSection == "favorites" && !_viewingMedia.IsFavorite)
        {
            RemoveCurrentViewerItemAndAdvance(Strings.T("Đã bỏ yêu thích", "Removed from favorites"));
            return;
        }
        foreach (var tile in _currentTimeline.AllTilesInOrder)
            if (tile.Item.Id == _viewingMedia.Id) tile.NotifyFavoriteChanged();
        _timelineViewCache.Clear();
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
        {
            _gridMutation++;
            _viewerRemovedIds.Add(removedId);
            _currentMediaItems.RemoveAt(idx);
        }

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

    private void OnFullVaultBackupClick(object sender, RoutedEventArgs e)
    {
        var dlg = new VaultBackupDialog(_session)
        {
            Owner = this
        };
        dlg.ShowDialog();
    }

    private void OnRestoreFromZipClick(object sender, RoutedEventArgs e)
    {
        var dlg = new VaultRestoreDialog(_session)
        {
            Owner = this
        };
        if (dlg.ShowDialog() == true && dlg.DidModifyVault)
        {
            RefreshSidebarStatsAsync();
            RefreshCurrentView();
        }
    }

    private async void OnIntegrityCheckClick(object sender, RoutedEventArgs e)
    {
        if (_integrityCts is not null)
        {
            _integrityCts.Cancel();
            return;
        }

        bool confirmed = ModernMessageDialog.ShowConfirm(
            owner: this,
            title: Strings.T("Kiểm tra toàn vẹn dữ liệu — LocalVault", "Data Integrity Check — LocalVault"),
            headline: Strings.T(
                "Bắt đầu kiểm tra toàn vẹn (SHA-256) cho toàn bộ ảnh & video trong kho?",
                "Start deep SHA-256 integrity verification for all media in your vault?"),
            bullets: new[]
            {
                new ModernDialogBullet(SymbolRegular.Checkmark16, Color.FromRgb(22, 163, 74),
                    Strings.T("Đối chiếu từng tệp vật lý với mã SHA-256 gốc để phát hiện tệp mất tích hoặc hỏng dữ liệu (bit-rot).",
                        "Verifies every file on disk against its stored SHA-256 checksum to detect missing or corrupted files.")),
                new ModernDialogBullet(SymbolRegular.HardDrive20, Color.FromRgb(71, 85, 105),
                    Strings.T("Đọc tuần tự 1 luồng nhẹ nhàng bảo vệ ổ cứng; có thể bấm 'Dừng kiểm tra' bất kỳ lúc nào.",
                        "Reads sequentially on a single thread to stay gentle on HDDs; you can stop anytime."))
            },
            kind: ModernDialogKind.Question,
            confirmText: Strings.T("Bắt đầu kiểm tra", "Start check"),
            cancelText: Strings.T("Hủy", "Cancel"));

        if (!confirmed)
            return;

        _integrityCts = new CancellationTokenSource();
        BtnIntegrityCheck.Content = Strings.T("Dừng kiểm tra", "Stop check");
        SetBusy(true, Strings.T("Đang kiểm tra toàn vẹn dữ liệu (SHA-256)...", "Running integrity check (SHA-256)..."));

        try
        {
            var progress = new Progress<IntegrityCheckProgress>(p =>
            {
                MainProgressBar.Maximum = Math.Max(1, p.Total);
                MainProgressBar.Value = p.Processed;
                StatusText.Text = Strings.T(
                    $"Kiểm tra toàn vẹn ({p.Processed:N0}/{p.Total:N0}) • Lỗi: {p.IssueCount} — {p.CurrentFileName}",
                    $"Verifying integrity ({p.Processed:N0}/{p.Total:N0}) • Issues: {p.IssueCount} — {p.CurrentFileName}");
            });

            var report = await Task.Run(() => _session.IntegrityService.RunCheckAsync(
                verifySha256: true,
                progress: progress,
                ct: _integrityCts.Token));

            string durText = $"{report.Duration.TotalSeconds:F1}s";
            var bullets = new List<ModernDialogBullet>
            {
                new(SymbolRegular.Checkmark16, Color.FromRgb(22, 163, 74),
                    Strings.T($"Đạt toàn vẹn: {report.HealthyCount:N0} / {report.TotalChecked:N0} tệp ({durText})",
                        $"Healthy: {report.HealthyCount:N0} / {report.TotalChecked:N0} files ({durText})"))
            };

            if (report.Issues.Count > 0)
            {
                bullets.Add(new(SymbolRegular.ShieldError20, Color.FromRgb(220, 38, 38),
                    Strings.T($"Phát hiện {report.Issues.Count} vấn đề ({report.MissingCount} tệp thiếu, {report.CorruptedCount} tệp hỏng/sai mã băm).",
                        $"Found {report.Issues.Count} issue(s) ({report.MissingCount} missing, {report.CorruptedCount} corrupted).")));
            }
            if (!string.IsNullOrWhiteSpace(report.LogFilePath))
            {
                bullets.Add(new(SymbolRegular.Document20, Color.FromRgb(71, 85, 105),
                    Strings.T($"Báo cáo chi tiết: {report.LogFilePath}", $"Detailed report: {report.LogFilePath}")));
            }

            StatusText.Text = report.IsHealthy
                ? Strings.T($"Kiểm tra toàn vẹn hoàn tất: 100% an toàn ({report.HealthyCount:N0} tệp).", $"Integrity OK: {report.HealthyCount:N0} files verified.")
                : Strings.T($"Kiểm tra toàn vẹn phát hiện {report.Issues.Count} vấn đề.", $"Integrity check found {report.Issues.Count} issue(s).");

            ModernMessageDialog.ShowInfo(
                owner: this,
                title: Strings.T("Kết quả kiểm tra toàn vẹn", "Integrity Check Result"),
                headline: report.WasCancelled
                    ? Strings.T("Đã dừng kiểm tra giữa chừng", "Integrity check stopped")
                    : report.IsHealthy
                        ? Strings.T("Toàn bộ tệp trong kho đều nguyên vẹn 100%!", "All files in your vault are 100% intact!")
                        : Strings.T($"Phát hiện {report.Issues.Count} tệp có dấu hiệu thiếu hoặc hỏng!", $"Found {report.Issues.Count} missing or corrupted file(s)!"),
                bullets: bullets,
                kind: report.IsHealthy ? ModernDialogKind.Success : ModernDialogKind.Warning,
                okText: Strings.T("Đóng", "Close"));
        }
        catch (Exception ex)
        {
            ModernMessageDialog.ShowError(this, ex.Message);
        }
        finally
        {
            _integrityCts?.Dispose();
            _integrityCts = null;
            BtnIntegrityCheck.Content = Strings.T("Kiểm tra toàn vẹn", "Verify integrity");
            SetBusy(false, StatusText.Text);
        }
    }

    private void OnStorageOpenDuplicatesClick(object sender, RoutedEventArgs e)
    {
        _currentSection = "duplicates";
        RefreshCurrentView();
    }

    private async void OnVacuumDatabaseClick(object sender, RoutedEventArgs e)
    {
        if (_session.ImportQueue.GetSnapshot().ActiveTask is not null)
        {
            ModernMessageDialog.ShowInfo(
                owner: this,
                title: Strings.T("Tối ưu dữ liệu — LocalVault", "Optimize Data — LocalVault"),
                headline: Strings.T("Hàng đợi nhập dữ liệu đang chạy", "Import queue is currently running"),
                subtitle: Strings.T(
                    "Vui lòng chờ hoàn tất hoặc tạm dừng hàng đợi trước khi tối ưu dữ liệu.",
                    "Please wait or pause the import queue before optimizing data."),
                kind: ModernDialogKind.Info);
            return;
        }

        BtnVacuumDatabase.IsEnabled = false;
        SetBusy(true, Strings.T("Đang tối ưu dữ liệu...", "Optimizing data..."));
        try
        {
            var (beforeBytes, afterBytes, deleted, failed, backupBytes) = await Task.Run(() => _session.OptimizeDatabase());
            var (tempDeleted, tempFailed, tempBytes) = await Task.Run(() => _session.CleanupOrphanTempFiles(aggressive: true));
            int totalFailed = failed + tempFailed;
            long savedBytes = Math.Max(0, beforeBytes - afterBytes + backupBytes + tempBytes);
            string beforeStr = FormatStorageHuman(beforeBytes);
            string afterStr = FormatStorageHuman(afterBytes);
            string savedStr = FormatStorageHuman(savedBytes);

            StatusText.Text = Strings.T(
                $"Đã tối ưu dữ liệu: {beforeStr} → {afterStr} (giải phóng {savedStr}).",
                $"Data optimized: {beforeStr} → {afterStr} (reclaimed {savedStr}).");

            _session.InvalidateStorageStatsCache();
            LoadStorageStats(forceDiskRescan: true);
            UpdateSidebarDriveCard(force: true);

            ModernMessageDialog.ShowInfo(
                owner: this,
                title: Strings.T("Tối ưu dữ liệu", "Optimize Data"),
                headline: totalFailed == 0
                    ? Strings.T("Tối ưu dữ liệu hoàn tất!", "Data optimization complete!")
                    : Strings.T($"Không thể xóa {totalFailed} tệp cũ/tạm.", $"Could not delete {totalFailed} old/temp files."),
                bullets: new[]
                {
                    new ModernDialogBullet(SymbolRegular.Checkmark16, Color.FromRgb(22, 163, 74),
                        Strings.T($"Dung lượng dữ liệu: {beforeStr} → {afterStr}", $"Data size: {beforeStr} → {afterStr}")),
                    new ModernDialogBullet(SymbolRegular.Sparkle20, Color.FromRgb(37, 99, 235),
                        Strings.T($"Tổng dung lượng đã giải phóng: {savedStr}", $"Total reclaimed: {savedStr}")),
                    new ModernDialogBullet(SymbolRegular.Database20, Color.FromRgb(109, 40, 217),
                        Strings.T($"Đã xóa {deleted} bản sao trước cập nhật ({FormatStorageHuman(backupBytes)}). Giữ tối đa 2 bản gần nhất.",
                            $"Deleted {deleted} pre-upgrade backups ({FormatStorageHuman(backupBytes)}). Keeping up to 2 latest backups.")),
                    new ModernDialogBullet(SymbolRegular.Delete20, Color.FromRgb(234, 88, 12),
                        Strings.T($"Đã dọn {tempDeleted} tệp tạm/staging thừa ({FormatStorageHuman(tempBytes)}).",
                            $"Cleaned {tempDeleted} orphan temp/staging files ({FormatStorageHuman(tempBytes)})."))
                },
                kind: totalFailed == 0 ? ModernDialogKind.Success : ModernDialogKind.Warning,
                okText: Strings.T("Đóng", "Close"));
        }
        catch (Exception ex)
        {
            ModernMessageDialog.ShowError(this, ex.Message);
        }
        finally
        {
            BtnVacuumDatabase.IsEnabled = true;
            SetBusy(false, StatusText.Text);
        }
    }

    private async Task CheckAndPurgeExpiredTrashAsync(bool showWhenEmpty)
    {
        int expiredCount = _session.TrashCleanup.CountExpiredItems(_session.Config.TrashRetentionDays);
        if (expiredCount == 0)
        {
            if (showWhenEmpty)
                ModernMessageDialog.ShowInfo(this, "LocalVault", Strings.T("Không có tệp rác nào quá hạn 30 ngày.", "No trashed items older than 30 days."), kind: ModernDialogKind.Info);
            return;
        }

        bool confirmed = ModernMessageDialog.ShowConfirm(
            owner: this,
            title: Strings.T("Dọn dẹp Thùng rác quá hạn — LocalVault", "Purge Expired Trash — LocalVault"),
            headline: Strings.T(
                $"Xóa vĩnh viễn {expiredCount} tệp trong Thùng rác đã quá {_session.Config.TrashRetentionDays} ngày?",
                $"Permanently delete {expiredCount} trashed item(s) older than {_session.Config.TrashRetentionDays} days?"),
            subtitle: Strings.T("Tệp gốc trong ổ cứng và bản ghi cơ sở dữ liệu sẽ bị xóa hoàn toàn.", "Files on disk and database records will be permanently removed."),
            warningFootnote: Strings.T("Hành động này không thể hoàn tác.", "This action cannot be undone."),
            kind: ModernDialogKind.Danger,
            confirmText: Strings.T("Xóa vĩnh viễn", "Delete permanently"),
            cancelText: Strings.T("Hủy", "Cancel"));

        if (!confirmed)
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

    private void OnThemeLightClick(object sender, RoutedEventArgs e) => ApplySelectedTheme("Light");
    private void OnThemeDarkClick(object sender, RoutedEventArgs e) => ApplySelectedTheme("Dark");

    private void ApplySelectedTheme(string tag)
    {
        if (_initializingSettings || string.Equals(_session.Config.Theme, tag, StringComparison.OrdinalIgnoreCase))
            return;

        _session.Config.Theme = tag;
        _session.SaveConfig();
        ApplicationThemeManager.Apply(tag == "Light" ? ApplicationTheme.Light : ApplicationTheme.Dark);
        UpdateSegmentedButtonsVisual();
        ApplyMemoriesButtonVisualState(_cachedTodayMemoriesCount, _cachedTodayMemoriesYears);
        ApplyQueueThemeColors();
        UpdateActiveNavHighlight();
        RenderScrubberMarkers();
        if (_currentSection == "storage")
        {
            _session.InvalidateStorageStatsCache();
            LoadStorageStats(forceDiskRescan: true);
        }
    }

    private void OnLangViClick(object sender, RoutedEventArgs e) => ApplySelectedLanguage("vi");
    private void OnLangEnClick(object sender, RoutedEventArgs e) => ApplySelectedLanguage("en");

    private void ApplySelectedLanguage(string tag)
    {
        if (_initializingSettings || string.Equals(_session.Config.Language, tag, StringComparison.OrdinalIgnoreCase))
            return;

        _session.Config.Language = tag;
        _session.SaveConfig();
        Strings.CurrentLanguage = tag;
        UpdateSegmentedButtonsVisual();
        ApplyLocalization();
        RefreshCurrentView();
    }

    private async void OnTrashRestoreAllClick(object sender, RoutedEventArgs e)
    {
        var trashed = _currentMediaItems.ToList();
        if (trashed.Count == 0) return;

        await AnimateRemoveFromCurrentTimelineAsync(
            trashed,
            () =>
            {
                foreach (var item in trashed)
                    _session.Repository.RestoreFromTrash(item.Id);
                return Task.CompletedTask;
            },
            Strings.T($"Đã khôi phục toàn bộ {trashed.Count} tệp về Thư viện.", $"Restored all {trashed.Count} items to Library."));
    }

    private async void OnBulkDeletePermanentClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedMediaItems();
        if (selected.Count == 0) return;

        bool confirmed = ModernMessageDialog.ShowConfirm(
            owner: this,
            title: Strings.T("Xác nhận xóa vĩnh viễn — LocalVault", "Confirm permanent delete — LocalVault"),
            headline: Strings.T(
                $"Bạn có chắc chắn muốn xóa vĩnh viễn {selected.Count} mục đã chọn?",
                $"Are you sure you want to permanently delete {selected.Count} selected item(s)?"),
            subtitle: Strings.T(
                "Tệp gốc trong ổ cứng và bản ghi cơ sở dữ liệu sẽ bị xóa hoàn toàn, KHÔNG thể khôi phục.",
                "Original files on disk and database records will be permanently deleted and CANNOT be recovered."),
            warningFootnote: Strings.T("Hành động này không thể hoàn tác.", "This action cannot be undone."),
            kind: ModernDialogKind.Danger,
            confirmText: Strings.T("Xóa vĩnh viễn", "Delete permanently"),
            cancelText: Strings.T("Hủy", "Cancel"));

        if (!confirmed)
            return;

        int deleted = 0;
        SetBusy(true, Strings.T($"Đang xóa vĩnh viễn {selected.Count} mục...", $"Permanently deleting {selected.Count} item(s)..."));
        MainProgressBar.Visibility = Visibility.Visible;
        MainProgressBar.IsIndeterminate = false;
        MainProgressBar.Maximum = selected.Count;
        MainProgressBar.Value = 0;

        try
        {
            var progress = new Progress<TrashCleanupProgress>(p =>
            {
                MainProgressBar.Value = p.Processed;
                StatusText.Text = Strings.T($"Đang xóa vĩnh viễn ({p.Processed}/{p.Total}): {p.CurrentFileName}", $"Deleting ({p.Processed}/{p.Total}): {p.CurrentFileName}");
            });

            await AnimateRemoveFromCurrentTimelineAsync(
                selected,
                async () =>
                {
                    deleted = await _session.TrashCleanup.PurgeItemsPermanentlyAsync(selected, progress);
                },
                Strings.T($"Đã xóa vĩnh viễn {selected.Count} mục đã chọn.", $"Permanently deleted {selected.Count} item(s)."),
                refreshDriveCard: true);

            if (deleted > 0)
                StatusText.Text = Strings.T($"Đã xóa vĩnh viễn {deleted} mục đã chọn.", $"Permanently deleted {deleted} item(s).");
        }
        finally
        {
            SetBusy(false, StatusText.Text);
        }
    }

    private async void OnTrashEmptyAllClick(object sender, RoutedEventArgs e)
    {
        var trashed = _session.Repository.QueryMedia(onlyTrashed: true, limit: 10000);
        if (trashed.Count == 0) return;

        bool confirmed = ModernMessageDialog.ShowConfirm(
            owner: this,
            title: Strings.T("Xác nhận xóa vĩnh viễn — LocalVault", "Confirm permanent delete — LocalVault"),
            headline: Strings.T(
                $"Bạn có chắc chắn muốn xóa vĩnh viễn toàn bộ {trashed.Count} mục trong Thùng rác?",
                $"Are you sure you want to permanently delete all {trashed.Count} items in Trash?"),
            subtitle: Strings.T(
                "Tệp gốc trong ổ cứng và bản ghi cơ sở dữ liệu sẽ bị xóa hoàn toàn, KHÔNG thể khôi phục.",
                "Original files on disk and database records will be permanently deleted and CANNOT be recovered."),
            warningFootnote: Strings.T("Hành động này không thể hoàn tác.", "This action cannot be undone."),
            kind: ModernDialogKind.Danger,
            confirmText: Strings.T("Xóa vĩnh viễn", "Delete permanently"),
            cancelText: Strings.T("Hủy", "Cancel"));

        if (!confirmed)
            return;

        int purged = 0;
        SetBusy(true, $"Đang xóa vĩnh viễn {trashed.Count} tệp trong Thùng rác...");
        try
        {
            var progress = new Progress<TrashCleanupProgress>(p =>
            {
                MainProgressBar.Maximum = Math.Max(1, p.Total);
                MainProgressBar.Value = p.Processed;
                StatusText.Text = $"Đang xóa vĩnh viễn [{p.Processed}/{p.Total}]: {p.CurrentFileName}";
            });

            await AnimateRemoveFromCurrentTimelineAsync(
                trashed,
                async () =>
                {
                    purged = await _session.TrashCleanup.PurgeItemsPermanentlyAsync(trashed, progress);
                },
                $"Đã xóa vĩnh viễn {trashed.Count} tệp khỏi Thùng rác.",
                refreshDriveCard: true);

            if (purged > 0)
                StatusText.Text = $"Đã xóa vĩnh viễn {purged} tệp khỏi Thùng rác theo xác nhận của bạn.";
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

    private void ApplyThumbnailCorners()
    {
        bool rounded = _session.Config.RoundThumbnailCorners;
        TimelineListBox.Resources["ThumbnailRadius"] = new CornerRadius(rounded ? 10 : 0);
        // The selected image is inset by the two-DIP blue frame.
        TimelineListBox.Resources["SelectedThumbnailRadius"] = new CornerRadius(rounded ? 8 : 0);
    }

    private void RoundThumbnailCorners_Click(object sender, RoutedEventArgs e)
    {
        _session.Config.RoundThumbnailCorners = RoundThumbnailCornersSwitch.IsChecked == true;
        ApplyThumbnailCorners();
        _session.SaveConfig();
    }

    private void LanShareWithoutPin_Click(object sender, RoutedEventArgs e)
    {
        _session.Config.LanShareWithoutPin = LanShareWithoutPinSwitch.IsChecked == true;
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

    private void AutoCheckUpdatesCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_initializingSettings) return;
        _session.Config.AutoCheckUpdatesOnStartup = AutoCheckUpdatesCheckBox.IsChecked == true;
        _session.SaveConfig();
    }

    private async void OnCheckUpdatesNowClick(object sender, RoutedEventArgs e)
    {
        await CheckForAppUpdateAsync(manual: true);
    }

    private async Task CheckForAppUpdateAsync(bool manual)
    {
        if (manual)
        {
            BtnCheckUpdatesNow.IsEnabled = false;
            SettingsUpdateStatusText.Text = Strings.T("Đang kiểm tra bản cập nhật mới...", "Checking for updates...");
        }
        else
        {
            // Trễ nhẹ để không tranh tài nguyên lúc vừa mở app
            await Task.Delay(1800);
        }

        var result = await _session.UpdateService.CheckForUpdateAsync();

        await Dispatcher.InvokeAsync(() =>
        {
            if (manual)
                BtnCheckUpdatesNow.IsEnabled = true;

            SettingsCurrentVersionBadge.Text = $"v{result.CurrentVersion.ToString(3)}";

            if (result.HasUpdate && result.Update is not null)
            {
                _availableUpdate = result.Update;
                string newVer = $"v{result.Update.LatestVersion.ToString(3)}";
                BtnUpdatePill.Content = newVer;
                BtnUpdatePill.ToolTip = Strings.T(
                    $"Có bản mới {newVer} — Bấm để xem chi tiết & cập nhật",
                    $"New version {newVer} available — Click to view & update");
                BtnUpdatePill.Visibility = Visibility.Visible;
                BtnOpenUpdateFromSettings.Visibility = Visibility.Visible;
                SettingsUpdateStatusText.Text = Strings.T(
                    $"Đã có phiên bản mới {newVer}! Bấm nút cập nhật để nâng cấp tự động.",
                    $"Version {newVer} is available! Click Update to upgrade.");
                StartUpdatePillPulse();
            }
            else
            {
                _availableUpdate = null;
                BtnUpdatePill.Visibility = Visibility.Collapsed;
                BtnOpenUpdateFromSettings.Visibility = Visibility.Collapsed;
                StopUpdatePillPulse();

                if (manual)
                {
                    SettingsUpdateStatusText.Text = result.Succeeded
                        ? Strings.T(
                            $"Bạn đang dùng phiên bản mới nhất (v{result.CurrentVersion.ToString(3)}).",
                            $"You are up to date (v{result.CurrentVersion.ToString(3)}).")
                        : Strings.T(
                            $"Chưa thể kiểm tra cập nhật ({result.ErrorMessage ?? "không có kết nối mạng"}).",
                            $"Could not check for updates ({result.ErrorMessage ?? "offline"}).");
                }
            }
        });
    }

    private void StartUpdatePillPulse()
    {
        if (_isUpdatePillPulseRunning)
            return;

        _isUpdatePillPulseRunning = true;
        var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
        var anim = new DoubleAnimation(1.0, 1.07, TimeSpan.FromMilliseconds(1050))
        {
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = ease
        };
        UpdatePillScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        UpdatePillScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void StopUpdatePillPulse()
    {
        if (!_isUpdatePillPulseRunning)
            return;

        _isUpdatePillPulseRunning = false;
        UpdatePillScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        UpdatePillScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        UpdatePillScale.ScaleX = 1.0;
        UpdatePillScale.ScaleY = 1.0;
    }

    private void OnUpdatePillClick(object sender, RoutedEventArgs e)
    {
        if (_availableUpdate is null) return;
        var dlg = new AppUpdateDialog(_session, _availableUpdate)
        {
            Owner = this
        };
        dlg.ShowDialog();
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
        if (busy)
        {
            StatusActiveImportPanel.Visibility = Visibility.Collapsed;
            StatusIdlePanel.Visibility = Visibility.Visible;
            StatusSpeedBadge.Visibility = Visibility.Collapsed;
        }
        MainProgressBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = status;
        if (!busy) ApplyQueueSnapshot(_session.ImportQueue.GetSnapshot());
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
    private bool _showSingleFacePeople;
    private bool _isReclusteringPeople;
    private List<PersonGroup> _peopleGroups = new();
    private LocalVault.Core.AI.AiScanProgress? _latestAiProgress;
    private int _aiUiDispatchScheduled;
    private DispatcherTimer? _aiAutoScanDebounceTimer;
    private volatile bool _aiYieldedToImport;
    private bool _aiFullCycleActive;
    private bool _aiCycleDonePeoplePets;
    private bool _aiCycleDoneOcr;
    private bool _aiCycleDoneSemantic;
    private int _aiCycleFacesFound;
    private int _aiCyclePetsFound;
    private int _aiCycleDocsFound;
    private int _aiCycleSemanticIndexed;

    private bool IsAnyAiPipelineRunning =>
        _session.AiScanner.IsRunning || _session.DocumentScanner.IsRunning || _session.SemanticSearch.IsIndexing;

    private void SetStatusBarIndicator(bool isBusy, bool isError = false, bool isWarning = false)
    {
        if (isBusy)
        {
            StatusBusySpinner.Visibility = Visibility.Visible;
            StatusIcon.Visibility = Visibility.Collapsed;
            return;
        }

        StatusBusySpinner.Visibility = Visibility.Collapsed;
        StatusIcon.Visibility = Visibility.Visible;
        if (isError)
        {
            StatusIcon.Symbol = SymbolRegular.DismissCircle20;
            StatusIcon.Foreground = CreateFrozenBrush(Color.FromRgb(239, 68, 68));
        }
        else if (isWarning)
        {
            StatusIcon.Symbol = SymbolRegular.Warning20;
            StatusIcon.Foreground = CreateFrozenBrush(Color.FromRgb(245, 158, 11));
        }
        else
        {
            StatusIcon.Symbol = SymbolRegular.CheckmarkCircle20;
            StatusIcon.Foreground = CreateFrozenBrush(Color.FromRgb(34, 197, 94));
        }
    }

    private string BuildAiCycleCompletionSummary()
    {
        var parts = new List<string>(4);
        if (_aiCycleFacesFound > 0)
            parts.Add(Strings.T($"{_aiCycleFacesFound:N0} khuôn mặt", $"{_aiCycleFacesFound:N0} face(s)"));
        if (_aiCyclePetsFound > 0)
            parts.Add(Strings.T($"{_aiCyclePetsFound:N0} thú cưng", $"{_aiCyclePetsFound:N0} pet(s)"));
        if (_aiCycleDocsFound > 0)
            parts.Add(Strings.T($"{_aiCycleDocsFound:N0} tài liệu", $"{_aiCycleDocsFound:N0} document(s)"));
        if (_aiCycleSemanticIndexed > 0)
            parts.Add(Strings.T($"{_aiCycleSemanticIndexed:N0} chỉ mục tìm kiếm", $"{_aiCycleSemanticIndexed:N0} search index(es)"));

        return parts.Count > 0
            ? Strings.T($"Quét AI hoàn tất toàn bộ chu trình: {string.Join(", ", parts)}.", $"All AI scan cycles complete: {string.Join(", ", parts)}.")
            : Strings.T("Quét AI hoàn tất toàn bộ chu trình (thư viện đã cập nhật đầy đủ).", "All AI scan cycles complete (library up to date).");
    }

    private void ResetAiCycleCounters()
    {
        _aiFullCycleActive = false;
        _aiCycleDonePeoplePets = false;
        _aiCycleDoneOcr = false;
        _aiCycleDoneSemantic = false;
        _aiCycleFacesFound = 0;
        _aiCyclePetsFound = 0;
        _aiCycleDocsFound = 0;
        _aiCycleSemanticIndexed = 0;
    }

    private void ScheduleProactiveAiAutoScan(int delayMs = 2500)
    {
        if (!_session.Config.AutoScanAiAfterImport)
            return;
        if (!_session.AiScanner.HasFaceModels && !_session.AiScanner.HasPetModels
            && !_session.DocumentScanner.HasOcrModels && !_session.SemanticSearch.HasModels)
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
        if (!_session.Config.AutoScanAiAfterImport || IsAnyAiPipelineRunning || _session.ImportQueue.GetSnapshot().IsBusy)
            return;

        bool skipPeoplePets = _aiCycleDonePeoplePets;
        bool skipOcr = _aiCycleDoneOcr;
        bool skipSemantic = _aiCycleDoneSemantic;

        _ = Task.Run(() =>
        {
            try
            {
                // Chu trình 1: Người & Thú cưng (chỉ chạy tối đa 1 lượt trong mỗi phiên tự động để tuyệt đối không lặp vô hạn)
                if (!skipPeoplePets)
                {
                    var (uf, up, _) = _session.Repository.GetAiScanPendingCounts();
                    bool needFaces = _session.AiScanner.HasFaceModels && uf > 0;
                    bool needPets = _session.AiScanner.HasPetModels && up > 0;
                    if (needFaces || needPets)
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (!_aiFullCycleActive)
                            {
                                ResetAiCycleCounters();
                                _aiFullCycleActive = true;
                            }
                            _aiCycleDonePeoplePets = true;
                            SetStatusBarIndicator(isBusy: true);
                            StatusText.Text = Strings.T(
                                "Đang thực thi quét AI [1/3 • Người & Thú cưng]...",
                                "Running AI scan [1/3 • People & Pets]...");
                        });
                        _session.AiScanner.TryStartScan(scanFaces: needFaces, scanPets: needPets, rescanAll: false);
                        return;
                    }
                }

                // Chu trình 2: OCR Tài liệu
                if (!skipOcr && _session.DocumentScanner.HasOcrModels && !_session.DocumentScanner.IsRunning)
                {
                    var (unscannedDocs, _) = _session.Repository.GetDocumentScanPendingCounts();
                    if (unscannedDocs > 0)
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (!_aiFullCycleActive)
                            {
                                ResetAiCycleCounters();
                                _aiFullCycleActive = true;
                            }
                            _aiCycleDonePeoplePets = true;
                            _aiCycleDoneOcr = true;
                            SetStatusBarIndicator(isBusy: true);
                            StatusText.Text = Strings.T(
                                $"Đang thực thi quét AI [2/3 • OCR Tài liệu]: còn {unscannedDocs:N0} mục...",
                                $"Running AI scan [2/3 • Document OCR]: {unscannedDocs:N0} item(s) left...");
                        });
                        _session.DocumentScanner.TryStartScan(rescanAll: false);
                        return;
                    }
                }

                // Chu trình 3: Tìm kiếm thông minh (SigLIP)
                if (!skipSemantic && _session.SemanticSearch.HasModels && !_session.SemanticSearch.IsIndexing)
                {
                    var (idxSem, totalSem) = _session.SemanticSearch.GetIndexCounts();
                    if (idxSem < totalSem)
                    {
                        int remainSem = totalSem - idxSem;
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (!_aiFullCycleActive)
                            {
                                ResetAiCycleCounters();
                                _aiFullCycleActive = true;
                            }
                            _aiCycleDonePeoplePets = true;
                            _aiCycleDoneOcr = true;
                            _aiCycleDoneSemantic = true;
                            SetStatusBarIndicator(isBusy: true);
                            StatusText.Text = Strings.T(
                                $"Đang thực thi quét AI [3/3 • Tìm kiếm thông minh]: còn {remainSem:N0} mục...",
                                $"Running AI scan [3/3 • Smart Search]: {remainSem:N0} item(s) left...");
                        });
                        _session.SemanticSearch.TryStartIndex(reindexAll: false);
                        return;
                    }
                }

                // Đã hoàn tất TẤT CẢ các chu trình quét AI!
                Dispatcher.BeginInvoke(() =>
                {
                    if (_aiFullCycleActive && !IsAnyAiPipelineRunning)
                    {
                        string summary = BuildAiCycleCompletionSummary();
                        ResetAiCycleCounters();
                        SetStatusBarIndicator(isBusy: false);
                        StatusText.Text = summary;
                    }
                });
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

            if ((_currentSection == "people" && (result.FacesFound > 0 || _peopleCacheWriteVersion != _session.ConnectionFactory.WriteVersion))
                || _currentSection == "pets")
                RefreshCurrentView();

            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                ResetAiCycleCounters();
                SetStatusBarIndicator(isBusy: IsAnyAiPipelineRunning, isError: true);
                StatusText.Text = Strings.T($"Lỗi quét AI (Người & Thú cưng): {result.ErrorMessage}", $"AI scan error (People & Pets): {result.ErrorMessage}");
                return;
            }

            if (result.StageName == "Cancelled")
            {
                ResetAiCycleCounters();
                SetStatusBarIndicator(isBusy: IsAnyAiPipelineRunning, isWarning: true);
                StatusText.Text = Strings.T("Đã dừng quét AI (kết quả đã quét vẫn được lưu).", "AI scan stopped (progress saved).");
                return;
            }

            _aiCycleFacesFound += result.FacesFound;
            _aiCyclePetsFound += result.PetsFound;

            bool continueAutoChain = result.StageName == "Done"
                && _session.Config.AutoScanAiAfterImport
                && !_session.ImportQueue.GetSnapshot().IsBusy;

            if (continueAutoChain)
            {
                // KHÔNG báo "Quét AI hoàn tất" sớm! Kiểm tra tiếp OCR & Tìm kiếm thông minh trước khi chốt hoàn tất.
                _aiFullCycleActive = true;
                _aiCycleDonePeoplePets = true;
                SetStatusBarIndicator(isBusy: true);
                StatusText.Text = Strings.T(
                    "Đang thực thi quét AI: xong bước Người & Thú cưng, đang kiểm tra chu trình tiếp theo...",
                    "AI scan running: People & Pets step done, checking next cycle...");
                ScheduleProactiveAiAutoScan(delayMs: 600);
            }
            else if (!IsAnyAiPipelineRunning)
            {
                SetStatusBarIndicator(isBusy: false);
                StatusText.Text = Strings.T(
                    $"Quét Người & Thú cưng hoàn tất ({result.ProviderLabel}): phát hiện {result.FacesFound} khuôn mặt, {result.PetsFound} thú cưng.",
                    $"People & Pets scan complete ({result.ProviderLabel}): {result.FacesFound} face(s), {result.PetsFound} pet(s).");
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
            BtnPeopleRecluster.Visibility = (_currentSection == "people" && !_selectedPersonId.HasValue && !isRunning)
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (isRunning)
            {
                AiPeoplePetsBanner.Visibility = Visibility.Visible;
                string stageLabel = p.StageName switch
                {
                    "PeoplePets" => Strings.T("Đang nhận diện người & thú cưng", "Detecting people & pets"),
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
            else if (!hasModels && EmptyStatePanel.Visibility != Visibility.Visible)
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
            SetStatusBarIndicator(isBusy: true);
            string stageText = p.StageName switch
            {
                "PeoplePets" => Strings.T("Người & Thú cưng", "People & Pets"),
                "People" => Strings.T("Người", "People"),
                "Pets" => Strings.T("Thú cưng", "Pets"),
                "Clustering" => Strings.T("Gom nhóm khuôn mặt", "Clustering faces"),
                _ => p.StageName
            };
            StatusText.Text = p.StageName == "Clustering"
                ? Strings.T($"Đang thực thi quét AI [{stageText}]...", $"Running AI scan [{stageText}]...")
                : Strings.T(
                    $"Đang thực thi quét AI [{stageText} • {p.ProviderLabel}]: {p.Processed:N0}/{Math.Max(1, p.Total):N0} — {p.CurrentItemName}",
                    $"Running AI scan [{stageText} • {p.ProviderLabel}]: {p.Processed:N0}/{Math.Max(1, p.Total):N0} — {p.CurrentItemName}");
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
                ModernMessageDialog.ShowInfo(
                    owner: this,
                    title: "Documents OCR — LocalVault",
                    headline: Strings.T("Chưa tìm thấy mô hình OCR", "OCR models not found"),
                    subtitle: Strings.T($"Cần có vie.traineddata và/hoặc eng.traineddata trong:\n{_session.Paths.OcrModelsDirectory}",
                        $"Expected vie.traineddata and/or eng.traineddata in:\n{_session.Paths.OcrModelsDirectory}"),
                    kind: ModernDialogKind.Info);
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
            ModernMessageDialog.ShowInfo(
                owner: this,
                title: "AI Local — LocalVault",
                headline: Strings.T("Chưa tìm thấy mô hình AI", "AI models not found"),
                subtitle: _session.Paths.ModelsDirectory,
                bullets: new[]
                {
                    new ModernDialogBullet(SymbolRegular.Document20, Color.FromRgb(71, 85, 105), "models\\faces\\det_500m.onnx"),
                    new ModernDialogBullet(SymbolRegular.Document20, Color.FromRgb(71, 85, 105), "models\\faces\\w600k_mbf.onnx"),
                    new ModernDialogBullet(SymbolRegular.Document20, Color.FromRgb(71, 85, 105), "models\\pets\\yolov8n.onnx")
                },
                kind: ModernDialogKind.Info);
            return;
        }

        // Quét cả People + Pets trong 1 lượt đọc ảnh (kèm Prefetch)
        bool started = _session.AiScanner.TryStartScan(scanFaces: true, scanPets: true, rescanAll: false);
        if (started)
        {
            UpdateAiBannerState();
            SetStatusBarIndicator(isBusy: true);
            StatusText.Text = Strings.T("Đang thực thi quét AI [Người & Thú cưng]...", "Running AI scan [People & Pets]...");
        }
    }

    private void OnAiRescanClick(object sender, RoutedEventArgs e)
    {
        if (_currentSection == "documents")
        {
            if (_session.DocumentScanner.IsRunning) return;
            bool askDoc = ModernMessageDialog.ShowConfirm(
                owner: this,
                title: Strings.T("Quét lại OCR — LocalVault", "Rescan OCR — LocalVault"),
                headline: Strings.T("Quét lại OCR toàn bộ ảnh trong kho cho mục Tài liệu?", "Rescan OCR for all images in library?"),
                subtitle: Strings.T("Các mục bạn đã đánh dấu hoặc gỡ thủ công vẫn được giữ nguyên.", "Manual Document overrides are preserved."),
                kind: ModernDialogKind.Question,
                confirmText: Strings.T("Quét lại", "Rescan"),
                cancelText: Strings.T("Hủy", "Cancel"));
            if (askDoc && _session.DocumentScanner.TryStartScan(rescanAll: true))
            {
                UpdateDocOcrBannerState();
                SetStatusBarIndicator(isBusy: true);
                StatusText.Text = Strings.T("Đang thực thi quét AI [OCR Tài liệu]...", "Running AI scan [Document OCR]...");
            }
            return;
        }

        if (_session.AiScanner.IsRunning)
            return;

        bool ask = ModernMessageDialog.ShowConfirm(
            owner: this,
            title: Strings.T("Quét lại AI — LocalVault", "Rescan AI — LocalVault"),
            headline: Strings.T("Quét lại toàn bộ ảnh/video trong kho cho Người & Thú cưng?", "Rescan entire library for People & Pets?"),
            subtitle: Strings.T("Các nhóm đã đặt tên thủ công, người đã ẩn và ảnh thú cưng đã loại trừ vẫn được giữ nguyên.",
                "Manual names, hidden people, and dismissed items are preserved."),
            kind: ModernDialogKind.Question,
            confirmText: Strings.T("Quét lại", "Rescan"),
            cancelText: Strings.T("Hủy", "Cancel"));

        if (!ask)
            return;

        if (_session.AiScanner.TryStartScan(scanFaces: true, scanPets: true, rescanAll: true))
        {
            UpdateAiBannerState();
            SetStatusBarIndicator(isBusy: true);
            StatusText.Text = Strings.T("Đang thực thi quét lại AI [Người & Thú cưng]...", "Rescanning AI [People & Pets]...");
        }
    }

    private void OnShowHiddenPeopleChanged(object sender, RoutedEventArgs e)
    {
        _showHiddenPeople = ChkShowHiddenPeople.IsChecked == true;
        if (_currentSection == "people" && !_selectedPersonId.HasValue)
            RefreshCurrentView();
    }

    private void OnShowSingleFacePeopleChanged(object sender, RoutedEventArgs e)
    {
        _showSingleFacePeople = ChkShowSingleFacePeople.IsChecked == true;
        if (_currentSection == "people" && !_selectedPersonId.HasValue)
            RefreshCurrentView();
    }

    private async void OnPeopleReclusterClick(object sender, RoutedEventArgs e)
    {
        if (_isReclusteringPeople || _session.AiScanner.IsRunning)
            return;

        _isReclusteringPeople = true;
        BtnPeopleRecluster.IsEnabled = false;
        SetStatusBarIndicator(isBusy: true);
        StatusText.Text = Strings.T("Đang gom nhóm khuôn mặt...", "Re-clustering faces...");

        try
        {
            await Task.Run(() => _session.AiScanner.ReclusterAllAutoFaces());

            SetStatusBarIndicator(isBusy: IsAnyAiPipelineRunning);
            StatusText.Text = Strings.T("Đã gom nhóm khuôn mặt xong.", "Face re-clustering complete.");

            if (_currentSection == "people")
                RefreshCurrentView(forceReload: true);
        }
        catch (Exception ex)
        {
            SetStatusBarIndicator(isBusy: IsAnyAiPipelineRunning, isError: true);
            StatusText.Text = Strings.T($"Lỗi gom nhóm khuôn mặt: {ex.Message}", $"Face re-cluster error: {ex.Message}");
        }
        finally
        {
            _isReclusteringPeople = false;
            BtnPeopleRecluster.IsEnabled = true;
        }
    }

    private sealed class PersonCardVisual
    {
        private int _avatarState; // 0 = NotLoaded, >0 = Loading for navVer, -1 = Loaded, -2 = Failed

        public Border Card { get; }
        public Ellipse Avatar { get; }
        public TextBlock CountText { get; }
        public Border DropOverlay { get; }
        public Border SuccessOverlay { get; }
        public double BaseOpacity { get; }
        public string? CoverAvatarRelativePath { get; private set; }

        public PersonCardVisual(
            Border card,
            Ellipse avatar,
            TextBlock countText,
            Border dropOverlay,
            Border successOverlay,
            double baseOpacity,
            string? coverAvatarRelativePath,
            bool alreadyLoaded)
        {
            Card = card;
            Avatar = avatar;
            CountText = countText;
            DropOverlay = dropOverlay;
            SuccessOverlay = successOverlay;
            BaseOpacity = baseOpacity;
            CoverAvatarRelativePath = coverAvatarRelativePath;
            _avatarState = alreadyLoaded ? -1 : 0;
        }

        public bool NeedsAvatarLoadFor(int navVer)
        {
            if (string.IsNullOrWhiteSpace(CoverAvatarRelativePath))
                return false;
            int s = Volatile.Read(ref _avatarState);
            return s >= 0 && s != navVer;
        }

        public bool TryBeginAvatarLoad(int navVer)
        {
            while (true)
            {
                int cur = Volatile.Read(ref _avatarState);
                if (cur < 0 || cur == navVer)
                    return false;
                if (Interlocked.CompareExchange(ref _avatarState, navVer, cur) == cur)
                    return true;
            }
        }

        public void MarkAvatarLoaded() => Volatile.Write(ref _avatarState, -1);
        public void MarkAvatarFailed(int navVer) => Interlocked.CompareExchange(ref _avatarState, -2, navVer);
        public void ResetAvatarLoading(int navVer) => Interlocked.CompareExchange(ref _avatarState, 0, navVer);

        public void SetCoverAvatar(string? newRelPath, BitmapImage? bmp)
        {
            CoverAvatarRelativePath = newRelPath;
            if (bmp is not null)
            {
                var brush = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };
                brush.Freeze();
                Avatar.Fill = brush;
                Volatile.Write(ref _avatarState, -1);
            }
            else
            {
                Volatile.Write(ref _avatarState, 0);
            }
        }
    }

    private const string PersonDragFormat = "LocalVault.PersonGroupDrag";
    private readonly Dictionary<long, PersonCardVisual> _personCardRefs = new();
    private Point _personDragStartPoint;
    private Point _personDragGrabOffset;
    private PersonGroup? _personDragCandidate;
    private PersonGroup? _personDraggingSource;
    private PersonGroup? _personDragHoveredTarget;
    private bool _isDraggingPersonCard;
    private bool _suppressNextPersonCardClick;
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

    private void OnPopupPersonChangeCoverClick(object sender, RoutedEventArgs e)
    {
        PersonCardMenuPopup.IsOpen = false;
        if (_popupContextPerson is not null)
            OnPersonChangeCoverClick(_popupContextPerson);
    }

    private void OnPopupPersonToggleHideClick(object sender, RoutedEventArgs e)
    {
        PersonCardMenuPopup.IsOpen = false;
        if (_popupContextPerson is not null)
            OnPersonToggleHideClick(_popupContextPerson);
    }

    private void OnPopupPersonMoveBottomClick(object sender, RoutedEventArgs e)
    {
        PersonCardMenuPopup.IsOpen = false;
        if (_popupContextPerson is not null)
            _ = OnPersonMoveBottomClickAsync(_popupContextPerson);
    }

    private void OnPopupPersonDismissClick(object sender, RoutedEventArgs e)
    {
        PersonCardMenuPopup.IsOpen = false;
        if (_popupContextPerson is not null)
            _ = OnPersonDismissClickAsync(_popupContextPerson);
    }

    private void EnsurePersonCardAvatarLoaded(PersonCardVisual vis, int expectedNav, int expectedGen)
    {
        if (!vis.NeedsAvatarLoadFor(expectedNav) || string.IsNullOrWhiteSpace(vis.CoverAvatarRelativePath))
            return;

        string relAvatar = vis.CoverAvatarRelativePath;
        var cached = TryGetCachedThumbnailOnly(relAvatar);
        if (cached is not null)
        {
            var brush = new ImageBrush(cached) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            vis.Avatar.Fill = brush;
            vis.MarkAvatarLoaded();
            return;
        }

        if (!vis.TryBeginAvatarLoad(expectedNav))
            return;

        _ = Task.Run(async () =>
        {
            if (expectedNav != _navVersion || expectedGen != _peopleGridGeneration)
            {
                vis.ResetAvatarLoading(expectedNav);
                return;
            }

            await _thumbLoadConcurrency.WaitAsync();
            _session.BeginUiThumbnailLoad();
            try
            {
                if (expectedNav != _navVersion || expectedGen != _peopleGridGeneration)
                {
                    vis.ResetAvatarLoading(expectedNav);
                    return;
                }

                var bmp = LoadThumbnailFromDiskFast(_session.Paths.ToFullPath(relAvatar), decodePixelHeight: 160);
                if (bmp is null)
                {
                    vis.MarkAvatarFailed(expectedNav);
                    return;
                }

                _thumbCache.Set(relAvatar, bmp);
                if (expectedNav != _navVersion || expectedGen != _peopleGridGeneration)
                {
                    vis.ResetAvatarLoading(expectedNav);
                    return;
                }

                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (!_isWindowClosing && expectedNav == _navVersion && expectedGen == _peopleGridGeneration)
                    {
                        var brush = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };
                        brush.Freeze();
                        vis.Avatar.Fill = brush;
                        vis.MarkAvatarLoaded();
                    }
                    else
                    {
                        vis.ResetAvatarLoading(expectedNav);
                    }
                }, DispatcherPriority.Loaded);
            }
            catch
            {
                vis.ResetAvatarLoading(expectedNav);
            }
            finally
            {
                _session.EndUiThumbnailLoad();
                _thumbLoadConcurrency.Release();
            }
        });
    }

    private void LoadVisiblePeopleAvatars(int expectedNav)
    {
        if (expectedNav != _navVersion
            || _currentSection != "people"
            || _selectedPersonId.HasValue
            || PeopleOverviewPanel.Visibility != Visibility.Visible)
            return;

        int gen = _peopleGridGeneration;
        double vpHeight = PeopleOverviewPanel.ViewportHeight;
        bool hasViewport = vpHeight > 1.0 && PeopleCardsWrap.ActualWidth > 1.0;
        double vpTop = PeopleOverviewPanel.VerticalOffset - 520;
        double vpBottom = PeopleOverviewPanel.VerticalOffset + vpHeight + 520;

        int fallbackCount = 0;
        foreach (UIElement child in PeopleCardsWrap.Children)
        {
            if (child is not Border card || card.Tag is not PersonGroup pg)
                continue;
            if (!_personCardRefs.TryGetValue(pg.Id, out var vis) || !vis.NeedsAvatarLoadFor(expectedNav))
                continue;

            if (!hasViewport || card.ActualHeight <= 0)
            {
                if (fallbackCount < 48)
                {
                    EnsurePersonCardAvatarLoaded(vis, expectedNav, gen);
                    fallbackCount++;
                }
                continue;
            }

            double cardY = card.TranslatePoint(new Point(0, 0), PeopleCardsWrap).Y;
            if (cardY + card.ActualHeight >= vpTop && cardY <= vpBottom)
            {
                EnsurePersonCardAvatarLoaded(vis, expectedNav, gen);
            }
        }
    }

    private void PeopleOverviewPanel_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_currentSection == "people" && !_selectedPersonId.HasValue && PeopleOverviewPanel.Visibility == Visibility.Visible)
            LoadVisiblePeopleAvatars(_navVersion);
    }

    private void PeopleOverviewPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_currentSection == "people" && !_selectedPersonId.HasValue && PeopleOverviewPanel.Visibility == Visibility.Visible)
            LoadVisiblePeopleAvatars(_navVersion);
    }

    private void BuildPeopleCardsGrid(int navVer = -1)
    {
        PeopleCardsWrap.Children.Clear();
        _personCardRefs.Clear();
        _peopleCardsBuildComplete = false;
        int gridGen = Interlocked.Increment(ref _peopleGridGeneration);
        bool isLight = string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase);
        int expectedNav = navVer >= 0 ? navVer : _navVersion;
        var groupsSnapshot = _peopleGroups.ToList();

        // v1.0.0: Vẽ ngay 40 thẻ đầu tiên (Vùng Đỏ), phần còn lại vẽ theo lô 40 thẻ ở Background để mở tab tức thì!
        const int batchSize = 40;
        void AppendBatch(int startIndex)
        {
            if (expectedNav != _navVersion || gridGen != _peopleGridGeneration || _currentSection != "people" || _selectedPersonId.HasValue)
                return;

            int endIndex = Math.Min(startIndex + batchSize, groupsSnapshot.Count);
            for (int idx = startIndex; idx < endIndex; idx++)
            {
                var person = groupsSnapshot[idx];
                var captured = person;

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

                var avatarCircle = new Ellipse
                {
                    Width = 104,
                    Height = 104,
                    Stroke = new SolidColorBrush(isLight ? Color.FromRgb(226, 232, 240) : Color.FromRgb(51, 65, 85)),
                    StrokeThickness = 1.5,
                    HorizontalAlignment = HorizontalAlignment.Center
                };

                var avatarBmp = !string.IsNullOrWhiteSpace(person.CoverAvatarRelativePath)
                    ? TryGetCachedThumbnailOnly(person.CoverAvatarRelativePath)
                    : null;

                if (avatarBmp is not null)
                {
                    var cachedBrush = new ImageBrush(avatarBmp) { Stretch = Stretch.UniformToFill };
                    cachedBrush.Freeze();
                    avatarCircle.Fill = cachedBrush;
                }
                else
                {
                    avatarCircle.Fill = new SolidColorBrush(Color.FromRgb(226, 232, 240));
                }

                stack.Children.Add(avatarCircle);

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

                var countTextBlock = new TextBlock
                {
                    Text = Strings.T($"{person.MediaCount} mục", $"{person.MediaCount} items"),
                    FontSize = 11.5,
                    Opacity = 0.60,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                stack.Children.Add(countTextBlock);

                cardRoot.Children.Add(stack);

                // Lớp overlay "Thả ra để gộp" hiện khi kéo 1 thẻ Người khác đè lên thẻ này
                var dropOverlay = new Border
                {
                    Margin = new Thickness(-12, -14, -12, -12),
                    CornerRadius = new CornerRadius(12),
                    Background = new SolidColorBrush(Color.FromArgb(218, 37, 99, 235)),
                    Visibility = Visibility.Collapsed,
                    Opacity = 0.0,
                    IsHitTestVisible = false,
                    Child = new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(8),
                        Children =
                        {
                            new SymbolIcon
                            {
                                Symbol = SymbolRegular.PeopleTeam20,
                                FontSize = 28,
                                Foreground = Brushes.White,
                                HorizontalAlignment = HorizontalAlignment.Center,
                                Margin = new Thickness(0, 0, 0, 6)
                            },
                            new TextBlock
                            {
                                Text = Strings.T("Thả ra để gộp", "Drop to merge"),
                                FontSize = 13,
                                FontWeight = FontWeights.Bold,
                                Foreground = Brushes.White,
                                TextAlignment = TextAlignment.Center,
                                TextWrapping = TextWrapping.Wrap
                            }
                        }
                    }
                };
                Panel.SetZIndex(dropOverlay, 20);
                cardRoot.Children.Add(dropOverlay);

                // Lớp overlay "Đã gộp thành công" hiện ngắn trên thẻ đích sau khi gộp xong
                var successOverlay = new Border
                {
                    Margin = new Thickness(-12, -14, -12, -12),
                    CornerRadius = new CornerRadius(12),
                    Background = new SolidColorBrush(Color.FromArgb(224, 22, 163, 74)),
                    Visibility = Visibility.Collapsed,
                    Opacity = 0.0,
                    IsHitTestVisible = false,
                    Child = new StackPanel
                    {
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(8),
                        Children =
                        {
                            new SymbolIcon
                            {
                                Symbol = SymbolRegular.CheckmarkCircle24,
                                FontSize = 30,
                                Foreground = Brushes.White,
                                HorizontalAlignment = HorizontalAlignment.Center,
                                Margin = new Thickness(0, 0, 0, 6)
                            },
                            new TextBlock
                            {
                                Text = Strings.T("Đã gộp thành công", "Merged successfully"),
                                FontSize = 12.5,
                                FontWeight = FontWeights.Bold,
                                Foreground = Brushes.White,
                                TextAlignment = TextAlignment.Center,
                                TextWrapping = TextWrapping.Wrap
                            }
                        }
                    }
                };
                Panel.SetZIndex(successOverlay, 25);
                cardRoot.Children.Add(successOverlay);

                var cardVisual = new PersonCardVisual(
                    cardBorder,
                    avatarCircle,
                    countTextBlock,
                    dropOverlay,
                    successOverlay,
                    cardBorder.Opacity,
                    person.CoverAvatarRelativePath,
                    alreadyLoaded: avatarBmp is not null);
                _personCardRefs[captured.Id] = cardVisual;
                cardBorder.Tag = captured;

                if (idx < batchSize && cardVisual.NeedsAvatarLoadFor(expectedNav))
                    EnsurePersonCardAvatarLoaded(cardVisual, expectedNav, gridGen);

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
                    PopupPersonChangeCoverText.Text = Strings.T("Đổi ảnh bìa...", "Change cover photo...");
                    PopupPersonMoveBottomText.Text = captured.IsDemoted
                        ? Strings.T("Đưa lại vị trí cũ", "Restore normal order")
                        : Strings.T("Đưa xuống cuối", "Move to bottom");
                    PopupPersonMoveBottomIcon.Symbol = captured.IsDemoted ? SymbolRegular.ArrowUp20 : SymbolRegular.ArrowDown20;
                    PopupPersonHideText.Text = captured.IsHidden
                        ? Strings.T("Hiện lại khuôn mặt này", "Unhide person")
                        : Strings.T("Ẩn khuôn mặt này", "Hide person");
                    PopupPersonHideIcon.Symbol = captured.IsHidden ? SymbolRegular.Eye20 : SymbolRegular.EyeOff20;
                    PopupPersonDismissText.Text = Strings.T("Loại bỏ người này", "Remove this person");
                    PersonCardMenuPopup.PlacementTarget = moreBtn;
                    PersonCardMenuPopup.IsOpen = true;
                };
                cardRoot.Children.Add(moreBtn);
                cardBorder.Child = cardRoot;

                cardBorder.MouseEnter += (_, _) =>
                {
                    if (_isDraggingPersonCard) return;
                    cardBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(147, 197, 253));
                    moreBtn.Opacity = 0.95;
                };
                cardBorder.MouseLeave += (_, _) =>
                {
                    if (_isDraggingPersonCard) return;
                    cardBorder.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");
                    moreBtn.Opacity = 0.0;
                };
                cardBorder.PreviewMouseLeftButtonDown += (_, ev) =>
                {
                    if (moreBtn.IsMouseOver)
                    {
                        _personDragCandidate = null;
                        return;
                    }
                    _suppressNextPersonCardClick = false;
                    _personDragStartPoint = ev.GetPosition(PersonDragOverlayCanvas);
                    _personDragGrabOffset = ev.GetPosition(cardBorder);
                    _personDragCandidate = captured;
                };
                cardBorder.MouseLeftButtonUp += (_, _) =>
                {
                    _personDragCandidate = null;
                    if (moreBtn.IsMouseOver || _isDraggingPersonCard || _suppressNextPersonCardClick)
                    {
                        _suppressNextPersonCardClick = false;
                        return;
                    }
                    _selectedPersonId = captured.Id;
                    RefreshCurrentView();
                };

                PeopleCardsWrap.Children.Add(cardBorder);
            }

            if (endIndex < groupsSnapshot.Count)
            {
                Dispatcher.BeginInvoke(() => AppendBatch(endIndex), DispatcherPriority.Background);
            }
            else
            {
                _peopleCardsBuildComplete = true;
                Dispatcher.BeginInvoke(() => LoadVisiblePeopleAvatars(expectedNav), DispatcherPriority.Loaded);
            }
        }

        AppendBatch(0);
    }

    private void PeopleOverviewPanel_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            if (_isDraggingPersonCard)
                EndPersonDragOverlay(commitDrop: false);
            _personDragCandidate = null;
            return;
        }

        Point canvasPos = e.GetPosition(PersonDragOverlayCanvas);

        if (!_isDraggingPersonCard)
        {
            if (_personDragCandidate is null)
                return;

            if (Math.Abs(canvasPos.X - _personDragStartPoint.X) < 8 && Math.Abs(canvasPos.Y - _personDragStartPoint.Y) < 8)
                return;

            BeginPersonDragOverlay(_personDragCandidate, canvasPos);
            return;
        }

        UpdatePersonDragOverlayPosition(canvasPos);
        UpdatePersonDragHoverTarget(e.GetPosition(PeopleCardsWrap), canvasPos);
    }

    private void PeopleOverviewPanel_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _personDragCandidate = null;
        if (_isDraggingPersonCard)
        {
            e.Handled = true;
            EndPersonDragOverlay(commitDrop: true);
        }
    }

    private void PeopleOverviewPanel_LostMouseCapture(object sender, MouseEventArgs e)
    {
        if (_isDraggingPersonCard)
            EndPersonDragOverlay(commitDrop: false);
    }

    private void BeginPersonDragOverlay(PersonGroup source, Point canvasPos)
    {
        _isDraggingPersonCard = true;
        _suppressNextPersonCardClick = true;
        _personDraggingSource = source;
        _personDragCandidate = null;
        _personDragHoveredTarget = null;

        if (_personCardRefs.TryGetValue(source.Id, out var srcVis))
        {
            PersonDragOverlayAvatar.Fill = srcVis.Avatar.Fill;
            PersonDragOverlayName.Text = source.IsHidden ? $"{source.DisplayName} (Ẩn)" : source.DisplayName;
            PersonDragOverlayCount.Text = srcVis.CountText.Text;
            srcVis.Card.Opacity = 0.28;
        }

        PersonDragOverlayCanvas.Visibility = Visibility.Visible;
        UpdatePersonDragOverlayPosition(canvasPos);
        Mouse.Capture(PeopleOverviewPanel);
        Mouse.OverrideCursor = Cursors.Hand;
    }

    private void UpdatePersonDragOverlayPosition(Point canvasPos)
    {
        Canvas.SetLeft(PersonDragOverlayCard, canvasPos.X - _personDragGrabOffset.X);
        Canvas.SetTop(PersonDragOverlayCard, canvasPos.Y - _personDragGrabOffset.Y);

        // Cuộn mượt khi kéo gần mép trên/dưới của lưới Người
        const double edgeZone = 48.0;
        if (canvasPos.Y < edgeZone && PeopleOverviewPanel.VerticalOffset > 0)
            PeopleOverviewPanel.ScrollToVerticalOffset(Math.Max(0, PeopleOverviewPanel.VerticalOffset - 18));
        else if (canvasPos.Y > PeopleOverviewPanel.ActualHeight - edgeZone && PeopleOverviewPanel.VerticalOffset < PeopleOverviewPanel.ScrollableHeight)
            PeopleOverviewPanel.ScrollToVerticalOffset(Math.Min(PeopleOverviewPanel.ScrollableHeight, PeopleOverviewPanel.VerticalOffset + 18));
    }

    private void UpdatePersonDragHoverTarget(Point wrapPos, Point canvasPos)
    {
        PersonGroup? hitTarget = null;
        if (_personDraggingSource is not null
            && canvasPos.X >= 0 && canvasPos.Y >= 0
            && canvasPos.X <= PeopleOverviewPanel.ActualWidth
            && canvasPos.Y <= PeopleOverviewPanel.ActualHeight)
        {
            foreach (var (pid, vis) in _personCardRefs)
            {
                if (pid == _personDraggingSource.Id || vis.Card.Tag is not PersonGroup candidate)
                    continue;
                var topLeft = vis.Card.TranslatePoint(new Point(0, 0), PeopleCardsWrap);
                if (wrapPos.X >= topLeft.X && wrapPos.X <= topLeft.X + vis.Card.ActualWidth
                    && wrapPos.Y >= topLeft.Y && wrapPos.Y <= topLeft.Y + vis.Card.ActualHeight)
                {
                    hitTarget = candidate;
                    break;
                }
            }
        }

        if (_personDragHoveredTarget?.Id == hitTarget?.Id)
            return;

        if (_personDragHoveredTarget is not null && _personCardRefs.TryGetValue(_personDragHoveredTarget.Id, out var oldVis))
            SetPersonCardDropOverlayVisible(oldVis, false);

        _personDragHoveredTarget = hitTarget;

        if (hitTarget is not null && _personCardRefs.TryGetValue(hitTarget.Id, out var newVis))
            SetPersonCardDropOverlayVisible(newVis, true);
    }

    private static void SetPersonCardDropOverlayVisible(PersonCardVisual vis, bool visible)
    {
        var dur = TimeSpan.FromMilliseconds(120);
        var (scale, _) = EnsureTileTransforms(vis.Card);
        if (visible)
        {
            vis.Card.BorderBrush = new SolidColorBrush(Color.FromRgb(37, 99, 235));
            vis.Card.BorderThickness = new Thickness(2);
            vis.DropOverlay.Visibility = Visibility.Visible;
            vis.DropOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(vis.DropOverlay.Opacity, 1.0, dur));
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.03, dur));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.03, dur));
        }
        else
        {
            vis.Card.BorderThickness = new Thickness(1);
            vis.Card.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");
            vis.DropOverlay.BeginAnimation(OpacityProperty, null);
            vis.DropOverlay.Opacity = 0.0;
            vis.DropOverlay.Visibility = Visibility.Collapsed;
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, dur));
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, dur));
        }
    }

    private void EndPersonDragOverlay(bool commitDrop)
    {
        var dragged = _personDraggingSource;
        var target = _personDragHoveredTarget;

        _isDraggingPersonCard = false;
        _personDraggingSource = null;
        _personDragHoveredTarget = null;

        if (Mouse.Captured == PeopleOverviewPanel)
            Mouse.Capture(null);
        Mouse.OverrideCursor = null;
        PersonDragOverlayCanvas.Visibility = Visibility.Collapsed;

        if (target is not null && _personCardRefs.TryGetValue(target.Id, out var tgtVis))
            SetPersonCardDropOverlayVisible(tgtVis, false);

        if (commitDrop && dragged is not null && target is not null && dragged.Id != target.Id)
        {
            _ = MergePersonInPlaceAsync(dragged, target);
        }
        else if (dragged is not null && _personCardRefs.TryGetValue(dragged.Id, out var srcVis))
        {
            srcVis.Card.Opacity = srcVis.BaseOpacity;
        }
    }

    private async Task ShowPersonMergedSuccessOverlayAsync(PersonCardVisual vis)
    {
        try
        {
            vis.SuccessOverlay.Visibility = Visibility.Visible;
            vis.SuccessOverlay.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(150)));
            await Task.Delay(1250);
            if (!PeopleCardsWrap.Children.Contains(vis.Card))
                return;

            var fadeOut = new DoubleAnimation(1.0, 0.0, TimeSpan.FromMilliseconds(280));
            fadeOut.Completed += (_, _) =>
            {
                vis.SuccessOverlay.Visibility = Visibility.Collapsed;
            };
            vis.SuccessOverlay.BeginAnimation(OpacityProperty, fadeOut);
        }
        catch { }
    }

    private void OnDismissPersonSuggestionsClick(object sender, RoutedEventArgs e)
    {
        PersonSuggestionsBanner.Visibility = Visibility.Collapsed;
        PersonSuggestionsWrap.Children.Clear();
    }

    private void LoadPersonMergeSuggestionsAsync(PersonGroup currentPerson, int expectedNav)
    {
        PersonSuggestionsBanner.Visibility = Visibility.Collapsed;
        PersonSuggestionsWrap.Children.Clear();

        _ = Task.Run(() => _session.AiScanner.FindMergeSuggestionsForPerson(currentPerson.Id, maxSuggestions: 5))
            .ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully || t.Result.Count == 0 || expectedNav != _navVersion)
                    return;

                Dispatcher.BeginInvoke(() =>
                {
                    if (_isWindowClosing || expectedNav != _navVersion || _currentSection != "people" || _selectedPersonId != currentPerson.Id)
                        return;

                    BuildPersonSuggestionsBanner(currentPerson, t.Result, expectedNav);
                }, DispatcherPriority.Background);
            }, TaskScheduler.Default);
    }

    private void BuildPersonSuggestionsBanner(
        PersonGroup currentPerson,
        List<LocalVault.Core.AI.LocalAiScanService.PersonMergeSuggestion> suggestions,
        int expectedNav)
    {
        PersonSuggestionsWrap.Children.Clear();
        if (suggestions.Count == 0)
        {
            PersonSuggestionsBanner.Visibility = Visibility.Collapsed;
            return;
        }

        PersonSuggestionsTitle.Text = Strings.T(
            $"Gợi ý học AI: Có phải cùng là \"{currentPerson.DisplayName}\" không?",
            $"AI Learning: Are these also \"{currentPerson.DisplayName}\"?");

        bool isLight = string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase);

        foreach (var sug in suggestions)
        {
            var cand = sug.Candidate;
            int pct = Math.Clamp((int)Math.Round(sug.Similarity * 100f), 1, 99);

            var pill = new Border
            {
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(8, 6, 8, 6),
                Margin = new Thickness(0, 0, 8, 6),
                BorderThickness = new Thickness(1)
            };
            pill.SetResourceReference(Border.BackgroundProperty, "ControlFillColorDefaultBrush");
            pill.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

            var avatar = new Ellipse
            {
                Width = 38,
                Height = 38,
                Stroke = new SolidColorBrush(isLight ? Color.FromRgb(203, 213, 225) : Color.FromRgb(71, 85, 105)),
                StrokeThickness = 1,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            var cachedBmp = !string.IsNullOrWhiteSpace(cand.CoverAvatarRelativePath)
                ? TryGetCachedThumbnailOnly(cand.CoverAvatarRelativePath)
                : null;
            if (cachedBmp is not null)
            {
                var brush = new ImageBrush(cachedBmp) { Stretch = Stretch.UniformToFill };
                brush.Freeze();
                avatar.Fill = brush;
            }
            else
            {
                avatar.Fill = new SolidColorBrush(Color.FromRgb(226, 232, 240));
                if (!string.IsNullOrWhiteSpace(cand.CoverAvatarRelativePath))
                {
                    string relPath = cand.CoverAvatarRelativePath;
                    _ = Task.Run(() => LoadCachedThumbnailBitmap(relPath)).ContinueWith(lt =>
                    {
                        if (!lt.IsCompletedSuccessfully || lt.Result is null || expectedNav != _navVersion)
                            return;
                        Dispatcher.BeginInvoke(() =>
                        {
                            if (!_isWindowClosing && expectedNav == _navVersion)
                            {
                                var brush = new ImageBrush(lt.Result) { Stretch = Stretch.UniformToFill };
                                brush.Freeze();
                                avatar.Fill = brush;
                            }
                        }, DispatcherPriority.Loaded);
                    }, TaskScheduler.Default);
                }
            }
            row.Children.Add(avatar);

            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            info.Children.Add(new TextBlock
            {
                Text = cand.DisplayName,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                MaxWidth = 115,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            info.Children.Add(new TextBlock
            {
                Text = Strings.T($"{cand.MediaCount} mục • {pct}%", $"{cand.MediaCount} items • {pct}%"),
                FontSize = 11,
                Opacity = 0.68
            });
            row.Children.Add(info);

            var btnAccept = new Wpf.Ui.Controls.Button
            {
                Content = Strings.T("Đúng", "Yes"),
                Icon = new SymbolIcon(SymbolRegular.Checkmark16),
                Appearance = ControlAppearance.Primary,
                Padding = new Thickness(8, 4, 8, 4),
                CornerRadius = new CornerRadius(7),
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 4, 0),
                ToolTip = Strings.T($"Gộp \"{cand.DisplayName}\" vào \"{currentPerson.DisplayName}\" để AI học thêm kiểu mặt này",
                    $"Merge \"{cand.DisplayName}\" into \"{currentPerson.DisplayName}\" so AI learns this appearance")
            };

            var btnReject = new Wpf.Ui.Controls.Button
            {
                Icon = new SymbolIcon(SymbolRegular.Dismiss16),
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(6, 4, 6, 4),
                CornerRadius = new CornerRadius(7),
                ToolTip = Strings.T("Không phải người này (AI sẽ ghi nhớ để không gợi ý/gộp nhầm nữa)",
                    "Not this person (AI will remember and avoid false matches)")
            };

            btnAccept.Click += async (_, _) =>
            {
                btnAccept.IsEnabled = false;
                btnReject.IsEnabled = false;
                await Task.Run(() => _session.Repository.MergePeople(cand.Id, currentPerson.Id));
                if (_isWindowClosing) return;

                PersonSuggestionsWrap.Children.Remove(pill);
                if (PersonSuggestionsWrap.Children.Count == 0)
                    PersonSuggestionsBanner.Visibility = Visibility.Collapsed;

                StatusText.Text = Strings.T(
                    $"Đã gộp \"{cand.DisplayName}\" vào \"{currentPerson.DisplayName}\" — AI đã ghi nhận dữ liệu học mới.",
                    $"Merged \"{cand.DisplayName}\" into \"{currentPerson.DisplayName}\" — AI updated.");
                LoadMediaGrid(forceReload: true);
            };

            btnReject.Click += async (_, _) =>
            {
                btnAccept.IsEnabled = false;
                btnReject.IsEnabled = false;
                await Task.Run(() => _session.Repository.RecordPersonRejectedGroup(currentPerson.Id, cand.Id));
                if (_isWindowClosing) return;

                PersonSuggestionsWrap.Children.Remove(pill);
                if (PersonSuggestionsWrap.Children.Count == 0)
                    PersonSuggestionsBanner.Visibility = Visibility.Collapsed;

                StatusText.Text = Strings.T(
                    $"AI đã ghi nhớ \"{cand.DisplayName}\" không phải \"{currentPerson.DisplayName}\".",
                    $"AI learned \"{cand.DisplayName}\" is not \"{currentPerson.DisplayName}\".");
            };

            row.Children.Add(btnAccept);
            row.Children.Add(btnReject);
            pill.Child = row;
            PersonSuggestionsWrap.Children.Add(pill);
        }

        PersonSuggestionsBanner.Visibility = Visibility.Visible;
    }

    private void OnCurrentPersonRenameClick(object sender, RoutedEventArgs e)
    {
        if (!_selectedPersonId.HasValue) return;
        var person = _session.Repository.GetPeopleGroups(includeHidden: true).FirstOrDefault(p => p.Id == _selectedPersonId.Value);
        if (person is not null)
            OnPersonRenameClick(person);
    }

    private void OnCurrentPersonChangeCoverClick(object sender, RoutedEventArgs e)
    {
        if (!_selectedPersonId.HasValue) return;
        var person = _session.Repository.GetPeopleGroups(includeHidden: true).FirstOrDefault(p => p.Id == _selectedPersonId.Value);
        if (person is not null)
            OnPersonChangeCoverClick(person);
    }

    private async void OnPersonChangeCoverClick(PersonGroup person)
    {
        var faces = await Task.Run(() => _session.Repository.GetFaceAvatarsForPerson(person.Id));
        if (_isWindowClosing || !IsLoaded)
            return;

        if (faces.Count == 0)
        {
            ModernMessageDialog.ShowInfo(
                owner: this,
                title: "LocalVault",
                headline: Strings.T("Chưa có ảnh khuôn mặt nào trong nhóm này.", "No face photos available in this person's group."),
                kind: ModernDialogKind.Info);
            return;
        }

        var dlg = new PickPersonCoverDialog(
            person,
            faces,
            LoadCachedThumbnailBitmap,
            TryGetCachedThumbnailOnly,
            owner: this);

        if (dlg.ShowDialog() == true && dlg.SelectedFace is { } chosen)
        {
            await Task.Run(() => _session.Repository.SetPersonCoverFace(person.Id, chosen.FaceId));
            if (_isWindowClosing || !IsLoaded)
                return;

            person.CoverFaceId = chosen.FaceId;
            person.CoverAvatarRelativePath = chosen.AvatarRelativePath;

            var inList = _peopleGroups.FirstOrDefault(p => p.Id == person.Id);
            if (inList is not null)
            {
                inList.CoverFaceId = chosen.FaceId;
                inList.CoverAvatarRelativePath = chosen.AvatarRelativePath;
            }

            if (_personCardRefs.TryGetValue(person.Id, out var cardVis))
            {
                var bmp = TryGetCachedThumbnailOnly(chosen.AvatarRelativePath)
                    ?? LoadCachedThumbnailBitmap(chosen.AvatarRelativePath);
                cardVis.SetCoverAvatar(chosen.AvatarRelativePath, bmp);
                if (bmp is null && _currentSection == "people" && !_selectedPersonId.HasValue)
                    EnsurePersonCardAvatarLoaded(cardVis, _navVersion, _peopleGridGeneration);
            }

            if (_currentSection == "people" && !_selectedPersonId.HasValue && _peopleCardsBuildComplete)
                _peopleCacheWriteVersion = _session.ConnectionFactory.WriteVersion;

            StatusText.Text = Strings.T(
                $"Đã đổi ảnh bìa cho \"{person.DisplayName}\".",
                $"Updated cover photo for \"{person.DisplayName}\".");
        }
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

    private void OnCurrentPersonMoveBottomClick(object sender, RoutedEventArgs e)
    {
        if (!_selectedPersonId.HasValue) return;
        var person = _session.Repository.GetPeopleGroups(includeHidden: true).FirstOrDefault(p => p.Id == _selectedPersonId.Value);
        if (person is not null)
            _ = OnPersonMoveBottomClickAsync(person);
    }

    private void OnCurrentPersonDismissClick(object sender, RoutedEventArgs e)
    {
        if (!_selectedPersonId.HasValue) return;
        var person = _session.Repository.GetPeopleGroups(includeHidden: true).FirstOrDefault(p => p.Id == _selectedPersonId.Value);
        if (person is not null)
            _ = OnPersonDismissClickAsync(person);
    }

    private async Task OnPersonMoveBottomClickAsync(PersonGroup person)
    {
        if (person.IsDemoted)
        {
            await Task.Run(() => _session.Repository.RestorePersonSortOrder(person.Id));
            if (_isWindowClosing) return;
            person.DemotedOrder = 0;
            StatusText.Text = Strings.T(
                $"Đã đưa \"{person.DisplayName}\" trở lại vị trí sắp xếp bình thường.",
                $"Restored \"{person.DisplayName}\" to normal order.");
            RefreshCurrentView(forceReload: true);
            return;
        }

        bool isPeopleOverview = _currentSection == "people" && !_selectedPersonId.HasValue;
        Border? card = null;
        if (isPeopleOverview && _personCardRefs.TryGetValue(person.Id, out var vis) && PeopleCardsWrap.Children.Contains(vis.Card))
            card = vis.Card;

        var dbTask = Task.Run(() => _session.Repository.MovePersonToBottom(person.Id));

        if (card is not null)
        {
            var fadeDur = TimeSpan.FromMilliseconds(150);
            var fadeEase = new CubicEase { EasingMode = EasingMode.EaseInOut };
            card.BeginAnimation(OpacityProperty, new DoubleAnimation(card.Opacity, 0.0, fadeDur) { EasingFunction = fadeEase });
            await Task.WhenAll(dbTask, Task.Delay(fadeDur));
        }
        else
        {
            await dbTask;
        }

        if (_isWindowClosing) return;

        int newOrder = dbTask.Result;
        person.DemotedOrder = newOrder;
        StatusText.Text = Strings.T(
            $"Đã đưa \"{person.DisplayName}\" xuống cuối danh sách.",
            $"Moved \"{person.DisplayName}\" to the bottom.");

        if (!isPeopleOverview || _currentSection != "people" || _selectedPersonId.HasValue)
        {
            if (_selectedPersonId == person.Id)
            {
                BtnPersonMoveBottom.Content = Strings.T("Đưa lại vị trí cũ", "Restore order");
                BtnPersonMoveBottom.Icon = new SymbolIcon(SymbolRegular.ArrowUp20);
            }
            return;
        }

        if (card is not null)
        {
            double vpTop = PeopleOverviewPanel.VerticalOffset - 220;
            double vpBottom = PeopleOverviewPanel.VerticalOffset + PeopleOverviewPanel.ViewportHeight + 220;
            var beforePositions = new Dictionary<Border, Point>();
            foreach (UIElement child in PeopleCardsWrap.Children)
            {
                if (child is Border b && !ReferenceEquals(b, card))
                {
                    var pt = b.TranslatePoint(new Point(0, 0), PeopleCardsWrap);
                    if (pt.Y >= vpTop && pt.Y <= vpBottom)
                        beforePositions[b] = pt;
                }
            }

            PeopleCardsWrap.Children.Remove(card);
            card.BeginAnimation(OpacityProperty, null);
            card.Opacity = person.IsHidden ? 0.52 : 1.0;
            PeopleCardsWrap.Children.Add(card);

            var inList = _peopleGroups.FirstOrDefault(p => p.Id == person.Id);
            if (inList is not null)
            {
                inList.DemotedOrder = newOrder;
                _peopleGroups.Remove(inList);
                _peopleGroups.Add(inList);
            }

            _peopleCacheWriteVersion = _session.ConnectionFactory.WriteVersion;
            PeopleCardsWrap.UpdateLayout();
            LoadVisiblePeopleAvatars(_navVersion);

            var shiftEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            var shiftDur = TimeSpan.FromMilliseconds(220);
            foreach (var (otherCard, oldPt) in beforePositions)
            {
                var newPt = otherCard.TranslatePoint(new Point(0, 0), PeopleCardsWrap);
                double dx = oldPt.X - newPt.X;
                double dy = oldPt.Y - newPt.Y;
                if (Math.Abs(dx) > 0.5 || Math.Abs(dy) > 0.5)
                {
                    var (_, tr) = EnsureTileTransforms(otherCard);
                    tr.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(dx, 0.0, shiftDur) { EasingFunction = shiftEase });
                    tr.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(dy, 0.0, shiftDur) { EasingFunction = shiftEase });
                }
            }
        }
    }

    private async Task OnPersonDismissClickAsync(PersonGroup person)
    {
        bool confirmed = ModernMessageDialog.ShowConfirm(
            owner: this,
            title: Strings.T("Loại bỏ người này — LocalVault", "Remove person — LocalVault"),
            headline: Strings.T($"Loại bỏ \"{person.DisplayName}\" khỏi mục Người?", $"Remove \"{person.DisplayName}\" from People?"),
            subtitle: Strings.T(
                "Ảnh và video gốc trong Thư viện vẫn được giữ nguyên 100%. Nhóm khuôn mặt này sẽ bị gỡ khỏi danh sách Người và AI sẽ không tự gom lại.",
                "Original photos and videos in your Library are 100% preserved. This face group will be removed from People and won't be auto-clustered again."),
            kind: ModernDialogKind.Danger,
            confirmText: Strings.T("Loại bỏ", "Remove"),
            cancelText: Strings.T("Hủy", "Cancel"));

        if (!confirmed || _isWindowClosing)
            return;

        bool isPeopleOverview = _currentSection == "people" && !_selectedPersonId.HasValue;
        Border? card = null;
        if (isPeopleOverview && _personCardRefs.TryGetValue(person.Id, out var vis) && PeopleCardsWrap.Children.Contains(vis.Card))
            card = vis.Card;

        var dbTask = Task.Run(() => _session.Repository.DismissPersonGroup(person.Id));

        if (card is not null)
        {
            var fadeEase = new CubicEase { EasingMode = EasingMode.EaseInOut };
            var fadeDur = TimeSpan.FromMilliseconds(170);
            card.IsHitTestVisible = false;
            var (scale, translate) = EnsureTileTransforms(card);
            card.BeginAnimation(OpacityProperty, new DoubleAnimation(card.Opacity, 0.0, fadeDur) { EasingFunction = fadeEase });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.90, fadeDur) { EasingFunction = fadeEase });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.90, fadeDur) { EasingFunction = fadeEase });
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0.0, 8.0, fadeDur) { EasingFunction = fadeEase });
            await Task.WhenAll(dbTask, Task.Delay(fadeDur));
        }
        else
        {
            await dbTask;
        }

        if (_isWindowClosing) return;

        StatusText.Text = Strings.T(
            $"Đã loại bỏ \"{person.DisplayName}\" khỏi mục Người (ảnh gốc vẫn được giữ nguyên).",
            $"Removed \"{person.DisplayName}\" from People (originals preserved).");

        if (_selectedPersonId == person.Id)
        {
            _selectedPersonId = null;
            RefreshCurrentView(forceReload: true);
            return;
        }

        if (!isPeopleOverview || _currentSection != "people" || _selectedPersonId.HasValue)
            return;

        double vpTop = PeopleOverviewPanel.VerticalOffset - 220;
        double vpBottom = PeopleOverviewPanel.VerticalOffset + PeopleOverviewPanel.ViewportHeight + 220;
        var beforePositions = new Dictionary<Border, Point>();
        foreach (UIElement child in PeopleCardsWrap.Children)
        {
            if (child is Border b && !ReferenceEquals(b, card))
            {
                var pt = b.TranslatePoint(new Point(0, 0), PeopleCardsWrap);
                if (pt.Y >= vpTop && pt.Y <= vpBottom)
                    beforePositions[b] = pt;
            }
        }

        if (card is not null)
            PeopleCardsWrap.Children.Remove(card);
        _personCardRefs.Remove(person.Id);
        _peopleGroups.RemoveAll(p => p.Id == person.Id);

        SectionCountLabel.Text = Strings.T($"{_peopleGroups.Count:N0} người", $"{_peopleGroups.Count:N0} people");
        _peopleCacheWriteVersion = _session.ConnectionFactory.WriteVersion;

        PeopleCardsWrap.UpdateLayout();
        LoadVisiblePeopleAvatars(_navVersion);

        var shiftEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var shiftDur = TimeSpan.FromMilliseconds(220);
        foreach (var (otherCard, oldPt) in beforePositions)
        {
            var newPt = otherCard.TranslatePoint(new Point(0, 0), PeopleCardsWrap);
            double dx = oldPt.X - newPt.X;
            double dy = oldPt.Y - newPt.Y;
            if (Math.Abs(dx) > 0.5 || Math.Abs(dy) > 0.5)
            {
                var (_, tr) = EnsureTileTransforms(otherCard);
                tr.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(dx, 0.0, shiftDur) { EasingFunction = shiftEase });
                tr.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(dy, 0.0, shiftDur) { EasingFunction = shiftEase });
            }
        }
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

    private async void OnPersonMergeClick(PersonGroup sourcePerson)
    {
        bool includeSingletons = _showSingleFacePeople;
        var others = await Task.Run(() =>
            _session.Repository.GetPeopleGroups(includeHidden: true, includeSingletons: includeSingletons)
                .Where(p => p.Id != sourcePerson.Id)
                .ToList());

        if (_isWindowClosing || !IsLoaded)
            return;

        if (others.Count == 0)
        {
            ModernMessageDialog.ShowInfo(
                owner: this,
                title: "LocalVault",
                headline: Strings.T("Chưa có nhóm người nào khác để gộp.", "No other people groups available to merge."),
                kind: ModernDialogKind.Info);
            return;
        }

        // Hộp thoại Gộp Người dạng lưới thẻ lớn ảo hóa (mở tức thì, nạp avatar bất đồng bộ)
        var dlg = new MergePersonDialog(
            sourcePerson,
            others,
            LoadCachedThumbnailBitmap,
            TryGetCachedThumbnailOnly,
            owner: this);

        if (dlg.ShowDialog() == true && dlg.SelectedTarget is { } chosenTarget)
        {
            await MergePersonInPlaceAsync(sourcePerson, chosenTarget);
        }
    }

    private async Task MergePersonInPlaceAsync(PersonGroup sourcePerson, PersonGroup targetPerson)
    {
        if (sourcePerson.Id == targetPerson.Id)
            return;

        bool isPeopleOverview = _currentSection == "people" && !_selectedPersonId.HasValue;
        Border? sourceCard = null;
        if (isPeopleOverview && _personCardRefs.TryGetValue(sourcePerson.Id, out var srcRef) && PeopleCardsWrap.Children.Contains(srcRef.Card))
        {
            sourceCard = srcRef.Card;
        }

        // Chạy ghi SQLite gộp người ở nền song song với hiệu ứng xóa thẻ mượt mà (giống hiệu ứng xóa ảnh ở Thư viện!)
        var dbTask = Task.Run(() =>
        {
            _session.Repository.MergePeople(sourcePerson.Id, targetPerson.Id);
            return _session.Repository
                .GetPeopleGroups(includeHidden: true, includeSingletons: true)
                .FirstOrDefault(p => p.Id == targetPerson.Id);
        });

        if (sourceCard is not null)
        {
            var fadeEase = new CubicEase { EasingMode = EasingMode.EaseInOut };
            var fadeDur = TimeSpan.FromMilliseconds(170);
            sourceCard.IsHitTestVisible = false;
            var (scale, translate) = EnsureTileTransforms(sourceCard);
            sourceCard.BeginAnimation(OpacityProperty, new DoubleAnimation(sourceCard.Opacity, 0.0, fadeDur) { EasingFunction = fadeEase });
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1.0, 0.90, fadeDur) { EasingFunction = fadeEase });
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1.0, 0.90, fadeDur) { EasingFunction = fadeEase });
            translate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0.0, 8.0, fadeDur) { EasingFunction = fadeEase });

            await Task.WhenAll(dbTask, Task.Delay(fadeDur));
        }
        else
        {
            await dbTask;
        }

        var updatedTarget = dbTask.Result;
        int newTargetCount = updatedTarget?.MediaCount ?? (targetPerson.MediaCount + sourcePerson.MediaCount);
        StatusText.Text = Strings.T(
            $"Đã gộp \"{sourcePerson.DisplayName}\" vào \"{updatedTarget?.DisplayName ?? targetPerson.DisplayName}\".",
            $"Merged \"{sourcePerson.DisplayName}\" into \"{updatedTarget?.DisplayName ?? targetPerson.DisplayName}\".");

        if (_selectedPersonId == sourcePerson.Id)
        {
            _selectedPersonId = targetPerson.Id;
            RefreshCurrentView(forceReload: true);
            return;
        }

        if (!isPeopleOverview || _currentSection != "people" || _selectedPersonId.HasValue)
            return;

        // Cập nhật trực tiếp tại chỗ (KHÔNG load lại trang, KHÔNG hiện loading spinner!) + hiệu ứng FLIP trượt thẻ kế cận mượt mà
        double vpTop = PeopleOverviewPanel.VerticalOffset - 220;
        double vpBottom = PeopleOverviewPanel.VerticalOffset + PeopleOverviewPanel.ViewportHeight + 220;
        var beforePositions = new Dictionary<Border, Point>();
        foreach (UIElement child in PeopleCardsWrap.Children)
        {
            if (child is Border b && !ReferenceEquals(b, sourceCard))
            {
                var pt = b.TranslatePoint(new Point(0, 0), PeopleCardsWrap);
                if (pt.Y >= vpTop && pt.Y <= vpBottom)
                    beforePositions[b] = pt;
            }
        }

        if (sourceCard is not null)
            PeopleCardsWrap.Children.Remove(sourceCard);
        _personCardRefs.Remove(sourcePerson.Id);
        _peopleGroups.RemoveAll(p => p.Id == sourcePerson.Id);

        var targetInList = _peopleGroups.FirstOrDefault(p => p.Id == targetPerson.Id);
        if (targetInList is not null)
        {
            targetInList.MediaCount = newTargetCount;
            if (updatedTarget is not null)
            {
                targetInList.CoverFaceId = updatedTarget.CoverFaceId;
                targetInList.CoverAvatarRelativePath = updatedTarget.CoverAvatarRelativePath;
                targetInList.Name = updatedTarget.Name;
            }
        }

        if (_personCardRefs.TryGetValue(targetPerson.Id, out var tgtRef))
        {
            tgtRef.CountText.Text = Strings.T($"{newTargetCount} mục", $"{newTargetCount} items");
            if (updatedTarget is not null
                && !string.Equals(tgtRef.CoverAvatarRelativePath, updatedTarget.CoverAvatarRelativePath, StringComparison.OrdinalIgnoreCase))
            {
                var coverBmp = !string.IsNullOrWhiteSpace(updatedTarget.CoverAvatarRelativePath)
                    ? (TryGetCachedThumbnailOnly(updatedTarget.CoverAvatarRelativePath)
                       ?? LoadCachedThumbnailBitmap(updatedTarget.CoverAvatarRelativePath))
                    : null;
                tgtRef.SetCoverAvatar(updatedTarget.CoverAvatarRelativePath, coverBmp);
            }
        }

        SectionCountLabel.Text = Strings.T($"{_peopleGroups.Count} người", $"{_peopleGroups.Count} people");
        _peopleCacheWriteVersion = _session.ConnectionFactory.WriteVersion;

        PeopleCardsWrap.UpdateLayout();
        LoadVisiblePeopleAvatars(_navVersion);

        // Hiệu ứng FLIP trượt mượt các thẻ xung quanh lấp vào chỗ trống
        var shiftEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var shiftDur = TimeSpan.FromMilliseconds(220);
        foreach (var (card, oldPt) in beforePositions)
        {
            var newPt = card.TranslatePoint(new Point(0, 0), PeopleCardsWrap);
            double dx = oldPt.X - newPt.X;
            double dy = oldPt.Y - newPt.Y;
            if (Math.Abs(dx) > 0.5 || Math.Abs(dy) > 0.5)
            {
                var (_, tr) = EnsureTileTransforms(card);
                tr.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(dx, 0.0, shiftDur) { EasingFunction = shiftEase });
                tr.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(dy, 0.0, shiftDur) { EasingFunction = shiftEase });
            }
        }

        // Nhấn nhẹ vào thẻ đích + hiện lớp overlay "Đã gộp thành công"
        if (_personCardRefs.TryGetValue(targetPerson.Id, out var pulseRef))
        {
            var (tScale, _) = EnsureTileTransforms(pulseRef.Card);
            var pulseAnim = new DoubleAnimation(1.0, 1.05, TimeSpan.FromMilliseconds(120))
            {
                AutoReverse = true,
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            };
            tScale.BeginAnimation(ScaleTransform.ScaleXProperty, pulseAnim);
            tScale.BeginAnimation(ScaleTransform.ScaleYProperty, pulseAnim);
            _ = ShowPersonMergedSuccessOverlayAsync(pulseRef);
        }
    }

    private void BuildPetFilterChips()
    {
        int expectedNav = _navVersion;
        PetsFilterChipsPanel.Children.Clear();
        PetsFilterChipsPanel.Visibility = Visibility.Collapsed;

        _ = Task.Run(() =>
        {
            var summaries = _session.Repository.GetPetCategorySummaries();
            int totalAll = summaries.Count > 0 ? _session.Repository.GetTotalPetsMediaCount() : 0;
            return (Summaries: summaries, TotalAll: totalAll);
        }).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully || expectedNav != _navVersion)
                return;

            var (summaries, totalAll) = t.Result;
            Dispatcher.BeginInvoke(() =>
            {
                if (expectedNav != _navVersion || _currentSection != "pets")
                    return;

                PetsFilterChipsPanel.Children.Clear();
                if (summaries.Count == 0)
                {
                    PetsFilterChipsPanel.Visibility = Visibility.Collapsed;
                    return;
                }

                PetsFilterChipsPanel.Visibility = Visibility.Visible;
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
            }, DispatcherPriority.Background);
        }, TaskScheduler.Default);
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

    private long? ActiveAlbumId => _currentSection switch
    {
        "albums" => _selectedAlbumId,
        "locked_albums" => _selectedLockedAlbumId,
        _ => null
    };

    private async void OnBulkDismissClick(object sender, RoutedEventArgs e)
    {
        var selected = GetSelectedMediaItems();
        if (selected.Count == 0) return;

        if (ActiveAlbumId is long albumId)
        {
            await AnimateRemoveFromCurrentTimelineAsync(selected, () =>
            {
                _session.Repository.RemoveFromAlbum(albumId, selected.Select(item => item.Id));
                return Task.CompletedTask;
            }, Strings.T($"Đã loại {selected.Count} mục khỏi album và giữ nguyên tệp gốc.",
                $"Removed {selected.Count} item(s) from the album. Originals kept."));
        }
        else if (_currentSection == "screenshots")
        {
            await AnimateRemoveFromCurrentTimelineAsync(selected, () =>
            {
                _session.Repository.DismissScreenshots(selected.Select(item => item.Id));
                return Task.CompletedTask;
            }, Strings.T($"Đã loại {selected.Count} mục khỏi Screenshots và giữ nguyên tệp gốc.",
                $"Removed {selected.Count} item(s) from Screenshots. Originals kept."));
        }
        else if (_currentSection == "people" && _selectedPersonId.HasValue)
        {
            long personId = _selectedPersonId.Value;
            await AnimateRemoveFromCurrentTimelineAsync(
                selected,
                () =>
                {
                    foreach (var item in selected)
                        _session.Repository.RemoveMediaFromPerson(personId, item.Id);
                    return Task.CompletedTask;
                },
                Strings.T(
                    $"Đã gỡ {selected.Count} mục khỏi nhóm người này (ảnh gốc được giữ nguyên).",
                    $"Removed {selected.Count} item(s) from this person."));
        }
        else if (_currentSection == "pets")
        {
            await AnimateRemoveFromCurrentTimelineAsync(
                selected,
                () =>
                {
                    foreach (var item in selected)
                        _session.Repository.DismissPetForMedia(item.Id);
                    return Task.CompletedTask;
                },
                Strings.T(
                    $"Đã đánh dấu {selected.Count} mục không phải thú cưng (ảnh gốc được giữ nguyên).",
                    $"Dismissed {selected.Count} item(s) from Pets."));
            BuildPetFilterChips();
        }
        else if (_currentSection == "documents")
        {
            await AnimateRemoveFromCurrentTimelineAsync(
                selected,
                () =>
                {
                    foreach (var item in selected)
                        _session.Repository.SetMediaDocumentManualOverride(item.Id, isDocument: false);
                    return Task.CompletedTask;
                },
                Strings.T(
                    $"Đã gỡ {selected.Count} mục khỏi Tài liệu (giữ nguyên ảnh gốc & văn bản OCR).",
                    $"Removed {selected.Count} item(s) from Documents."));
            BuildDocumentFilterChips();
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

            if (_currentSection == "documents")
                RefreshCurrentView();

            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                ResetAiCycleCounters();
                SetStatusBarIndicator(isBusy: IsAnyAiPipelineRunning, isError: true);
                StatusText.Text = Strings.T($"Lỗi quét OCR Tài liệu: {result.ErrorMessage}", $"Document OCR error: {result.ErrorMessage}");
                return;
            }

            if (result.StageName == "Cancelled")
            {
                ResetAiCycleCounters();
                SetStatusBarIndicator(isBusy: IsAnyAiPipelineRunning, isWarning: true);
                StatusText.Text = Strings.T("Đã dừng quét OCR Tài liệu (kết quả đã quét vẫn được lưu).", "Document OCR stopped (progress saved).");
                return;
            }

            _aiCycleDocsFound += result.DocumentsFound;

            bool continueAutoChain = result.StageName == "Done"
                && _session.Config.AutoScanAiAfterImport
                && !_session.ImportQueue.GetSnapshot().IsBusy;

            if (continueAutoChain)
            {
                _aiFullCycleActive = true;
                _aiCycleDonePeoplePets = true;
                _aiCycleDoneOcr = true;
                SetStatusBarIndicator(isBusy: true);
                StatusText.Text = Strings.T(
                    "Đang thực thi quét AI: xong bước OCR Tài liệu, đang kiểm tra chu trình Tìm kiếm thông minh...",
                    "AI scan running: Document OCR step done, checking Smart Search cycle...");
                ScheduleProactiveAiAutoScan(delayMs: 600);
            }
            else if (!IsAnyAiPipelineRunning && result.Total > 0)
            {
                SetStatusBarIndicator(isBusy: false);
                StatusText.Text = Strings.T(
                    $"Quét OCR Tài liệu hoàn tất ({result.Total:N0} ảnh): phát hiện {result.DocumentsFound:N0} tài liệu mới.",
                    $"Document OCR complete ({result.Total:N0} images): {result.DocumentsFound:N0} document(s) detected.");
            }
        });
    }

    private void RefreshSemanticSettingsCardAsync()
    {
        if (!_session.SemanticSearch.HasModels)
        {
            SemanticIndexStatusIcon.Symbol = SymbolRegular.Warning20;
            SemanticIndexStatusIcon.Foreground = CreateFrozenBrush(Color.FromRgb(245, 158, 11));
            SemanticIndexStatusText.Text = Strings.T(
                "Chưa có mô hình tìm kiếm ngữ nghĩa. Hãy đặt các tệp mô hình vào thư mục models/semantic/ trong kho để bật tính năng này.",
                "Semantic search models not found. Place the model files into the vault's models/semantic/ folder to enable this feature.");
            BtnSemanticIndexToggle.IsEnabled = false;
            SemanticIndexProgressBar.Visibility = Visibility.Collapsed;
            return;
        }

        BtnSemanticIndexToggle.IsEnabled = true;
        if (_session.SemanticSearch.IsIndexing)
        {
            ApplySemanticProgressToUi(_session.SemanticSearch.LatestProgress);
            return;
        }

        _ = Task.Run(() => _session.SemanticSearch.GetIndexCounts()).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully) return;
            var (idx, total) = t.Result;
            Dispatcher.BeginInvoke(() =>
            {
                double pct = total > 0 ? Math.Min(100.0, idx * 100.0 / total) : 0;
                SemanticIndexProgressBar.Visibility = Visibility.Visible;
                SemanticIndexProgressBar.Value = pct;
                BtnSemanticIndexToggle.Content = Strings.T("Phân tích ảnh", "Analyze photos");
                BtnSemanticIndexToggle.Appearance = ControlAppearance.Primary;
                SemanticIndexStatusIcon.Symbol = idx >= total && total > 0 ? SymbolRegular.CheckmarkCircle20 : SymbolRegular.Info20;
                SemanticIndexStatusIcon.Foreground = CreateFrozenBrush(idx >= total && total > 0 ? Color.FromRgb(22, 163, 74) : Color.FromRgb(2, 132, 199));
                SemanticIndexStatusText.Text = idx >= total && total > 0
                    ? Strings.T($"Đã sẵn sàng: {idx:N0} / {total:N0} ảnh & video (100%)", $"Ready: {idx:N0} / {total:N0} photos & videos (100%)")
                    : Strings.T($"Đã lập chỉ mục: {idx:N0} / {total:N0} ảnh & video ({pct:F0}%)", $"Indexed: {idx:N0} / {total:N0} photos & videos ({pct:F0}%)");
            }, DispatcherPriority.Background);
        }, TaskScheduler.Default);
    }

    private void OnSemanticIndexToggleClick(object sender, RoutedEventArgs e)
    {
        if (_session.SemanticSearch.IsIndexing)
        {
            _session.SemanticSearch.CancelIndex();
            return;
        }

        if (!_session.SemanticSearch.HasModels)
            return;

        _session.SemanticSearch.TryStartIndex(reindexAll: false);
        BtnSemanticIndexToggle.Content = Strings.T("Dừng lập chỉ mục", "Stop indexing");
        BtnSemanticIndexToggle.Appearance = ControlAppearance.Danger;
    }

    private void OnSemanticIndexProgressChanged(LocalVault.Core.AI.SemanticIndexProgress p)
    {
        Dispatcher.BeginInvoke(() => ApplySemanticProgressToUi(p), DispatcherPriority.Background);
    }

    private void OnSemanticIndexCompleted(LocalVault.Core.AI.SemanticIndexProgress p)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ApplySemanticProgressToUi(p);
            if (!string.IsNullOrWhiteSpace(p.ErrorMessage))
            {
                ResetAiCycleCounters();
                SetStatusBarIndicator(isBusy: IsAnyAiPipelineRunning, isError: true);
                StatusText.Text = Strings.T($"Lỗi lập chỉ mục Tìm kiếm thông minh: {p.ErrorMessage}", $"Smart Search index error: {p.ErrorMessage}");
            }
            else if (p.StageName == "Cancelled")
            {
                ResetAiCycleCounters();
                SetStatusBarIndicator(isBusy: IsAnyAiPipelineRunning, isWarning: true);
                StatusText.Text = Strings.T("Đã dừng lập chỉ mục Tìm kiếm thông minh.", "Smart Search indexing stopped.");
            }
            else if (p.StageName == "Done")
            {
                _aiCycleSemanticIndexed += p.IndexedCount;
                if (!IsAnyAiPipelineRunning)
                {
                    if (_aiFullCycleActive)
                    {
                        string summary = BuildAiCycleCompletionSummary();
                        ResetAiCycleCounters();
                        SetStatusBarIndicator(isBusy: false);
                        StatusText.Text = summary;
                    }
                    else if (p.IndexedCount > 0)
                    {
                        SetStatusBarIndicator(isBusy: false);
                        StatusText.Text = Strings.T(
                            $"Lập chỉ mục Tìm kiếm thông minh hoàn tất ({p.IndexedCount:N0} mục mới).",
                            $"Smart Search indexing complete ({p.IndexedCount:N0} new items).");
                    }
                    else
                    {
                        SetStatusBarIndicator(isBusy: false);
                    }
                }
            }

            if (_currentSection == "settings")
                RefreshSemanticSettingsCardAsync();
        }, DispatcherPriority.Background);
    }

    private void ApplySemanticProgressToUi(LocalVault.Core.AI.SemanticIndexProgress p)
    {
        if (p.IsRunning)
        {
            SemanticIndexProgressBar.Visibility = Visibility.Visible;
            SemanticIndexProgressBar.Value = p.ProgressPercent;
            SemanticIndexStatusText.Text = Strings.T(
                $"Đang lập chỉ mục tìm kiếm AI ({p.Processed:N0}/{p.Total:N0}): {p.CurrentItemName}",
                $"Indexing smart search ({p.Processed:N0}/{p.Total:N0}): {p.CurrentItemName}");
            BtnSemanticIndexToggle.Content = Strings.T("Dừng lập chỉ mục", "Stop indexing");
            BtnSemanticIndexToggle.Appearance = ControlAppearance.Danger;

            if (!_session.ImportQueue.GetSnapshot().IsBusy && !_session.AiScanner.IsRunning && !_session.DocumentScanner.IsRunning && !_isTrashPurging)
            {
                SetStatusBarIndicator(isBusy: true);
                StatusText.Text = Strings.T(
                    $"Đang thực thi quét AI [Tìm kiếm thông minh]: {p.Processed:N0}/{Math.Max(1, p.Total):N0} — {p.CurrentItemName}",
                    $"Running AI scan [Smart Search]: {p.Processed:N0}/{Math.Max(1, p.Total):N0} — {p.CurrentItemName}");
            }
        }
        else
        {
            BtnSemanticIndexToggle.Content = Strings.T("Phân tích ảnh", "Analyze photos");
            BtnSemanticIndexToggle.Appearance = ControlAppearance.Primary;
        }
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
            BtnPeopleRecluster.Visibility = (_currentSection == "people" && !_selectedPersonId.HasValue && !isRunning)
                ? Visibility.Visible
                : Visibility.Collapsed;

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
            else if (!hasModels && EmptyStatePanel.Visibility != Visibility.Visible)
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
            SetStatusBarIndicator(isBusy: true);
            StatusText.Text = Strings.T(
                $"Đang thực thi quét AI [OCR Tài liệu]: {p.Processed:N0}/{Math.Max(1, p.Total):N0} — {p.CurrentItemName}",
                $"Running AI scan [Document OCR]: {p.Processed:N0}/{Math.Max(1, p.Total):N0} — {p.CurrentItemName}");
        }
    }

    private void BuildDocumentFilterChips()
    {
        int expectedNav = _navVersion;
        PetsFilterChipsPanel.Children.Clear();
        PetsFilterChipsPanel.Visibility = Visibility.Collapsed;

        _ = Task.Run(() =>
        {
            var (docCount, hasTextCount) = _session.Repository.GetDocumentFilterCounts();
            return (DocCount: docCount, HasTextCount: hasTextCount);
        }).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully || expectedNav != _navVersion)
                return;

            var (docCount, hasTextCount) = t.Result;
            Dispatcher.BeginInvoke(() =>
            {
                if (expectedNav != _navVersion || _currentSection != "documents")
                    return;

                PetsFilterChipsPanel.Children.Clear();
                if (docCount == 0 && hasTextCount == 0)
                {
                    PetsFilterChipsPanel.Visibility = Visibility.Collapsed;
                    return;
                }

                PetsFilterChipsPanel.Visibility = Visibility.Visible;
                AddDocFilterChip("docs", Strings.T($"Tài liệu & Giấy tờ ({docCount})", $"Documents ({docCount})"));
                AddDocFilterChip("has_text", Strings.T($"Mọi ảnh có chữ OCR ({hasTextCount})", $"All OCR text ({hasTextCount})"));
            }, DispatcherPriority.Background);
        }, TaskScheduler.Default);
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
        if (_currentSection == "documents" && !nextIsDoc)
        {
            RemoveCurrentViewerItemAndAdvance(Strings.T("Đã bỏ đánh dấu Tài liệu", "Removed document mark"));
            return;
        }
        UpdateViewerTopBarStates(_viewingMedia);
        if (_currentSection == "favorites" && !_viewingMedia.IsFavorite)
        {
            RemoveCurrentViewerItemAndAdvance(Strings.T("Đã bỏ yêu thích", "Removed from favorites"));
            return;
        }
        foreach (var tile in _currentTimeline.AllTilesInOrder)
            if (tile.Item.Id == _viewingMedia.Id) tile.NotifyFavoriteChanged();
        _timelineViewCache.Clear();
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

    private sealed class PlaceCardVisual
    {
        private int _coverState; // 0 = NotLoaded, >0 = Loading for navVer, -1 = Loaded, -2 = Failed

        public Border Card { get; }
        public System.Windows.Controls.Image? CoverImage { get; }
        public string? CoverRelativePath { get; }

        public PlaceCardVisual(Border card, System.Windows.Controls.Image? coverImage, string? coverRelativePath, bool alreadyLoaded)
        {
            Card = card;
            CoverImage = coverImage;
            CoverRelativePath = coverRelativePath;
            _coverState = alreadyLoaded ? -1 : 0;
        }

        public bool NeedsCoverLoadFor(int navVer)
        {
            if (CoverImage is null || string.IsNullOrWhiteSpace(CoverRelativePath))
                return false;
            int s = Volatile.Read(ref _coverState);
            return s >= 0 && s != navVer;
        }

        public bool TryBeginCoverLoad(int navVer)
        {
            while (true)
            {
                int cur = Volatile.Read(ref _coverState);
                if (cur < 0 || cur == navVer)
                    return false;
                if (Interlocked.CompareExchange(ref _coverState, navVer, cur) == cur)
                    return true;
            }
        }

        public void MarkCoverLoaded() => Volatile.Write(ref _coverState, -1);
        public void MarkCoverFailed(int navVer) => Interlocked.CompareExchange(ref _coverState, -2, navVer);
        public void ResetCoverLoading(int navVer) => Interlocked.CompareExchange(ref _coverState, 0, navVer);
    }

    private string? _selectedPlaceKey;
    private List<PlaceGroup> _placeGroups = new();
    private readonly List<PlaceCardVisual> _placeCardVisuals = new();

    private void EnsurePlaceCardCoverLoaded(PlaceCardVisual vis, int expectedNav, int expectedGen)
    {
        if (!vis.NeedsCoverLoadFor(expectedNav) || vis.CoverImage is null || string.IsNullOrWhiteSpace(vis.CoverRelativePath))
            return;

        string relCover = vis.CoverRelativePath;
        var cached = TryGetCachedThumbnailOnly(relCover);
        if (cached is not null)
        {
            vis.CoverImage.Source = cached;
            vis.MarkCoverLoaded();
            return;
        }

        if (!vis.TryBeginCoverLoad(expectedNav))
            return;

        _ = Task.Run(async () =>
        {
            if (expectedNav != _navVersion || expectedGen != _placesGridGeneration)
            {
                vis.ResetCoverLoading(expectedNav);
                return;
            }

            await _thumbLoadConcurrency.WaitAsync();
            _session.BeginUiThumbnailLoad();
            try
            {
                if (expectedNav != _navVersion || expectedGen != _placesGridGeneration)
                {
                    vis.ResetCoverLoading(expectedNav);
                    return;
                }

                var bmp = LoadThumbnailFromDiskFast(_session.Paths.ToFullPath(relCover), decodePixelHeight: 220);
                if (bmp is null)
                {
                    vis.MarkCoverFailed(expectedNav);
                    return;
                }

                _thumbCache.Set(relCover, bmp);
                if (expectedNav != _navVersion || expectedGen != _placesGridGeneration)
                {
                    vis.ResetCoverLoading(expectedNav);
                    return;
                }

                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (!_isWindowClosing && expectedNav == _navVersion && expectedGen == _placesGridGeneration)
                    {
                        vis.CoverImage.Source = bmp;
                        vis.MarkCoverLoaded();
                    }
                    else
                    {
                        vis.ResetCoverLoading(expectedNav);
                    }
                }, DispatcherPriority.Loaded);
            }
            catch
            {
                vis.ResetCoverLoading(expectedNav);
            }
            finally
            {
                _session.EndUiThumbnailLoad();
                _thumbLoadConcurrency.Release();
            }
        });
    }

    private void LoadVisiblePlaceCovers(int expectedNav)
    {
        if (expectedNav != _navVersion
            || _currentSection != "places"
            || !string.IsNullOrEmpty(_selectedPlaceKey)
            || PlacesOverviewPanel.Visibility != Visibility.Visible)
            return;

        int gen = _placesGridGeneration;
        double vpHeight = PlacesOverviewPanel.ViewportHeight;
        bool hasViewport = vpHeight > 1.0 && PlacesCardsWrap.ActualWidth > 1.0;
        double vpTop = PlacesOverviewPanel.VerticalOffset - 520;
        double vpBottom = PlacesOverviewPanel.VerticalOffset + vpHeight + 520;

        int fallbackCount = 0;
        foreach (var vis in _placeCardVisuals)
        {
            if (!vis.NeedsCoverLoadFor(expectedNav))
                continue;

            if (!hasViewport || vis.Card.ActualHeight <= 0)
            {
                if (fallbackCount < 42)
                {
                    EnsurePlaceCardCoverLoaded(vis, expectedNav, gen);
                    fallbackCount++;
                }
                continue;
            }

            double cardY = vis.Card.TranslatePoint(new Point(0, 0), PlacesCardsWrap).Y;
            if (cardY + vis.Card.ActualHeight >= vpTop && cardY <= vpBottom)
            {
                EnsurePlaceCardCoverLoaded(vis, expectedNav, gen);
            }
        }
    }

    private void PlacesOverviewPanel_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_currentSection == "places" && string.IsNullOrEmpty(_selectedPlaceKey) && PlacesOverviewPanel.Visibility == Visibility.Visible)
            LoadVisiblePlaceCovers(_navVersion);
    }

    private void PlacesOverviewPanel_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (_currentSection == "places" && string.IsNullOrEmpty(_selectedPlaceKey) && PlacesOverviewPanel.Visibility == Visibility.Visible)
            LoadVisiblePlaceCovers(_navVersion);
    }

    private void BuildPlacesCardsGrid(int navVer = -1)
    {
        PlacesCardsWrap.Children.Clear();
        _placeCardVisuals.Clear();
        _placesCardsBuildComplete = false;
        int gridGen = Interlocked.Increment(ref _placesGridGeneration);
        int expectedNav = navVer >= 0 ? navVer : _navVersion;
        var placesSnapshot = _placeGroups.ToList();

        // v1.0.0: Vẽ ngay 36 địa điểm đầu tiên (Vùng Đỏ), phần còn lại vẽ theo lô ở Background + bỏ DropShadowEffect nặng!
        const int batchSize = 36;
        void AppendBatch(int startIndex)
        {
            if (expectedNav != _navVersion || gridGen != _placesGridGeneration || _currentSection != "places" || !string.IsNullOrEmpty(_selectedPlaceKey))
                return;

            int endIndex = Math.Min(startIndex + batchSize, placesSnapshot.Count);
            for (int idx = startIndex; idx < endIndex; idx++)
            {
                var place = placesSnapshot[idx];
                var captured = place;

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

                var coverBmp = !string.IsNullOrWhiteSpace(place.CoverThumbnailRelativePath)
                    ? TryGetCachedThumbnailOnly(place.CoverThumbnailRelativePath)
                    : null;

                System.Windows.Controls.Image? coverImg = null;
                if (!string.IsNullOrWhiteSpace(place.CoverThumbnailRelativePath))
                {
                    var imgScale = new ScaleTransform(1.0, 1.0);
                    coverImg = new System.Windows.Controls.Image
                    {
                        Source = coverBmp,
                        Stretch = Stretch.UniformToFill,
                        RenderTransformOrigin = new Point(0.5, 0.5),
                        RenderTransform = imgScale
                    };
                    RenderOptions.SetBitmapScalingMode(coverImg, BitmapScalingMode.LowQuality);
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

                var bottomScrim = new Border
                {
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Height = 68,
                    IsHitTestVisible = false,
                    Background = new LinearGradientBrush(
                        Color.FromArgb(0, 0, 0, 0),
                        Color.FromArgb(215, 0, 0, 0),
                        new Point(0, 0),
                        new Point(0, 1))
                };
                tileGrid.Children.Add(bottomScrim);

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
                    IsHitTestVisible = false
                };
                tileGrid.Children.Add(labelText);

                tileBorder.Child = tileGrid;
                tileBorder.MouseLeftButtonUp += (_, _) =>
                {
                    _selectedPlaceKey = captured.PlaceKey;
                    ClearSelection();
                    RefreshCurrentView();
                };

                var placeVis = new PlaceCardVisual(tileBorder, coverImg, place.CoverThumbnailRelativePath, alreadyLoaded: coverBmp is not null);
                _placeCardVisuals.Add(placeVis);
                PlacesCardsWrap.Children.Add(tileBorder);
                if (idx < batchSize && placeVis.NeedsCoverLoadFor(expectedNav))
                    EnsurePlaceCardCoverLoaded(placeVis, expectedNav, gridGen);
            }

            if (endIndex < placesSnapshot.Count)
            {
                Dispatcher.BeginInvoke(() => AppendBatch(endIndex), DispatcherPriority.Background);
            }
            else
            {
                _placesCardsBuildComplete = true;
                Dispatcher.BeginInvoke(() => LoadVisiblePlaceCovers(expectedNav), DispatcherPriority.Loaded);
            }
        }

        AppendBatch(0);
    }
}
