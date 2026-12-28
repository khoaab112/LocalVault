using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalVault.App.Localization;
using LocalVault.Core.Models;

namespace LocalVault.App.Timeline;

public enum TimelineRowKind
{
    YearHeader = 0,
    DateHeader = 1,
    MediaRow = 2
}

public sealed class TimelineTileViewModel : INotifyPropertyChanged
{
    private static readonly Brush SelectedOuterBrush = CreateFrozenBrush(26, 115, 232); // Match the selection checkmark

    private BitmapImage? _thumbnailImage;
    private volatile bool _thumbRequested;
    private volatile bool _isInViewport;
    private bool _isSelected;
    private bool _isSelectionModeActive;
    private bool _isLastViewed;

    public event PropertyChangedEventHandler? PropertyChanged;

    public MediaItem Item { get; }
    public DateOnly DateKey { get; }
    public double TileWidth { get; set; }
    public double TileHeight { get; set; }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged(nameof(IsSelected));
                OnPropertyChanged(nameof(OuterBackground));
                OnPropertyChanged(nameof(InnerPadding));
                OnPropertyChanged(nameof(SelectedCheckVisibility));
                OnPropertyChanged(nameof(UnselectedRingVisibility));
            }
        }
    }

    public bool IsSelectionModeActive
    {
        get => _isSelectionModeActive;
        set
        {
            if (_isSelectionModeActive != value)
            {
                _isSelectionModeActive = value;
                OnPropertyChanged(nameof(IsSelectionModeActive));
                OnPropertyChanged(nameof(UnselectedRingVisibility));
            }
        }
    }

    public bool IsLastViewed
    {
        get => _isLastViewed;
        set
        {
            if (_isLastViewed != value)
            {
                _isLastViewed = value;
                OnPropertyChanged(nameof(IsLastViewed));
                OnPropertyChanged(nameof(LastViewedBorderVisibility));
            }
        }
    }

    public Brush OuterBackground => _isSelected ? SelectedOuterBrush : Brushes.Transparent;
    public Thickness InnerPadding => _isSelected ? new Thickness(2) : new Thickness(0);
    public Visibility SelectedCheckVisibility => _isSelected ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UnselectedRingVisibility => (!_isSelected && _isSelectionModeActive) ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LastViewedBorderVisibility => (_isLastViewed && !_isSelected) ? Visibility.Visible : Visibility.Collapsed;

    public BitmapImage? ThumbnailImage
    {
        get => _thumbnailImage;
        set
        {
            if (!ReferenceEquals(_thumbnailImage, value))
            {
                _thumbnailImage = value;
                OnPropertyChanged(nameof(ThumbnailImage));
            }
        }
    }

    private void OnPropertyChanged(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public bool IsInViewport => _isInViewport;

    public bool TryMarkThumbRequested()
    {
        _isInViewport = true;
        if (_thumbRequested || _thumbnailImage is not null)
            return false;
        _thumbRequested = true;
        return true;
    }

    /// <summary>
    /// Hủy yêu cầu tải & giải phóng tham chiếu thumbnail khi ô ảnh cuộn ra khỏi màn hình (tiết kiệm RAM cho kho 100.000+ ảnh).
    /// </summary>
    public void ReleaseThumbnail()
    {
        _isInViewport = false;
        _thumbRequested = false;
        if (_thumbnailImage is not null)
        {
            ThumbnailImage = null;
        }
    }

    public void ClearPendingRequestFlag()
    {
        _thumbRequested = false;
    }

    public void NotifyFavoriteChanged()
    {
        OnPropertyChanged(nameof(FavoriteBadgeVisibility));
    }

    public Visibility VideoBadgeVisibility => Item.MediaType == MediaKind.Video ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LivePhotoBadgeVisibility => Item.MediaType == MediaKind.LivePhoto ? Visibility.Visible : Visibility.Collapsed;
    public Visibility FavoriteBadgeVisibility => Item.IsFavorite ? Visibility.Visible : Visibility.Collapsed;
    public string DurationText { get; }
    public string ToolTipText { get; }

    public TimelineTileViewModel(MediaItem item, BitmapImage? cachedThumb, DateOnly dateKey)
    {
        Item = item;
        DateKey = dateKey;
        _thumbnailImage = cachedThumb;
        DurationText = FormatGooglePhotosDuration(item.DurationMs);

        DateTime effectiveLocal = (item.DateTakenUtc ?? item.ImportedAtUtc).ToLocalTime();
        string dateText = effectiveLocal.ToString("dd/MM/yyyy HH:mm");
        ToolTipText = $"{item.OriginalFileName} • {item.Width}×{item.Height} • {dateText}";
    }

    public double SafeAspectRatio
    {
        get
        {
            if (Item.Width > 0 && Item.Height > 0)
            {
                double ratio = (double)Item.Width / Item.Height;
                return Math.Clamp(ratio, 0.48, 2.45);
            }
            return 1.0;
        }
    }

    private static string FormatGooglePhotosDuration(long? durationMs)
    {
        if (!durationMs.HasValue || durationMs.Value <= 0)
            return "0:00";

        var ts = TimeSpan.FromMilliseconds(durationMs.Value);
        if (ts.Hours > 0)
            return $"{ts.Hours}:{ts.Minutes:D2}:{ts.Seconds:D2}";
        return $"{ts.Minutes}:{ts.Seconds:D2}";
    }
}

