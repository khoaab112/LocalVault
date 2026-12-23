using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalVault.Core.Sync;
using LocalVault.App.Localization;
using QRCoder;
using ControlAppearance = Wpf.Ui.Controls.ControlAppearance;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;
using Button = Wpf.Ui.Controls.Button;

namespace LocalVault.App;

public partial class MainWindow
{
    PhoneHost? _phoneHost;
    System.Windows.Forms.NotifyIcon? _phoneTray;
    bool _exitFromTray;
    void ShowPhoneTray()
    {
        if (_phoneTray == null)
        {
            var menu = new System.Windows.Forms.ContextMenuStrip();
            _phoneTray = new System.Windows.Forms.NotifyIcon
            {
                Text = "LocalVault",
                Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
                ContextMenuStrip = menu
            };
            void Restore() { Show(); WindowState = WindowState.Normal; Activate(); _phoneTray.Visible = false; }
            _phoneTray.DoubleClick += (_, _) => Restore();
            menu.Items.Add("Mở LocalVault", null, (_, _) => Restore());
            menu.Items.Add("Thoát", null, (_, _) => { Restore(); _exitFromTray = true; Close(); _exitFromTray = false; });
        }
        _phoneTray.Visible = true;
        Hide();
    }
    bool _phoneChanged;
    volatile bool _jobsChanged = true;
    PhoneJob[] _jobs = [];
    record BackupRow(string Id, string Title, string Status, string Action, bool Busy, bool Waiting,
        double Percent, double Speed, bool Indeterminate, Visibility Bar, bool Paused, string Name, PhoneHost.Transfer? Progress);
    BackupRow[] _backups = [];

    void RefreshPhoneQueue()
    {
        if (_phoneHost is not { } host) return;
        if (_jobsChanged)
        {
            _jobsChanged = false;
            try { _jobs = host.Store.Jobs(); }
            catch (Exception ex) { _jobsChanged = true; BtnPhone.ToolTip = ex.Message; return; }
        }
        var rows = _jobs.Select(job =>
        {
            var p = job.Device;
            var live = host.Activity.GetValueOrDefault(p.Id);
            bool online = DateTime.UtcNow - live.Seen < TimeSpan.FromSeconds(12);
            var progress = live.Progress;
            bool busy = online && !p.Paused && (progress != null || live.Status == "Đang đối chiếu" ||
                live.Status.StartsWith("Đang sao lưu", StringComparison.Ordinal));
            bool waiting = !busy && job.Pending && !p.Paused;
            var status = p.Paused ? Strings.T("Đã tạm dừng", "Paused") :
                !online ? (waiting ? Strings.T("Chờ điện thoại kết nối lại", "Waiting for phone to reconnect")
                                    : Strings.T("Ngoại tuyến", "Offline")) :
                waiting && !live.Error && live.Status != "Chờ cắm sạc" ? Strings.T("Đang chờ sao lưu", "Waiting for backup") : live.Status;
            var code = PhoneIdentity.Code(p.DeviceKey ?? p.Id);
            int folders = p.Albums.Count(a => a.Selected);
            var title = Strings.T($"Sao lưu · {p.Name}  ({code})  ·  {folders} thư mục",
                                  $"Backup · {p.Name}  ({code})  ·  {folders} folders");
            var percent = progress is { Total: > 0 } ? Math.Clamp(100d * progress.Sent / progress.Total, 0, 100) : 0;
            return new BackupRow(p.Id, title, status, p.Paused ? Strings.T("Tiếp tục", "Resume") : Strings.T("Tạm dừng", "Pause"),
                busy, waiting, percent, busy ? progress?.Speed ?? 0 : 0, busy && progress is not { Total: > 0 },
                busy ? Visibility.Visible : Visibility.Collapsed, p.Paused, p.Name, busy ? progress : null);
        }).ToArray();
        if (_backups.SequenceEqual(rows)) return;
        _backups = rows;
        PhoneQueueList.ItemsSource = rows;
        ApplyQueueSnapshot(_session.ImportQueue.GetSnapshot());
    }

    void TogglePhoneJob(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || _phoneHost == null) return;
        try
        {
            var store = _phoneHost.Store;
            var p = store.Get(id);
            if (p.Revoked) return;
            store.Save(p with { Paused = !p.Paused });
            RefreshPhoneQueue();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Đồng bộ điện thoại"); }
    }

    async void StartPhoneSync(object sender, RoutedEventArgs e)
    {
        Loaded -= StartPhoneSync;
        try
        {
            var host = _phoneHost = new PhoneHost(_session);
            host.Store.QueueChanged += () => _jobsChanged = true;
            var jobs = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            jobs.Tick += (_, _) => RefreshPhoneQueue();
            jobs.Start();
            Closed += (_, _) => jobs.Stop();
            RefreshPhoneQueue();
            host.Store.Changed += () => Dispatcher.BeginInvoke(() => _phoneChanged = true);
            var refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
            refresh.Tick += (_, _) =>
            {
                if (!_phoneChanged) return;
                _phoneChanged = false;
                RefreshCurrentView(true);
                ScheduleProactiveAiAutoScan(15000);
            };
            refresh.Start();
            Closed += (_, _) => refresh.Stop();
            if (host.Store.List().Any(d => !d.Phone.Revoked)) await host.Start();
        }
        catch (Exception ex) { BtnPhone.ToolTip = ex.Message; }
    }

    async void OnPhoneClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var host = _phoneHost ??= new PhoneHost(_session);
            BtnPhone.IsEnabled = false;
            await host.Start();
            new PhonesWindow(host, _session) { Owner = this }.ShowDialog();
            RefreshPhoneQueue();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Đồng bộ điện thoại"); }
        finally { BtnPhone.IsEnabled = true; }
    }
}

