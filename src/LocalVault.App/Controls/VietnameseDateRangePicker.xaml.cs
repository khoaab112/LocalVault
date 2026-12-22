using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace LocalVault.App.Controls;

public partial class VietnameseDateRangePicker : UserControl
{
    private static readonly string[] ViWeekdays = { "CN", "T2", "T3", "T4", "T5", "T6", "T7" };
    private static readonly string[] EnWeekdays = { "Su", "Mo", "Tu", "We", "Th", "Fr", "Sa" };

    private static readonly Brush AccentBrush = CreateFrozen(Color.FromRgb(26, 115, 232));
    private static readonly Brush RangeBgLightBrush = CreateFrozen(Color.FromArgb(46, 26, 115, 232));
    private static readonly Brush RangeBgHoverBrush = CreateFrozen(Color.FromArgb(26, 26, 115, 232));
    private static readonly Brush WhiteBrush = CreateFrozen(Colors.White);

    private DateTime _minDate = new(2020, 1, 1);
    private DateTime _maxDate = DateTime.Today;
    private DateTime _startDate = DateTime.Today.AddMonths(-1);
    private DateTime _endDate = DateTime.Today;
    private DateTime _leftDisplayMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private DateTime _rightDisplayMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private bool _suppressComboEvents;
    private bool _isEnglish;

    public event Action<DateTime, DateTime>? RangeChanged;

    public DateTime StartDate => _startDate;
    public DateTime EndDate => _endDate;
    public bool IsExpanded => CalendarPopupPanel.Visibility == Visibility.Visible;

    public VietnameseDateRangePicker()
    {
        InitializeComponent();
        BuildWeekdayHeaders();
        RebuildYearAndMonthCombos();
        RenderAll();
    }

    public void SetLanguage(bool isEnglish)
    {
        _isEnglish = isEnglish;
        LblFromTitle.Text = isEnglish ? "FROM DATE" : "TỪ NGÀY";
        LblToTitle.Text = isEnglish ? "TO DATE" : "ĐẾN NGÀY";
        BtnPrevMonth.ToolTip = isEnglish ? "Previous month" : "Tháng trước";
        BtnNextMonth.ToolTip = isEnglish ? "Next month" : "Tháng sau";
        BuildWeekdayHeaders();
        RebuildYearAndMonthCombos();
        RenderAll();
    }

    public void SetDataBounds(DateTime minDate, DateTime maxDate)
    {
        minDate = minDate.Date;
        maxDate = maxDate.Date;
        if (maxDate < minDate)
            maxDate = minDate;

        _minDate = minDate;
        _maxDate = maxDate;

        _startDate = ClampDate(_startDate);
        _endDate = ClampDate(_endDate);
        if (_endDate < _startDate)
            _endDate = _startDate;

        _leftDisplayMonth = new DateTime(_startDate.Year, _startDate.Month, 1);
        _rightDisplayMonth = new DateTime(_endDate.Year, _endDate.Month, 1);

        RebuildYearAndMonthCombos();
        RenderAll();
    }

    public void SetSelectedRange(DateTime start, DateTime end, bool raiseEvent = false)
    {
        _startDate = ClampDate(start.Date);
        _endDate = ClampDate(end.Date);
        if (_endDate < _startDate)
            (_startDate, _endDate) = (_endDate, _startDate);

        _leftDisplayMonth = new DateTime(_startDate.Year, _startDate.Month, 1);
        _rightDisplayMonth = new DateTime(_endDate.Year, _endDate.Month, 1);

        RebuildYearAndMonthCombos();
        RenderAll();
        if (raiseEvent)
            RangeChanged?.Invoke(_startDate, _endDate);
    }

    public void SetExpanded(bool expanded)
    {
        CalendarPopupPanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        ChevronIcon.Symbol = expanded ? SymbolRegular.ChevronUp20 : SymbolRegular.ChevronDown20;
    }

    private void OnHeaderToggleClick(object sender, MouseButtonEventArgs e)
    {
        if (!IsEnabled)
            return;
        SetExpanded(!IsExpanded);
    }

    private DateTime ClampDate(DateTime d)
    {
        if (d < _minDate) return _minDate;
        if (d > _maxDate) return _maxDate;
        return d;
    }

    private DateTime ClampToMonth(DateTime targetMonthFirst, int preferredDay)
    {
        int maxDay = DateTime.DaysInMonth(targetMonthFirst.Year, targetMonthFirst.Month);
        var candidate = new DateTime(targetMonthFirst.Year, targetMonthFirst.Month, Math.Clamp(preferredDay, 1, maxDay));
        return ClampDate(candidate);
    }

