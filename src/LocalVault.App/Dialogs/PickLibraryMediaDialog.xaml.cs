using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalVault.App.Localization;
using LocalVault.Core.Models;
using Wpf.Ui.Controls;

namespace LocalVault.App.Dialogs;

public sealed class PickableMediaTileViewModel : INotifyPropertyChanged
{
    private static readonly Brush DefaultBg = FreezeBrush(226, 232, 240);
    private static readonly Brush SelectedBg = FreezeBrush(26, 115, 232);

    private BitmapImage? _thumbnail;
    private bool _isSelected;
    private volatile bool _thumbRequested;
    private volatile bool _isInViewport;

    public event PropertyChangedEventHandler? PropertyChanged;

    public MediaItem Item { get; }
    public string DurationText { get; }
    public string ToolTipText { get; }
    public Visibility VideoBadgeVisibility => Item.MediaType == MediaKind.Video ? Visibility.Visible : Visibility.Collapsed;
    public bool IsInViewport => _isInViewport;

    public BitmapImage? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (!ReferenceEquals(_thumbnail, value))
            {
                _thumbnail = value;
                OnChanged(nameof(Thumbnail));
            }
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnChanged(nameof(IsSelected));
                OnChanged(nameof(OuterBackground));
                OnChanged(nameof(InnerPadding));
                OnChanged(nameof(SelectedCheckVisibility));
                OnChanged(nameof(UnselectedRingVisibility));
            }
        }
    }

    public Brush OuterBackground => _isSelected ? SelectedBg : DefaultBg;
    public Thickness InnerPadding => _isSelected ? new Thickness(3) : new Thickness(0);
    public Visibility SelectedCheckVisibility => _isSelected ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UnselectedRingVisibility => _isSelected ? Visibility.Collapsed : Visibility.Visible;

    public PickableMediaTileViewModel(MediaItem item, BitmapImage? cachedThumb)
    {
        Item = item;
        _thumbnail = cachedThumb;

        if (item.DurationMs is > 0)
        {
            var ts = TimeSpan.FromMilliseconds(item.DurationMs.Value);
            DurationText = ts.Hours > 0 ? $"{ts.Hours}:{ts.Minutes:D2}:{ts.Seconds:D2}" : $"{ts.Minutes}:{ts.Seconds:D2}";
        }
        else
        {
            DurationText = "0:00";
        }

        var dt = (item.DateTakenUtc ?? item.ImportedAtUtc).ToLocalTime();
        ToolTipText = dt.ToString("dd/MM/yyyy HH:mm");
    }

    public bool TryMarkThumbRequested()
    {
        _isInViewport = true;
        if (_thumbRequested || _thumbnail is not null)
            return false;
        _thumbRequested = true;
        return true;
    }

    public void ClearPendingFlag() => _thumbRequested = false;

    public void ReleaseThumbnail()
    {
        _isInViewport = false;
        _thumbRequested = false;
        if (_thumbnail is not null)
            Thumbnail = null;
    }

    private void OnChanged(string prop) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));

    private static SolidColorBrush FreezeBrush(byte r, byte g, byte b)
    {
        var bsh = new SolidColorBrush(Color.FromRgb(r, g, b));
        bsh.Freeze();
        return bsh;
    }
}

public sealed class PickableMediaRowViewModel
{
    public List<PickableMediaTileViewModel> Tiles { get; }

    public PickableMediaRowViewModel(List<PickableMediaTileViewModel> tiles)
    {
        Tiles = tiles;
    }
}

public partial class PickLibraryMediaDialog : Window
{
    private const int ColumnsPerRow = 5;

    private readonly List<MediaItem> _allItems;
    private readonly Func<string?, BitmapImage?> _thumbLoader;
    private readonly ObservableCollection<PickableMediaRowViewModel> _visibleRows = new();
    private readonly List<PickableMediaTileViewModel> _allVisibleTiles = new();
    private readonly HashSet<long> _selectedIds = new();
    private readonly SemaphoreSlim _loadConcurrency = new(3, 3);
    private readonly string _confirmLabelFormat;
    private int _listGeneration;
    private bool _isClosed;

    public List<long> SelectedMediaIds => _selectedIds.ToList();

    public PickLibraryMediaDialog(
        string title,
        string subtitle,
        string confirmLabelFormat,
        SymbolRegular iconSymbol,
        IReadOnlyList<MediaItem> libraryItems,
        Func<string?, BitmapImage?> thumbLoader)
    {
        InitializeComponent();

        _allItems = libraryItems.ToList();
        _thumbLoader = thumbLoader;
        _confirmLabelFormat = confirmLabelFormat;

        TitleText.Text = title;
        SubtitleText.Text = subtitle;
        HeaderIcon.Symbol = iconSymbol;
        BtnCancel.Content = Strings.T("Hủy", "Cancel");
        BtnClearSelection.Content = Strings.T("Bỏ chọn", "Clear");

        Closed += (_, _) =>
        {
            _isClosed = true;
            Interlocked.Increment(ref _listGeneration);
        };

        MediaPickerList.ItemsSource = _visibleRows;
        RebuildList(string.Empty);
        UpdateFooterState();
    }

