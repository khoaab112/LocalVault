using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalVault.Core.Models;
using Wpf.Ui.Controls;
using Button = System.Windows.Controls.Button;
using Image = System.Windows.Controls.Image;
using TextBlock = System.Windows.Controls.TextBlock;

namespace LocalVault.App.Dialogs;

public partial class ModernAlbumDialog : Window
{
    private readonly HashSet<string> _forbiddenNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(Album Album, Border CardBorder, UIElement CheckIcon)> _albumCardRows = new();
    private readonly bool _disallowDuplicate;
    private readonly bool _showExistingCards;
    private string? _selectedExistingAlbumName;
    private string? _resultAlbumName;
    private bool _suppressTextChanged;

    public string AlbumName =>
        !string.IsNullOrWhiteSpace(_resultAlbumName)
            ? _resultAlbumName
            : (!string.IsNullOrWhiteSpace(_selectedExistingAlbumName)
                ? _selectedExistingAlbumName
                : AlbumNameTextBox.Text.Trim());

    public ModernAlbumDialog(
        string title,
        string prompt,
        string confirmButtonText,
        IReadOnlyList<Album>? existingAlbums = null,
        string? initialName = null,
        bool disallowDuplicate = false,
        long? excludeAlbumId = null,
        Func<string?, BitmapImage?>? coverThumbLoader = null)
    {
        InitializeComponent();

        _disallowDuplicate = disallowDuplicate;
        DialogTitleText.Text = title;
        BtnConfirmAction.Content = confirmButtonText;

        if (existingAlbums is not null)
        {
            foreach (var alb in existingAlbums)
            {
                if (!excludeAlbumId.HasValue || alb.Id != excludeAlbumId.Value)
                    _forbiddenNames.Add(alb.Name.Trim());
            }
        }

        // Khi ở chế độ "Thêm vào album" và đã có album sẵn -> Tách bạch rõ 2 luồng:
        // 1) Chọn album có sẵn -> nút xanh dương "Thêm vào ..." ở chân hộp thoại
        // 2) Tạo album mới -> ô nhập riêng + nút xanh lá "Tạo mới & thêm" ngay bên cạnh
        _showExistingCards = !disallowDuplicate && existingAlbums is not null && existingAlbums.Count > 0;
        if (_showExistingCards)
        {
            SizeToContent = SizeToContent.Manual;
            Width = 1120;
            Height = 760;
            ExistingAlbumsSection.Visibility = Visibility.Visible;
            SuggestionChipsRow.Visibility = Visibility.Collapsed;
            BtnCreateNewAndAdd.Visibility = Visibility.Visible;
            FooterSelectionHint.Visibility = Visibility.Visible;
            BtnConfirmAction.IsDefault = false;
            DialogPromptText.Text = "Hoặc tạo album mới:";
            InputPlaceholder.Text = "Nhập tên album mới cần tạo...";

            foreach (var alb in existingAlbums!)
            {
                AddExistingAlbumCardRow(alb, coverThumbLoader?.Invoke(alb.CoverThumbnailRelativePath));
            }
        }
        else
        {
            ExistingAlbumsSection.Visibility = Visibility.Collapsed;
            SuggestionChipsRow.Visibility = Visibility.Visible;
            BtnCreateNewAndAdd.Visibility = Visibility.Collapsed;
            FooterSelectionHint.Visibility = Visibility.Collapsed;
            DialogPromptText.Text = prompt;
            InputPlaceholder.Text = "Nhập tên album...";
        }

        if (!string.IsNullOrWhiteSpace(initialName))
        {
            if (_showExistingCards && _forbiddenNames.Contains(initialName.Trim()))
            {
                _selectedExistingAlbumName = existingAlbums!
                    .FirstOrDefault(a => string.Equals(a.Name.Trim(), initialName.Trim(), StringComparison.OrdinalIgnoreCase))?.Name
                    ?? initialName.Trim();
            }
            else
            {
                AlbumNameTextBox.Text = initialName;
            }
        }

        UpdatePlaceholder();
        UpdateAlbumRowSelectionVisuals();
        UpdateSplitActionStates();

        Loaded += (_, _) =>
        {
            if (_showExistingCards)
            {
                FitToOwnerStage();
            }
            else
            {
                AlbumNameTextBox.Focus();
                AlbumNameTextBox.SelectAll();
            }
        };
    }

