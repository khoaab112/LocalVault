using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalVault.Core.Models;
using LocalVault.Core.Sync;
using ControlAppearance = Wpf.Ui.Controls.ControlAppearance;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;
using Button = Wpf.Ui.Controls.Button;

namespace LocalVault.App.Dialogs;

internal sealed class SendToPhoneDialog : Window
{
    const long StorageReserveBytes = 50L * 1024 * 1024; // 50 MB safety reserve

    readonly PhoneHost host;
    readonly List<MediaItem> selectedItems;
    List<DownloadCandidate> candidates;
    readonly Func<string?, BitmapSource?> thumbLoader;
    readonly bool dark;

    readonly StackPanel previewStrip = new() { Orientation = Orientation.Horizontal };
    readonly StackPanel deviceListPanel = new();
    readonly WrapPanel pillsPanel = new() { VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock checkingText = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    readonly Border alertBox = new() { CornerRadius = new CornerRadius(9), Padding = new Thickness(12, 9, 12, 9), Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    readonly StackPanel alertContent = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock alertIcon = new() { FontSize = 13.5, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
    readonly TextBlock alertText = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    readonly DockPanel duplicateRow = new() { Margin = new Thickness(0, 10, 0, 0), Visibility = Visibility.Collapsed };
    readonly CheckBox forceRedownloadCheck = new() { Content = "Vẫn tải các tệp đã có trên điện thoại", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
    readonly Button viewDuplicatesBtn;
    readonly Button sendBtn;
    readonly Button retryCheckBtn;
    readonly DispatcherTimer presenceTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    PhoneHost.OnlineDownloadDevice[] devices = [];
    string? selectedDeviceId;
    PhoneHost.PreflightResult? lastPreflight;
    CancellationTokenSource? preflightCts;
    bool checking;

    public DownloadJobSummary? CreatedJob { get; private set; }

    public SendToPhoneDialog(
        PhoneHost host,
        List<MediaItem> selectedItems,
        Func<string?, BitmapSource?> thumbLoader,
        bool darkTheme)
    {
        this.host = host;
        this.selectedItems = new List<MediaItem>(selectedItems);
        this.thumbLoader = thumbLoader;
        this.dark = darkTheme;
        this.candidates = host.Store.BuildDownloadCandidates(this.selectedItems.Select(m => m.Id).ToList());

        Title = "Tải về điện thoại";
        Width = 600;
        MaxHeight = Math.Min(740, SystemParameters.WorkArea.Height - 40);
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(dark ? Color.FromRgb(21, 24, 30) : Colors.White);
        Foreground = new SolidColorBrush(dark ? Color.FromRgb(241, 245, 249) : Color.FromRgb(15, 23, 42));

        var outer = new StackPanel();

        // Top Header with divider (matching mockup)
        var headerBorder = new Border
        {
            Padding = new Thickness(22, 16, 22, 14),
            BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = new SolidColorBrush(dark ? Color.FromRgb(36, 41, 51) : Color.FromRgb(226, 232, 240))
        };
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(new SymbolIcon(SymbolRegular.Phone20)
        {
            FontSize = 24,
            Foreground = new SolidColorBrush(Color.FromRgb(34, 197, 94)),
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        var titleStack = new StackPanel();
        titleStack.Children.Add(new TextBlock { Text = "Tải về điện thoại", FontSize = 19, FontWeight = FontWeights.Bold });
        titleStack.Children.Add(new TextBlock
        {
            Text = "Lưu vào: Pictures/LocalVault/  ·  Album LocalVault",
            FontSize = 12.5,
            Foreground = new SolidColorBrush(dark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(100, 116, 139)),
            Margin = new Thickness(0, 2, 0, 0)
        });
        header.Children.Add(titleStack);
        headerBorder.Child = header;
        outer.Children.Add(headerBorder);

        var body = new StackPanel { Margin = new Thickness(22, 16, 22, 18) };

        // Thumbnail preview strip
        RebuildPreviewStrip();
        body.Children.Add(previewStrip);

        // Device picker section
        body.Children.Add(new TextBlock
        {
            Text = "Thiết bị nhận",
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 16, 0, 8)
        });
        var deviceScroll = new ScrollViewer
        {
            Content = deviceListPanel,
            MaxHeight = 190,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        body.Children.Add(deviceScroll);

        // Unified Summary Card (pills + alert + duplicate actions)
        var summaryCard = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 12, 14, 12),
            Margin = new Thickness(0, 12, 0, 0),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(dark ? Color.FromRgb(26, 30, 38) : Color.FromRgb(248, 250, 252)),
            BorderBrush = new SolidColorBrush(dark ? Color.FromRgb(44, 50, 62) : Color.FromRgb(226, 232, 240))
        };
        var sumStack = new StackPanel();
        sumStack.Children.Add(pillsPanel);
        sumStack.Children.Add(checkingText);

        alertContent.Children.Add(alertIcon);
        alertContent.Children.Add(alertText);
        alertBox.Child = alertContent;
        sumStack.Children.Add(alertBox);

        // Duplicate controls row: checkbox "Vẫn tải các tệp đã có" + button "Xem ảnh trùng"
        viewDuplicatesBtn = new Button
        {
            Content = "Xem ảnh trùng",
            Icon = new SymbolIcon(SymbolRegular.ImageCopy20),
            Padding = new Thickness(12, 6, 12, 6),
            CornerRadius = new CornerRadius(9),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Background = new SolidColorBrush(dark ? Color.FromRgb(23, 42, 58) : Color.FromRgb(240, 249, 255)),
            MouseOverBackground = new SolidColorBrush(dark ? Color.FromRgb(30, 56, 78) : Color.FromRgb(224, 242, 254)),
            BorderBrush = new SolidColorBrush(dark ? Color.FromRgb(42, 78, 110) : Color.FromRgb(147, 197, 253)),
            Foreground = new SolidColorBrush(dark ? Color.FromRgb(125, 211, 252) : Color.FromRgb(3, 105, 161))
        };
        viewDuplicatesBtn.Click += OnViewDuplicatesClick;
        DockPanel.SetDock(viewDuplicatesBtn, Dock.Right);
        duplicateRow.Children.Add(viewDuplicatesBtn);

        forceRedownloadCheck.Foreground = new SolidColorBrush(dark ? Color.FromRgb(226, 232, 240) : Color.FromRgb(30, 41, 59));
        forceRedownloadCheck.Checked += (_, _) => { if (lastPreflight != null) ApplyPreflightResult(lastPreflight); };
        forceRedownloadCheck.Unchecked += (_, _) => { if (lastPreflight != null) ApplyPreflightResult(lastPreflight); };
        var checkWrap = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        checkWrap.Children.Add(forceRedownloadCheck);
        checkWrap.Children.Add(new SymbolIcon(SymbolRegular.Info16)
        {
            FontSize = 14,
            Margin = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(dark ? Color.FromRgb(148, 163, 184) : Color.FromRgb(100, 116, 139)),
            ToolTip = "Khi bật, cả các tệp đã có trên điện thoại cũng sẽ được tải thêm vào album LocalVault (không ghi đè bản cũ)."
        });
        duplicateRow.Children.Add(checkWrap);
        sumStack.Children.Add(duplicateRow);

        summaryCard.Child = sumStack;
        body.Children.Add(summaryCard);

        // Footer action buttons
        var actions = new DockPanel { Margin = new Thickness(0, 16, 0, 0) };
        retryCheckBtn = new Button
        {
            Content = "Kiểm tra lại",
            Icon = new SymbolIcon(SymbolRegular.ArrowClockwise16),
            Appearance = ControlAppearance.Secondary,
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(9),
            Visibility = Visibility.Collapsed
        };
        retryCheckBtn.Click += (_, _) => { if (selectedDeviceId != null) _ = RunPreflightAsync(selectedDeviceId); };
        DockPanel.SetDock(retryCheckBtn, Dock.Left);
        actions.Children.Add(retryCheckBtn);

        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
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
        rightBtns.Children.Add(cancelBtn);

        sendBtn = new Button
        {
            Content = "Tải về điện thoại",
            Icon = new SymbolIcon(SymbolRegular.ArrowDownload20),
            Appearance = ControlAppearance.Primary,
            Background = new SolidColorBrush(Color.FromRgb(21, 128, 61)),
            MouseOverBackground = new SolidColorBrush(Color.FromRgb(22, 163, 74)),
            Foreground = Brushes.White,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(18, 9, 18, 9),
            CornerRadius = new CornerRadius(9),
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            IsEnabled = false
        };
        sendBtn.Click += OnConfirmSend;
        rightBtns.Children.Add(sendBtn);
        actions.Children.Add(rightBtns);
        body.Children.Add(actions);

        outer.Children.Add(body);
        Content = outer;

        Loaded += (_, _) =>
        {
            RefreshDevices(initial: true);
            presenceTimer.Tick += (_, _) => CheckSelectedDeviceOnline();
            presenceTimer.Start();
        };
        Closed += (_, _) =>
        {
            presenceTimer.Stop();
            preflightCts?.Cancel();
            preflightCts?.Dispose();
        };
    }

    void RebuildPreviewStrip()
    {
        previewStrip.Children.Clear();
        int maxThumbs = 6;
        int shown = Math.Min(maxThumbs, selectedItems.Count);
        for (int i = 0; i < shown; i++)
        {
            var m = selectedItems[i];
            var bmp = thumbLoader(m.ThumbnailRelativePath);
            var frame = new Border
            {
                Width = 58,
                Height = 58,
                CornerRadius = new CornerRadius(10),
                Margin = new Thickness(0, 0, 7, 0),
                ClipToBounds = true,
                Background = new SolidColorBrush(dark ? Color.FromRgb(38, 43, 52) : Color.FromRgb(226, 232, 240))
            };
            if (bmp != null)
            {
                frame.Child = new Image { Source = bmp, Stretch = Stretch.UniformToFill };
            }
            else
            {
                frame.Child = new SymbolIcon(m.MediaType == MediaKind.Video ? SymbolRegular.Video20 : SymbolRegular.Image20)
                {
                    FontSize = 20,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Opacity = 0.65
                };
            }
            previewStrip.Children.Add(frame);
        }
        if (selectedItems.Count > maxThumbs)
        {
            var more = new Border
            {
                Width = 58,
                Height = 58,
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(dark ? Color.FromRgb(38, 45, 58) : Color.FromRgb(219, 234, 254))
            };
            more.Child = new TextBlock
            {
                Text = $"+{selectedItems.Count - maxThumbs}",
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            previewStrip.Children.Add(more);
        }
    }

    record PillSpec(SymbolRegular Icon, string Text, Color LightBg, Color LightFg, Color DarkBg, Color DarkFg);

    void SetPills(params PillSpec[] specs)
    {
        pillsPanel.Children.Clear();
        for (int i = 0; i < specs.Length; i++)
        {
            if (i > 0)
            {
                pillsPanel.Children.Add(new TextBlock
                {
                    Text = "·",
                    FontSize = 13,
                    Foreground = new SolidColorBrush(dark ? Color.FromRgb(107, 114, 128) : Color.FromRgb(148, 163, 184)),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(6, 0, 6, 4)
                });
            }
            var s = specs[i];
            var fgBrush = new SolidColorBrush(dark ? s.DarkFg : s.LightFg);
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new SymbolIcon(s.Icon)
            {
                FontSize = 13.5,
                Foreground = fgBrush,
                Margin = new Thickness(0, 0, 5, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            row.Children.Add(new TextBlock
            {
                Text = s.Text,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = fgBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
            var pill = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(9, 4, 10, 4),
                Margin = new Thickness(0, 0, 0, 4),
                Background = new SolidColorBrush(dark ? s.DarkBg : s.LightBg),
                Child = row
            };
            pillsPanel.Children.Add(pill);
        }
    }

    static PillSpec BluePill(SymbolRegular icon, string text) =>
        new(icon, text, Color.FromRgb(224, 242, 254), Color.FromRgb(3, 105, 161), Color.FromRgb(23, 42, 58), Color.FromRgb(125, 211, 252));
    static PillSpec GreenPill(SymbolRegular icon, string text) =>
        new(icon, text, Color.FromRgb(220, 252, 231), Color.FromRgb(21, 128, 61), Color.FromRgb(19, 46, 33), Color.FromRgb(74, 222, 128));
    static PillSpec IndigoPill(SymbolRegular icon, string text) =>
        new(icon, text, Color.FromRgb(219, 234, 254), Color.FromRgb(29, 78, 216), Color.FromRgb(27, 40, 69), Color.FromRgb(147, 197, 253));
    static PillSpec AmberPill(SymbolRegular icon, string text) =>
        new(icon, text, Color.FromRgb(254, 243, 199), Color.FromRgb(180, 83, 9), Color.FromRgb(51, 38, 15), Color.FromRgb(252, 211, 77));
    static PillSpec EmeraldPill(SymbolRegular icon, string text) =>
        new(icon, text, Color.FromRgb(236, 253, 245), Color.FromRgb(5, 150, 105), Color.FromRgb(17, 46, 38), Color.FromRgb(52, 211, 153));

    void RefreshDevices(bool initial)
    {
        devices = host.OnlineDownloadDevices();
        if (initial && devices.Length == 1)
            selectedDeviceId = devices[0].Phone.Id;

        RenderDeviceCards();

        if (devices.Length == 0)
        {
            pillsPanel.Children.Clear();
            checkingText.Text = "Chờ thiết bị kết nối Wi-Fi…";
            checkingText.Visibility = Visibility.Visible;
            SetAlert("Không có thiết bị Android trực tuyến hỗ trợ nhận tệp.", isError: true);
            duplicateRow.Visibility = Visibility.Collapsed;
            sendBtn.IsEnabled = false;
            return;
        }

        if (selectedDeviceId != null && devices.Any(d => d.Phone.Id == selectedDeviceId))
        {
            if (initial) _ = RunPreflightAsync(selectedDeviceId);
        }
        else if (selectedDeviceId == null)
        {
            SetPills(
                BluePill(SymbolRegular.Document20, $"{candidates.Count:N0} mục"),
                AmberPill(SymbolRegular.Save20, $"Cần: {FormatSize(candidates.Sum(c => c.FileSize))}"));
            checkingText.Text = "Chọn một thiết bị ở trên để đối chiếu tệp và dung lượng.";
            checkingText.Visibility = Visibility.Visible;
            alertBox.Visibility = Visibility.Collapsed;
            duplicateRow.Visibility = Visibility.Collapsed;
            sendBtn.IsEnabled = false;
        }
    }

    void CheckSelectedDeviceOnline()
    {
        var current = host.OnlineDownloadDevices();
        if (selectedDeviceId != null)
        {
            var match = current.FirstOrDefault(d => d.Phone.Id == selectedDeviceId);
            if (match == null)
            {
                preflightCts?.Cancel();
                checking = false;
                devices = current;
                RenderDeviceCards();
                SetAlert("Thiết bị đã chọn vừa mất kết nối. Không tự chuyển sang máy khác.", isError: true);
                sendBtn.IsEnabled = false;
                retryCheckBtn.Visibility = Visibility.Visible;
                return;
            }
            if (!checking && lastPreflight != null && !lastPreflight.ReceiveAllowed && match.Capabilities.ReceiveAllowed)
            {
                devices = current;
                RenderDeviceCards();
                _ = RunPreflightAsync(selectedDeviceId);
                return;
            }
        }
        devices = current;
        RenderDeviceCards();
    }

    void RenderDeviceCards()
    {
        deviceListPanel.Children.Clear();
        foreach (var d in devices)
        {
            bool isSelected = d.Phone.Id == selectedDeviceId;
            var code = PhoneIdentity.Code(d.Phone.DeviceKey ?? d.Phone.Id);
            var freeText = d.Capabilities.FreeBytes.HasValue
                ? $"Trống {FormatSize(d.Capabilities.FreeBytes.Value)}"
                : "Chưa rõ dung lượng";
            var permText = d.Capabilities.ReceiveAllowed
                ? "Đã cấp quyền"
                : "Chưa cấp quyền nhận";
            var transportTag = d.UsbConnected && host.PreferUsb(d.Phone.Id)
                ? (d.WifiConnected ? "USB + Wi-Fi (Ưu tiên USB)" : "USB (Ưu tiên USB)")
                : "Wi-Fi";

            var card = new Border
            {
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(15, 12, 15, 12),
                Margin = new Thickness(0, 0, 0, 6),
                BorderThickness = new Thickness(isSelected ? 1.5 : 1),
                Cursor = System.Windows.Input.Cursors.Hand,
                Background = new SolidColorBrush(isSelected
                    ? (dark ? Color.FromRgb(17, 45, 30) : Color.FromRgb(240, 253, 244))
                    : (dark ? Color.FromRgb(28, 32, 40) : Colors.White)),
                BorderBrush = new SolidColorBrush(isSelected
                    ? (dark ? Color.FromRgb(31, 122, 67) : Color.FromRgb(34, 197, 94))
                    : (dark ? Color.FromRgb(48, 54, 68) : Color.FromRgb(203, 213, 225)))
            };

            var row = new DockPanel();
            var rightBadge = new TextBlock
            {
                Text = freeText,
                FontSize = 13,
                FontWeight = FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(dark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(71, 85, 105))
            };
            DockPanel.SetDock(rightBadge, Dock.Right);
            row.Children.Add(rightBadge);

            var left = new StackPanel();
            left.Children.Add(new TextBlock
            {
                Text = $"{d.Phone.Name}   {code}",
                FontSize = 14.5,
                FontWeight = FontWeights.Bold
            });
            left.Children.Add(new TextBlock
            {
                Text = $"● {transportTag}  ·  {permText}",
                FontSize = 12.5,
                Foreground = new SolidColorBrush(d.Capabilities.ReceiveAllowed
                    ? (dark ? Color.FromRgb(52, 211, 153) : Color.FromRgb(21, 128, 61))
                    : (dark ? Color.FromRgb(251, 191, 36) : Color.FromRgb(180, 83, 9))),
                Margin = new Thickness(0, 3, 0, 0)
            });
            row.Children.Add(left);
            card.Child = row;

            string deviceId = d.Phone.Id;
            card.MouseLeftButtonUp += (_, _) =>
            {
                if (selectedDeviceId == deviceId && !checking) return;
                selectedDeviceId = deviceId;
                RenderDeviceCards();
                _ = RunPreflightAsync(deviceId);
            };
            deviceListPanel.Children.Add(card);
        }
    }

    async Task RunPreflightAsync(string deviceId)
    {
        preflightCts?.Cancel();
        preflightCts?.Dispose();
        preflightCts = new CancellationTokenSource();
        var ct = preflightCts.Token;

        checking = true;
        lastPreflight = null;
        sendBtn.IsEnabled = false;
        retryCheckBtn.Visibility = Visibility.Collapsed;
        alertBox.Visibility = Visibility.Collapsed;
        duplicateRow.Visibility = Visibility.Collapsed;
        pillsPanel.Children.Clear();
        checkingText.Text = $"Đang kiểm tra… Đối chiếu {candidates.Count:N0} mục với điện thoại.";
        checkingText.Foreground = new SolidColorBrush(dark ? Color.FromRgb(156, 163, 175) : Color.FromRgb(71, 85, 105));
        checkingText.Visibility = Visibility.Visible;

        var dev = devices.FirstOrDefault(d => d.Phone.Id == deviceId);
        if (dev != null && dev.UsbConnected && !dev.WifiConnected)
        {
            checking = false;
            lastPreflight = new PhoneHost.PreflightResult(new HashSet<string>(StringComparer.OrdinalIgnoreCase), null, true);
            checkingText.Visibility = Visibility.Collapsed;
            SetPills(
                BluePill(SymbolRegular.Document20, $"{candidates.Count:N0} mục"),
                IndigoPill(SymbolRegular.ArrowDownload20, $"Đề xuất: {candidates.Count:N0}"),
                AmberPill(SymbolRegular.Save20, $"Cần: {FormatSize(candidates.Sum(c => c.FileSize))}"),
                EmeraldPill(SymbolRegular.UsbStick20, "USB"));
            SetAlert("Đang kết nối qua cáp USB (ưu tiên USB). Điện thoại sẽ đối chiếu bản trùng trực tiếp khi nhận.", isError: false, isCheckmark: true);
            duplicateRow.Visibility = Visibility.Visible;
            viewDuplicatesBtn.Visibility = Visibility.Collapsed;
            sendBtn.IsEnabled = candidates.Count > 0;
            return;
        }
        viewDuplicatesBtn.Visibility = Visibility.Visible;

        try
        {
            var result = await host.RequestPreflightAsync(deviceId, candidates, ct);
            if (ct.IsCancellationRequested || selectedDeviceId != deviceId) return;
            lastPreflight = result;
            checking = false;
            ApplyPreflightResult(result);
        }
        catch (OperationCanceledException)
        {
            checking = false;
        }
        catch (Exception ex)
        {
            if (selectedDeviceId != deviceId) return;
            checking = false;
            checkingText.Visibility = Visibility.Collapsed;
            SetAlert(ex.Message, isError: true);
            retryCheckBtn.Visibility = Visibility.Visible;
            sendBtn.IsEnabled = false;
        }
    }

    void ApplyPreflightResult(PhoneHost.PreflightResult result)
    {
        checkingText.Visibility = Visibility.Collapsed;

        int total = candidates.Count;
        int already = candidates.Count(c => result.ExistingHashes.Contains(c.Sha256));
        bool forceAll = forceRedownloadCheck.IsChecked == true;
        int toDownload = forceAll ? total : (total - already);
        long neededBytes = forceAll
            ? candidates.Sum(c => c.FileSize)
            : candidates.Where(c => !result.ExistingHashes.Contains(c.Sha256)).Sum(c => c.FileSize);

        var pills = new List<PillSpec>
        {
            BluePill(SymbolRegular.Document20, $"{total:N0} mục"),
            GreenPill(SymbolRegular.Checkmark20, $"Trùng: {already:N0}"),
            IndigoPill(SymbolRegular.ArrowDownload20, $"Đề xuất: {toDownload:N0}")
        };
        if (toDownload > 0)
            pills.Add(AmberPill(SymbolRegular.Save20, $"Cần: {FormatSize(neededBytes)}"));
        if (result.FreeBytes.HasValue)
            pills.Add(EmeraldPill(SymbolRegular.HardDrive20, $"Trống: {FormatSize(result.FreeBytes.Value)}"));
        SetPills(pills.ToArray());

        if (already > 0)
        {
            duplicateRow.Visibility = Visibility.Visible;
            viewDuplicatesBtn.Content = $"Xem ảnh trùng ({already:N0})";
        }
        else
        {
            duplicateRow.Visibility = Visibility.Collapsed;
            forceRedownloadCheck.IsChecked = false;
        }

        if (total == 0)
        {
            SetAlert("Không còn ảnh/video nào trong danh sách tải.", isError: false);
            sendBtn.IsEnabled = false;
            return;
        }

        if (!result.ReceiveAllowed)
        {
            SetAlert("Điện thoại chưa cấp quyền nhận tệp từ PC này. Hãy mở LocalVault Sync trên điện thoại và bật \"Cho phép nhận tệp từ PC này\".", isError: false);
            retryCheckBtn.Visibility = Visibility.Visible;
            sendBtn.IsEnabled = false;
            return;
        }

        if (toDownload == 0)
        {
            SetAlert("Tất cả tệp đã có trên điện thoại. Không cần tải lại.", isError: false, isCheckmark: true);
            sendBtn.IsEnabled = false;
            return;
        }

        if (result.FreeBytes.HasValue && neededBytes + StorageReserveBytes > result.FreeBytes.Value)
        {
            SetAlert($"Không đủ dung lượng trống trên điện thoại (cần {FormatSize(neededBytes)} + dự phòng 50 MB, hiện còn {FormatSize(result.FreeBytes.Value)}).", isError: true);
            retryCheckBtn.Visibility = Visibility.Visible;
            sendBtn.IsEnabled = false;
            return;
        }

        if (forceAll && already > 0)
        {
            SetAlert($"Sẽ tải lại {already:N0} tệp đã có vào album LocalVault (Pictures/LocalVault/).", isError: false, isCheckmark: true);
        }
        else
        {
            alertBox.Visibility = Visibility.Collapsed;
        }
        retryCheckBtn.Visibility = Visibility.Collapsed;
        sendBtn.IsEnabled = true;
    }

    void OnViewDuplicatesClick(object sender, RoutedEventArgs e)
    {
        if (lastPreflight == null) return;
        var dupMediaIds = candidates
            .Where(c => lastPreflight.ExistingHashes.Contains(c.Sha256))
            .Select(c => c.MediaId)
            .ToHashSet();
        var dupItems = selectedItems.Where(m => dupMediaIds.Contains(m.Id)).ToList();
        if (dupItems.Count == 0) return;

        var dlg = new DuplicateOnPhoneDialog(dupItems, thumbLoader, dark) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.ConfirmedRemovedIds.Count > 0)
        {
            selectedItems.RemoveAll(m => dlg.ConfirmedRemovedIds.Contains(m.Id));
            candidates = host.Store.BuildDownloadCandidates(selectedItems.Select(m => m.Id).ToList());
            RebuildPreviewStrip();
            ApplyPreflightResult(lastPreflight);
        }
    }

    void SetAlert(string message, bool isError, bool isCheckmark = false)
    {
        alertIcon.Text = isError ? "!" : (isCheckmark ? "✓" : "ⓘ");
        alertText.Text = message;
        var fg = new SolidColorBrush(isError
            ? (dark ? Color.FromRgb(252, 165, 165) : Color.FromRgb(185, 28, 28))
            : (dark ? Color.FromRgb(245, 183, 79) : Color.FromRgb(146, 64, 14)));
        alertIcon.Foreground = fg;
        alertText.Foreground = fg;
        alertBox.Background = new SolidColorBrush(isError
            ? (dark ? Color.FromRgb(45, 20, 23) : Color.FromRgb(254, 242, 242))
            : (dark ? Color.FromRgb(42, 31, 13) : Color.FromRgb(255, 251, 235)));
        alertBox.BorderThickness = new Thickness(1);
        alertBox.BorderBrush = new SolidColorBrush(isError
            ? (dark ? Color.FromRgb(127, 29, 29) : Color.FromRgb(254, 202, 202))
            : (dark ? Color.FromRgb(120, 73, 16) : Color.FromRgb(253, 230, 138)));
        alertBox.Visibility = Visibility.Visible;
    }

    void OnConfirmSend(object sender, RoutedEventArgs e)
    {
        if (selectedDeviceId == null || lastPreflight == null || selectedItems.Count == 0) return;
        try
        {
            bool forceRedownload = forceRedownloadCheck.IsChecked == true;
            CreatedJob = host.Store.CreateDownloadJob(
                selectedDeviceId,
                selectedItems.Select(m => m.Id).ToList(),
                lastPreflight.ExistingHashes,
                forceRedownload: forceRedownload);
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            SetAlert(ex.Message, isError: true);
            sendBtn.IsEnabled = false;
        }
    }

    static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return $"{bytes / (1024d * 1024 * 1024):N2} GB";
        if (bytes >= 1024L * 1024) return $"{bytes / (1024d * 1024):N1} MB";
        if (bytes >= 1024L) return $"{bytes / 1024d:N1} KB";
        return $"{bytes:N0} B";
    }
}