    private void BuildWeekdayHeaders()
    {
        var names = _isEnglish ? EnWeekdays : ViWeekdays;
        FillWeekdays(LeftWeekdaysGrid, names);
        FillWeekdays(RightWeekdaysGrid, names);
    }

    private static void FillWeekdays(System.Windows.Controls.Primitives.UniformGrid grid, string[] names)
    {
        grid.Children.Clear();
        foreach (string n in names)
        {
            grid.Children.Add(new TextBlock
            {
                Text = n,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Opacity = 0.56,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 2, 0, 2)
            });
        }
    }

    private sealed record IntChoice(int Value, string Label)
    {
        public override string ToString() => Label;
    }

    private void RebuildYearAndMonthCombos()
    {
        _suppressComboEvents = true;
        try
        {
            // Khóa chặt quan hệ: Tháng/Năm bắt đầu <= Tháng/Năm kết thúc!
            var minMonth = new DateTime(_minDate.Year, _minDate.Month, 1);
            var maxMonth = new DateTime(_maxDate.Year, _maxDate.Month, 1);

            if (_leftDisplayMonth < minMonth) _leftDisplayMonth = minMonth;
            if (_leftDisplayMonth > maxMonth) _leftDisplayMonth = maxMonth;
            if (_rightDisplayMonth < _leftDisplayMonth) _rightDisplayMonth = _leftDisplayMonth;
            if (_rightDisplayMonth > maxMonth) _rightDisplayMonth = maxMonth;

            // Left (Từ ngày): năm trong [_minDate.Year .. _maxDate.Year]
            var leftYears = Enumerable.Range(_minDate.Year, Math.Max(1, _maxDate.Year - _minDate.Year + 1))
                .Select(y => new IntChoice(y, y.ToString()))
                .ToList();
            int leftYear = Math.Clamp(_leftDisplayMonth.Year, _minDate.Year, _maxDate.Year);
            LeftYearCombo.ItemsSource = leftYears;
            LeftYearCombo.SelectedItem = leftYears.FirstOrDefault(x => x.Value == leftYear) ?? leftYears[0];
            _leftDisplayMonth = RebuildMonthCombo(LeftMonthCombo, leftYear, _leftDisplayMonth.Month, _minDate, _maxDate);

            // Right (Đến ngày): chỉ cho chọn từ [_leftDisplayMonth .. _maxDate] -> TUYỆT ĐỐI không thể chọn nhỏ hơn Từ ngày!
            var rightMinDate = new DateTime(_leftDisplayMonth.Year, _leftDisplayMonth.Month, 1);
            if (rightMinDate < _minDate) rightMinDate = _minDate;

            var rightYears = Enumerable.Range(rightMinDate.Year, Math.Max(1, _maxDate.Year - rightMinDate.Year + 1))
                .Select(y => new IntChoice(y, y.ToString()))
                .ToList();
            int rightYear = Math.Clamp(_rightDisplayMonth.Year, rightMinDate.Year, _maxDate.Year);
            RightYearCombo.ItemsSource = rightYears;
            RightYearCombo.SelectedItem = rightYears.FirstOrDefault(x => x.Value == rightYear) ?? rightYears[^1];
            _rightDisplayMonth = RebuildMonthCombo(RightMonthCombo, rightYear, _rightDisplayMonth.Month, rightMinDate, _maxDate);
        }
        finally
        {
            _suppressComboEvents = false;
        }
    }

    private DateTime RebuildMonthCombo(ComboBox monthCombo, int year, int desiredMonth, DateTime boundMin, DateTime boundMax)
    {
        int mStart = year == boundMin.Year ? boundMin.Month : 1;
        int mEnd = year == boundMax.Year ? boundMax.Month : 12;
        int clampedMonth = Math.Clamp(desiredMonth, mStart, mEnd);

        var months = Enumerable.Range(mStart, Math.Max(1, mEnd - mStart + 1))
            .Select(m => new IntChoice(
                m,
                _isEnglish ? new DateTime(year, m, 1).ToString("MMM") : $"Tháng {m}"))
            .ToList();

        monthCombo.ItemsSource = months;
        monthCombo.SelectedItem = months.FirstOrDefault(x => x.Value == clampedMonth) ?? months[0];
        return new DateTime(year, clampedMonth, 1);
    }

    private void ApplyLeftMonthChange(DateTime newLeftMonth)
    {
        _leftDisplayMonth = newLeftMonth;
        _startDate = ClampToMonth(newLeftMonth, _startDate.Day);

        // Nếu Từ ngày vượt quá Đến ngày -> tự đẩy Đến ngày lên bằng Từ ngày
        if (_endDate < _startDate)
        {
            _endDate = _startDate;
            _rightDisplayMonth = new DateTime(_endDate.Year, _endDate.Month, 1);
        }

        RebuildYearAndMonthCombos();
        RenderAll();
        RangeChanged?.Invoke(_startDate, _endDate);
    }

    private void ApplyRightMonthChange(DateTime newRightMonth)
    {
        if (newRightMonth < _leftDisplayMonth)
            newRightMonth = _leftDisplayMonth;

        _rightDisplayMonth = newRightMonth;
        _endDate = ClampToMonth(newRightMonth, _endDate.Day);

        if (_endDate < _startDate)
            _endDate = _startDate;

        RebuildYearAndMonthCombos();
        RenderAll();
        RangeChanged?.Invoke(_startDate, _endDate);
    }

    private void OnLeftYearComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents || LeftYearCombo.SelectedItem is not IntChoice yChoice)
            return;

        int mStart = yChoice.Value == _minDate.Year ? _minDate.Month : 1;
        int mEnd = yChoice.Value == _maxDate.Year ? _maxDate.Month : 12;
        int clampedMonth = Math.Clamp(_leftDisplayMonth.Month, mStart, mEnd);
        ApplyLeftMonthChange(new DateTime(yChoice.Value, clampedMonth, 1));
    }

    private void OnLeftMonthComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents || LeftMonthCombo.SelectedItem is not IntChoice mChoice)
            return;

        int year = (LeftYearCombo.SelectedItem as IntChoice)?.Value ?? _leftDisplayMonth.Year;
        ApplyLeftMonthChange(new DateTime(year, mChoice.Value, 1));
    }

    private void OnRightYearComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents || RightYearCombo.SelectedItem is not IntChoice yChoice)
            return;

        var rightMin = new DateTime(_leftDisplayMonth.Year, _leftDisplayMonth.Month, 1);
        int mStart = yChoice.Value == rightMin.Year ? rightMin.Month : 1;
        int mEnd = yChoice.Value == _maxDate.Year ? _maxDate.Month : 12;
        int clampedMonth = Math.Clamp(_rightDisplayMonth.Month, mStart, mEnd);
        ApplyRightMonthChange(new DateTime(yChoice.Value, clampedMonth, 1));
    }

    private void OnRightMonthComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressComboEvents || RightMonthCombo.SelectedItem is not IntChoice mChoice)
            return;

        int year = (RightYearCombo.SelectedItem as IntChoice)?.Value ?? _rightDisplayMonth.Year;
        ApplyRightMonthChange(new DateTime(year, mChoice.Value, 1));
    }

    private void OnPrevMonthClick(object sender, RoutedEventArgs e)
    {
        var minMonth = new DateTime(_minDate.Year, _minDate.Month, 1);
        var prev = _leftDisplayMonth.AddMonths(-1);
        if (prev < minMonth)
            return;

        ApplyLeftMonthChange(prev);
    }

    private void OnNextMonthClick(object sender, RoutedEventArgs e)
    {
        var maxMonth = new DateTime(_maxDate.Year, _maxDate.Month, 1);
        var next = _rightDisplayMonth.AddMonths(1);
        if (next > maxMonth)
            return;

        ApplyRightMonthChange(next);
    }

    private void RenderAll()
    {
        TxtStartSummary.Text = FormatCompactDate(_startDate);
        TxtEndSummary.Text = FormatCompactDate(_endDate);

        TxtHintFooter.Text = _isEnglish
            ? "Pick start date on the left, end date on the right"
            : "Chọn ngày bắt đầu bên trái, ngày kết thúc bên phải";

        var minMonth = new DateTime(_minDate.Year, _minDate.Month, 1);
        var maxMonth = new DateTime(_maxDate.Year, _maxDate.Month, 1);

        BtnPrevMonth.IsEnabled = _leftDisplayMonth > minMonth;
        BtnNextMonth.IsEnabled = _rightDisplayMonth < maxMonth;

        RenderMonthGrid(LeftDaysGrid, _leftDisplayMonth, isLeftCalendar: true);
        RenderMonthGrid(RightDaysGrid, _rightDisplayMonth, isLeftCalendar: false);
    }

    private string FormatCompactDate(DateTime d) =>
        _isEnglish ? d.ToString("MMM d, yyyy") : $"{d.Day:D2} thg {d.Month}, {d.Year}";

    private void RenderMonthGrid(System.Windows.Controls.Primitives.UniformGrid grid, DateTime monthFirst, bool isLeftCalendar)
    {
        grid.Children.Clear();
        int firstDow = (int)monthFirst.DayOfWeek; // Sunday = 0
        DateTime gridStart = monthFirst.AddDays(-firstDow);

        for (int i = 0; i < 42; i++)
        {
            DateTime day = gridStart.AddDays(i);
            bool inCurrentMonth = day.Month == monthFirst.Month && day.Year == monthFirst.Year;
            bool inDataBounds = day >= _minDate && day <= _maxDate;
            // Trên lịch phải (Đến ngày), khóa thêm các ngày nhỏ hơn Từ ngày để không thể chọn ngược!
            bool selectable = inDataBounds && (isLeftCalendar || day >= _startDate);

            if (!inCurrentMonth)
            {
                grid.Children.Add(new TextBlock
                {
                    Text = day.Day.ToString(),
                    FontSize = 11.5,
                    Opacity = 0.22,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 4, 0, 4),
                    IsHitTestVisible = false
                });
                continue;
            }

            bool isStart = day == _startDate;
            bool isEnd = day == _endDate;
            bool isSingleDay = isStart && isEnd;
            // Trên lịch trái chỉ tô đậm mốc BẮT ĐẦU; trên lịch phải chỉ tô đậm mốc KẾT THÚC (tránh trùng 2 chấm xanh khi 2 bên cùng tháng!)
            bool isSolidCap = (isLeftCalendar && isStart) || (!isLeftCalendar && isEnd);
            bool isInRange = day > _startDate && day < _endDate;

            var bandBorder = new Border
            {
                Height = 28,
                Margin = new Thickness(0, 1, 0, 1),
                Background = isInRange || ((isStart || isEnd) && !isSingleDay)
                    ? RangeBgLightBrush
                    : Brushes.Transparent,
                CornerRadius = isStart && !isSingleDay
                    ? new CornerRadius(7, 0, 0, 7)
                    : isEnd && !isSingleDay
                        ? new CornerRadius(0, 7, 7, 0)
                        : new CornerRadius(0)
            };

            var capBorder = new Border
            {
                CornerRadius = isSolidCap
                    ? (isSingleDay ? new CornerRadius(7) : isStart ? new CornerRadius(7, 0, 0, 7) : new CornerRadius(0, 7, 7, 0))
                    : new CornerRadius(6),
                Background = isSolidCap ? AccentBrush : Brushes.Transparent,
                Cursor = selectable ? Cursors.Hand : Cursors.Arrow,
                IsEnabled = selectable
            };

            var numText = new TextBlock
            {
                Text = day.Day.ToString(),
                FontSize = 12,
                FontWeight = isSolidCap ? FontWeights.Bold : FontWeights.Normal,
                Foreground = isSolidCap ? WhiteBrush : Foreground,
                Opacity = selectable ? 1.0 : 0.26,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            capBorder.Child = numText;

            if (selectable)
            {
                capBorder.MouseLeftButtonUp += (_, _) => OnDayClicked(day, isLeftCalendar);
                capBorder.MouseEnter += (_, _) =>
                {
                    if (!isSolidCap)
                        capBorder.Background = RangeBgHoverBrush;
                };
                capBorder.MouseLeave += (_, _) =>
                {
                    if (!isSolidCap)
                        capBorder.Background = Brushes.Transparent;
                };
            }

            bandBorder.Child = capBorder;
            grid.Children.Add(bandBorder);
        }
    }

    private void OnDayClicked(DateTime day, bool isLeftCalendar)
    {
        if (isLeftCalendar)
        {
            _startDate = day;
            if (_endDate < _startDate)
            {
                _endDate = _startDate;
                _rightDisplayMonth = new DateTime(_endDate.Year, _endDate.Month, 1);
            }
        }
        else
        {
            _endDate = day;
            if (_endDate < _startDate)
                _endDate = _startDate;
        }

        RebuildYearAndMonthCombos();
        RenderAll();
        RangeChanged?.Invoke(_startDate, _endDate);
    }

    private static SolidColorBrush CreateFrozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
