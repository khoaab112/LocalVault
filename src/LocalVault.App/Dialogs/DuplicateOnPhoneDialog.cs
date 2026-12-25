using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalVault.Core.Models;
using ControlAppearance = Wpf.Ui.Controls.ControlAppearance;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;
using Button = Wpf.Ui.Controls.Button;

namespace LocalVault.App.Dialogs;

internal sealed class DuplicateOnPhoneDialog : Window
{
    readonly List<MediaItem> duplicates;
    readonly HashSet<long> removedIds = new();
    readonly Func<string?, BitmapSource?> thumbLoader;
    readonly bool dark;

    readonly WrapPanel gridPanel = new() { Orientation = Orientation.Horizontal };
    readonly TextBlock footerSummary = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
    readonly Button removeAllBtn;
    readonly Button restoreAllBtn;

    public HashSet<long> ConfirmedRemovedIds { get; private set; } = new();

    public DuplicateOnPhoneDialog(
        List<MediaItem> duplicates,
        Func<string?, BitmapSource?> thumbLoader,
        bool darkTheme)
    {
        this.duplicates = duplicates;
        this.thumbLoader = thumbLoader;
        this.dark = darkTheme;

        Title = $"Ảnh/video đã có trên điện thoại ({duplicates.Count:N0})";
        Width = 760;
        Height = Math.Min(640, SystemParameters.WorkArea.Height - 50);
        MinWidth = 540;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(dark ? Color.FromRgb(20, 23, 29) : Colors.White);
        Foreground = new SolidColorBrush(dark ? Color.FromRgb(241, 245, 249) : Color.FromRgb(15, 23, 42));

        var root = new DockPanel();

        // Top Header
        var headerBorder = new Border
        {
            Padding = new Thickness(22, 16, 22, 14),
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = new SolidColorBrush(dark ? Color.FromRgb(38, 43, 54) : Color.FromRgb(226, 232, 240))
        };
        var headerDock = new DockPanel();
        var topActions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
        DockPanel.SetDock(topActions, Dock.Right);

        restoreAllBtn = new Button
        {
            Content = "Khôi phục tất cả",
            Appearance = ControlAppearance.Secondary,
            Padding = new Thickness(12, 7, 12, 7),
            CornerRadius = new CornerRadius(9),
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 8, 0),
            Visibility = Visibility.Collapsed
        };
        restoreAllBtn.Click += (_, _) => { removedIds.Clear(); RenderGrid(); };
        topActions.Children.Add(restoreAllBtn);

        removeAllBtn = new Button
        {
            Content = "Xóa tất cả",
            Icon = new SymbolIcon(SymbolRegular.Delete20),
            Background = new SolidColorBrush(dark ? Color.FromRgb(49, 24, 29) : Color.FromRgb(254, 242, 242)),
            MouseOverBackground = new SolidColorBrush(dark ? Color.FromRgb(68, 30, 36) : Color.FromRgb(254, 226, 226)),
            BorderBrush = new SolidColorBrush(dark ? Color.FromRgb(105, 42, 49) : Color.FromRgb(254, 202, 202)),
            Foreground = new SolidColorBrush(dark ? Color.FromRgb(252, 165, 165) : Color.FromRgb(220, 38, 38)),
            Padding = new Thickness(13, 7, 13, 7),
            CornerRadius = new CornerRadius(9),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold
        };
        removeAllBtn.Click += (_, _) =>
        {
            foreach (var m in duplicates) removedIds.Add(m.Id);
            RenderGrid();
        };
        topActions.Children.Add(removeAllBtn);
        headerDock.Children.Add(topActions);

