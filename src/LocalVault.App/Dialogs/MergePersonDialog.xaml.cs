using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalVault.App.Localization;
using LocalVault.Core.Models;

namespace LocalVault.App.Dialogs;

public partial class MergePersonDialog : Window, INotifyPropertyChanged
{
    public sealed class CandidateCardItem : INotifyPropertyChanged
    {
        private static readonly Brush DefaultRowBg = CreateFrozenBrush(255, 255, 255);
        private static readonly Brush HoverRowBg = CreateFrozenBrush(248, 250, 252);
        private static readonly Brush SelectedRowBg = CreateFrozenBrush(239, 246, 255);
        private static readonly Brush DefaultRowBorder = CreateFrozenBrush(226, 232, 240);
        private static readonly Brush HoverRowBorder = CreateFrozenBrush(147, 197, 253);
        private static readonly Brush SelectedBlue = CreateFrozenBrush(37, 99, 235);
        private static readonly Brush DefaultRadioStroke = CreateFrozenBrush(203, 213, 225);
        private static readonly Brush PlaceholderAvatar = CreateFrozenBrush(226, 232, 240);

        private Brush _avatarFill;
        private int _avatarRequested;
        private bool _isSelected;
        private bool _isHovered;

        public event PropertyChangedEventHandler? PropertyChanged;

        public PersonGroup Person { get; }
        public string DisplayLabel { get; }
        public string CountText { get; }

