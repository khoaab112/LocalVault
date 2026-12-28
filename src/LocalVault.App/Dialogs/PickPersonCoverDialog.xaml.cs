using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalVault.App.Localization;
using LocalVault.Core.Data;
using LocalVault.Core.Models;

namespace LocalVault.App.Dialogs;

public partial class PickPersonCoverDialog : Window, INotifyPropertyChanged
{
    public sealed class FaceOptionItem : INotifyPropertyChanged
    {
        private static readonly Brush DefaultCardBg = CreateFrozenBrush(255, 255, 255);
        private static readonly Brush HoverCardBg = CreateFrozenBrush(248, 250, 252);
        private static readonly Brush SelectedCardBg = CreateFrozenBrush(239, 246, 255);
        private static readonly Brush DefaultCardBorder = CreateFrozenBrush(226, 232, 240);
        private static readonly Brush HoverCardBorder = CreateFrozenBrush(147, 197, 253);
        private static readonly Brush SelectedBlue = CreateFrozenBrush(37, 99, 235);
        private static readonly Brush DefaultRing = CreateFrozenBrush(226, 232, 240);
        private static readonly Brush PlaceholderAvatar = CreateFrozenBrush(226, 232, 240);

        private Brush _avatarFill;
        private int _avatarRequested;
        private bool _isSelected;
        private bool _isHovered;

        public event PropertyChangedEventHandler? PropertyChanged;

        public VaultRepository.PersonFaceOption Option { get; }
        public string DateLabel { get; }
        public string CurrentBadgeText { get; }
        public Visibility CurrentBadgeVisibility => Option.IsCurrentCover ? Visibility.Visible : Visibility.Collapsed;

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

        public Brush CardBackground => _isSelected ? SelectedCardBg : (_isHovered ? HoverCardBg : DefaultCardBg);
        public Brush CardBorderBrush => _isSelected ? SelectedBlue : (_isHovered ? HoverCardBorder : DefaultCardBorder);
        public Thickness CardBorderThickness => _isSelected ? new Thickness(1.8) : new Thickness(1);
        public Brush AvatarRingBrush => _isSelected ? SelectedBlue : DefaultRing;
        public double AvatarRingThickness => _isSelected ? 2.5 : 1.5;
        public Visibility CheckVisibility => _isSelected ? Visibility.Visible : Visibility.Collapsed;

        public bool TryMarkAvatarRequested() => Interlocked.CompareExchange(ref _avatarRequested, 1, 0) == 0;

        public FaceOptionItem(VaultRepository.PersonFaceOption option, BitmapImage? cachedAvatar)
        {
            Option = option;
            DateLabel = option.DateTakenUtc.HasValue
                ? option.DateTakenUtc.Value.ToLocalTime().ToString("dd/MM/yyyy")
                : $"#{option.FaceId}";
            CurrentBadgeText = Strings.T("Đang dùng", "Current");
            _isSelected = option.IsCurrentCover;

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
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardBackground)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardBorderBrush)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardBorderThickness)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AvatarRingBrush)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AvatarRingThickness)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CheckVisibility)));
        }

        private static Brush CreateFrozenBrush(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }

    public sealed class FaceGridRow
    {
        public List<FaceOptionItem> Cells { get; }
        public FaceGridRow(List<FaceOptionItem> cells) => Cells = cells;
    }

    private readonly List<FaceOptionItem> _allItems;
    private readonly ObservableCollection<FaceGridRow> _visibleRows = new();
    private readonly Func<string?, BitmapImage?> _avatarDiskLoader;
    private readonly SemaphoreSlim _avatarGate = new(4, 4);
    private readonly CancellationTokenSource _cts = new();
    private int _columnCount = 5;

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

    public VaultRepository.PersonFaceOption? SelectedFace { get; private set; }

    public PickPersonCoverDialog(
        PersonGroup person,
        IReadOnlyList<VaultRepository.PersonFaceOption> faces,
        Func<string?, BitmapImage?> avatarDiskLoader,
        Func<string?, BitmapImage?>? cachedAvatarLookup = null,
        Window? owner = null)
    {
        InitializeComponent();
        DataContext = this;

        if (owner is not null)
        {
            Owner = owner;
            Width = Math.Clamp(owner.ActualWidth * 0.78, 700, 1080);
            Height = Math.Clamp(owner.ActualHeight * 0.84, 540, 820);
        }

        _columnCount = ComputeColumnCount(Width);
        _avatarDiskLoader = avatarDiskLoader;

        _allItems = faces
            .Select(f => new FaceOptionItem(f, cachedAvatarLookup?.Invoke(f.AvatarRelativePath)))
            .ToList();

        var initial = _allItems.FirstOrDefault(i => i.IsSelected);
        if (initial is not null)
        {
            SelectedFace = initial.Option;
            BtnConfirm.IsEnabled = true;
        }

        TitleText.Text = Strings.T($"Đổi ảnh bìa cho \"{person.DisplayName}\"", $"Change cover photo for \"{person.DisplayName}\"");
        SubtitleText.Text = Strings.T(
            "Chọn một khuôn mặt trong album của người này làm ảnh đại diện (nhấp đúp để chọn nhanh):",
            "Choose a face from this person's album as cover photo (double-click to apply):");
        CountBadgeText.Text = Strings.T($"{faces.Count} ảnh", $"{faces.Count} faces");
        FooterHintText.Text = Strings.T(
            "Ảnh bìa bạn chọn sẽ được giữ nguyên kể cả khi chạy Gom nhóm lại.",
            "Your chosen cover photo is preserved even when re-clustering.");
        BtnCancel.Content = Strings.T("Hủy", "Cancel");
        BtnConfirm.Content = Strings.T("Đặt làm ảnh bìa", "Set as cover");

        FacesListBox.ItemsSource = _visibleRows;
        Closed += (_, _) =>
        {
            try { _cts.Cancel(); } catch { }
            try { _cts.Dispose(); } catch { }
            try { _avatarGate.Dispose(); } catch { }
        };

        RebuildRows();
    }

    private static int ComputeColumnCount(double width)
    {
        if (width >= 960) return 5;
        if (width >= 760) return 4;
        return 3;
    }

    private void Window_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        int nextCols = ComputeColumnCount(ActualWidth);
        if (nextCols != _columnCount)
        {
            ColumnCount = nextCols;
            RebuildRows();
        }
    }

    private void RebuildRows()
    {
        _visibleRows.Clear();
        int cols = Math.Max(3, _columnCount);
        for (int i = 0; i < _allItems.Count; i += cols)
        {
            int take = Math.Min(cols, _allItems.Count - i);
            _visibleRows.Add(new FaceGridRow(_allItems.GetRange(i, take)));
        }
    }

    private void FaceCard_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not FaceOptionItem card)
            return;

        string relPath = card.Option.AvatarRelativePath;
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
                    }, System.Windows.Threading.DispatcherPriority.Loaded);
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

    private void FaceCard_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FaceOptionItem card })
            card.IsHovered = true;
    }

    private void FaceCard_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: FaceOptionItem card })
            card.IsHovered = false;
    }

    private void FaceCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: FaceOptionItem card })
            return;

        foreach (var item in _allItems)
            item.IsSelected = ReferenceEquals(item, card);

        SelectedFace = card.Option;
        BtnConfirm.IsEnabled = true;

        if (e.ClickCount == 2)
        {
            DialogResult = true;
            Close();
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && e.ButtonState == MouseButtonState.Pressed)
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
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && SelectedFace is not null)
        {
            DialogResult = true;
            Close();
            e.Handled = true;
        }
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (SelectedFace is null) return;
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
