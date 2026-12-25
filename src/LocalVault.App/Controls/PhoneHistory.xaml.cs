using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LocalVault.App.Dialogs;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;
using ControlAppearance = Wpf.Ui.Controls.ControlAppearance;
using Entry = LocalVault.Core.Sync.PhoneStore.ActivityEntry;
using Button = Wpf.Ui.Controls.Button;

namespace LocalVault.App.Controls;

public partial class PhoneHistory : UserControl
{
    readonly Func<Entry[]> read;
    readonly Action<long> clear;
    Entry[] rows = [];
    Entry? error;
    int filter;
    DateTime today;

    sealed record Row(Entry? Entry, string Day, string Clock = "", string Category = "",
        string State = "", SymbolRegular Icon = SymbolRegular.Info16, Brush? Tint = null, Brush? Fill = null);

    public PhoneHistory(Func<Entry[]> read, Action<long> clear)
    {
        this.read = read;
        this.clear = clear;
        InitializeComponent();
        foreach (var title in new[] { "Tất cả", "Đối chiếu & Sao lưu", "Hệ thống", "Lỗi & Cảnh báo" })
        {
            int index = Filters.Children.Count;
            var button = new Button { Content = title, FontSize = 13, Height = 32,
                Padding = new Thickness(10,0,10,0), CornerRadius = new CornerRadius(5),
                BorderThickness = new Thickness(0) };
            button.Click += (_,_) => { filter = index; Draw(); };
            Filters.Children.Add(button);
        }
        Search.TextChanged += (_,_) => Draw();
        DateFilter.SelectedDatesChanged += (_,_) =>
        {
            CalendarPopup.IsOpen = false;
            ChooseDay.Content = DateFilter.SelectedDate?.ToString("dd/MM/yyyy") ?? "Chọn ngày";
            Draw();
        };
    }

    public void Reload()
    {
        var next = read();
        if (today == DateTime.Today && next.SequenceEqual(rows)) return;
        rows = next;
        today = DateTime.Today;
        Count.Text = $"{rows.Length:N0} sự kiện";
        ((Button)Filters.Children[3]).Content = $"Lỗi & Cảnh báo ({rows.Count(e => e.Error)})";
        error = rows.FirstOrDefault(e => e.Error);
        Warning.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        ErrorText.Text = error == null ? "" : $"Lỗi gần nhất  {error.Time} — {FormatFriendlyError(error.Message)}";
        Draw();
    }

    void FitToolbar(object sender, SizeChangedEventArgs e)
    {
        // Measure both groups at their natural widths before docking them.
        Segments.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        Actions.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        bool wrap = e.NewSize.Width < Segments.DesiredSize.Width + Actions.DesiredSize.Width + 12;
        DockPanel.SetDock(Segments, wrap ? Dock.Top : Dock.Left);
        Actions.HorizontalAlignment = wrap ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        DockPanel.SetDock(Actions, wrap ? Dock.Top : Dock.Right);
        Actions.Margin = new Thickness(0,wrap ? 8 : 0,0,0);
    }

