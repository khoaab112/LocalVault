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
    private readonly List<(Album Album, Border CardBorder, SymbolIcon CheckIcon)> _albumCardRows = new();
    private readonly bool _disallowDuplicate;

    public string AlbumName => AlbumNameTextBox.Text.Trim();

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

        // Khi ở chế độ "Thêm vào album" và đã có album sẵn -> HIỂN THỊ TRỰC TIẾP danh sách album cho người dùng bấm chọn ngay!
        bool showExistingCards = !disallowDuplicate && existingAlbums is not null && existingAlbums.Count > 0;
        if (showExistingCards)
        {
            ExistingAlbumsSection.Visibility = Visibility.Visible;
            SuggestionChipsRow.Visibility = Visibility.Collapsed;
            DialogPromptText.Text = "Hoặc gõ tên để tạo album mới:";
            InputPlaceholder.Text = "Gõ tên album mới (hoặc chọn phía trên)...";

            foreach (var alb in existingAlbums!)
            {
                AddExistingAlbumCardRow(alb, coverThumbLoader?.Invoke(alb.CoverThumbnailRelativePath));
            }
        }
        else
        {
            ExistingAlbumsSection.Visibility = Visibility.Collapsed;
            SuggestionChipsRow.Visibility = Visibility.Visible;
            DialogPromptText.Text = prompt;
            InputPlaceholder.Text = "Nhập tên album...";
        }

        if (!string.IsNullOrWhiteSpace(initialName))
            AlbumNameTextBox.Text = initialName;

        UpdatePlaceholder();
        UpdateAlbumRowSelectionVisuals();

        Loaded += (_, _) =>
        {
            if (!showExistingCards)
            {
                AlbumNameTextBox.Focus();
                AlbumNameTextBox.SelectAll();
            }
        };
    }

    private void AddExistingAlbumCardRow(Album album, BitmapImage? coverThumb)
    {
        var cardBorder = new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 12, 8),
            Margin = new Thickness(2, 2, 2, 4),
            Cursor = Cursors.Hand
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Cover thumbnail 40x40 or soft pastel book icon
        var thumbBorder = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(7),
            ClipToBounds = true,
            Background = new SolidColorBrush(Color.FromRgb(224, 236, 255))
        };

        if (coverThumb is not null)
        {
            thumbBorder.Child = new Image { Source = coverThumb, Stretch = Stretch.UniformToFill };
        }
        else
        {
            thumbBorder.Child = new SymbolIcon
            {
                Symbol = SymbolRegular.Book20,
                FontSize = 18,
                Foreground = new SolidColorBrush(Color.FromRgb(26, 115, 232)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        Grid.SetColumn(thumbBorder, 0);
        grid.Children.Add(thumbBorder);

        // Name & media count
        var infoStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(11, 0, 8, 0)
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
            FontSize = 11.5,
            Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
            Margin = new Thickness(0, 1, 0, 0)
        });
        Grid.SetColumn(infoStack, 1);
        grid.Children.Add(infoStack);

        // Selected blue checkmark
        var checkIcon = new SymbolIcon
        {
            Symbol = SymbolRegular.CheckmarkCircle20,
            Filled = true,
            FontSize = 20,
            Foreground = new SolidColorBrush(Color.FromRgb(26, 115, 232)),
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        Grid.SetColumn(checkIcon, 2);
        grid.Children.Add(checkIcon);

        cardBorder.Child = grid;

        cardBorder.MouseEnter += (_, _) =>
        {
            if (!IsAlbumSelected(album.Name))
                cardBorder.Background = new SolidColorBrush(Color.FromRgb(241, 245, 249));
        };
        cardBorder.MouseLeave += (_, _) => UpdateAlbumRowSelectionVisuals();

        cardBorder.MouseLeftButtonDown += (_, e) =>
        {
            AlbumNameTextBox.Text = album.Name;
            AlbumNameTextBox.CaretIndex = album.Name.Length;
            UpdateAlbumRowSelectionVisuals();

            // Nhấn đúp chuột vào 1 album có sẵn -> Thêm ngay lập tức!
            if (e.ClickCount == 2)
            {
                DialogResult = true;
                Close();
            }
        };

        _albumCardRows.Add((album, cardBorder, checkIcon));
        ExistingAlbumsCardsPanel.Children.Add(cardBorder);
    }

    private bool IsAlbumSelected(string albumName) =>
        string.Equals(AlbumNameTextBox.Text.Trim(), albumName.Trim(), StringComparison.OrdinalIgnoreCase);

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
        UpdatePlaceholder();
        UpdateAlbumRowSelectionVisuals();
        ValidateLive();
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
                ShowValidationError("Vui lòng chọn một album hoặc nhập tên album mới.");
                return false;
            }
            ClearValidationError();
            return false;
        }

        if (_disallowDuplicate && _forbiddenNames.Contains(trimmed))
        {
            ShowValidationError($"Album \"{trimmed}\" đã tồn tại — vui lòng chọn tên khác.");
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

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (!ValidateLive(showEmptyError: true))
        {
            AlbumNameTextBox.Focus();
            return;
        }

        DialogResult = true;
        Close();
    }
}