        var titleStack = new StackPanel();
        titleStack.Children.Add(new TextBlock
        {
            Text = $"Danh sách ảnh trùng trên điện thoại ({duplicates.Count:N0})",
            FontSize = 17.5,
            FontWeight = FontWeights.Bold
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = "Xóa các mục muốn bỏ khỏi lượt tải này (không xóa ảnh trong kho PC), sau đó bấm Xác nhận.",
            FontSize = 12.5,
            Foreground = new SolidColorBrush(dark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(100, 116, 139)),
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        headerDock.Children.Add(titleStack);
        headerBorder.Child = headerDock;
        DockPanel.SetDock(headerBorder, Dock.Top);
        root.Children.Add(headerBorder);

        // Footer
        var footerBorder = new Border
        {
            Padding = new Thickness(22, 13, 22, 15),
            BorderThickness = new Thickness(0, 1, 0, 0),
            BorderBrush = new SolidColorBrush(dark ? Color.FromRgb(38, 43, 54) : Color.FromRgb(226, 232, 240))
        };
        var footerDock = new DockPanel();
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(btns, Dock.Right);

        var cancelBtn = new Button
        {
            Content = "Đóng",
            Background = new SolidColorBrush(dark ? Color.FromRgb(38, 43, 54) : Color.FromRgb(241, 245, 249)),
            MouseOverBackground = new SolidColorBrush(dark ? Color.FromRgb(50, 56, 70) : Color.FromRgb(226, 232, 240)),
            BorderBrush = new SolidColorBrush(dark ? Color.FromRgb(58, 66, 82) : Color.FromRgb(203, 213, 225)),
            Foreground = new SolidColorBrush(dark ? Color.FromRgb(241, 245, 249) : Color.FromRgb(15, 23, 42)),
            Padding = new Thickness(18, 9, 18, 9),
            CornerRadius = new CornerRadius(9),
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 10, 0)
        };
        cancelBtn.Click += (_, _) => { DialogResult = false; Close(); };
        btns.Children.Add(cancelBtn);

        var confirmBtn = new Button
        {
            Content = "Xác nhận",
            Icon = new SymbolIcon(SymbolRegular.Checkmark20),
            Appearance = ControlAppearance.Primary,
            Background = new SolidColorBrush(Color.FromRgb(34, 197, 94)),
            MouseOverBackground = new SolidColorBrush(Color.FromRgb(22, 163, 74)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(20, 9, 20, 9),
            CornerRadius = new CornerRadius(9),
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold
        };
        confirmBtn.Click += (_, _) =>
        {
            ConfirmedRemovedIds = new HashSet<long>(removedIds);
            DialogResult = true;
            Close();
        };
        btns.Children.Add(confirmBtn);
        footerDock.Children.Add(btns);
        footerDock.Children.Add(footerSummary);
        footerBorder.Child = footerDock;
        DockPanel.SetDock(footerBorder, Dock.Bottom);
        root.Children.Add(footerBorder);

        // Scrollable Photo Grid
        var scroll = new ScrollViewer
        {
            Content = gridPanel,
            Padding = new Thickness(20, 16, 12, 16),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        root.Children.Add(scroll);

        Content = root;
        RenderGrid();
    }

    void RenderGrid()
    {
        gridPanel.Children.Clear();
        int remaining = 0;

        foreach (var item in duplicates)
        {
            bool isRemoved = removedIds.Contains(item.Id);
            if (!isRemoved) remaining++;

            var cardBorder = new Border
            {
                Width = 222,
                Height = 266,
                CornerRadius = new CornerRadius(12),
                Margin = new Thickness(0, 0, 14, 14),
                BorderThickness = new Thickness(isRemoved ? 2 : 1),
                BorderBrush = new SolidColorBrush(isRemoved
                    ? Color.FromRgb(220, 38, 38)
                    : (dark ? Color.FromRgb(48, 54, 68) : Color.FromRgb(203, 213, 225))),
                Background = new SolidColorBrush(dark ? Color.FromRgb(30, 34, 43) : Color.FromRgb(241, 245, 249)),
                ClipToBounds = true,
                ToolTip = string.IsNullOrWhiteSpace(item.OriginalFileName) ? $"#{item.Id}" : item.OriginalFileName
            };

            // Clip inner content cleanly to rounded corners
            var clipGrid = new Grid();
            clipGrid.Clip = new RectangleGeometry(new Rect(0, 0, 220, 264), 11, 11);

            // Photo / Video thumbnail
            var bmp = thumbLoader(item.ThumbnailRelativePath);
            if (bmp != null)
            {
                clipGrid.Children.Add(new Image
                {
                    Source = bmp,
                    Stretch = Stretch.UniformToFill,
                    Opacity = isRemoved ? 0.32 : 1.0
                });
            }
            else
            {
                clipGrid.Children.Add(new SymbolIcon(item.MediaType == MediaKind.Video ? SymbolRegular.Video24 : SymbolRegular.Image24)
                {
                    FontSize = 36,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Opacity = isRemoved ? 0.25 : 0.6
                });
            }

            // Video badge top-left if video
            if (item.MediaType == MediaKind.Video)
            {
                clipGrid.Children.Add(new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(10, 10, 0, 0),
                    Padding = new Thickness(7, 3, 7, 3),
                    CornerRadius = new CornerRadius(6),
                    Background = new SolidColorBrush(Color.FromArgb(185, 16, 19, 25)),
                    Child = new TextBlock { Text = "Video", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White }
                });
            }

            // Center badge if marked removed
            if (isRemoved)
            {
                clipGrid.Children.Add(new Border
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Padding = new Thickness(12, 5, 12, 5),
                    CornerRadius = new CornerRadius(8),
                    Background = new SolidColorBrush(Color.FromArgb(215, 185, 28, 28)),
                    Child = new TextBlock { Text = "Đã bỏ khỏi lượt tải", FontSize = 12, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White }
                });
            }

            // Top-right floating Trash / Undo button
            long mediaId = item.Id;
            var iconBtn = new Button
            {
                Width = 34,
                Height = 34,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(9),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 10, 10, 0),
                ToolTip = isRemoved ? "Hoàn tác" : "Bỏ khỏi lượt tải",
                Background = new SolidColorBrush(Color.FromArgb(185, 24, 27, 34)),
                MouseOverBackground = new SolidColorBrush(isRemoved ? Color.FromArgb(220, 37, 99, 235) : Color.FromArgb(225, 185, 28, 28)),
                BorderThickness = new Thickness(0),
                Content = new SymbolIcon(isRemoved ? SymbolRegular.ArrowUndo20 : SymbolRegular.Delete20)
                {
                    FontSize = 16,
                    Foreground = new SolidColorBrush(isRemoved ? Color.FromRgb(226, 232, 240) : Color.FromRgb(248, 113, 113))
                }
            };
            iconBtn.Click += (_, _) =>
            {
                if (!removedIds.Remove(mediaId)) removedIds.Add(mediaId);
                RenderGrid();
            };
            clipGrid.Children.Add(iconBtn);

            // Bottom dark translucent info bar: "25/12/2026 15:55  ·  1.2 MB"
            string dateLabel = item.DateTakenUtc.HasValue
                ? item.DateTakenUtc.Value.ToLocalTime().ToString("dd/MM/yyyy HH:mm")
                : (string.IsNullOrWhiteSpace(item.OriginalFileName) ? $"#{item.Id}" : item.OriginalFileName);
            var bottomBar = new Border
            {
                VerticalAlignment = VerticalAlignment.Bottom,
                Padding = new Thickness(11, 8, 11, 8),
                Background = new SolidColorBrush(Color.FromArgb(205, 18, 21, 28)),
                Child = new TextBlock
                {
                    Text = $"{dateLabel}  ·  {FormatSize(item.FileSize)}",
                    FontSize = 12,
                    FontWeight = FontWeights.Medium,
                    Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                    TextTrimming = TextTrimming.CharacterEllipsis
                }
            };
            clipGrid.Children.Add(bottomBar);

            cardBorder.Child = clipGrid;
            gridPanel.Children.Add(cardBorder);
        }

        restoreAllBtn.Visibility = removedIds.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        removeAllBtn.IsEnabled = remaining > 0;
        footerSummary.Foreground = new SolidColorBrush(dark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(71, 85, 105));
        footerSummary.Text = removedIds.Count == 0
            ? $"Giữ nguyên {duplicates.Count:N0} mục trùng"
            : $"Sẽ bỏ {removedIds.Count:N0} mục · Còn {remaining:N0} mục trùng";
    }

    static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024 * 1024):N2} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024d * 1024):N1} MB";
        if (bytes >= 1024L) return $"{bytes / 1024d:N1} KB";
        return $"{bytes:N0} B";
    }
}