public sealed class TimelineRowViewModel : INotifyPropertyChanged
{
    private static readonly Brush GrayCircleBrush = CreateFrozenRowBrush(95, 99, 104);     // #5F6368
    private static readonly Brush BlueSelectedBrush = CreateFrozenRowBrush(26, 115, 232);  // #1A73E8

    private bool _isAllSelected;
    private bool _isSelectionModeActive;

    public event PropertyChangedEventHandler? PropertyChanged;

    public TimelineRowKind Kind { get; init; }
    public DateOnly? DateKey { get; init; }
    public int Year { get; init; }
    public int Month { get; init; }
    public string HeaderText { get; init; } = string.Empty;
    public string SubHeaderText { get; init; } = string.Empty;
    public string ScrubberLabel { get; init; } = string.Empty;
    public double EstimatedHeight { get; init; }
    public double CumulativeTopOffset { get; set; }
    public List<TimelineTileViewModel> Tiles { get; init; } = new();

    public Brush DayCheckFill => _isAllSelected ? BlueSelectedBrush : GrayCircleBrush;

    public bool IsAllSelected
    {
        get => _isAllSelected;
        set
        {
            if (_isAllSelected != value)
            {
                _isAllSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsAllSelected)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DayCheckFill)));
            }
        }
    }

    public bool IsSelectionModeActive
    {
        get => _isSelectionModeActive;
        set
        {
            if (_isSelectionModeActive != value)
            {
                _isSelectionModeActive = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelectionModeActive)));
            }
        }
    }

    private static SolidColorBrush CreateFrozenRowBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    public Visibility YearHeaderVisibility => Kind == TimelineRowKind.YearHeader ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DateHeaderVisibility => Kind == TimelineRowKind.DateHeader ? Visibility.Visible : Visibility.Collapsed;
    public Visibility MediaRowVisibility => Kind == TimelineRowKind.MediaRow ? Visibility.Visible : Visibility.Collapsed;
}

public sealed class ScrubberYearMarker
{
    public int Year { get; init; }
    public string Label { get; init; } = string.Empty;
    public double NormalizedY { get; init; } // 0.0 -> 1.0
    public double TargetOffsetY { get; init; }
}

public sealed class TimelineBuildResult
{
    public List<TimelineRowViewModel> Rows { get; } = new();
    public List<ScrubberYearMarker> YearMarkers { get; } = new();
    public List<TimelineTileViewModel> AllTilesInOrder { get; } = new();
    public Dictionary<DateOnly, List<TimelineTileViewModel>> TilesByDate { get; } = new();
    public Dictionary<DateOnly, TimelineRowViewModel> DateHeadersByDate { get; } = new();
    public double TotalEstimatedHeight { get; set; }
}

/// <summary>
/// Xây dựng bố cục lưới ảnh kiểu Google Photos (Justified Row Layout):
/// - Nhóm theo Năm và Ngày chụp
/// - Giữ nguyên tỷ lệ tự nhiên của ảnh/video quay ngang & chụp dọc trong hàng cùng chiều cao
/// - Tạo chỉ mục tọa độ dọc cho thanh Timeline Scrubber nhảy nhanh theo Tháng / Năm
/// </summary>
public static class TimelineLayoutEngine
{
    private const double TileGap = 8.0;
    private const double YearHeaderHeight = 46.0;
    private const double DateHeaderHeight = 36.0;