    private void RebuildList(string filter)
    {
        Interlocked.Increment(ref _listGeneration);
        _visibleRows.Clear();
        _allVisibleTiles.Clear();

        string q = filter.Trim();
        IEnumerable<MediaItem> filtered = string.IsNullOrEmpty(q)
            ? _allItems
            : _allItems.Where(m =>
                m.OriginalFileName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || (m.PlaceCity?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                || (m.PlaceCountry?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                || (m.Description?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false)
                || ((m.DateTakenUtc ?? m.ImportedAtUtc).ToLocalTime().Year.ToString().Contains(q)));

        var currentRow = new List<PickableMediaTileViewModel>(ColumnsPerRow);
        foreach (var item in filtered)
        {
            var vm = new PickableMediaTileViewModel(item, null)
            {
                IsSelected = _selectedIds.Contains(item.Id)
            };
            _allVisibleTiles.Add(vm);
            currentRow.Add(vm);

            if (currentRow.Count == ColumnsPerRow)
            {
                _visibleRows.Add(new PickableMediaRowViewModel(currentRow));
                currentRow = new List<PickableMediaTileViewModel>(ColumnsPerRow);
            }
        }

        if (currentRow.Count > 0)
            _visibleRows.Add(new PickableMediaRowViewModel(currentRow));

        EmptyPickerLabel.Visibility = _allVisibleTiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BtnSelectAllVisible.IsEnabled = _allVisibleTiles.Count > 0;
        BtnSelectAllVisible.Content = Strings.T(
            $"Chọn tất cả ({_allVisibleTiles.Count:N0})",
            $"Select all ({_allVisibleTiles.Count:N0})");
    }

    private void Tile_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not PickableMediaTileViewModel vm)
            return;
        if (!vm.TryMarkThumbRequested())
            return;

        string? rel = vm.Item.ThumbnailRelativePath;
        if (string.IsNullOrWhiteSpace(rel))
            return;

        int gen = _listGeneration;
        _ = Task.Run(async () =>
        {
            if (_isClosed || gen != _listGeneration || !vm.IsInViewport)
            {
                vm.ClearPendingFlag();
                return;
            }

            await _loadConcurrency.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_isClosed || gen != _listGeneration || !vm.IsInViewport)
                {
                    vm.ClearPendingFlag();
                    return;
                }

                var bmp = _thumbLoader(rel);
                if (bmp is not null && !_isClosed && gen == _listGeneration && vm.IsInViewport)
                {
                    await Dispatcher.BeginInvoke(() =>
                    {
                        if (!_isClosed && gen == _listGeneration && vm.IsInViewport)
                            vm.Thumbnail = bmp;
                        else
                            vm.ClearPendingFlag();
                    }, DispatcherPriority.Background);
                }
                else
                {
                    vm.ClearPendingFlag();
                }
            }
            catch
            {
                vm.ClearPendingFlag();
            }
            finally
            {
                _loadConcurrency.Release();
            }
        });
    }

    private void Tile_Unloaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.DataContext is PickableMediaTileViewModel vm)
        {
            vm.ReleaseThumbnail();
        }
    }

    private void Tile_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not PickableMediaTileViewModel vm)
            return;

        bool next = !vm.IsSelected;
        vm.IsSelected = next;
        if (next)
            _selectedIds.Add(vm.Item.Id);
        else
            _selectedIds.Remove(vm.Item.Id);

        UpdateFooterState();
    }

    private void OnSelectAllVisibleClick(object sender, RoutedEventArgs e)
    {
        foreach (var vm in _allVisibleTiles)
        {
            vm.IsSelected = true;
            _selectedIds.Add(vm.Item.Id);
        }
        UpdateFooterState();
    }

    private void OnClearSelectionClick(object sender, RoutedEventArgs e)
    {
        foreach (var vm in _allVisibleTiles)
            vm.IsSelected = false;
        _selectedIds.Clear();
        UpdateFooterState();
    }

    private void UpdateFooterState()
    {
        int count = _selectedIds.Count;
        BtnConfirm.IsEnabled = count > 0;
        BtnConfirm.Content = count > 0
            ? string.Format(_confirmLabelFormat, count)
            : string.Format(_confirmLabelFormat, 0).Replace("(0)", "").Trim();
        SelectionSummaryText.Text = count > 0
            ? Strings.T($"Đã chọn {count} mục", $"{count} item(s) selected")
            : Strings.T("Chưa chọn mục nào", "No items selected");
    }

    private void SearchTextBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        RebuildList(SearchTextBox.Text);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (_selectedIds.Count == 0) return;
        DialogResult = true;
        Close();
    }
}