        public Brush AvatarFill
        {
            get => _avatarFill;
            set
            {
                if (ReferenceEquals(_avatarFill, value)) return;
                _avatarFill = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AvatarFill)));
            }
        }

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                NotifyVisuals();
            }
        }

        public bool IsHovered
        {
            get => _isHovered;
            set
            {
                if (_isHovered == value) return;
                _isHovered = value;
                NotifyVisuals();
            }
        }

        public Brush RowBackground => _isSelected ? SelectedRowBg : (_isHovered ? HoverRowBg : DefaultRowBg);
        public Brush RowBorderBrush => _isSelected ? SelectedBlue : (_isHovered ? HoverRowBorder : DefaultRowBorder);
        public Thickness RowBorderThickness => _isSelected ? new Thickness(1.6) : new Thickness(1);
        public Brush RadioStroke => _isSelected ? SelectedBlue : DefaultRadioStroke;
        public Visibility RadioInnerVisibility => _isSelected ? Visibility.Visible : Visibility.Collapsed;

        public bool TryMarkAvatarRequested() => Interlocked.CompareExchange(ref _avatarRequested, 1, 0) == 0;

        public CandidateCardItem(PersonGroup person, BitmapImage? cachedAvatar)
        {
            Person = person;
            DisplayLabel = person.IsHidden ? $"{person.DisplayName} (Đã ẩn)" : person.DisplayName;
            CountText = Strings.T($"{person.MediaCount} mục", $"{person.MediaCount} items");

            if (cachedAvatar is not null)
            {
                var brush = new ImageBrush(cachedAvatar) { Stretch = Stretch.UniformToFill };
                brush.Freeze();
                _avatarFill = brush;
                _avatarRequested = 1;
            }
            else
            {
                _avatarFill = PlaceholderAvatar;
            }
        }

        private void NotifyVisuals()
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowBackground)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowBorderBrush)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowBorderThickness)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RadioStroke)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RadioInnerVisibility)));
        }

        private static Brush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }

    public sealed class CandidateGridRow
    {
        public List<CandidateCardItem> Cells { get; }
        public CandidateGridRow(List<CandidateCardItem> cells) => Cells = cells;
    }

    private readonly List<CandidateCardItem> _allItems;
    private readonly ObservableCollection<CandidateGridRow> _visibleRows = new();
    private readonly Func<string?, BitmapImage?> _avatarDiskLoader;
    private readonly SemaphoreSlim _avatarGate = new(4, 4);
    private readonly CancellationTokenSource _cts = new();
    private int _columnCount = 3;

    public event PropertyChangedEventHandler? PropertyChanged;

    public int ColumnCount
    {
        get => _columnCount;
        private set
        {
            if (_columnCount == value) return;
            _columnCount = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ColumnCount)));
        }
    }

    public PersonGroup? SelectedTarget { get; private set; }

    public MergePersonDialog(
        PersonGroup sourcePerson,
        IReadOnlyList<PersonGroup> candidates,
        Func<string?, BitmapImage?> avatarDiskLoader,
        Func<string?, BitmapImage?>? cachedAvatarLookup = null,
        Window? owner = null)
    {
        InitializeComponent();
        DataContext = this;

        if (owner is not null)
        {
            Owner = owner;
            double targetW = Math.Clamp(owner.ActualWidth * 0.80, 740, 1140);
            double targetH = Math.Clamp(owner.ActualHeight * 0.88, 580, 860);
            Width = targetW;
            Height = targetH;
        }

        _columnCount = Width >= 920 ? 3 : 2;

        _avatarDiskLoader = avatarDiskLoader;
        _allItems = candidates
            .Select(p => new CandidateCardItem(p, cachedAvatarLookup?.Invoke(p.CoverAvatarRelativePath)))
            .ToList();

        TitleText.Text = Strings.T($"Gộp \"{sourcePerson.DisplayName}\" vào...", $"Merge \"{sourcePerson.DisplayName}\" into...");
        SubtitleText.Text = Strings.T(
            $"Chọn người cần gộp toàn bộ {sourcePerson.MediaCount} mục của \"{sourcePerson.DisplayName}\" vào:",
            $"Select destination person to merge all {sourcePerson.MediaCount} item(s) of \"{sourcePerson.DisplayName}\" into:");
        SearchPlaceholder.Text = Strings.T("Tìm kiếm theo tên hoặc mã người...", "Search by name or person ID...");
        EmptyMatchText.Text = Strings.T("Không tìm thấy người nào khớp từ khóa.", "No matching people found.");
        FooterHintText.Text = Strings.T("Lưu ý: Hành động này không thể hoàn tác.", "Note: This action cannot be undone.");
        BtnCancel.Content = Strings.T("Hủy", "Cancel");
        BtnConfirm.Content = Strings.T("Xác nhận gộp", "Confirm merge");

        CandidatesListBox.ItemsSource = _visibleRows;
        Closed += (_, _) =>
        {
            try { _cts.Cancel(); } catch { }
            try { _cts.Dispose(); } catch { }
            try { _avatarGate.Dispose(); } catch { }
        };

        ApplyFilter(string.Empty);
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        int nextCols = ActualWidth >= 920 ? 3 : 2;
        if (nextCols != _columnCount)
        {
            ColumnCount = nextCols;
            ApplyFilter(SearchTextBox?.Text ?? string.Empty);
        }
    }

    private void ApplyFilter(string filter)
    {
        string q = filter.Trim();
        var matched = new List<CandidateCardItem>(_allItems.Count);

        foreach (var item in _allItems)
        {
            if (string.IsNullOrEmpty(q)
                || item.Person.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
                || item.Person.Id.ToString().Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                matched.Add(item);
            }
        }

        _visibleRows.Clear();
        int cols = Math.Max(2, _columnCount);
        for (int i = 0; i < matched.Count; i += cols)
        {
            int take = Math.Min(cols, matched.Count - i);
            _visibleRows.Add(new CandidateGridRow(matched.GetRange(i, take)));
        }

        EmptyMatchText.Visibility = matched.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CandidateCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not CandidateCardItem card)
            return;

        string? relPath = card.Person.CoverAvatarRelativePath;
        if (string.IsNullOrWhiteSpace(relPath) || !card.TryMarkAvatarRequested())
            return;

        var token = _cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                await _avatarGate.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    if (token.IsCancellationRequested) return;
                    var bmp = _avatarDiskLoader(relPath);
                    if (bmp is null || token.IsCancellationRequested) return;

                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (token.IsCancellationRequested) return;
                        var brush = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };
                        brush.Freeze();
                        card.AvatarFill = brush;
                    }, System.Windows.Threading.DispatcherPriority.Background);
                }
                finally
                {
                    try { _avatarGate.Release(); } catch (ObjectDisposedException) { }
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch { }
        });
    }

    private void CandidateCard_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CandidateCardItem card })
            card.IsHovered = true;
    }

    private void CandidateCard_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CandidateCardItem card })
            card.IsHovered = false;
    }

    private void CandidateCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CandidateCardItem card })
            return;

        foreach (var item in _allItems)
            item.IsSelected = ReferenceEquals(item, card);

        SelectedTarget = card.Person;
        BtnConfirm.IsEnabled = true;

        if (e.ClickCount == 2)
        {
            DialogResult = true;
            Close();
        }
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ApplyFilter(SearchTextBox.Text);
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
        if (SelectedTarget is null) return;
        DialogResult = true;
        Close();
    }
}
