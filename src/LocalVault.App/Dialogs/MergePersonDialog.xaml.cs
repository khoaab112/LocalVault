using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LocalVault.App.Localization;
using LocalVault.Core.Models;

namespace LocalVault.App.Dialogs;

public partial class MergePersonDialog : Window
{
    private sealed record RowVisual(
        PersonGroup Person,
        Border RowBorder,
        Ellipse RadioOuter,
        Ellipse RadioInner,
        Border PickButtonBadge);

    private readonly List<PersonGroup> _allCandidates;
    private readonly Func<string?, BitmapImage?> _avatarLoader;
    private readonly List<RowVisual> _rows = new();

    public PersonGroup? SelectedTarget { get; private set; }

    public MergePersonDialog(
        PersonGroup sourcePerson,
        IReadOnlyList<PersonGroup> candidates,
        Func<string?, BitmapImage?> avatarLoader)
    {
        InitializeComponent();

        _allCandidates = candidates.ToList();
        _avatarLoader = avatarLoader;

        TitleText.Text = Strings.T($"Gộp \"{sourcePerson.DisplayName}\" vào...", $"Merge \"{sourcePerson.DisplayName}\" into...");
        SubtitleText.Text = Strings.T(
            $"Chọn người cần gộp toàn bộ {sourcePerson.MediaCount} mục của \"{sourcePerson.DisplayName}\" vào:",
            $"Select destination person to merge all {sourcePerson.MediaCount} item(s) of \"{sourcePerson.DisplayName}\" into:");
        SearchPlaceholder.Text = Strings.T("Tìm kiếm theo tên hoặc mã người...", "Search by name or person ID...");
        FooterHintText.Text = Strings.T("Lưu ý: Hành động này không thể hoàn tác.", "Note: This action cannot be undone.");
        BtnCancel.Content = Strings.T("Hủy", "Cancel");
        BtnConfirm.Content = Strings.T("Xác nhận gộp", "Confirm merge");

        RebuildList(string.Empty);
    }