    public static TimelineBuildResult Build(
        IReadOnlyList<MediaItem> items,
        Func<string?, BitmapImage?> thumbLoader,
        double viewportWidth,
        bool isVietnamese,
        double targetRowHeight = 200.0)
    {
        double minJustifiedRowHeight = targetRowHeight * 0.78;
        double maxJustifiedRowHeight = targetRowHeight * 1.22;

        var result = new TimelineBuildResult();
        if (items.Count == 0)
            return result;

        double usableWidth = Math.Max(360.0, viewportWidth - 20.0);
        int currentYear = DateTime.Now.Year;

        // Gom theo Ngày địa phương (nếu không rõ ngày chụp -> dùng ngày thêm vào làm ngày chụp)
        var groups = items
            .GroupBy(item =>
            {
                DateTime localDt = (item.DateTakenUtc ?? item.ImportedAtUtc).ToLocalTime();
                return new DateOnly(localDt.Year, localDt.Month, localDt.Day);
            })
            .OrderByDescending(g => g.Key)
            .ToList();

        int? lastEmittedYear = null;
        double offsetY = 0;

        foreach (var dayGroup in groups)
        {
            DateOnly? date = dayGroup.Key;
            int year = date?.Year ?? 0;
            int month = date?.Month ?? 0;
            string scrubberLabel = FormatScrubberMonthYear(date, isVietnamese);

            // Chèn tiêu đề Năm khi chuyển sang năm mới (hoặc mục Chưa rõ ngày)
            if (lastEmittedYear != year)
            {
                string yearText = year > 0
                    ? year.ToString(CultureInfo.InvariantCulture)
                    : (isVietnamese ? "Chưa rõ ngày" : "Unknown Date");

                var yearRow = new TimelineRowViewModel
                {
                    Kind = TimelineRowKind.YearHeader,
                    Year = year,
                    Month = month,
                    HeaderText = yearText,
                    ScrubberLabel = scrubberLabel,
                    EstimatedHeight = YearHeaderHeight,
                    CumulativeTopOffset = offsetY
                };
                result.Rows.Add(yearRow);

                if (year > 0)
                {
                    result.YearMarkers.Add(new ScrubberYearMarker
                    {
                        Year = year,
                        Label = yearText,
                        TargetOffsetY = offsetY
                    });
                }

                offsetY += YearHeaderHeight;
                lastEmittedYear = year;
            }

            // Tiêu đề Ngày (kèm địa danh nếu các ảnh trong ngày có GPS/địa danh)
            string dayHeader = FormatDayHeader(date, currentYear, isVietnamese);
            string placeSubtitle = dayGroup
                .Select(m => string.IsNullOrWhiteSpace(m.PlaceCity) ? m.PlaceCountry : $"{m.PlaceCity}, {m.PlaceCountry}".Trim(',', ' '))
                .FirstOrDefault(p => !string.IsNullOrWhiteSpace(p)) ?? string.Empty;

            var dateRow = new TimelineRowViewModel
            {
                Kind = TimelineRowKind.DateHeader,
                DateKey = date,
                Year = year,
                Month = month,
                HeaderText = dayHeader,
                SubHeaderText = placeSubtitle,
                ScrubberLabel = scrubberLabel,
                EstimatedHeight = DateHeaderHeight,
                CumulativeTopOffset = offsetY
            };
            result.Rows.Add(dateRow);
            if (date.HasValue)
                result.DateHeadersByDate[date.Value] = dateRow;
            offsetY += DateHeaderHeight;

            // Chia các ảnh trong ngày thành các hàng Justified giữ đúng tỷ lệ ngang/dọc
            DateOnly keyDate = date ?? DateOnly.FromDateTime(DateTime.Now);
            var dayTiles = dayGroup.Select(m => new TimelineTileViewModel(m, thumbLoader(m.ThumbnailRelativePath), keyDate)).ToList();
            result.TilesByDate[keyDate] = dayTiles;
            result.AllTilesInOrder.AddRange(dayTiles);
            var currentRow = new List<TimelineTileViewModel>();
            double currentAspectSum = 0;

            foreach (var tile in dayTiles)
            {
                currentRow.Add(tile);
                currentAspectSum += tile.SafeAspectRatio;

                double naturalRowWidth = currentAspectSum * targetRowHeight + (currentRow.Count - 1) * TileGap;
                if (naturalRowWidth >= usableWidth)
                {
                    double availableForImages = Math.Max(120.0, usableWidth - (currentRow.Count - 1) * TileGap);
                    double rowHeight = Math.Clamp(availableForImages / currentAspectSum, minJustifiedRowHeight, maxJustifiedRowHeight);

                    foreach (var t in currentRow)
                    {
                        t.TileHeight = Math.Floor(rowHeight);
                        t.TileWidth = Math.Floor(rowHeight * t.SafeAspectRatio);
                    }

                    result.Rows.Add(new TimelineRowViewModel
                    {
                        Kind = TimelineRowKind.MediaRow,
                        Year = year,
                        Month = month,
                        ScrubberLabel = scrubberLabel,
                        EstimatedHeight = Math.Floor(rowHeight) + TileGap,
                        CumulativeTopOffset = offsetY,
                        Tiles = currentRow
                    });
                    offsetY += Math.Floor(rowHeight) + TileGap;

                    currentRow = new List<TimelineTileViewModel>();
                    currentAspectSum = 0;
                }
            }

            // Hàng cuối cùng của ngày (không kéo giãn quá mức để giữ đúng tỷ lệ tự nhiên như Google Photos)
            if (currentRow.Count > 0)
            {
                double availableForImages = Math.Max(120.0, usableWidth - (currentRow.Count - 1) * TileGap);
                double naturalWidth = currentAspectSum * targetRowHeight;
                double rowHeight = naturalWidth > availableForImages
                    ? Math.Clamp(availableForImages / currentAspectSum, minJustifiedRowHeight, targetRowHeight)
                    : targetRowHeight;

                foreach (var t in currentRow)
                {
                    t.TileHeight = Math.Floor(rowHeight);
                    t.TileWidth = Math.Floor(rowHeight * t.SafeAspectRatio);
                }

                result.Rows.Add(new TimelineRowViewModel
                {
                    Kind = TimelineRowKind.MediaRow,
                    Year = year,
                    Month = month,
                    ScrubberLabel = scrubberLabel,
                    EstimatedHeight = Math.Floor(rowHeight) + TileGap,
                    CumulativeTopOffset = offsetY,
                    Tiles = currentRow
                });
                offsetY += Math.Floor(rowHeight) + TileGap;
            }
        }

        result.TotalEstimatedHeight = Math.Max(1.0, offsetY);

        // Chuẩn hóa vị trí Y (0..1) cho các mốc Năm trên thanh Scrubber
        for (int i = 0; i < result.YearMarkers.Count; i++)
        {
            var m = result.YearMarkers[i];
            result.YearMarkers[i] = new ScrubberYearMarker
            {
                Year = m.Year,
                Label = m.Label,
                TargetOffsetY = m.TargetOffsetY,
                NormalizedY = Math.Clamp(m.TargetOffsetY / result.TotalEstimatedHeight, 0.0, 0.96)
            };
        }

        return result;
    }

