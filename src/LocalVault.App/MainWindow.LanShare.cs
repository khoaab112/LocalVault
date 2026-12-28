using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using LocalVault.App.Dialogs;
using LocalVault.Core.Sync;
using Wpf.Ui.Controls;
using TextBlock = System.Windows.Controls.TextBlock;

namespace LocalVault.App;

public partial class MainWindow
{
    private LanShareHost? _lanShareHost;
    private DispatcherTimer? _lanSharesRefreshTimer;
    private readonly HashSet<string> _expandedLanShareTokens = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _lanShareCountdownBlocks = new(StringComparer.Ordinal);
    private string _lastLanSharesStructureKey = string.Empty;

    private LanShareHost GetOrCreateLanShareHost()
    {
        if (_lanShareHost == null)
        {
            _lanShareHost = new LanShareHost(_session);
            _lanShareHost.Service.Changed += OnLanShareStateChanged;
        }
        return _lanShareHost;
    }

    private void OnLanShareStateChanged()
    {
        Dispatcher.BeginInvoke(() =>
        {
            UpdateLanShareButtonState();
            UpdateLanSharesSidebarBadge();
            if (_currentSection == "shares")
                RefreshLanSharesPanel();
        });
    }

    private void UpdateLanSharesSidebarBadge()
    {
        if (BadgeSharesBorder == null || BadgeSharesText == null) return;
        int count = _lanShareHost?.IsRunning == true
            ? _lanShareHost.Service.ListActiveShares().Length
            : 0;
        BadgeSharesText.Text = count.ToString();
        BadgeSharesBorder.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateLanShareButtonState()
    {
        if (BtnShareAlbumLan == null) return;
        bool isNormalAlbum = _currentSection == "albums" && _selectedAlbumId.HasValue;
        BtnShareAlbumLan.Visibility = isNormalAlbum ? Visibility.Visible : Visibility.Collapsed;
        if (!isNormalAlbum) return;

        bool active = _lanShareHost?.IsRunning == true &&
                      _lanShareHost.Service.GetActiveShareForAlbum(_selectedAlbumId!.Value) != null;
        BtnShareAlbumLan.Content = active
            ? Localization.Strings.T("Đang chia sẻ LAN", "Sharing LAN")
            : Localization.Strings.T("Chia sẻ LAN", "Share LAN");
        BtnShareAlbumLan.Appearance = active
            ? ControlAppearance.Primary
            : ControlAppearance.Secondary;
    }

    private void OnShareAlbumLanClick(object sender, RoutedEventArgs e)
    {
        if (_currentSection != "albums" || !_selectedAlbumId.HasValue) return;
        var album = _albums.FirstOrDefault(a => a.Id == _selectedAlbumId.Value);
        if (album == null || album.IsLocked) return;

        OpenLanShareDialogForAlbum(album);
    }

    private void OpenLanShareDialogForAlbum(Core.Models.Album album)
    {
        if (album == null || album.IsLocked) return;
        OpenLanShareDialog(album.Id, album.Name);
    }

    private void OpenLanShareDialog(long albumId, string albumName, LanShareSessionInfo? existingSession = null, long[]? customMediaIds = null)
    {
        var host = GetOrCreateLanShareHost();
        var dialog = new LanShareDialog(host, albumId, albumName, existingSession, customMediaIds, _session.Config.LanShareWithoutPin)
        {
            Owner = this
        };
        dialog.ShowDialog();
        UpdateLanShareButtonState();
        UpdateLanSharesSidebarBadge();
        if (_currentSection == "shares")
            RefreshLanSharesPanel();
    }

    private void OnViewerShareLanClick(object sender, RoutedEventArgs e)
    {
        ViewerMorePopup.IsOpen = false;
        var item = _viewingMedia;
        if (item == null || item.IsLocked || item.TrashedAtUtc.HasValue)
            return;

        string title = string.IsNullOrWhiteSpace(item.OriginalFileName)
            ? Localization.Strings.T("Chia sẻ nhanh (1 mục)", "Quick Share (1 item)")
            : item.OriginalFileName;
        OpenLanShareDialog(0, title, existingSession: null, customMediaIds: new[] { item.Id });
    }

    private void OnBulkShareLanClick(object sender, RoutedEventArgs e)
    {
        if (_selectedMediaIds.Count == 0) return;
        if (_currentSection is "locked" or "locked_albums" or "trash") return;

        long[] selectedIds = _selectedMediaIds.ToArray();
        var activeShares = _lanShareHost?.IsRunning == true
            ? _lanShareHost.Service.ListActiveShares()
            : [];

        if (activeShares.Length == 0)
        {
            string title = Localization.Strings.T($"Chia sẻ nhanh ({selectedIds.Length} mục)", $"Quick Share ({selectedIds.Length} items)");
            OpenLanShareDialog(0, title, existingSession: null, customMediaIds: selectedIds);
            return;
        }

        // Có phiên đang chia sẻ -> cho chọn thêm vào link đang chạy hoặc tạo phiên mới
        var menu = new ContextMenu { Style = (Style)FindResource("AlbumMenuStyle") };
        var actionStyle = (Style)FindResource("AlbumActionStyle");

        var createNew = new System.Windows.Controls.MenuItem
        {
            Header = Localization.Strings.T($"Tạo chia sẻ mới ({selectedIds.Length} mục)", $"New LAN share ({selectedIds.Length} items)"),
            Style = actionStyle,
            Icon = new SymbolIcon(SymbolRegular.Share20) { FontSize = 18, Foreground = CreateFrozenBrush(Color.FromRgb(16, 185, 129)) }
        };
        createNew.Click += (_, _) =>
        {
            string title = Localization.Strings.T($"Chia sẻ nhanh ({selectedIds.Length} mục)", $"Quick Share ({selectedIds.Length} items)");
            OpenLanShareDialog(0, title, existingSession: null, customMediaIds: selectedIds);
        };
        menu.Items.Add(createNew);
        menu.Items.Add(new Separator { Template = (ControlTemplate)FindResource("AlbumDivider") });

        foreach (var share in activeShares)
        {
            var captured = share;
            var rem = captured.Remaining;
            var addToExisting = new System.Windows.Controls.MenuItem
            {
                Header = Localization.Strings.T(
                    $"Thêm vào: {captured.AlbumName} (còn {(int)rem.TotalMinutes:D2}:{rem.Seconds:D2})",
                    $"Add to: {captured.AlbumName} ({(int)rem.TotalMinutes:D2}:{rem.Seconds:D2} left)"),
                Style = actionStyle,
                Icon = new SymbolIcon(SymbolRegular.AddCircle20) { FontSize = 18, Foreground = CreateFrozenBrush(Color.FromRgb(37, 99, 235)) }
            };
            addToExisting.Click += (_, _) =>
            {
                int added = _lanShareHost!.Service.AddMediaToShare(captured.Token, selectedIds);
                UpdateLanSharesSidebarBadge();
                if (_currentSection == "shares") RefreshLanSharesPanel();
                StatusText.Text = added > 0
                    ? Localization.Strings.T(
                        $"Đã thêm {added} mục vào phiên chia sẻ LAN \"{captured.AlbumName}\".",
                        $"Added {added} items to LAN share \"{captured.AlbumName}\".")
                    : Localization.Strings.T(
                        $"Các mục đã chọn vốn đã có trong phiên chia sẻ LAN \"{captured.AlbumName}\".",
                        $"Selected items are already in LAN share \"{captured.AlbumName}\".");
            };
            menu.Items.Add(addToExisting);
        }

        menu.PlacementTarget = BtnBulkShareLan;
        menu.IsOpen = true;
    }

    private void StartLanSharesRefreshTimer()
    {
        if (_lanSharesRefreshTimer == null)
        {
            _lanSharesRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _lanSharesRefreshTimer.Tick += (_, _) =>
            {
                if (_currentSection == "shares")
                    RefreshLanSharesPanel(countdownTickOnly: true);
            };
        }
        _lanSharesRefreshTimer.Start();
    }

    private void StopLanSharesRefreshTimer()
    {
        _lanSharesRefreshTimer?.Stop();
    }

    private async void OnStopAllLanSharesClick(object sender, RoutedEventArgs e)
    {
        if (_lanShareHost == null) return;
        await _lanShareHost.StopAllSharesAsync();
        UpdateLanShareButtonState();
        UpdateLanSharesSidebarBadge();
        RefreshLanSharesPanel();
    }

    private void RefreshLanSharesPanel(bool countdownTickOnly = false)
    {
        if (LanSharesItemsPanel == null) return;

        var active = _lanShareHost?.IsRunning == true
            ? _lanShareHost.Service.ListActiveShares()
            : [];

        UpdateLanSharesSidebarBadge();

        if (active.Length == 0)
        {
            _lastLanSharesStructureKey = string.Empty;
            _lanShareCountdownBlocks.Clear();
            TxtLanSharesSummary.Text = Localization.Strings.T(
                "Chưa có phiên chia sẻ LAN nào đang hoạt động.",
                "No active LAN share sessions.");
            BtnStopAllLanShares.Visibility = Visibility.Collapsed;
            LanSharesEmptyCard.Visibility = Visibility.Visible;
            LanSharesScroll.Visibility = Visibility.Collapsed;
            LanSharesItemsPanel.Children.Clear();
            return;
        }

        string structureKey = string.Join("|", active.Select(s =>
            $"{s.Token}:{s.RequirePin}:{s.MediaCount}:{s.ViewCount}:{s.DownloadCount}:{s.Clients.Length}:{s.ExpiresAtUtc.Ticks}:{_expandedLanShareTokens.Contains(s.Token)}"));

        if (countdownTickOnly && structureKey == _lastLanSharesStructureKey)
        {
            foreach (var s in active)
            {
                if (_lanShareCountdownBlocks.TryGetValue(s.Token, out var tb))
                {
                    var rem = s.Remaining;
                    tb.Text = $"{(int)rem.TotalMinutes:D2}:{rem.Seconds:D2}";
                }
            }
            return;
        }

        _lastLanSharesStructureKey = structureKey;
        _lanShareCountdownBlocks.Clear();

        int totalClients = active.Sum(s => s.Clients.Length);
        TxtLanSharesSummary.Text = Localization.Strings.T(
            $"{active.Length} phiên đang chia sẻ · {totalClients} thiết bị đã truy cập",
            $"{active.Length} active shares · {totalClients} devices connected");
        BtnStopAllLanShares.Visibility = Visibility.Visible;
        LanSharesEmptyCard.Visibility = Visibility.Collapsed;
        LanSharesScroll.Visibility = Visibility.Visible;

        string primaryIp = LanShareHost.GetLanIpv4Addresses().FirstOrDefault() ?? "127.0.0.1";
        LanSharesItemsPanel.Children.Clear();

        foreach (var session in active)
        {
            LanSharesItemsPanel.Children.Add(BuildLanShareCard(session, primaryIp));
        }
    }

    private Border BuildLanShareCard(LanShareSessionInfo session, string primaryIp)
    {
        var card = new Border
        {
            Margin = new Thickness(0, 0, 0, 12),
            Padding = new Thickness(18, 16, 18, 16),
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1)
        };
        card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");

        var root = new StackPanel();

        // Row 1: Album Name + Status Pill + Action Buttons
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(actions, Dock.Right);

        var btnQr = new Wpf.Ui.Controls.Button
        {
            Content = Localization.Strings.T("Xem mã QR", "Show QR"),
            Icon = new SymbolIcon(SymbolRegular.QrCode20),
            Appearance = ControlAppearance.Secondary,
            Padding = new Thickness(12, 6, 12, 6),
            CornerRadius = new CornerRadius(9),
            Margin = new Thickness(0, 0, 8, 0)
        };
        btnQr.Click += (_, _) => OpenLanShareDialog(session.AlbumId, session.AlbumName, existingSession: session);

        var btnExtend = new Wpf.Ui.Controls.Button
        {
            Content = "+15 phút",
            Icon = new SymbolIcon(SymbolRegular.Clock20),
            Appearance = ControlAppearance.Secondary,
            Padding = new Thickness(12, 6, 12, 6),
            CornerRadius = new CornerRadius(9),
            Margin = new Thickness(0, 0, 8, 0)
        };
        btnExtend.Click += (_, _) =>
        {
            _lanShareHost?.Service.ExtendShare(session.Token, TimeSpan.FromMinutes(15));
            RefreshLanSharesPanel();
        };

        var btnStop = new Wpf.Ui.Controls.Button
        {
            Content = Localization.Strings.T("Dừng", "Stop"),
            Icon = new SymbolIcon(SymbolRegular.Stop20),
            Appearance = ControlAppearance.Danger,
            Padding = new Thickness(14, 6, 14, 6),
            CornerRadius = new CornerRadius(9)
        };
        btnStop.Click += async (_, _) =>
        {
            if (_lanShareHost != null)
                await _lanShareHost.StopShareAsync(session.Token);
            UpdateLanShareButtonState();
            RefreshLanSharesPanel();
        };

        actions.Children.Add(btnQr);
        actions.Children.Add(btnExtend);
        actions.Children.Add(btnStop);
        header.Children.Add(actions);

        var titleStack = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = session.AlbumName,
            FontSize = 16.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        });
        titleStack.Children.Add(new Border
        {
            Background = CreateFrozenBrush(Color.FromArgb(30, 16, 185, 129)),
            BorderBrush = CreateFrozenBrush(Color.FromArgb(55, 16, 185, 129)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(10, 3, 10, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new System.Windows.Shapes.Ellipse
                    {
                        Width = 6,
                        Height = 6,
                        Fill = CreateFrozenBrush(Color.FromRgb(16, 185, 129)),
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 6, 0)
                    },
                    new TextBlock
                    {
                        Text = "Đang chia sẻ",
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = CreateFrozenBrush(Color.FromRgb(5, 150, 105)),
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            }
        });
        header.Children.Add(titleStack);
        root.Children.Add(header);

        // Row 2: Stats Grid with subtle vertical dividers matching Mockup 1
        var statsGrid = new Grid { Margin = new Thickness(0, 2, 0, 12) };
        statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        statsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.35, GridUnitType.Star) });

        var rem = session.Remaining;
        string pinDisplay = session.Pin.Length == 6 ? $"{session.Pin[..3]} {session.Pin[3..]}" : session.Pin;
        string startLocal = session.CreatedAtUtc.ToLocalTime().ToString("HH:mm:ss");
        string expireLocal = session.ExpiresAtUtc.ToLocalTime().ToString("HH:mm:ss");
        string shareUrl = _lanShareHost != null ? _lanShareHost.BuildShareUrl(primaryIp, session.Token) : "";

        Border MakeVDivider() => new()
        {
            Width = 1,
            Margin = new Thickness(14, 4, 18, 4),
            Background = CreateFrozenBrush(Color.FromArgb(36, 100, 116, 139))
        };

        // Col 0: NỘI DUNG CHIA SẺ + clickable icon to view photos
        var col0 = new StackPanel();
        col0.Children.Add(new TextBlock { Text = "NỘI DUNG CHIA SẺ", FontSize = 11, FontWeight = FontWeights.SemiBold, Opacity = 0.6 });
        var col0ValRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 0, 0) };
        col0ValRow.Children.Add(new TextBlock
        {
            Text = $"{session.MediaCount} mục · {FormatLanBytes(session.TotalBytes)}",
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        });
        var btnMiniPreview = new Wpf.Ui.Controls.Button
        {
            Icon = new SymbolIcon(SymbolRegular.Document20) { FontSize = 15 },
            Appearance = ControlAppearance.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(5, 2, 5, 2),
            Margin = new Thickness(4, 0, 0, 0),
            ToolTip = "Xem / ẩn danh sách ảnh đang chia sẻ"
        };
        btnMiniPreview.Click += (_, _) =>
        {
            if (!_expandedLanShareTokens.Add(session.Token))
                _expandedLanShareTokens.Remove(session.Token);
            RefreshLanSharesPanel();
        };
        col0ValRow.Children.Add(btnMiniPreview);
        col0.Children.Add(col0ValRow);
        col0.Children.Add(new TextBlock
        {
            Text = $"{session.ViewCount} lượt mở · {session.DownloadCount} lượt tải",
            FontSize = 11.5,
            Opacity = 0.65,
            Margin = new Thickness(0, 2, 0, 0)
        });

        // Col 1: THỜI GIAN CÒN LẠI + stopwatch icon
        var col1 = new StackPanel();
        col1.Children.Add(new TextBlock { Text = "THỜI GIAN CÒN LẠI", FontSize = 11, FontWeight = FontWeights.SemiBold, Opacity = 0.6 });
        var col1ValRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 0, 0) };
        var cdText = new TextBlock
        {
            Text = $"{(int)rem.TotalMinutes:D2}:{rem.Seconds:D2}",
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        _lanShareCountdownBlocks[session.Token] = cdText;
        col1ValRow.Children.Add(cdText);
        col1ValRow.Children.Add(new SymbolIcon(SymbolRegular.Clock20) { FontSize = 15, Opacity = 0.55, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        col1.Children.Add(col1ValRow);
        col1.Children.Add(new TextBlock
        {
            Text = $"Bắt đầu {startLocal} → Hết hạn {expireLocal}",
            FontSize = 11.5,
            Opacity = 0.65,
            Margin = new Thickness(0, 2, 0, 0)
        });

        // Col 2: MÃ PIN & LIÊN KẾT + inline copy PIN & compact link pill right next to it
        var col2 = new StackPanel();
        col2.Children.Add(new TextBlock { Text = "MÃ PIN & LIÊN KẾT", FontSize = 11, FontWeight = FontWeights.SemiBold, Opacity = 0.6 });
        var col2Top = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 3, 0, 0) };

        if (session.RequirePin)
        {
            col2Top.Children.Add(new TextBlock
            {
                Text = $"PIN: {pinDisplay}",
                FontSize = 14.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            var btnCopyPinInline = new Wpf.Ui.Controls.Button
            {
                Icon = new SymbolIcon(SymbolRegular.Copy16) { FontSize = 14 },
                Appearance = ControlAppearance.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(5, 2, 5, 2),
                Margin = new Thickness(3, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Sao chép mã PIN"
            };
            btnCopyPinInline.Click += (_, _) =>
            {
                if (TryCopyLanText(session.Pin))
                    StatusText.Text = Localization.Strings.T("Đã sao chép mã PIN 6 số.", "Copied 6-digit PIN.");
            };
            col2Top.Children.Add(btnCopyPinInline);
        }
        else
        {
            col2Top.Children.Add(new TextBlock
            {
                Text = "Không cần mã PIN",
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = CreateFrozenBrush(Color.FromRgb(16, 185, 129)),
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        if (!string.IsNullOrEmpty(shareUrl))
        {
            var linkPill = new Wpf.Ui.Controls.Button
            {
                Appearance = ControlAppearance.Secondary,
                Padding = new Thickness(9, 3, 9, 3),
                CornerRadius = new CornerRadius(7),
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Sao chép liên kết LAN",
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new SymbolIcon(SymbolRegular.Copy16) { FontSize = 13, Opacity = 0.78, Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center },
                        new TextBlock { Text = "Sao chép link", FontSize = 11.5, FontWeight = FontWeights.Medium, VerticalAlignment = VerticalAlignment.Center }
                    }
                }
            };
            linkPill.Click += (_, _) =>
            {
                if (TryCopyLanText(shareUrl))
                    StatusText.Text = Localization.Strings.T("Đã sao chép liên kết LAN.", "Copied LAN share link.");
            };
            col2Top.Children.Add(linkPill);
        }
        col2.Children.Add(col2Top);
        col2.Children.Add(new TextBlock
        {
            Text = shareUrl,
            FontSize = 11.5,
            Opacity = 0.62,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0)
        });

        var div1 = MakeVDivider();
        var div2 = MakeVDivider();
        Grid.SetColumn(col0, 0);
        Grid.SetColumn(div1, 1);
        Grid.SetColumn(col1, 2);
        Grid.SetColumn(div2, 3);
        Grid.SetColumn(col2, 4);
        statsGrid.Children.Add(col0);
        statsGrid.Children.Add(div1);
        statsGrid.Children.Add(col1);
        statsGrid.Children.Add(div2);
        statsGrid.Children.Add(col2);
        root.Children.Add(statsGrid);

        // Row 3: Connected Devices / Clients list
        var devBox = new Border
        {
            Padding = new Thickness(12, 8, 12, 8),
            CornerRadius = new CornerRadius(8),
            Background = CreateFrozenBrush(Color.FromArgb(14, 100, 116, 139))
        };
        var devStack = new StackPanel();
        devStack.Children.Add(new TextBlock
        {
            Text = session.Clients.Length > 0
                ? $"THIẾT BỊ ĐÃ TRUY CẬP ({session.Clients.Length})"
                : "THIẾT BỊ ĐÃ TRUY CẬP (Chưa có thiết bị nào mở liên kết)",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Opacity = 0.68,
            Margin = new Thickness(0, 0, 0, session.Clients.Length > 0 ? 6 : 0)
        });

        if (session.Clients.Length > 0)
        {
            var chips = new WrapPanel { Orientation = Orientation.Horizontal };
            foreach (var c in session.Clients)
            {
                var symbol = c.DeviceLabel is "iPhone" or "Android"
                    ? SymbolRegular.Phone20
                    : c.DeviceLabel == "iPad"
                        ? SymbolRegular.Tablet20
                        : SymbolRegular.Laptop20;
                var chipHost = new Grid { Margin = new Thickness(0, 0, 10, 4) };
                var chip = new Border
                {
                    Padding = new Thickness(10, 5, 11, 5),
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    BorderBrush = CreateFrozenBrush(Color.FromArgb(65, 59, 130, 246)),
                    Background = CreateFrozenBrush(Color.FromArgb(20, 59, 130, 246)),
                    Child = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Children =
                        {
                            new SymbolIcon(symbol) { FontSize = 14, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center },
                            new TextBlock
                            {
                                Text = $"{c.DeviceLabel} ({c.BrowserLabel}) · {c.Ip} · {c.LastSeenUtc.ToLocalTime():HH:mm}",
                                FontSize = 12,
                                VerticalAlignment = VerticalAlignment.Center
                            }
                        }
                    }
                };
                var onlineDot = new System.Windows.Shapes.Ellipse
                {
                    Width = 8,
                    Height = 8,
                    Fill = CreateFrozenBrush(Color.FromRgb(16, 185, 129)),
                    Stroke = Brushes.White,
                    StrokeThickness = 1.2,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(0, -3, -3, 0)
                };
                chipHost.Children.Add(chip);
                chipHost.Children.Add(onlineDot);
                chips.Children.Add(chipHost);
            }
            devStack.Children.Add(chips);
        }

        devBox.Child = devStack;
        root.Children.Add(devBox);

        // Row 4: Redesigned "ẢNH / VIDEO ĐANG CHIA SẺ" section matching Mockup 2
        if (_lanShareHost != null)
        {
            var sharedItems = _lanShareHost.Service.GetAlbumItems(session.Token);
            if (sharedItems.Length > 0)
            {
                bool showAll = _expandedLanShareTokens.Contains(session.Token);
                int showLimit = showAll ? Math.Min(sharedItems.Length, 60) : Math.Min(sharedItems.Length, 8);

                var previewBorder = new Border
                {
                    Margin = new Thickness(0, 12, 0, 0),
                    Padding = new Thickness(16, 14, 16, 12),
                    CornerRadius = new CornerRadius(12),
                    BorderThickness = new Thickness(1),
                    Background = CreateFrozenBrush(Color.FromArgb(12, 59, 130, 246))
                };
                previewBorder.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");

                var previewStack = new StackPanel();

                // Header: "ẢNH / VIDEO ĐANG CHIA SẺ" + blue "• X mục" pill + eye icon hint | Right: "Xem tất cả →"
                var previewHeader = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };

                if (sharedItems.Length > 8)
                {
                    var btnViewAll = new Wpf.Ui.Controls.Button
                    {
                        Content = showAll ? "Thu gọn" : "Xem tất cả →",
                        Appearance = ControlAppearance.Transparent,
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(8, 3, 8, 3),
                        FontSize = 12,
                        FontWeight = FontWeights.Medium,
                        Cursor = System.Windows.Input.Cursors.Hand
                    };
                    btnViewAll.Click += (_, _) =>
                    {
                        if (!_expandedLanShareTokens.Add(session.Token))
                            _expandedLanShareTokens.Remove(session.Token);
                        RefreshLanSharesPanel();
                    };
                    DockPanel.SetDock(btnViewAll, Dock.Right);
                    previewHeader.Children.Add(btnViewAll);
                }

                var headerLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                headerLeft.Children.Add(new TextBlock
                {
                    Text = "ẢNH / VIDEO ĐANG CHIA SẺ",
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0)
                });
                headerLeft.Children.Add(new Border
                {
                    Background = CreateFrozenBrush(Color.FromArgb(28, 37, 99, 235)),
                    BorderBrush = CreateFrozenBrush(Color.FromArgb(48, 37, 99, 235)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(9, 2, 9, 2),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0),
                    Child = new TextBlock
                    {
                        Text = $"{sharedItems.Length} mục",
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = CreateFrozenBrush(Color.FromRgb(37, 99, 235)),
                        VerticalAlignment = VerticalAlignment.Center
                    }
                });
                headerLeft.Children.Add(new SymbolIcon(SymbolRegular.Eye20)
                {
                    FontSize = 14,
                    Opacity = 0.62,
                    Margin = new Thickness(0, 0, 5, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
                headerLeft.Children.Add(new TextBlock
                {
                    Text = "Bấm ảnh để xem",
                    FontSize = 12,
                    Opacity = 0.65,
                    VerticalAlignment = VerticalAlignment.Center
                });
                previewHeader.Children.Add(headerLeft);
                previewStack.Children.Add(previewHeader);

                var previewWrap = new WrapPanel { Orientation = Orientation.Horizontal };
                var bottomScrim = new LinearGradientBrush(
                    Color.FromArgb(0, 0, 0, 0),
                    Color.FromArgb(200, 0, 0, 0),
                    new Point(0, 0.45),
                    new Point(0, 1));
                bottomScrim.Freeze();

                for (int i = 0; i < showLimit; i++)
                {
                    var sh = sharedItems[i];
                    bool isVid = sh.MediaType == Core.Models.MediaKind.Video;
                    bool isLive = sh.MediaType == Core.Models.MediaKind.LivePhoto;

                    var itemCol = new StackPanel
                    {
                        Width = 104,
                        Margin = new Thickness(0, 0, 12, 8),
                        Cursor = System.Windows.Input.Cursors.Hand,
                        ToolTip = $"{sh.FileName} ({FormatLanBytes(sh.FileSize)})"
                    };

                    var thumbCard = new Border
                    {
                        Width = 104,
                        Height = 104,
                        CornerRadius = new CornerRadius(12),
                        ClipToBounds = true,
                        Background = CreateFrozenBrush(Color.FromRgb(15, 23, 42))
                    };
                    var gridOverlay = new Grid();
                    var imgCtrl = new System.Windows.Controls.Image { Stretch = Stretch.UniformToFill };
                    gridOverlay.Children.Add(imgCtrl);

                    // Bottom gradient scrim
                    gridOverlay.Children.Add(new Border { Background = bottomScrim, IsHitTestVisible = false });

                    // Top-right media type badge
                    gridOverlay.Children.Add(new Border
                    {
                        Width = 24,
                        Height = 24,
                        CornerRadius = new CornerRadius(7),
                        HorizontalAlignment = HorizontalAlignment.Right,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(0, 6, 6, 0),
                        Background = CreateFrozenBrush(Color.FromArgb(145, 15, 23, 42)),
                        Child = new SymbolIcon(isVid ? SymbolRegular.Video20 : SymbolRegular.Image20)
                        {
                            FontSize = 13,
                            Foreground = Brushes.White,
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center
                        }
                    });

                    // Center play circle for video
                    if (isVid)
                    {
                        gridOverlay.Children.Add(new Border
                        {
                            Width = 34,
                            Height = 34,
                            CornerRadius = new CornerRadius(17),
                            HorizontalAlignment = HorizontalAlignment.Center,
                            VerticalAlignment = VerticalAlignment.Center,
                            Background = CreateFrozenBrush(Color.FromArgb(155, 0, 0, 0)),
                            Child = new SymbolIcon(SymbolRegular.Play20)
                            {
                                FontSize = 16,
                                Filled = true,
                                Foreground = Brushes.White,
                                HorizontalAlignment = HorizontalAlignment.Center,
                                VerticalAlignment = VerticalAlignment.Center,
                                Margin = new Thickness(2, 0, 0, 0)
                            }
                        });
                    }

                    // Bottom-left overlay text (type + duration/size)
                    string subOverlay = isVid && sh.DurationMs is > 0
                        ? $"{sh.DurationMs.Value / 60000}:{(sh.DurationMs.Value / 1000) % 60:D2}"
                        : FormatLanBytes(sh.FileSize);
                    var overlayMeta = new StackPanel
                    {
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Bottom,
                        Margin = new Thickness(8, 0, 8, 7),
                        IsHitTestVisible = false
                    };
                    overlayMeta.Children.Add(new TextBlock
                    {
                        Text = isVid ? "Video" : isLive ? "Live" : "Ảnh",
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = Brushes.White
                    });
                    overlayMeta.Children.Add(new TextBlock
                    {
                        Text = subOverlay,
                        FontSize = 10.5,
                        Foreground = CreateFrozenBrush(Color.FromArgb(215, 255, 255, 255))
                    });
                    gridOverlay.Children.Add(overlayMeta);
                    thumbCard.Child = gridOverlay;
                    itemCol.Children.Add(thumbCard);

                    // Caption under thumbnail
                    itemCol.Children.Add(new TextBlock
                    {
                        Text = sh.FileName,
                        FontSize = 11.5,
                        Opacity = 0.72,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        Margin = new Thickness(2, 5, 2, 0)
                    });

                    long capturedId = sh.Id;
                    itemCol.MouseLeftButtonUp += async (_, _) =>
                    {
                        var media = _session.Repository.GetMediaById(capturedId);
                        if (media != null) await OpenViewerAsync(media);
                    };

                    _ = Task.Run(() =>
                    {
                        var auth = _lanShareHost?.Service.AuthorizeMedia(session.Token, capturedId);
                        string? path = auth?.ThumbnailFullPath ?? auth?.FullPath;
                        if (string.IsNullOrEmpty(path) || !System.IO.File.Exists(path)) return null;
                        try
                        {
                            var bmp = new System.Windows.Media.Imaging.BitmapImage();
                            bmp.BeginInit();
                            bmp.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
                            bmp.DecodePixelWidth = 220;
                            bmp.UriSource = new Uri(path);
                            bmp.EndInit();
                            bmp.Freeze();
                            return bmp;
                        }
                        catch { return null; }
                    }).ContinueWith(t =>
                    {
                        if (t.Result != null)
                            Dispatcher.BeginInvoke(() => imgCtrl.Source = t.Result);
                    });

                    previewWrap.Children.Add(itemCol);
                }

                previewStack.Children.Add(previewWrap);
                previewBorder.Child = previewStack;
                root.Children.Add(previewBorder);
            }
        }

        card.Child = root;
        return card;
    }

    private static bool TryCopyLanText(string text)
    {
        for (int attempt = 0; attempt < 6; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(text, false);
                return true;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                Thread.Sleep(30);
            }
            catch
            {
                return false;
            }
        }
        return false;
    }

    private static string FormatLanBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    private void DisposeLanShareHost()
    {
        StopLanSharesRefreshTimer();
        if (_lanShareHost != null)
        {
            _lanShareHost.Service.Changed -= OnLanShareStateChanged;
            try { _lanShareHost.Dispose(); } catch { }
            _lanShareHost = null;
        }
    }
}