    private void RebuildList(string filter)
    {
        CandidatesListPanel.Children.Clear();
        _rows.Clear();

        string q = filter.Trim();
        var filtered = string.IsNullOrEmpty(q)
            ? _allCandidates
            : _allCandidates.Where(p =>
                p.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                p.Id.ToString().Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();

        if (filtered.Count == 0)
        {
            CandidatesListPanel.Children.Add(new TextBlock
            {
                Text = Strings.T("Không tìm thấy người nào khớp từ khóa.", "No matching people found."),
                FontSize = 13,
                Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139)),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 28, 0, 0)
            });
            return;
        }

        foreach (var cand in filtered)
        {
            var captured = cand;
            var rowBorder = new Border
            {
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 0, 0, 7),
                Cursor = Cursors.Hand
            };

            var rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Radio
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Avatar
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // Name
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Count pill
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Pick pill

            // Radio circle
            var radioHost = new Grid { Width = 18, Height = 18, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            var radioOuter = new Ellipse
            {
                Width = 18,
                Height = 18,
                Stroke = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                StrokeThickness = 1.6,
                Fill = Brushes.White
            };
            var radioInner = new Ellipse
            {
                Width = 9,
                Height = 9,
                Fill = new SolidColorBrush(Color.FromRgb(26, 115, 232)),
                Visibility = Visibility.Collapsed,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            radioHost.Children.Add(radioOuter);
            radioHost.Children.Add(radioInner);
            Grid.SetColumn(radioHost, 0);
            rowGrid.Children.Add(radioHost);

            // Circular Avatar
            var av = new Ellipse
            {
                Width = 36,
                Height = 36,
                Margin = new Thickness(0, 0, 12, 0),
                Stroke = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                StrokeThickness = 1
            };
            var bmp = _avatarLoader(cand.CoverAvatarRelativePath);
            av.Fill = bmp is not null
                ? new ImageBrush(bmp) { Stretch = Stretch.UniformToFill }
                : new SolidColorBrush(Color.FromRgb(226, 232, 240));
            Grid.SetColumn(av, 1);
            rowGrid.Children.Add(av);

            // Name
            string nameText = cand.IsHidden ? $"{cand.DisplayName} (Đã ẩn)" : cand.DisplayName;
            var nameBlock = new TextBlock
            {
                Text = nameText,
                FontSize = 13.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42)),
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(nameBlock, 2);
            rowGrid.Children.Add(nameBlock);

            // Count Pill
            var countPill = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(241, 245, 249)),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = Strings.T($"{cand.MediaCount} mục", $"{cand.MediaCount} items"),
                    FontSize = 11.5,
                    Foreground = new SolidColorBrush(Color.FromRgb(71, 85, 105)),
                    FontWeight = FontWeights.Medium
                }
            };
            Grid.SetColumn(countPill, 3);
            rowGrid.Children.Add(countPill);

            // Hover/Active "Chọn" pill button
            var pickBadge = new Border
            {
                Background = Brushes.White,
                BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed,
                Child = new TextBlock
                {
                    Text = Strings.T("Chọn", "Select"),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59))
                }
            };
            Grid.SetColumn(pickBadge, 4);
            rowGrid.Children.Add(pickBadge);

            rowBorder.Child = rowGrid;

            var visual = new RowVisual(captured, rowBorder, radioOuter, radioInner, pickBadge);
            _rows.Add(visual);

            rowBorder.MouseEnter += (_, _) =>
            {
                if (SelectedTarget?.Id != captured.Id)
                {
                    rowBorder.Background = new SolidColorBrush(Color.FromRgb(248, 250, 252));
                    rowBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(147, 197, 253));
                    pickBadge.Visibility = Visibility.Visible;
                }
            };
            rowBorder.MouseLeave += (_, _) =>
            {
                if (SelectedTarget?.Id != captured.Id)
                {
                    rowBorder.Background = Brushes.White;
                    rowBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240));
                    pickBadge.Visibility = Visibility.Collapsed;
                }
            };
            rowBorder.MouseLeftButtonDown += (_, ev) =>
            {
                SelectCandidate(captured);
                if (ev.ClickCount == 2)
                {
                    DialogResult = true;
                    Close();
                }
            };

            CandidatesListPanel.Children.Add(rowBorder);
        }

        UpdateSelectionVisuals();
    }

    private void SelectCandidate(PersonGroup person)
    {
        SelectedTarget = person;
        BtnConfirm.IsEnabled = true;
        UpdateSelectionVisuals();
    }

    private void UpdateSelectionVisuals()
    {
        foreach (var r in _rows)
        {
            bool sel = SelectedTarget?.Id == r.Person.Id;
            r.RowBorder.Background = sel
                ? new SolidColorBrush(Color.FromRgb(239, 246, 255))
                : Brushes.White;
            r.RowBorder.BorderBrush = sel
                ? new SolidColorBrush(Color.FromRgb(26, 115, 232))
                : new SolidColorBrush(Color.FromRgb(226, 232, 240));
            r.RadioOuter.Stroke = sel
                ? new SolidColorBrush(Color.FromRgb(26, 115, 232))
                : new SolidColorBrush(Color.FromRgb(203, 213, 225));
            r.RadioInner.Visibility = sel ? Visibility.Visible : Visibility.Collapsed;
            r.PickButtonBadge.Visibility = sel ? Visibility.Visible : Visibility.Collapsed;
            if (sel)
            {
                r.PickButtonBadge.Background = new SolidColorBrush(Color.FromRgb(26, 115, 232));
                r.PickButtonBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(26, 115, 232));
                if (r.PickButtonBadge.Child is TextBlock tb)
                {
                    tb.Text = Strings.T("Đã chọn", "Selected");
                    tb.Foreground = Brushes.White;
                }
            }
            else
            {
                r.PickButtonBadge.Background = Brushes.White;
                r.PickButtonBadge.BorderBrush = new SolidColorBrush(Color.FromRgb(203, 213, 225));
                if (r.PickButtonBadge.Child is TextBlock tb)
                {
                    tb.Text = Strings.T("Chọn", "Select");
                    tb.Foreground = new SolidColorBrush(Color.FromRgb(30, 41, 59));
                }
            }
        }
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchTextBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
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
        if (SelectedTarget is null) return;
        DialogResult = true;
        Close();
    }
}