    private void FitToOwnerStage()
    {
        var workArea = SystemParameters.WorkArea;
        double baseW = Owner is not null && Owner.ActualWidth > 400 ? Owner.ActualWidth : workArea.Width;
        double baseH = Owner is not null && Owner.ActualHeight > 300 ? Owner.ActualHeight : workArea.Height;
        double targetW = Math.Clamp(baseW * 0.80, 760, Math.Min(1520, workArea.Width - 40));
        double targetH = Math.Clamp(baseH * 0.84, 560, Math.Min(960, workArea.Height - 40));

        Width = targetW;
        Height = targetH;

        if (Owner is not null)
        {
            double ownerLeft = Owner.WindowState == WindowState.Maximized ? workArea.Left : Owner.Left;
            double ownerTop = Owner.WindowState == WindowState.Maximized ? workArea.Top : Owner.Top;
            double ownerW = Owner.WindowState == WindowState.Maximized ? workArea.Width : Owner.ActualWidth;
            double ownerH = Owner.WindowState == WindowState.Maximized ? workArea.Height : Owner.ActualHeight;
            Left = Math.Clamp(ownerLeft + (ownerW - targetW) / 2.0, workArea.Left, workArea.Right - targetW);
            Top = Math.Clamp(ownerTop + (ownerH - targetH) / 2.0, workArea.Top, workArea.Bottom - targetH);
        }
    }

    private void AddExistingAlbumCardRow(Album album, BitmapImage? coverThumb)
    {
        var cardBorder = new Border
        {
            Width = 176,
            CornerRadius = new CornerRadius(12),
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8),
            Margin = new Thickness(7),
            Cursor = Cursors.Hand
        };

        var rootStack = new StackPanel { Orientation = Orientation.Vertical };