internal sealed class PhonesWindow : Window
{
    readonly PhoneHost host;
    readonly Core.VaultSession vault;
    readonly TextBlock info = new() { TextWrapping = TextWrapping.Wrap };
    readonly StackPanel list = new();
    readonly StackPanel invite = new();
    readonly TextBlock countdown = Label("",12);
    readonly TextBlock capacity = Label("",12);
    readonly Image codeImage = new() { Width=202, Height=202, SnapsToDevicePixels=true };
    readonly Grid codeBox = new() { Width=212, Height=212 };
    readonly StackPanel normalHeader = new();
    readonly DockPanel pairingHeader = new();
    readonly Border group = new();
    readonly DispatcherTimer clock = new() { Interval=TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    DateTime expires;
    string signature = "";
    readonly Dictionary<string,string> folderFilters=new();
    readonly Dictionary<(string Device,string Album),bool> draft = new();

    static TextBlock Label(string text, double size = 14, bool bold = false) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 4, 0, 5)
    };
    static void ApplySurface(Window window)
    {
        window.SetResourceReference(BackgroundProperty, "ApplicationBackgroundBrush");
        window.SetResourceReference(ForegroundProperty, "TextFillColorPrimaryBrush");
    }

    Button ActionButton(string caption, Action action, ControlAppearance appearance = ControlAppearance.Secondary)
    {
        var button = new Button
        {
            Content = caption, Appearance = appearance, CornerRadius = new CornerRadius(7),
            Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(0, 6, 8, 6)
        };
        button.Click += (_, _) => { try { action(); Update(); } catch (Exception ex) { MessageBox.Show(this, ex.Message); } };
        return button;
    }

    readonly StackPanel tabs = new() { Orientation = Orientation.Horizontal };
    readonly Dictionary<string,string> expanded = new();
    bool revokedTab;
    readonly System.Windows.Controls.ScrollViewer scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

    Button Tab(string title, int count, bool revoked)
    {
        bool selected = revokedTab == revoked;
        var b = ActionButton(title, () =>
        {
            if (revokedTab == revoked) return;
            draft.Clear();
            revokedTab = revoked;

            scroll.ScrollToTop();
            signature = "";
        });
        b.Margin = new Thickness(2);
        b.Padding = new Thickness(12,6,12,6);
        b.BorderThickness = new Thickness(0);
        b.Background = selected ? new SolidColorBrush(Color.FromArgb(40,105,160,230)) : Brushes.Transparent;
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(new SymbolIcon(revoked ? SymbolRegular.History20 : SymbolRegular.Phone20) { FontSize=15 });
        line.Children.Add(new TextBlock { Text=title, Margin=new Thickness(7,0,8,0), FontWeight=FontWeights.SemiBold });
        line.Children.Add(new Border { CornerRadius=new CornerRadius(10), Padding=new Thickness(6,1,6,1),
            Background=selected ? Brushes.LightBlue : Brushes.Gainsboro,
            Child=new TextBlock { Text=count.ToString(), FontSize=11, FontWeight=FontWeights.Bold, Foreground=Brushes.MidnightBlue } });
        b.Content = line;
        b.Opacity = selected ? 1 : 0.78;
        return b;
    }

    void ShowRevocations(PhoneStore.Revocation[] rows)
    {
        if (rows.Length == 0) { list.Children.Add(Label("Chưa có lịch sử thu hồi.")); return; }
        void Remove(PhoneStore.Revocation? row)
        {
            var title = row == null ? "Xóa tất cả lịch sử thu hồi?" : $"Xóa lần thu hồi của {row.Name}?";
            if (MessageBox.Show(this, title + "\nẢnh, cấu hình sao lưu và quyền kết nối không thay đổi.",
                "Lịch sử thu hồi", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            if (row == null) host.Store.ClearRevocations(rows[0].Id);
            else host.Store.DeleteRevocation(row.Id);
        }
        var clear = ActionButton("Xóa tất cả", () => Remove(null));
        clear.HorizontalAlignment = HorizontalAlignment.Right;
        list.Children.Add(clear);
        foreach (var row in rows)
        {
            var line = new DockPanel();
            var remove = ActionButton("Xóa", () => Remove(row));
            DockPanel.SetDock(remove, Dock.Right);
            line.Children.Add(remove);
            var text = new StackPanel();
            text.Children.Add(Label(row.Name + "  ·  " + row.Code, 15, true));
            text.Children.Add(Label(string.IsNullOrEmpty(row.Time) ? "Đã thu hồi trước khi có lịch sử" : "Thu hồi lúc " + row.Time,13));
            line.Children.Add(text);
            var border = new Border { Child=line, CornerRadius=new CornerRadius(10), Padding=new Thickness(14,8,8,8), Margin=new Thickness(0,0,8,8) };
            border.SetResourceReference(Border.BackgroundProperty,"CardBackgroundFillColorDefaultBrush");
            list.Children.Add(border);
        }
    }

    public PhonesWindow(PhoneHost service, Core.VaultSession session)
    {
        host = service;
        vault = session;
        Title = "Đồng bộ điện thoại";
        Width = Math.Min(1060,SystemParameters.WorkArea.Width); Height = Math.Min(800,SystemParameters.WorkArea.Height); MinWidth = 640; MinHeight = 450;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ApplySurface(this);
        var root = new DockPanel { Margin = new Thickness(24) };
        var head = new StackPanel();
        var add = ActionButton("Thêm thiết bị", ShowCode, ControlAppearance.Primary);
        add.Icon = new SymbolIcon(SymbolRegular.Add20);
        add.HorizontalAlignment = HorizontalAlignment.Right;
        var title = new DockPanel();
        DockPanel.SetDock(add, Dock.Right);
        title.Children.Add(add);
        title.Children.Add(Label(Title, 24, true));
        normalHeader.Children.Add(title);
        normalHeader.Children.Add(info);
        head.Children.Add(normalHeader);
        head.Children.Add(pairingHeader);
        BuildPairingPage();
        clock.Tick += (_,_) => TickCode();
        var options = new WrapPanel { Margin = new Thickness(0, 12, 0, 4) };
        var tray = new CheckBox { Content = "Chạy dưới khay khi đóng cửa sổ", IsChecked = vault.Config.PhoneSyncTray, Margin = new Thickness(0,0,22,0) };
        tray.Click += (_, _) => { vault.Config.PhoneSyncTray = tray.IsChecked == true; vault.Config.Save(vault.Paths.ConfigPath); };
        options.Children.Add(tray);
        const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
        string command = $"\"{Environment.ProcessPath}\" --vault-root \"{vault.Paths.VaultRoot}\"";
        var startup = new CheckBox
        {
            Content = "Khởi động cùng Windows trên PC này"
        };
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(run);
            startup.IsChecked = key?.GetValue("LocalVault") as string == command;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            startup.IsEnabled = false;
            startup.ToolTip = "Không đọc được cài đặt khởi động của Windows.";
            ToolTipService.SetShowOnDisabled(startup, true);
        }
        startup.Click += (_, _) =>
        {
            try
            {
                using var settings = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(run);
                if (startup.IsChecked == true) settings.SetValue("LocalVault", command);
                else if (settings.GetValue("LocalVault") as string == command) settings.DeleteValue("LocalVault", false);
            }
            catch (Exception ex) { startup.IsChecked = false; MessageBox.Show(this, ex.Message); }
        };
        options.Children.Add(startup);
        head.Children.Add(options);
        head.Children.Add(new Separator { Margin=new Thickness(0,6,0,6) });
        var note = Label("Đóng cửa sổ này vẫn tiếp tục sao lưu. Theo dõi tiến độ trong Hàng đợi.",13);
        note.Opacity=0.72;
        head.Children.Add(WithIcon(SymbolRegular.Info20,note));
        group.Child=tabs;
        group.CornerRadius=new CornerRadius(10);
        group.Padding=new Thickness(2);
        group.HorizontalAlignment=HorizontalAlignment.Left;
        group.Margin=new Thickness(0,7,0,8);
        group.SetResourceReference(Border.BackgroundProperty,"ControlFillColorTertiaryBrush");
        head.Children.Add(group);
        var body = new StackPanel();
        body.Children.Add(head);
        scroll.HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled;
        scroll.SizeChanged+=(_,_)=>{
            bool compact=ActualWidth<820||ActualHeight<620;
            root.Margin=new Thickness(compact?12:20);
            note.Visibility=ActualHeight<560?Visibility.Collapsed:Visibility.Visible;
        };
        body.Children.Add(invite);
        body.Children.Add(list);
        scroll.Content = body;
        add.Click += (_, _) => scroll.ScrollToTop();
        root.Children.Add(scroll);
        Content = root;
        host.Approve = name => Dispatcher.InvokeAsync(() => Approve(name)).Task;
        timer.Tick += (_, _) => { try { Update(); } catch (Exception ex) { info.Text = ex.Message; } };
        host.PreviewSession = Guid.NewGuid().ToString("N");
        Closed += (_, _) => { clock.Stop(); timer.Stop(); host.Approve = null; host.CancelInvite(); host.ClearPreviews(); };
        Update();
        timer.Start();
    }

    static DockPanel WithIcon(SymbolRegular symbol, UIElement text)
    {
        var line = new DockPanel();
        line.Children.Add(new SymbolIcon(symbol) { FontSize=16, Margin=new Thickness(0,0,9,0), VerticalAlignment=VerticalAlignment.Center });
        line.Children.Add(text);
        return line;
    }

    static Border Chip(TextBlock text, SymbolRegular symbol, Color color)
    {
        var content = WithIcon(symbol,text);
        System.Windows.Documents.TextElement.SetForeground(content,new SolidColorBrush(color));
        return new Border { Child=content, CornerRadius=new CornerRadius(6), Padding=new Thickness(9,0,9,0),
            Margin=new Thickness(8,3,0,3), VerticalAlignment=VerticalAlignment.Center,
            Background=new SolidColorBrush(Color.FromArgb(32,color.R,color.G,color.B)) };
    }

    void BuildPairingPage()
    {
        pairingHeader.Visibility=invite.Visibility=Visibility.Collapsed;
        bool dark = !string.Equals(vault.Config.Theme,"Light",StringComparison.OrdinalIgnoreCase);
        var blue = dark ? Color.FromRgb(126,204,255) : Color.FromRgb(0,97,157);
        var teal = dark ? Color.FromRgb(130,222,210) : Color.FromRgb(0,106,92);
        var back=ActionButton("←  Quay lại",LeavePairing);
        DockPanel.SetDock(back,Dock.Right);
        pairingHeader.Children.Add(back);
        var arrow=ActionButton("←",LeavePairing);
        arrow.Background=Brushes.Transparent;
        arrow.BorderThickness=new Thickness(0);
        arrow.FontSize=21;
        arrow.ToolTip="Quay lại";
        pairingHeader.Children.Add(arrow);
        var heading=new WrapPanel();
        var name=new StackPanel();
        name.Children.Add(Label(Title,21,true));
        var subtitle=Label("•  Thêm thiết bị mới");
        subtitle.Opacity=0.68;
        name.Children.Add(subtitle);
        heading.Children.Add(name);
        heading.Children.Add(Chip(Label("LAN: "+Environment.MachineName,12),SymbolRegular.Globe24,blue));
        heading.Children.Add(Chip(capacity,SymbolRegular.Save20,teal));
        pairingHeader.Children.Add(heading);

        var layout=new DockPanel();
        var box=new Border { Child=layout, BorderThickness=new Thickness(1), CornerRadius=new CornerRadius(12),
            Padding=new Thickness(20), Margin=new Thickness(0,15,4,4) };
        box.SetResourceReference(Border.BackgroundProperty,"CardBackgroundFillColorDefaultBrush");
        box.SetResourceReference(Border.BorderBrushProperty,"ControlElevationBorderBrush");
        invite.Children.Add(box);
        var right=new StackPanel { Width=226, Margin=new Thickness(12,0,0,0), VerticalAlignment=VerticalAlignment.Center };
        DockPanel.SetDock(right,Dock.Right);
        layout.Children.Add(right);
        RenderOptions.SetBitmapScalingMode(codeImage,BitmapScalingMode.NearestNeighbor);
        codeBox.Children.Add(codeImage);
        foreach(var side in new[]{HorizontalAlignment.Left,HorizontalAlignment.Right})
        foreach(var edge in new[]{VerticalAlignment.Top,VerticalAlignment.Bottom})
        {
            bool left=side==HorizontalAlignment.Left, top=edge==VerticalAlignment.Top;
            codeBox.Children.Add(new Border { Width=21,Height=21,Margin=new Thickness(4),HorizontalAlignment=side,VerticalAlignment=edge,
                BorderThickness=new Thickness(left?2:0,top?2:0,left?0:2,top?0:2), BorderBrush=Brushes.SteelBlue,
                CornerRadius=new CornerRadius(left&&top?6:0,!left&&top?6:0,!left&&!top?6:0,left&&!top?6:0) });
        }
        right.Children.Add(new Border { Child=codeBox,Background=Brushes.White,CornerRadius=new CornerRadius(10),HorizontalAlignment=HorizontalAlignment.Center });
        var time=WithIcon(SymbolRegular.Timer20,countdown);
        time.HorizontalAlignment=HorizontalAlignment.Center;
        time.Margin=new Thickness(0,6,0,0);
        System.Windows.Documents.TextElement.SetForeground(time,dark?Brushes.Orange:Brushes.SaddleBrown);
        right.Children.Add(time);
        var renew=ActionButton("Tạo mã mới",ShowCode);
        renew.Icon=new SymbolIcon(SymbolRegular.ArrowClockwise16);
        renew.HorizontalAlignment=HorizontalAlignment.Center;
        renew.Foreground=new SolidColorBrush(blue);
        renew.Background=Brushes.Transparent;
        renew.BorderThickness=new Thickness(0);
        right.Children.Add(renew);
        var steps=new StackPanel { VerticalAlignment=VerticalAlignment.Center };
        layout.Children.Add(steps);
        steps.Children.Add(WithIcon(SymbolRegular.Phone20,Label("Kết nối thiết bị Android mới",17,true)));
        void Step(string number,string text)
        {
            var row=new DockPanel { Margin=new Thickness(0,10,0,0) };
            row.Children.Add(new Border { CornerRadius=new CornerRadius(11),Width=22,Height=22,Margin=new Thickness(0,2,10,0),
                VerticalAlignment=VerticalAlignment.Top,Background=new SolidColorBrush(Color.FromRgb(0,119,181)),
                Child=new TextBlock { Text=number,Foreground=Brushes.White,HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center } });
            row.Children.Add(Label(text,14,number=="1"));
            steps.Children.Add(row);
        }
        Step("1","Mở LocalVault Sync trên điện thoại Android.");
        Step("2","Kết nối điện thoại với cùng mạng nội bộ như máy tính.");
        var pc=Chip(Label(Environment.MachineName,14,true),SymbolRegular.Desktop20,blue);
        pc.HorizontalAlignment=HorizontalAlignment.Left;
        pc.Margin=new Thickness(32,3,0,0);
        steps.Children.Add(pc);
        Step("3","Chọn Quét QR và hướng camera vào mã bên cạnh.");
        var tip=Label("Nếu không quét được, hãy tạo mã mới.",12);
        tip.Opacity=0.75;
        steps.Children.Add(WithIcon(SymbolRegular.Info20,tip));
        var actions=new WrapPanel();
        actions.Children.Add(ActionButton("Hủy kết nối",LeavePairing));
        actions.Children.Add(ActionButton("Sao chép mã",()=>{
            if(DateTime.UtcNow>=expires){MessageBox.Show(this,"Hãy tạo mã mới.");return;}
            Clipboard.SetText(invitation);
            tip.Text="Đã sao chép mã một lần. Chỉ dán trên điện thoại của bạn.";
        }));
        steps.Children.Add(actions);
    }

    void LeavePairing()
    {
        host.CancelInvite();
        clock.Stop();
        codeImage.Source=null;
        invite.Visibility=pairingHeader.Visibility=Visibility.Collapsed;
        normalHeader.Visibility=group.Visibility=list.Visibility=Visibility.Visible;
        scroll.ScrollToTop();
        signature="";
    }

    void TickCode()
    {
        int seconds=(int)Math.Ceiling((expires-DateTime.UtcNow).TotalSeconds);
        countdown.Text=seconds>0 ? $"Mã dùng một lần · còn {seconds} giây" : "Mã đã hết hạn";
        if(seconds>0)return;
        clock.Stop();
        host.CancelInvite();
        codeImage.Source=null;
        codeBox.Visibility=Visibility.Collapsed;
    }

    string invitation="";
    void ShowCode()
    {
        draft.Clear();
        revokedTab=false;
        expires=DateTime.UtcNow.AddMinutes(3);
        using var qr = QRCodeGenerator.GenerateQrCode(invitation=host.Invite(), QRCodeGenerator.ECCLevel.M);
        using var png = new PngByteQRCode(qr);
        using var bytes = new MemoryStream(png.GetGraphic(8));
        var img = new BitmapImage();
        img.BeginInit(); img.CacheOption = BitmapCacheOption.OnLoad; img.StreamSource = bytes; img.EndInit();
        codeImage.Source=img;
        normalHeader.Visibility=group.Visibility=list.Visibility=Visibility.Collapsed;
        invite.Visibility=pairingHeader.Visibility=codeBox.Visibility=Visibility.Visible;
        TickCode();
        clock.Start();
        scroll.ScrollToTop();
    }

    static string DeviceDetails(string? key, string? model) =>
        (key == null ? "Chưa có mã thiết bị · Cập nhật LocalVault Sync" : "Mã thiết bị  " + PhoneIdentity.Code(key))
        + (string.IsNullOrWhiteSpace(model) ? "" : "    ·    " + model);

    string? Approve(PhoneIdentity identity)
    {
        if (!IsVisible) return null;
        LeavePairing();
        var dialog = new Window
        {
            Owner = this,
            Title = "Xác nhận ghép nối",
            Width = 600,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        ApplySurface(dialog);
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(Label($"Cho phép {identity.Name} sao lưu vào kho này?", 18, true));
        var code=Chip(Label(DeviceDetails(identity.DeviceKey,null),14,true),SymbolRegular.Phone20,
            vault.Config.Theme=="Light"?Colors.SteelBlue:Colors.DeepSkyBlue);
        code.HorizontalAlignment=HorizontalAlignment.Left;
        code.Margin=new Thickness(0,9,0,10);panel.Children.Add(code);
        var known = host.Store.FindDevice(identity.DeviceKey);
        var legacy = host.Store.List().Where(d => d.Phone.DeviceKey == null).ToList();
        var options = new ComboBox { Margin = new Thickness(0, 10, 0, 10) };
        options.Items.Add(new ComboBoxItem { Content = "Thiết lập như thiết bị mới", Tag = "" });
        foreach (var d in legacy) options.Items.Add(new ComboBoxItem
        {
            Content = $"Khôi phục • {d.Phone.Name} · {PhoneIdentity.Code(d.Phone.Id)} · {d.Last} · {d.Count:N0} tệp · {d.Bytes / 1048576d:N1} MB",
            Tag = d.Phone.Id
        });
        options.SelectedIndex = 0;
        if (known != null)
        {
            panel.Children.Add(Label($"Đã nhận ra máy từng lưu với tên “{known.Name}”. Ghép lại sẽ giữ album và lịch sử, đồng thời ngắt kết nối cũ."));
        }
        else
        {
            panel.Children.Add(Label("Máy mới sẽ có danh sách album và lịch sử riêng."));
            if (legacy.Count > 0)
            {
                panel.Children.Add(Label("Chỉ chọn khôi phục nếu đây là hồ sơ cũ của chính máy này. Kết nối cũ sẽ bị ngắt."));
                panel.Children.Add(options);
            }
        }
        if (identity.DeviceKey != null) panel.Children.Add(Label("Hãy đối chiếu mã trên điện thoại trước khi cho phép."));
        var bar = new WrapPanel();
        bar.Children.Add(ActionButton(known == null ? "Cho phép" : "Cho phép ghép lại", () => dialog.DialogResult = true, ControlAppearance.Primary));
        bar.Children.Add(ActionButton("Từ chối", () => dialog.DialogResult = false));
        var layout=new StackPanel();
        var top=new DockPanel();
        var art=new Grid { Width=110,Height=115,Margin=new Thickness(20,0,0,0) };
        art.Children.Add(new SymbolIcon(SymbolRegular.Phone20){FontSize=68,Foreground=Brushes.SkyBlue,
            HorizontalAlignment=HorizontalAlignment.Left,VerticalAlignment=VerticalAlignment.Top});
        art.Children.Add(new SymbolIcon(SymbolRegular.ArrowSync16){FontSize=28,Foreground=Brushes.SteelBlue,
            HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Top});
        art.Children.Add(new SymbolIcon(SymbolRegular.LockClosed20){FontSize=54,Foreground=Brushes.SteelBlue,
            HorizontalAlignment=HorizontalAlignment.Right,VerticalAlignment=VerticalAlignment.Bottom});
        top.Children.Add(art);top.Children.Add(panel);layout.Children.Add(top);
        layout.Children.Add(new Separator());
        bar.HorizontalAlignment=HorizontalAlignment.Right;bar.Margin=new Thickness(16);
        layout.Children.Add(bar);dialog.Content=layout;
        return dialog.ShowDialog() == true ? known?.Id ?? (string)((ComboBoxItem)options.SelectedItem).Tag : null;
    }

    void Update()
    {
        capacity.Text=$"Còn trống {vault.ImportService.CheckAvailableDiskSpace(0).FreeBytes / 1073741824d:N1} GB";
        if (invite.Visibility == Visibility.Visible) return;
        var devices = host.Store.List().Where(d => !d.Phone.Revoked).ToList();
        var history = host.Store.Revocations();
        info.Text = $"LAN  •  {Environment.MachineName}  •  {capacity.Text}   {host.Error}";
        string Status(Phone p) =>
            host.Activity.TryGetValue(p.Id, out var a) && (DateTime.UtcNow - a.Seen).TotalSeconds < 12 ? "Trực tuyến  ·  " + a.Status : "Chờ kết nối";
        string key = host.PreviewVersion + "|" + string.Join("|", devices.Select(d => $"{d.Phone.Id}:{d.Phone.Revision}:{d.Count}:{d.Last}:{d.Error}:{Status(d.Phone)}"));
        key = $"{host.Store.FolderVersion}:{revokedTab}:{history.Length}:{history.FirstOrDefault()?.Id}:" + key;
        foreach(var log in logs.Values)if(log.IsVisible)((Action)log.Tag)();
        if (key == signature && list.Children.Count > 0) return;
        if (System.Windows.Input.Keyboard.FocusedElement is Wpf.Ui.Controls.TextBox field && field.Tag as string=="folderSearch" && key!=signature && signature!="") return;
        signature = key;
        list.Children.Clear();
        tabs.Children.Clear();
        tabs.Children.Add(Tab("Kết nối", devices.Count, false));
        tabs.Children.Add(Tab("Thu hồi", history.Length, true));
        if (revokedTab) { ShowRevocations(history); return; }
        if (devices.Count == 0) list.Children.Add(Label("\nChưa có thiết bị. Chọn Thêm thiết bị để ghép nối lần đầu.\nSau đó chỉ cần mở cả hai ứng dụng để tự sao lưu ảnh và video."));
        foreach (var d in devices)
        {
            var p = d.Phone;
            var card = new StackPanel();
            var surface = new Border
            {
                Child = card,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(16),
                Margin = new Thickness(0, 14, 8, 0)
            };
            surface.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorDefaultBrush");
            surface.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");
            list.Children.Add(surface);
            bool online=host.Activity.TryGetValue(p.Id,out var live) && DateTime.UtcNow-live.Seen<TimeSpan.FromSeconds(12);
            bool dark=vault.Config.Theme!="Light";
            var blue=dark?Colors.DeepSkyBlue:Colors.SteelBlue;
            var green=dark?Colors.MediumAquamarine:Colors.SeaGreen;
            var header=new StackPanel();
            var title=new WrapPanel();
            title.Children.Add(Label(p.Name,18,true));
            title.Children.Add(Chip(Label(online?"Trực tuyến":"Ngoại tuyến",12,true),SymbolRegular.Globe24,online?green:Colors.Gray));
            header.Children.Add(title);
            var code=Label("Mã thiết bị   "+PhoneIdentity.Code(p.DeviceKey??p.Id),13);
            code.Opacity=.74;
            header.Children.Add(code);
            var line=WithIcon(SymbolRegular.Phone20,header);
            var icon=(SymbolIcon)line.Children[0];
            icon.FontSize=32; icon.Foreground=new SolidColorBrush(blue);
            card.Children.Add(line);
            if(online && !p.Paused && live.Progress is { } t)
            {
                double percent=Math.Clamp(100d*t.Done/Math.Max(1,t.Count),0,100);
                var progress=new WrapPanel { Margin=new Thickness(0,8,0,4) };
                progress.Children.Add(Label($"Đang sao lưu {t.Done:N0} / {t.Count:N0} tệp",15,true));
                progress.Children.Add(Chip(Label($"{percent:N1}%",12,true),SymbolRegular.ArrowSync16,blue));
                card.Children.Add(progress);
                card.Children.Add(new ProgressBar { Height=8,Value=percent,Maximum=100,
                    Foreground=SyncStripe.Create() });
                var stats=new WrapPanel { Margin=new Thickness(-8,6,0,4) };
                stats.Children.Add(Chip(Label($"{t.Speed/1048576:N1} MB/s",13,true),SymbolRegular.Flash16,dark?Colors.Orange:Colors.DarkGoldenrod));
                stats.Children.Add(Chip(Label($"{t.Sent/1048576d:N1} MB / {t.Total/1048576d:N1} MB",13,true),SymbolRegular.Save20,blue));
                if(t.Speed>0)stats.Children.Add(Chip(Label($"Còn ~{Math.Ceiling(Math.Max(0d,(double)t.Total-t.Sent)/t.Speed):N0} s",13),SymbolRegular.Timer20,blue));
                card.Children.Add(stats);
            }
            var last = string.IsNullOrWhiteSpace(d.Last) ? "Chưa sao lưu" : $"Lần lưu cuối  {d.Last}";
            var saved=Label($"{d.Count:N0} tệp     ·     {d.Bytes / 1048576d:N1} MB     ·     {last}",13);
            saved.Opacity=.75;
            card.Children.Add(saved);
            var buttons = new WrapPanel();
            card.Children.Add(buttons);
            string? active = expanded.GetValueOrDefault(p.Id);
            void Edit(Func<Phone, Phone> change) => host.Store.Save(change(host.Store.Get(p.Id)));
            void Tool(string id, string caption, Action? click = null)
            {
                var tool=ActionButton(caption, () =>
                {
                    click?.Invoke();
                    if(active=="folders")foreach(var album in p.Albums)draft.Remove((p.Id,album.Id));
                    if (active == id && click == null) expanded.Remove(p.Id);
                    else expanded[p.Id] = id;
                    signature = "";
                }, (active??"pause")==id ? ControlAppearance.Primary : ControlAppearance.Secondary);
                tool.Icon=new SymbolIcon(id switch {
                    "pause"=>p.Paused?SymbolRegular.Play16:SymbolRegular.Pause16,
                    "scan"=>SymbolRegular.ArrowClockwise16,"folders"=>SymbolRegular.Folder20,
                    "history"=>SymbolRegular.History20,_=>SymbolRegular.Prohibited16 });
                if(id=="pause"){
                    tool.Background=new SolidColorBrush(p.Paused?Color.FromRgb(2,132,199):Color.FromRgb(245,158,11));
                    tool.BorderBrush=tool.Background;tool.Foreground=Brushes.White;
                    tool.MouseOverBackground=new SolidColorBrush(p.Paused?Color.FromRgb(3,105,161):Color.FromRgb(217,119,6));

                }
                buttons.Children.Add(tool);
            }
            Tool("pause", p.Paused ? "Tiếp tục" : "Tạm dừng", () => Edit(x => x with { Paused = !p.Paused }));
            Tool("scan", "Quét lại", () => Edit(x => x with { Scan = x.Scan + 1 }));
            Tool("folders", "Thư mục");
            Tool("history", "Lịch sử");
            Tool("revoke", "Thu hồi");

            card.Children.Add(new Separator { Margin = new Thickness(0, 8, 0, 6) });
            if (active is null or "pause")
            {
                var foot=new WrapPanel();
                var badge=Label(p.Paused?"Ⅱ  Đã tạm dừng":p.Albums.Any(a=>a.Selected)?"✓  Đã bật sao lưu":"Chưa chọn thư mục",13);
                badge.Foreground=new SolidColorBrush(p.Paused?Colors.DarkOrange:green);
                foot.Children.Add(badge);
                foot.Children.Add(Label("     ●   "+(online?live.Status:"Chờ kết nối"),13));
                card.Children.Add(foot);
                continue;
            }
            if (active == "history")
            {
                card.Children.Add(ActivityPanel(p.Id));
                continue;
            }
            if (active == "scan")
            {
                card.Children.Add(Label(p.Paused ? "Đã yêu cầu quét lại. Chọn Tiếp tục để bắt đầu." : "Đã gửi yêu cầu đối chiếu lại các thư mục đã chọn."));
                card.Children.Add(ActionButton("Sao lưu lại tệp đã xóa", () =>
                {
                    if (MessageBox.Show(this, "Cho phép nhập lại tệp đã xóa vĩnh viễn của máy này?", "Sao lưu lại", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
                    {
                        host.Store.AllowReimport(p.Id); Edit(x => x with { Scan = x.Scan + 1 });
                    }
                }));
                continue;
            }
            if (active == "revoke")
            {
                card.Children.Add(Label($"Ngắt kết nối {p.Name}? Ảnh đã lưu sẽ được giữ lại."));
                var confirm = new WrapPanel();
                confirm.Children.Add(ActionButton("Xác nhận thu hồi", () =>
                {
                    host.Store.Save(p with { Revoked = true });
                    host.Disconnect(p.Id);
                    expanded.Remove(p.Id);
                    foreach (var a in p.Albums) draft.Remove((p.Id,a.Id));
                }, ControlAppearance.Danger));
                confirm.Children.Add(ActionButton("Hủy", () => { expanded.Remove(p.Id); signature = ""; }));
                card.Children.Add(confirm);
                continue;
            }
            if (p.Albums.Length == 0)
            {
                card.Children.Add(Label("Đang chờ quyền đọc ảnh và video trên Android."));
                continue;
            }
            bool Selected(Album a) => draft.GetValueOrDefault((p.Id,a.Id),a.Selected);
            int count = p.Albums.Count(Selected);
            var tools = new WrapPanel();
            var folderTitle=WithIcon(SymbolRegular.Folder20,Label("Thư mục sao lưu",15,true));
            folderTitle.VerticalAlignment=VerticalAlignment.Center;
            var heading=new StackPanel {Orientation=Orientation.Horizontal};
            heading.Children.Add(folderTitle);
            var counter=Chip(Label($"Đã chọn {count} / {p.Albums.Length}",12,true),SymbolRegular.Checkmark16,green);
            counter.Margin=new Thickness(12,0,0,0);heading.Children.Add(counter);
            var frame=new Border { Child=heading,Padding=new Thickness(9,3,9,3),CornerRadius=new CornerRadius(8),
                BorderThickness=new Thickness(1),VerticalAlignment=VerticalAlignment.Center };
            frame.SetResourceReference(Border.BorderBrushProperty,"ControlElevationBorderBrush");
            tools.Children.Add(frame);
            var selectAll=ActionButton(count == p.Albums.Length ? "Bỏ chọn tất cả" : "Chọn tất cả", () =>
            {
                foreach (var a in p.Albums)
                {
                    bool select = count != p.Albums.Length;
                    if (a.Selected == select) draft.Remove((p.Id,a.Id));
                    else draft[(p.Id,a.Id)] = select;
                }
                signature = "";
            });
            selectAll.Icon=new SymbolIcon(SymbolRegular.CheckboxChecked20);
            var commands=new StackPanel {Orientation=Orientation.Horizontal};
            commands.Children.Add(selectAll);tools.Children.Add(commands);
            var save = ActionButton("Lưu và sao lưu", () =>
            {
                Edit(x => x with { Albums = x.Albums.Select(a => a.Selected == Selected(a)
                    ? a : a with { Selected=Selected(a), Status=null }).ToArray() });
                foreach (var a in p.Albums) draft.Remove((p.Id,a.Id));
            }, ControlAppearance.Primary);
            save.IsEnabled = p.Albums.Any(a => draft.ContainsKey((p.Id,a.Id)));
            save.Icon=new SymbolIcon(SymbolRegular.CloudArrowUp20);
            commands.Children.Add(save);
            var searchBox=new Wpf.Ui.Controls.TextBox { Tag="folderSearch",Icon=new SymbolIcon(SymbolRegular.Search16),PlaceholderText="Tìm kiếm thư mục…", Width=210,Margin=new Thickness(4,6,0,6), Text=folderFilters.GetValueOrDefault(p.Id,"") };

            var remaining=host.Store.Remaining(p);
            long total=remaining.Values.Sum(r=>(long)r.Count);
            bool uncertain=remaining.Values.Any(r=>r.Estimated);
            var summary=Label(uncertain&&total==0?"Chờ đối chiếu":total==0?"Đã sao lưu toàn bộ":
                $"{(uncertain?"≈ ":"")}{total:N0} tệp chưa lưu",12);
            summary.ToolTip="Tổng số tệp chưa lưu trong tất cả thư mục. Dấu ≈ cho biết số ước tính.";
            summary.Foreground=new SolidColorBrush(total==0&&!uncertain?green:dark?Colors.Goldenrod:Colors.DarkGoldenrod);
            summary.VerticalAlignment=VerticalAlignment.Center;
            summary.Margin=new Thickness(14,0,16,0);
            tools.Children.Insert(1,summary);
            var toolbar=new Grid {Margin=new Thickness(0,4,7,4)};
            toolbar.ColumnDefinitions.Add(new ColumnDefinition());
            toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width=GridLength.Auto });
            toolbar.RowDefinitions.Add(new RowDefinition {Height=GridLength.Auto});
            toolbar.RowDefinitions.Add(new RowDefinition {Height=GridLength.Auto});
            toolbar.Children.Add(tools);
            toolbar.Children.Add(searchBox);

            tools.Measure(new Size(double.PositiveInfinity,double.PositiveInfinity));
            var required=tools.DesiredSize.Width+searchBox.Width+12;
            toolbar.SizeChanged+=(_,_)=>{
                bool narrow=toolbar.ActualWidth<required;
                bool split=narrow&&toolbar.ActualWidth<required-222;
                if(split&&commands.Parent==tools){
                    tools.Children.Remove(commands);
                    toolbar.Children.Add(commands);
                    Grid.SetRow(commands,1);
                }else if(!split&&commands.Parent==toolbar){
                    toolbar.Children.Remove(commands);
                    Grid.SetRow(commands,0);
                    tools.Children.Add(commands);
                }
                toolbar.ColumnDefinitions[0].Width=split?new GridLength(290):new GridLength(1,GridUnitType.Star);
                toolbar.ColumnDefinitions[1].Width=split?new GridLength(1,GridUnitType.Star):GridLength.Auto;
                Grid.SetColumnSpan(tools,split?2:1);
                Grid.SetRow(searchBox,narrow?1:0);
                Grid.SetColumn(searchBox,narrow&&!split?0:1);
                searchBox.Width=narrow?double.NaN:210;
                searchBox.HorizontalAlignment=narrow?HorizontalAlignment.Stretch:HorizontalAlignment.Right;
            };
            card.Children.Add(toolbar);
            var grid = new WrapPanel();
            grid.SizeChanged+=(_,_)=>{
                int columns=Math.Max(1,(int)(grid.ActualWidth/126));
                grid.ItemWidth=Math.Floor(grid.ActualWidth/columns);
            };
            card.Children.Add(grid);
            var empty=Label("Không tìm thấy thư mục phù hợp.");
            card.Children.Add(empty);
            void Filter(){
                folderFilters[p.Id]=searchBox.Text;
                int shown=0;
                foreach(FrameworkElement item in grid.Children){
                    if(item.Tag==null){item.Visibility=searchBox.Text.Length==0?Visibility.Visible:Visibility.Collapsed;continue;}
                    bool match=item.Tag is string path && path.Contains(searchBox.Text.Trim(),StringComparison.OrdinalIgnoreCase);
                    item.Visibility=match?Visibility.Visible:Visibility.Collapsed;
                    if(match)shown++;
                }
                empty.Visibility=shown==0?Visibility.Visible:Visibility.Collapsed;
            }

            foreach (var a in p.Albums)
            {
                bool selected = Selected(a);
                grid.Children.Add(FolderTile(p.Id,a,remaining[a.Id],selected,() =>
                {
                    if (selected == a.Selected) draft[(p.Id,a.Id)] = !selected;
                    else draft.Remove((p.Id,a.Id));
                    signature = "";
                    Update();
                }));
            }
            var addFolder=ActionButton("Thêm thư mục",()=>{
                var picker=new Window { Title="Thêm thư mục sao lưu",Owner=this,Width=420,Height=420,WindowStartupLocation=WindowStartupLocation.CenterOwner };
                ApplySurface(picker);
                var choices=new StackPanel { Margin=new Thickness(16) };
                choices.Children.Add(Label("Chọn thư mục có ảnh hoặc video trên điện thoại.",14,true));
                foreach(var album in p.Albums.Where(a=>!Selected(a))){
                    var choose=new Button {Content=album.Name,Margin=new Thickness(0,4,0,0)};
                    choose.Click+=(_,_)=>{
                        if(album.Selected)draft.Remove((p.Id,album.Id));else draft[(p.Id,album.Id)]=true;
                        signature="";picker.Close();
                    };
                    choices.Children.Add(choose);
                }
                picker.Content=new ScrollViewer {Content=choices};picker.ShowDialog();
            });
            addFolder.Icon=new SymbolIcon(SymbolRegular.Add20);
            addFolder.Padding=new Thickness(4);addFolder.FontSize=12;
            addFolder.HorizontalAlignment=HorizontalAlignment.Stretch;addFolder.Height=146;addFolder.IsEnabled=count<p.Albums.Length;
            grid.Children.Add(addFolder);
            searchBox.TextChanged+=(_,_)=>Filter();
            Filter();
        }
    }

    readonly Dictionary<string,StackPanel> logs=new();
    StackPanel ActivityPanel(string id)
    {
        if(logs.TryGetValue(id,out var existing)){
            if(existing.Parent is Panel parent)parent.Children.Remove(existing);
            ((Action)existing.Tag)();
            return existing;
        }
        var root=logs[id]=new StackPanel();
        var heading=Label("Lịch sử hoạt động",15,true);
        root.Children.Add(heading);
        var filters=new WrapPanel();root.Children.Add(filters);
        var actions=new WrapPanel();root.Children.Add(actions);
        var search=new TextBox { Height=36,VerticalContentAlignment=VerticalAlignment.Center, Width=176,Margin=new Thickness(0,6,8,6),Padding=new Thickness(6),ToolTip="Tìm trong lịch sử" };
        var searchTitle=Label("Tìm kiếm",13);
        searchTitle.VerticalAlignment=VerticalAlignment.Center;
        searchTitle.Margin=new Thickness(0,0,10,0);
        actions.Children.Add(searchTitle);actions.Children.Add(search);
        var date=new DatePicker { Height=36,VerticalContentAlignment=VerticalAlignment.Center, Width=150,Margin=new Thickness(0,6,8,6) };actions.Children.Add(date);
        var warning=new Border {Background=new SolidColorBrush(Color.FromArgb(38,225,65,40)),Padding=new Thickness(8),CornerRadius=new CornerRadius(6)};
        root.Children.Add(warning);
        var table=new ListView {MaxHeight=285,Margin=new Thickness(0,8,0,0)};
        table.SetResourceReference(Control.BackgroundProperty,"ApplicationBackgroundBrush");
        table.SetResourceReference(Control.ForegroundProperty,"TextFillColorPrimaryBrush");
        table.SetResourceReference(Control.BorderBrushProperty,"ControlElevationBorderBrush");
        var view=new GridView();table.View=view;
        var headerStyle=new Style(typeof(GridViewColumnHeader));
        var template=new ControlTemplate(typeof(GridViewColumnHeader));
        var header=new FrameworkElementFactory(typeof(ContentPresenter));
        header.SetValue(FrameworkElement.MarginProperty,new Thickness(7,8,0,8));
        header.SetBinding(ContentPresenter.ContentProperty,new System.Windows.Data.Binding("Content"){RelativeSource=System.Windows.Data.RelativeSource.TemplatedParent});
        template.VisualTree=header;
        headerStyle.Setters.Add(new Setter(Control.TemplateProperty,template));
        headerStyle.Setters.Add(new Setter(Control.FontWeightProperty,FontWeights.SemiBold));
        headerStyle.Setters.Add(new Setter(Control.ForegroundProperty,new DynamicResourceExtension("TextFillColorPrimaryBrush")));
        view.ColumnHeaderContainerStyle=headerStyle;
        table.SizeChanged+=(_,_)=>{
            bool narrow=table.ActualWidth<680;
            view.Columns[0].Width=narrow?130:148;
            view.Columns[1].Width=narrow?94:108;
            view.Columns[3].Width=narrow?78:103;
            view.Columns[2].Width=Math.Max(120,table.ActualWidth-(narrow?332:390));
        };
        foreach(var (caption,field,width) in new[]{("Thời gian","Time",148),("Trạng thái","State",108),("Hoạt động / Chi tiết","Message",305),("Phân loại","Group",103)})
        {
            var column=new GridViewColumn { Header=caption,Width=width };
            if(field=="State"){
                var text=new FrameworkElementFactory(typeof(TextBlock));
                text.SetBinding(TextBlock.TextProperty,new System.Windows.Data.Binding(field));
                text.SetBinding(TextBlock.ForegroundProperty,new System.Windows.Data.Binding("Tint"));
                text.SetValue(TextBlock.FontWeightProperty,FontWeights.SemiBold);
                column.CellTemplate=new DataTemplate {VisualTree=text};
            }else column.DisplayMemberBinding=new System.Windows.Data.Binding(field);
            view.Columns.Add(column);
        }
        root.Children.Add(table);
        var footer=Label("",12);root.Children.Add(footer);
        int filter=0;
        PhoneStore.ActivityEntry[] rows=[];
        void Details(PhoneStore.ActivityEntry e)=>MessageBox.Show(this,e.Time+"\n"+e.Message,"Chi tiết hoạt động");
        void Draw()
        {
            var data=rows.Select(e=>{
                bool compare=e.Message.Contains("đối chiếu",StringComparison.OrdinalIgnoreCase);
                bool paused=e.Message.Contains("tạm dừng",StringComparison.OrdinalIgnoreCase);
                bool system=e.Message.Contains("Ghép")||e.Message.Contains("Khôi phục")||e.Message.Contains("Thu hồi");
                int type=e.Error?3:system?2:1;
                return new {Entry=e,e.Time,e.Message,Type=type,Group=e.Error?"Lỗi":system?"Hệ thống":compare?"Đối chiếu":"Sao lưu",
                    State=e.Error?"Lỗi":paused?"Tạm dừng":compare?"Đối chiếu":system?"Thiết bị":e.Message.StartsWith("Đã sao lưu")?"Hoàn tất":"Thông tin",
                    Tint=e.Error?Brushes.IndianRed:paused?Brushes.DarkOrange:system?Brushes.Teal:Brushes.DodgerBlue};
            }).Where(a=>(filter==0||filter==a.Type)&&a.Message.Contains(search.Text,StringComparison.OrdinalIgnoreCase)
                &&(date.SelectedDate==null||a.Time.StartsWith(date.SelectedDate.Value.ToString("yyyy-MM-dd")))).ToArray();
            table.ItemsSource=data;
            footer.Text=$"Hiển thị {data.Length} / {rows.Length} sự kiện";
        }
        void Reload()
        {
            var next=host.Store.Events(id);
            if(next.SequenceEqual(rows)&&filters.Children.Count>0)return;
            rows=next;
            heading.Text=$"Lịch sử hoạt động   ({rows.Length} sự kiện)";
            void Tabs(){
                filters.Children.Clear();
                foreach(var caption in new[]{"Tất cả","Đối chiếu & Sao lưu","Hệ thống",$"Lỗi & Cảnh báo ({rows.Count(e=>e.Error)})"}){
                    int index=filters.Children.Count;
                    filters.Children.Add(ActionButton(caption,()=>{filter=index;Tabs();Draw();},filter==index?ControlAppearance.Primary:ControlAppearance.Secondary));
                }
            }
            Tabs();
            var error=rows.FirstOrDefault(e=>e.Error);
            warning.Visibility=error==null?Visibility.Collapsed:Visibility.Visible;
            if(error!=null){
                var line=new DockPanel();
                var detail=ActionButton("Xem chi tiết",()=>Details(error));
                DockPanel.SetDock(detail,Dock.Right);line.Children.Add(detail);
                line.Children.Add(Label($"⚠  Lỗi gần nhất  {error.Time} — {error.Message}",12));warning.Child=line;
            }
            Draw();
        }
        table.MouseDoubleClick+=(_,_)=>{if(table.SelectedItem is {} item && item.GetType().GetProperty("Entry")?.GetValue(item) is PhoneStore.ActivityEntry e)Details(e);};
        search.TextChanged+=(_,_)=>Draw();date.SelectedDateChanged+=(_,_)=>Draw();
        actions.Children.Add(ActionButton("Bỏ lọc",()=>{filter=0;search.Clear();date.SelectedDate=null;filters.Children.Clear();Reload();}));
        actions.Children.Add(ActionButton("Xóa lịch sử",()=>{
            if(rows.Length==0)return;
            var through=rows[0].Id;
            if(MessageBox.Show(this,"Xóa lịch sử hoạt động của thiết bị này? Ảnh và tiến độ sẽ được giữ lại.","Xóa lịch sử",MessageBoxButton.YesNo,MessageBoxImage.Question,MessageBoxResult.No)==MessageBoxResult.Yes){
                host.Store.ClearEvents(id,through);Reload();
            }
        }));
        root.Tag=(Action)Reload;Reload();return root;
    }

    Button FolderTile(string device, Album album, PhoneStore.FolderRemaining remaining, bool selected, Action toggle)
    {
        var accent = new SolidColorBrush(Color.FromRgb(19,122,222));
        var tile = new StackPanel();
        var photo = new Grid { Height=80 };
        photo.SizeChanged+=(_,_)=>photo.Clip=new RectangleGeometry(new Rect(0,0,photo.ActualWidth,photo.ActualHeight),8,8);
        photo.SetResourceReference(Panel.BackgroundProperty,"ControlFillColorTertiaryBrush");
        if (host.Preview(device,album.Id) is { } source)
            photo.Children.Add(new Image { Source=source, Stretch=Stretch.UniformToFill });
        else photo.Children.Add(new SymbolIcon(SymbolRegular.Folder20) { FontSize=34, VerticalAlignment=VerticalAlignment.Center });
        photo.Children.Add(new Border {
            Background=selected?accent:new SolidColorBrush(Color.FromArgb(130,30,34,40)), BorderBrush=selected?Brushes.White:Brushes.Gray,
            BorderThickness=new Thickness(1.5), CornerRadius=new CornerRadius(11), Width=21, Height=21,
            HorizontalAlignment=HorizontalAlignment.Right, VerticalAlignment=VerticalAlignment.Top, Margin=new Thickness(4),
            Child=selected?new SymbolIcon(SymbolRegular.Checkmark16){ Foreground=Brushes.White, FontSize=14 }:null
        });
        bool complete=remaining.Count==0&&!remaining.Estimated;
        if(complete&&selected)photo.Children.Add(new Border { BorderBrush=Brushes.MediumSeaGreen,
            BorderThickness=new Thickness(2),CornerRadius=new CornerRadius(8) });
        tile.Children.Add(photo);
        void Line(string text, bool bold=false, Brush? color=null)
        {
            var t=Label(text,bold?13:text=="Đã sao lưu toàn bộ"?10:11,bold);
            if(color!=null)t.Foreground=color;
            t.TextWrapping=TextWrapping.NoWrap;
            t.TextTrimming=TextTrimming.CharacterEllipsis;
            t.Margin=new Thickness(2,bold?5:1,2,0);
            tile.Children.Add(t);
        }
        var name = Path.GetFileName(album.Name.TrimEnd('/','\\'));
        Line(string.IsNullOrEmpty(name) ? "Thư mục gốc" : name,true);
        string pending=complete?"Đã sao lưu toàn bộ":remaining.Estimated&&remaining.Count==0?"Chờ đối chiếu":
            $"Còn {(remaining.Estimated?"≈ ":"")}{remaining.Count:N0} mục";
        bool night=vault.Config.Theme!="Light";
        if(complete||remaining.Count==0)
            Line(pending,false,complete?(night?Brushes.MediumAquamarine:Brushes.SeaGreen):null);
        else
        {
            var countLine=new DockPanel { Margin=new Thickness(2,1,2,0) };
            var amount=new TextBlock { Text=$"{(remaining.Estimated?"≈ ":"")}{remaining.Count:N0}",FontSize=12 };
            DockPanel.SetDock(amount,Dock.Right);
            countLine.Children.Add(amount);
            countLine.Children.Add(new TextBlock {Text="Còn",FontSize=12});
            tile.Children.Add(countLine);
        }
        var detail=album.Status is "Đã đối chiếu" or "Đã sao lưu toàn bộ" ? null : album.Status;
        if(selected&&complete)
        {
            tile.Children.Add(new Border { Background=accent,CornerRadius=new CornerRadius(10),
                HorizontalAlignment=HorizontalAlignment.Left,Padding=new Thickness(7,1,7,1),Margin=new Thickness(1,2,0,0),
                Child=new TextBlock {Text="✓  Đã chọn",Foreground=Brushes.White,FontSize=11,FontWeight=FontWeights.SemiBold} });
        }
        else Line(selected?detail??"Đã chọn":remaining.Estimated?"Chờ đối chiếu":"Chưa chọn",false,
            !selected&&remaining.Estimated?(night?Brushes.Goldenrod:Brushes.DarkGoldenrod):null);
        var button = new Button {
            HorizontalAlignment=HorizontalAlignment.Stretch, HorizontalContentAlignment=HorizontalAlignment.Stretch, Tag=album.Name+" "+album.Id, Content=tile, Margin=new Thickness(0,4,7,4), Padding=new Thickness(7), CornerRadius=new CornerRadius(12),
            BorderThickness=new Thickness(1), ToolTip=$"{album.Id}\n{pending} · Tổng {album.Count:N0} mục · {album.Bytes/1048576d:N1} MB\n{detail}",
            BorderBrush=selected?accent:new SolidColorBrush(Color.FromArgb(70,125,139,156))
        };
        if(selected)button.Background=new SolidColorBrush(Color.FromArgb(42,8,144,224));
        System.Windows.Automation.AutomationProperties.SetName(button,album.Name+(selected?", đã chọn":", chưa chọn"));
        button.Click+=(_,_)=>toggle();
        return button;
    }
}

public static class SyncStripe
{
    public static DrawingBrush Create()
    {
        var drawing=new DrawingGroup();
        using(var dc=drawing.Open()){
            dc.DrawRectangle(Brushes.DodgerBlue,null,new Rect(0,0,16,16));
            var pen=new Pen(new SolidColorBrush(Color.FromArgb(78,255,255,255)),5);
            for(int i=0;i<=32;i+=16)dc.DrawLine(pen,new Point(i,0),new Point(i-16,16));
        }
        var tile=new Rect(0,0,16,16);
        var brush=new DrawingBrush(drawing){TileMode=TileMode.Tile,ViewboxUnits=BrushMappingMode.Absolute,
            Viewbox=tile,ViewportUnits=BrushMappingMode.Absolute,Viewport=tile};
        var transform=new TranslateTransform();
        brush.Transform=transform;
        transform.BeginAnimation(TranslateTransform.XProperty,new System.Windows.Media.Animation.DoubleAnimation(0,16,TimeSpan.FromMilliseconds(650)){
            RepeatBehavior=System.Windows.Media.Animation.RepeatBehavior.Forever});
        return brush;
    }
    public static void Start(object sender,RoutedEventArgs e)
    {
        if(sender is ProgressBar bar)bar.Foreground=Create();
    }
}