    void AlignColumns(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is ScrollViewer viewer && viewer.ViewportWidth > 0)
            Header.Margin = new Thickness(10,0,10 + Math.Max(0, Events.ActualWidth - viewer.ViewportWidth),0);
    }

    void Draw()
    {
        for (int i = 0; i < Filters.Children.Count; i++)
        {
            var button = (Button)Filters.Children[i];
            button.Appearance = i == filter ? ControlAppearance.Primary : ControlAppearance.Transparent;
        }
        var data = new List<Row>();
        var selected = DateFilter.SelectedDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string? lastDay = null;
        int count = 0;
        bool dark = Foreground is SolidColorBrush brush && brush.Color.R > 128;
        foreach (var entry in rows)
        {
            string message = entry.Message;
            bool Has(string part) => message.Contains(part, StringComparison.OrdinalIgnoreCase);
            bool system = Has("ghép") || Has("khôi phục") || Has("thu hồi");
            int type = entry.Error ? 3 : system ? 2 : 1;
            if ((filter != 0 && filter != type) || !Has(Search.Text) ||
                (selected != null && !entry.Time.StartsWith(selected, StringComparison.Ordinal))) continue;

            bool valid = DateTime.TryParseExact(entry.Time, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time);
            string day = !valid ? "Không rõ ngày" : (time.Date == today ? "Hôm nay — " :
                time.Date == today.AddDays(-1) ? "Hôm qua — " : "") + time.ToString("dd/MM/yyyy");
            if (day != lastDay)
            {
                data.Add(new Row(null, day));
                lastDay = day;
            }
            bool compare = Has("đối chiếu");
            string category = entry.Error ? "Lỗi" : system ? "Hệ thống" : compare ? "Đối chiếu" : "Sao lưu";
            var blue = dark ? Colors.DeepSkyBlue : Colors.RoyalBlue;
            var green = dark ? Colors.MediumAquamarine : Colors.Teal;
            var (state, icon, color) = entry.Error ? ("Lỗi", SymbolRegular.Warning16, dark ? Colors.Salmon : Colors.Firebrick)
                : Has("tạm dừng") ? ("Tạm dừng", SymbolRegular.PauseCircle20, dark ? Colors.Orange : Colors.SaddleBrown)
                : compare ? ("Đối chiếu", SymbolRegular.ArrowSwap20, blue)
                : system ? ("Thiết bị", SymbolRegular.Desktop16, green)
                : Has("đã sao lưu") ? ("Hoàn tất", SymbolRegular.CheckmarkCircle16, green)
                : ("Thông tin", SymbolRegular.Info16, blue);
            data.Add(new Row(entry with { Message = FormatFriendlyError(entry.Message) }, day, valid ? time.ToString("HH:mm:ss") : entry.Time, category,
                state, icon, new SolidColorBrush(color), new SolidColorBrush(Color.FromArgb(34,color.R,color.G,color.B))));
            count++;
        }
        Events.ItemsSource = data;
        Footer.Text = count == rows.Length ? $"Hiển thị {count:N0} sự kiện" : $"Hiển thị {count:N0} / {rows.Length:N0} sự kiện";
    }

    void ShowCalendar(object sender, RoutedEventArgs e) => CalendarPopup.IsOpen = true;
    void ResetFilters(object sender, RoutedEventArgs e)
    {
        filter = 0;
        Search.Clear();
        DateFilter.SelectedDate = null;
        Draw();
    }
    internal static string FormatFriendlyError(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return message;
        if (message.Contains("Attempted to perform an unauthorized operation", StringComparison.OrdinalIgnoreCase))
            return "Không đủ quyền truy cập thao tác này (Windows từ chối quyền ghi/đọc). Hãy kiểm tra quyền truy cập thư mục kho hoặc thử kết nối lại.";
        if (message.Contains("Access to the path", StringComparison.OrdinalIgnoreCase) && message.Contains("is denied", StringComparison.OrdinalIgnoreCase))
            return "Không có quyền truy cập tệp hoặc thư mục (Access denied). Hãy kiểm tra quyền ghi của ổ đĩa kho.";
        if (message.Contains("The process cannot access the file", StringComparison.OrdinalIgnoreCase))
            return "Tệp đang được chương trình khác sử dụng nên chưa thể đọc/ghi.";
        if (message.Contains("The operation was canceled", StringComparison.OrdinalIgnoreCase) || message.Contains("A task was canceled", StringComparison.OrdinalIgnoreCase))
            return "Thao tác đã bị hủy hoặc hết thời gian chờ kết nối.";
        if (message.Contains("No such host is known", StringComparison.OrdinalIgnoreCase) || message.Contains("A connection attempt failed", StringComparison.OrdinalIgnoreCase))
            return "Không thể kết nối tới điện thoại. Hãy kiểm tra mạng Wi-Fi hoặc cáp USB.";
        return message;
    }

    void Details(Entry entry) => ModernMessageDialog.ShowInfo(
        Window.GetWindow(this),
        title: "Chi tiết hoạt động",
        headline: FormatFriendlyError(entry.Message),
        subtitle: $"Thời gian: {entry.Time}",
        kind: entry.Error ? ModernDialogKind.Warning : ModernDialogKind.Info,
        okText: "Đóng");
    void ShowError(object sender, RoutedEventArgs e) { if (error != null) Details(error); }
    void ShowDetails(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is FrameworkElement { DataContext: Row { Entry: { } entry } }) Details(entry);
    }
    void ClearHistory(object sender, RoutedEventArgs e)
    {
        if (rows.Length == 0) return;
        long through = rows[0].Id;
        var owner = Window.GetWindow(this);
        if (!ModernMessageDialog.ShowConfirm(
            owner,
            title: "Xóa lịch sử",
            headline: "Xóa lịch sử hoạt động của thiết bị này?",
            subtitle: "Ảnh và tiến độ sao lưu sẽ được giữ nguyên.",
            kind: ModernDialogKind.Warning,
            confirmText: "Xóa lịch sử",
            cancelText: "Hủy")) return;
        try { clear(through); Reload(); }
        catch (Exception ex) { ModernMessageDialog.ShowError(owner, FormatFriendlyError(ex.Message), "Xóa lịch sử"); }
    }
}