    private static string FormatDayHeader(DateOnly? date, int currentYear, bool isVietnamese)
    {
        if (!date.HasValue)
            return isVietnamese ? "Không rõ ngày chụp" : "Date unknown";

        var dt = date.Value.ToDateTime(TimeOnly.MinValue);
        if (isVietnamese)
        {
            string dow = dt.DayOfWeek switch
            {
                DayOfWeek.Sunday => "CN",
                DayOfWeek.Monday => "Th 2",
                DayOfWeek.Tuesday => "Th 3",
                DayOfWeek.Wednesday => "Th 4",
                DayOfWeek.Thursday => "Th 5",
                DayOfWeek.Friday => "Th 6",
                DayOfWeek.Saturday => "Th 7",
                _ => ""
            };

            return date.Value.Year == currentYear
                ? $"{dow}, {date.Value.Day} thg {date.Value.Month}"
                : $"{dow}, {date.Value.Day} thg {date.Value.Month}, {date.Value.Year}";
        }
        else
        {
            var en = CultureInfo.GetCultureInfo("en-US");
            return date.Value.Year == currentYear
                ? dt.ToString("ddd, MMM d", en)
                : dt.ToString("ddd, MMM d, yyyy", en);
        }
    }

    private static string FormatScrubberMonthYear(DateOnly? date, bool isVietnamese)
    {
        if (!date.HasValue)
            return isVietnamese ? "Không rõ" : "Unknown";

        if (isVietnamese)
            return $"{date.Value.Day} thg {date.Value.Month}, {date.Value.Year}";

        var en = CultureInfo.GetCultureInfo("en-US");
        return date.Value.ToDateTime(TimeOnly.MinValue).ToString("MMM d, yyyy", en);
    }
}
