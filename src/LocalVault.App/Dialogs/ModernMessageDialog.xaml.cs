using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace LocalVault.App.Dialogs;

public enum ModernDialogKind
{
    Question,
    Info,
    Success,
    Warning,
    Danger
}

public sealed record ModernDialogBullet(SymbolRegular Icon, Color IconColor, string Text);

public partial class ModernMessageDialog : Window
{
    private readonly bool _isDanger;

    public ModernMessageDialog(
        string title,
        string headline,
        ModernDialogKind kind = ModernDialogKind.Question,
        IReadOnlyList<ModernDialogBullet>? bullets = null,
        string? subtitle = null,
        string confirmText = "Xác nhận",
        string? cancelText = "Hủy",
        string? warningFootnote = null)
    {
        InitializeComponent();
        _isDanger = kind == ModernDialogKind.Danger;

        Title = title;
        TitleText.Text = title;
        HeadlineText.Text = headline;
        BtnConfirm.Content = confirmText;

        if (string.IsNullOrWhiteSpace(cancelText))
        {
            BtnCancel.Visibility = Visibility.Collapsed;
        }
        else
        {
            BtnCancel.Content = cancelText;
            BtnCancel.Visibility = Visibility.Visible;
        }

        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            SubtitleText.Text = subtitle;
            SubtitleText.Visibility = Visibility.Visible;
        }

        if (!string.IsNullOrWhiteSpace(warningFootnote))
        {
            FootnoteText.Text = warningFootnote;
            FootnotePanel.Visibility = Visibility.Visible;
        }

        ApplyIconKind(kind);

        if (bullets is { Count: > 0 })
        {
            BulletsCard.Visibility = Visibility.Visible;
            for (int i = 0; i < bullets.Count; i++)
            {
                var b = bullets[i];
                var row = new Grid
                {
                    Margin = i < bullets.Count - 1 ? new Thickness(0, 0, 0, 9) : new Thickness(0)
                };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var icon = new SymbolIcon
                {
                    Symbol = b.Icon,
                    FontSize = 15,
                    Foreground = new SolidColorBrush(b.IconColor),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, 2, 0, 0)
                };
                Grid.SetColumn(icon, 0);
                row.Children.Add(icon);

                var txt = new TextBlock
                {
                    Text = b.Text,
                    FontSize = 13,
                    Opacity = 0.86,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 19,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(txt, 1);
                row.Children.Add(txt);

                BulletsStack.Children.Add(row);
            }
        }
    }

    private void ApplyIconKind(ModernDialogKind kind)
    {
        IconCircle.Visibility = Visibility.Visible;
        IconDangerTriangle.Visibility = Visibility.Collapsed;

        switch (kind)
        {
            case ModernDialogKind.Question:
                IconGradTop.Color = Color.FromRgb(59, 130, 246);
                IconGradBottom.Color = Color.FromRgb(29, 78, 216);
                IconGlyphText.Text = "?";
                IconGlyphText.Visibility = Visibility.Visible;
                IconSymbol.Visibility = Visibility.Collapsed;
                break;

            case ModernDialogKind.Info:
                IconGradTop.Color = Color.FromRgb(59, 130, 246);
                IconGradBottom.Color = Color.FromRgb(37, 99, 235);
                IconGlyphText.Text = "i";
                IconGlyphText.Visibility = Visibility.Visible;
                IconSymbol.Visibility = Visibility.Collapsed;
                break;

            case ModernDialogKind.Success:
                IconGradTop.Color = Color.FromRgb(34, 197, 94);
                IconGradBottom.Color = Color.FromRgb(21, 128, 61);
                IconGlyphText.Visibility = Visibility.Collapsed;
                IconSymbol.Symbol = SymbolRegular.Checkmark20;
                IconSymbol.Visibility = Visibility.Visible;
                break;

            case ModernDialogKind.Warning:
                IconGradTop.Color = Color.FromRgb(245, 158, 11);
                IconGradBottom.Color = Color.FromRgb(217, 119, 6);
                IconGlyphText.Text = "!";
                IconGlyphText.Visibility = Visibility.Visible;
                IconSymbol.Visibility = Visibility.Collapsed;
                break;

            case ModernDialogKind.Danger:
                IconCircle.Visibility = Visibility.Collapsed;
                IconDangerTriangle.Visibility = Visibility.Visible;
                BtnConfirm.Appearance = ControlAppearance.Danger;
                BtnConfirm.Background = new SolidColorBrush(Color.FromRgb(220, 38, 38));
                BtnConfirm.MouseOverBackground = new SolidColorBrush(Color.FromRgb(185, 28, 28));
                BtnConfirm.PressedBackground = new SolidColorBrush(Color.FromRgb(153, 27, 27));
                BtnConfirm.Foreground = Brushes.White;
                break;
        }
    }

    public static bool ShowConfirm(
        Window? owner,
        string title,
        string headline,
        IReadOnlyList<ModernDialogBullet>? bullets = null,
        ModernDialogKind kind = ModernDialogKind.Question,
        string confirmText = "Xác nhận",
        string cancelText = "Hủy",
        string? subtitle = null,
        string? warningFootnote = null)
    {
        var dlg = new ModernMessageDialog(title, headline, kind, bullets, subtitle, confirmText, cancelText, warningFootnote);
        if (owner is not null)
            dlg.Owner = owner;
        return dlg.ShowDialog() == true;
    }

    public static void ShowInfo(
        Window? owner,
        string title,
        string headline,
        IReadOnlyList<ModernDialogBullet>? bullets = null,
        ModernDialogKind kind = ModernDialogKind.Info,
        string okText = "Đóng",
        string? subtitle = null)
    {
        var dlg = new ModernMessageDialog(title, headline, kind, bullets, subtitle, confirmText: okText, cancelText: null);
        if (owner is not null)
            dlg.Owner = owner;
        dlg.ShowDialog();
    }

    public static void ShowError(Window? owner, string message, string title = "LocalVault")
    {
        ShowInfo(owner, title, message, kind: ModernDialogKind.Warning, okText: "Đóng");
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }
        }
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            DialogResult = false;
            Close();
        }
        else if (e.Key == Key.Enter && !_isDanger)
        {
            DialogResult = true;
            Close();
        }
    }
}