        // Large square cover thumbnail (160x140) with top-right blue checkmark overlay when selected
        var coverHost = new Grid { Height = 140 };
        var thumbBorder = new Border
        {
            CornerRadius = new CornerRadius(9),
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.FromRgb(224, 236, 255))
        };

        if (coverThumb is not null)
        {
            var img = new Image { Source = coverThumb, Stretch = Stretch.UniformToFill };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            thumbBorder.Child = img;
        }
        else
        {
            thumbBorder.Child = new SymbolIcon
            {
                Symbol = SymbolRegular.Book20,
                FontSize = 36,
                Foreground = new SolidColorBrush(Color.FromRgb(26, 115, 232)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        coverHost.Children.Add(thumbBorder);

        var checkIcon = new SymbolIcon
        {
            Symbol = SymbolRegular.CheckmarkCircle24,
            Filled = true,
            FontSize = 24,
            Foreground = new SolidColorBrush(Color.FromRgb(26, 115, 232)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var checkBadge = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Background = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 6, 6, 0),
            Child = checkIcon,
            Visibility = Visibility.Collapsed
        };
        coverHost.Children.Add(checkBadge);

        rootStack.Children.Add(coverHost);

        // Name & media count below cover
        var infoStack = new StackPanel
        {
            Margin = new Thickness(2, 8, 2, 2)
        };
        infoStack.Children.Add(new TextBlock
        {
            Text = album.Name,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        infoStack.Children.Add(new TextBlock
        {
            Text = $"{album.MediaCount} mục",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
            Margin = new Thickness(0, 2, 0, 0)
        });
        rootStack.Children.Add(infoStack);

        cardBorder.Child = rootStack;

        cardBorder.MouseEnter += (_, _) =>
        {
            if (!IsAlbumSelected(album.Name))
                cardBorder.Background = new SolidColorBrush(Color.FromRgb(241, 245, 249));
        };
        cardBorder.MouseLeave += (_, _) => UpdateAlbumRowSelectionVisuals();

        cardBorder.MouseLeftButtonDown += (_, e) =>
        {
            _selectedExistingAlbumName = album.Name;

            // Xóa ô nhập "Tạo album mới" để tránh nhập nhằng giữa chọn album có sẵn và tạo album mới
            if (!string.IsNullOrEmpty(AlbumNameTextBox.Text))
            {
                _suppressTextChanged = true;
                AlbumNameTextBox.Text = string.Empty;
                _suppressTextChanged = false;
                UpdatePlaceholder();
            }

            ClearValidationError();
            UpdateAlbumRowSelectionVisuals();
            UpdateSplitActionStates();

            // Nhấn đúp chuột vào 1 album có sẵn -> Thêm ngay lập tức!
            if (e.ClickCount == 2)
            {
                _resultAlbumName = album.Name;
                DialogResult = true;
                Close();
            }
        };

        _albumCardRows.Add((album, cardBorder, checkBadge));
        ExistingAlbumsCardsPanel.Children.Add(cardBorder);
    }

    private bool IsAlbumSelected(string albumName) =>
        !string.IsNullOrWhiteSpace(_selectedExistingAlbumName) &&
        string.Equals(_selectedExistingAlbumName.Trim(), albumName.Trim(), StringComparison.OrdinalIgnoreCase);

    private void UpdateAlbumRowSelectionVisuals()
    {
        foreach (var (alb, border, check) in _albumCardRows)
        {
            bool selected = IsAlbumSelected(alb.Name);
            border.Background = selected
                ? new SolidColorBrush(Color.FromRgb(239, 246, 255))
                : Brushes.White;
            border.BorderBrush = selected
                ? new SolidColorBrush(Color.FromRgb(26, 115, 232))
                : new SolidColorBrush(Color.FromRgb(226, 232, 240));
            border.BorderThickness = new Thickness(selected ? 1.5 : 1.0);
            check.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void UpdateSplitActionStates()
    {
        if (!_showExistingCards)
            return;

        string newName = AlbumNameTextBox.Text.Trim();
        bool hasNewName = !string.IsNullOrEmpty(newName);
        bool isDuplicateNewName = hasNewName && _forbiddenNames.Contains(newName);
        bool hasSelectedExisting = !string.IsNullOrWhiteSpace(_selectedExistingAlbumName);

        BtnCreateNewAndAdd.IsEnabled = hasNewName && !isDuplicateNewName;
        BtnConfirmAction.IsEnabled = hasSelectedExisting;

        if (hasSelectedExisting)
        {
            string displayName = _selectedExistingAlbumName!.Length > 24
                ? _selectedExistingAlbumName[..23] + "…"
                : _selectedExistingAlbumName;
            BtnConfirmAction.Content = $"Thêm vào \"{displayName}\"";
            FooterSelectionHint.Text = $"Đang chọn album có sẵn: \"{_selectedExistingAlbumName}\"";
            FooterSelectionHint.Foreground = new SolidColorBrush(Color.FromRgb(29, 78, 216));
        }
        else
        {
            BtnConfirmAction.Content = "Thêm vào album";
            if (hasNewName && !isDuplicateNewName)
            {
                FooterSelectionHint.Text = $"Sẵn sàng tạo album mới \"{newName}\" — nhấn nút \"Tạo mới & thêm\" ở trên.";
                FooterSelectionHint.Foreground = new SolidColorBrush(Color.FromRgb(21, 128, 61));
            }
            else
            {
                FooterSelectionHint.Text = "Chọn 1 album có sẵn ở trên, hoặc nhập tên để tạo album mới.";
                FooterSelectionHint.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            }
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
            DragMove();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
        }
        else if (e.Key == Key.Enter && _showExistingCards)
        {
            if (AlbumNameTextBox.IsKeyboardFocusWithin && !string.IsNullOrWhiteSpace(AlbumNameTextBox.Text))
            {
                OnCreateNewAndAddClick(sender, e);
                e.Handled = true;
            }
            else if (!string.IsNullOrWhiteSpace(_selectedExistingAlbumName))
            {
                OnConfirmClick(sender, e);
                e.Handled = true;
            }
        }
    }

    private void AlbumNameTextBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (ValidationErrorRow.Visibility != Visibility.Visible)
        {
            InputContainerBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(0, 103, 192));
            InputContainerBorder.BorderThickness = new Thickness(1.6);
        }
    }

    private void AlbumNameTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (ValidationErrorRow.Visibility != Visibility.Visible)
        {
            InputContainerBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225));
            InputContainerBorder.BorderThickness = new Thickness(1.3);
        }
    }

    private void AlbumNameTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressTextChanged)
            return;

        UpdatePlaceholder();

        if (_showExistingCards && !string.IsNullOrWhiteSpace(AlbumNameTextBox.Text) && _selectedExistingAlbumName is not null)
        {
            // Bắt đầu gõ tên album mới -> bỏ chọn album có sẵn phía trên
            _selectedExistingAlbumName = null;
        }

        UpdateAlbumRowSelectionVisuals();
        ValidateLive();
        UpdateSplitActionStates();
    }

    private void UpdatePlaceholder()
    {
        InputPlaceholder.Visibility = string.IsNullOrEmpty(AlbumNameTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private bool ValidateLive(bool showEmptyError = false)
    {
        string trimmed = AlbumNameTextBox.Text.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            if (showEmptyError)
            {
                ShowValidationError(_showExistingCards
                    ? "Vui lòng nhập tên album mới cần tạo."
                    : "Vui lòng nhập tên album.");
                return false;
            }
            ClearValidationError();
            return false;
        }

        if ((_disallowDuplicate || _showExistingCards) && _forbiddenNames.Contains(trimmed))
        {
            ShowValidationError(_showExistingCards
                ? $"Album \"{trimmed}\" đã có sẵn — hãy chọn ở danh sách phía trên hoặc nhập tên khác."
                : $"Album \"{trimmed}\" đã tồn tại — vui lòng chọn tên khác.");
            return false;
        }

        ClearValidationError();
        return true;
    }

    private void ShowValidationError(string message)
    {
        ValidationErrorText.Text = message;
        ValidationErrorRow.Visibility = Visibility.Visible;
        InputContainerBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(220, 38, 38));
        InputContainerBorder.BorderThickness = new Thickness(1.6);
    }

    private void ClearValidationError()
    {
        ValidationErrorRow.Visibility = Visibility.Collapsed;
        InputContainerBorder.BorderBrush = AlbumNameTextBox.IsFocused
            ? new SolidColorBrush(Color.FromRgb(0, 103, 192))
            : new SolidColorBrush(Color.FromRgb(203, 213, 225));
        InputContainerBorder.BorderThickness = new Thickness(AlbumNameTextBox.IsFocused ? 1.6 : 1.3);
    }

    private void OnSuggestionChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Content is string text)
        {
            AlbumNameTextBox.Text = text;
            AlbumNameTextBox.CaretIndex = text.Length;
            AlbumNameTextBox.Focus();
            ValidateLive();
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnCreateNewAndAddClick(object sender, RoutedEventArgs e)
    {
        if (!ValidateLive(showEmptyError: true))
        {
            AlbumNameTextBox.Focus();
            return;
        }

        _resultAlbumName = AlbumNameTextBox.Text.Trim();
        DialogResult = true;
        Close();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (_showExistingCards)
        {
            if (string.IsNullOrWhiteSpace(_selectedExistingAlbumName))
                return;

            _resultAlbumName = _selectedExistingAlbumName.Trim();
            DialogResult = true;
            Close();
            return;
        }

        if (!ValidateLive(showEmptyError: true))
        {
            AlbumNameTextBox.Focus();
            return;
        }

        _resultAlbumName = AlbumNameTextBox.Text.Trim();
        DialogResult = true;
        Close();
    }
}
