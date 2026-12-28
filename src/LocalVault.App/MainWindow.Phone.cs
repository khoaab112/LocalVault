using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalVault.Core.Sync;
using LocalVault.Wpd;
using LocalVault.App.Localization;
using LocalVault.App.Dialogs;
using LocalVault.App.Controls;
using QRCoder;
using ControlAppearance = Wpf.Ui.Controls.ControlAppearance;
using SymbolIcon = Wpf.Ui.Controls.SymbolIcon;
using SymbolRegular = Wpf.Ui.Controls.SymbolRegular;
using Button = Wpf.Ui.Controls.Button;

namespace LocalVault.App;

public partial class MainWindow
{
    PhoneHost? _phoneHost;
    Task<PhoneHost>? _phoneHostInitTask;
    bool _phoneQueueReloading;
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
            void Restore() { Show(); WindowState = WindowState.Normal; Activate(); _phoneTray.Visible = false; RefreshPhoneQueue(); }
            _phoneTray.DoubleClick += (_, _) => Restore();
            menu.Items.Add("Mở LocalVault", null, (_, _) => Restore());
            menu.Items.Add("Thoát", null, (_, _) => { Restore(); _exitFromTray = true; Close(); _exitFromTray = false; });
        }
        _phoneTray.Visible = true;
        Hide();
        TrimMemoryForBackgroundOrIdle(clearTimelineCache: true, thumbKeepCount: 150);
    }
    bool _phoneChanged;
    volatile bool _jobsChanged = true;
    PhoneJob[] _jobs = [];
    DownloadJobSummary[] _downloadJobs = [];
    static readonly Brush BackupIconBrush = new SolidColorBrush(Color.FromRgb(49, 139, 226));
    static readonly Brush DownloadIconBrush = new SolidColorBrush(Color.FromRgb(22, 163, 74));

    record BackupRow(string Id, string Title, string Status, string Action, bool Busy, bool Waiting,
        double Percent, double Speed, bool Indeterminate, Visibility Bar, bool Paused, string Name, PhoneHost.Transfer? Progress,
        bool IsDownload = false, bool CanCancel = false, bool CanRetry = false, bool CanDismiss = false, string? CustomDetail = null)
    {
        public bool CanToggle => IsDownload ? (Busy || Waiting || Paused) : ((Busy || Paused) && Action!="Đang tạm dừng…");
        public Visibility ActionVisibility => !IsDownload || CanToggle ? Visibility.Visible : Visibility.Collapsed;
        public Visibility CancelVisibility => CanCancel ? Visibility.Visible : Visibility.Collapsed;
        public Visibility RetryVisibility => CanRetry ? Visibility.Visible : Visibility.Collapsed;
        public Visibility DismissVisibility => CanDismiss ? Visibility.Visible : Visibility.Collapsed;
        public SymbolRegular IconSymbol => IsDownload ? SymbolRegular.ArrowDownload20 : SymbolRegular.Phone20;
        public Brush IconBrush => IsDownload ? DownloadIconBrush : BackupIconBrush;
        public string PercentText => Indeterminate ? "" : $"{Percent:N1}%";
        public string Detail => CustomDetail ?? (Progress is { Count: > 0 } t
            ? Strings.T($"{t.Done:N0} / {t.Count:N0} tệp   ·   Còn {Math.Max(0,t.Count-t.Done):N0} mục   ·   Đã truyền {t.Sent/1048576d:N1} MB   ·   {Speed/1048576d:N1} MB/s",
                        $"{t.Done:N0} / {t.Count:N0} files   ·   {Math.Max(0,t.Count-t.Done):N0} left   ·   {t.Sent/1048576d:N1} MB sent   ·   {Speed/1048576d:N1} MB/s")
            : "");
        public Visibility DetailVisibility => !string.IsNullOrEmpty(Detail) ? Visibility.Visible : Visibility.Collapsed;
    }
    BackupRow[] _backups = [];

    void UpdateBulkSendToPhoneVisibility()
    {
        if (BtnBulkSendToPhone == null) return;
        bool inTrash = _currentSection == "trash";
        bool inLocked = _currentSection is "locked" or "locked_albums";
        bool eligible = !inTrash && !inLocked
            && _selectedMediaIds.Count > 0
            && _phoneHost != null
            && _phoneHost.HasOnlineDownloadDevice();
        if (eligible)
        {
            var selected = GetSelectedMediaItems();
            eligible = selected.Any(m => !m.IsLocked && m.TrashedAtUtc == null);
        }
        var target = eligible ? Visibility.Visible : Visibility.Collapsed;
        if (BtnBulkSendToPhone.Visibility != target)
            BtnBulkSendToPhone.Visibility = target;
    }

    void OnBulkSendToPhoneClick(object sender, RoutedEventArgs e)
    {
        if (_phoneHost is not { } host) return;
        var selected = GetSelectedMediaItems().Where(m => !m.IsLocked && m.TrashedAtUtc == null).ToList();
        if (selected.Count == 0) return;
        bool dark = !string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase);
        var dlg = new Dialogs.SendToPhoneDialog(host, selected, LoadCachedThumbnailBitmap, dark)
        {
            Owner = this
        };
        if (dlg.ShowDialog() == true && dlg.CreatedJob != null)
        {
            host.RequestUsbDownload(dlg.CreatedJob.DeviceId);
            _jobsChanged = true;
            RefreshPhoneQueue();
            ClearSelection();
        }
    }

    void UpdateConnectedPhoneBadge(PhoneHost host)
    {
        var connectedIds = host.AttachedUsb
            .Concat(host.Activity.Where(kv => DateTime.UtcNow - kv.Value.Seen < TimeSpan.FromSeconds(12)).Select(kv => kv.Key))
            .Distinct()
            .ToArray();
        if (connectedIds.Length == 0)
        {
            BtnPhoneConnected.Visibility = Visibility.Collapsed;
            return;
        }
        var names = new List<string>();
        foreach (var id in connectedIds)
        {
            try
            {
                var p = host.Store.Get(id);
                if (!p.Revoked) names.Add(p.Name);
            }
            catch { }
        }
        if (names.Count == 0)
        {
            BtnPhoneConnected.Visibility = Visibility.Collapsed;
            return;
        }
        TxtPhoneConnectedName.Text = names.Count == 1 ? names[0] : $"{names[0]} (+{names.Count - 1})";
        BtnPhoneConnected.Visibility = Visibility.Visible;
    }

    void RefreshPhoneQueue()
    {
        if (_phoneHost is not { } host || !IsVisible) return;
        UpdateConnectedPhoneBadge(host);
        UpdateBulkSendToPhoneVisibility();
        if (_jobsChanged && !_phoneQueueReloading)
        {
            _jobsChanged = false;
            _phoneQueueReloading = true;
            _ = Task.Run(() =>
            {
                var jobs = host.Store.Jobs();
                var downloads = host.Store.ListDownloadJobs();
                return (jobs, downloads);
            }).ContinueWith(t =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    _phoneQueueReloading = false;
                    if (t.IsFaulted)
                    {
                        _jobsChanged = true;
                        BtnPhone.ToolTip = t.Exception?.GetBaseException().Message;
                        return;
                    }
                    _jobs = t.Result.jobs;
                    _downloadJobs = t.Result.downloads;
                    if (!_isWindowClosing && IsLoaded)
                        RefreshPhoneQueue();
                });
            }, TaskScheduler.Default);
        }
        var backupRows = _jobs.Select(job =>
        {
            var p = job.Device;
            var live = host.Current(p.Id);
            bool online = DateTime.UtcNow - live.Seen < TimeSpan.FromSeconds(12);
            var progress = online ? live.Progress : null;
            bool resumingLan = !p.Paused && online && host.ResumingLan(p.Id);
            bool busy = !p.Paused && (host.UsbRunning(p.Id) || resumingLan || online && (progress != null || live.Status == "Đang đối chiếu" ||
                live.Status.StartsWith("Đang sao lưu", StringComparison.Ordinal)));
            bool waiting = !busy && job.Pending && !p.Paused;
            var status = p.Paused ? Strings.T("Đã tạm dừng", "Paused") :
                resumingLan && progress == null && live.Status != "Đang đối chiếu" && !live.Status.StartsWith("Đang sao lưu", StringComparison.Ordinal)
                    ? Strings.T("Đang tiếp tục sao lưu…", "Resuming backup…") :
                !online ? (waiting ? Strings.T("Chờ điện thoại kết nối lại", "Waiting for phone to reconnect")
                                    : Strings.T("Ngoại tuyến", "Offline")) :
                waiting && !live.Error && live.Status != "Chờ cắm sạc" ? Strings.T("Đang chờ sao lưu", "Waiting for backup") : live.Status;
            if (!online && !p.Paused && host.AttachedUsb.Contains(p.Id)) status = "Đã cắm USB · Sẵn sàng sao lưu";
            if (!p.Paused && host.UsbStatus.TryGetValue(p.Id,out var usbStatus)) status = usbStatus;
            var code = PhoneIdentity.Code(p.DeviceKey ?? p.Id);
            int folders = p.Albums.Count(a => a.Selected);
            var title = Strings.T($"Sao lưu (Điện thoại → PC) · {p.Name}  ({code})  ·  {folders} thư mục",
                                  $"Backup (Phone → PC) · {p.Name}  ({code})  ·  {folders} folders");
            var percent = progress is { Count: > 0 } ? Math.Clamp(100d * progress.Done / progress.Count, 0, 100) : 0;
            var mode=host.BackupMode(p,busy);
            if (mode is BackupState.Complete or BackupState.Empty or BackupState.Review or BackupState.Unchanged)
            {
                waiting=false;
                if (!host.UsbStatus.ContainsKey(p.Id))status=mode.Caption();
            }
            return new BackupRow(p.Id, title, status, host.ConfirmingPause(p)?"Đang tạm dừng…":mode.Caption(),
                busy, waiting, percent, busy ? progress?.Speed ?? 0 : 0, busy && progress is not { Count: > 0 },
                busy ? Visibility.Visible : Visibility.Collapsed, p.Paused, p.Name, busy ? progress : null);
        });

        var downloadRows = _downloadJobs.Select(dj =>
        {
            bool usbAttached = host.PreferUsb(dj.DeviceId) && host.Store.IsUsbBound(dj.DeviceId);
            bool online = usbAttached || (host.Activity.TryGetValue(dj.DeviceId, out var devLive)
                && DateTime.UtcNow - devLive.Seen < TimeSpan.FromSeconds(12));
            PhoneHost.DownloadLive dlLive = default;
            bool hasLive = online && host.DownloadActivity.TryGetValue(dj.DeviceId, out dlLive)
                && DateTime.UtcNow - dlLive.Seen < TimeSpan.FromSeconds(10)
                && dlLive.Report.JobId == dj.Id;
            var rpt = hasLive ? dlLive.Report : null;
            bool receiveAllowed = dj.Source is "browse" or "shared"
                || (!host.Capabilities.TryGetValue(dj.DeviceId, out var cap) ? usbAttached : cap.ReceiveAllowed);

            bool isPaused = dj.Status == "paused";
            bool isActive = dj.Status is "queued" or "running";
            bool usbDlRunning = host.UsbDownloadRunning(dj.DeviceId);
            bool busy = isActive && (usbDlRunning || (online && receiveAllowed));
            bool waiting = isActive && !busy;
            int done = dj.CompletedItems + dj.SkippedItems;
            int total = Math.Max(1, dj.TotalItems);
            long receivedBytes = rpt != null ? Math.Max(dj.CompletedBytes, rpt.Received) : dj.CompletedBytes;
            double speed = busy && rpt != null ? rpt.Speed : 0;
            double percent = dj.TotalBytes > 0
                ? Math.Clamp(100d * receivedBytes / dj.TotalBytes, 0, 100)
                : Math.Clamp(100d * done / total, 0, 100);

            string status = dj.Status switch
            {
                "paused" => Strings.T("Đã tạm dừng tải về điện thoại", "Download paused"),
                "completed" => dj.SkippedItems > 0
                    ? Strings.T($"Hoàn tất · {dj.CompletedItems:N0} tệp mới ({dj.SkippedItems:N0} đã có) · Album LocalVault",
                                $"Completed · {dj.CompletedItems:N0} new ({dj.SkippedItems:N0} existing) · LocalVault album")
                    : Strings.T($"Hoàn tất · {dj.CompletedItems:N0} tệp · Album LocalVault",
                                $"Completed · {dj.CompletedItems:N0} files · LocalVault album"),
                "completed_with_errors" => Strings.T(
                    $"Hoàn tất với {dj.FailedItems:N0} lỗi · {dj.CompletedItems:N0} thành công" + (string.IsNullOrEmpty(dj.LastError) ? "" : $" · {dj.LastError}"),
                    $"Completed with {dj.FailedItems:N0} errors · {dj.CompletedItems:N0} succeeded"),
                "cancelled" => Strings.T("Đã hủy tải về điện thoại", "Download cancelled"),
                "revoked" => Strings.T("Đã dừng do thu hồi quyền thiết bị", "Stopped: device revoked"),
                _ when !online => Strings.T("Chờ điện thoại kết nối lại để tiếp tục tải", "Waiting for phone to reconnect"),
                _ when !receiveAllowed => Strings.T("Chờ điện thoại bật quyền nhận tệp từ PC này", "Waiting for receive permission on phone"),
                _ => string.IsNullOrEmpty(rpt?.CurrentName)
                    ? Strings.T("Đang tải về điện thoại · Album LocalVault", "Downloading to phone · LocalVault album")
                    : Strings.T($"Đang tải: {rpt.CurrentName}", $"Downloading: {rpt.CurrentName}")
            };

            string detail = Strings.T(
                $"{done:N0} / {dj.TotalItems:N0} tệp   ·   Còn {dj.PendingItems:N0} mục   ·   {receivedBytes / 1048576d:N1} / {dj.TotalBytes / 1048576d:N1} MB"
                + (speed > 1024 ? $"   ·   {speed / 1048576d:N1} MB/s" : ""),
                $"{done:N0} / {dj.TotalItems:N0} files   ·   {dj.PendingItems:N0} left   ·   {receivedBytes / 1048576d:N1} / {dj.TotalBytes / 1048576d:N1} MB"
                + (speed > 1024 ? $"   ·   {speed / 1048576d:N1} MB/s" : ""));

            string title = dj.Source switch
            {
                "browse" => Strings.T(
                    $"Tải về điện thoại (Thư viện PC → Điện thoại) · {dj.DeviceName}  ({dj.DeviceCode})",
                    $"Download to phone (PC Library → Phone) · {dj.DeviceName}  ({dj.DeviceCode})"),
                "shared" => Strings.T(
                    $"Tải về điện thoại (PC & Điện thoại) · {dj.DeviceName}  ({dj.DeviceCode})",
                    $"Download to phone (PC & Phone) · {dj.DeviceName}  ({dj.DeviceCode})"),
                _ => Strings.T(
                    $"Tải về điện thoại (PC → Điện thoại) · {dj.DeviceName}  ({dj.DeviceCode})",
                    $"Download to phone (PC → Phone) · {dj.DeviceName}  ({dj.DeviceCode})")
            };
            string action = isPaused ? Strings.T("Tiếp tục", "Resume") : Strings.T("Tạm dừng", "Pause");
            bool terminal = dj.Status is "completed" or "completed_with_errors" or "cancelled" or "revoked";
            var syntheticProgress = busy ? new PhoneHost.Transfer(done, dj.TotalItems, receivedBytes, dj.TotalBytes, speed) : null;

            return new BackupRow(
                "dl:" + dj.Id, title, status, action, busy, waiting, percent, speed,
                busy && dj.TotalBytes == 0,
                busy || isPaused ? Visibility.Visible : Visibility.Collapsed,
                isPaused, dj.DeviceName, syntheticProgress,
                IsDownload: true,
                CanCancel: isActive || isPaused,
                CanRetry: dj.Status == "completed_with_errors" && dj.FailedItems > 0,
                CanDismiss: terminal,
                CustomDetail: detail);
        });

        var rows = downloadRows.Concat(backupRows).ToArray();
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
            if (id.StartsWith("dl:", StringComparison.Ordinal))
            {
                var jobId = id[3..];
                var job = _phoneHost.Store.GetDownloadJob(jobId);
                if (job == null) return;
                if (job.Status == "paused")
                {
                    _phoneHost.Store.ResumeDownloadJob(jobId);
                    _phoneHost.RequestUsbDownload(job.DeviceId);
                }
                else if (job.Status is "queued" or "running")
                {
                    _phoneHost.Store.PauseDownloadJob(jobId);
                    _phoneHost.CancelDownloadStream(jobId);
                    _phoneHost.CancelUsbDownload(job.DeviceId);
                }
                _jobsChanged = true;
                RefreshPhoneQueue();
                return;
            }
            var store = _phoneHost.Store;
            var p = store.Get(id);
            if (p.Revoked) return;
            _phoneHost.TogglePause(p);
            RefreshPhoneQueue();
        }
        catch (Exception ex) { ModernMessageDialog.ShowError(this, PhoneHistory.FormatFriendlyError(ex.Message), "Đồng bộ điện thoại"); }
    }

    void CancelPhoneDownloadJob(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || _phoneHost == null || !id.StartsWith("dl:", StringComparison.Ordinal)) return;
        try
        {
            var jobId = id[3..];
            var job = _phoneHost.Store.CancelDownloadJob(jobId);
            _phoneHost.CancelDownloadStream(jobId);
            if (job != null) _phoneHost.CancelUsbDownload(job.DeviceId);
            _jobsChanged = true;
            RefreshPhoneQueue();
        }
        catch (Exception ex) { ModernMessageDialog.ShowError(this, PhoneHistory.FormatFriendlyError(ex.Message), "Tải về điện thoại"); }
    }

    void RetryPhoneDownloadJob(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || _phoneHost == null || !id.StartsWith("dl:", StringComparison.Ordinal)) return;
        try
        {
            var jobId = id[3..];
            var retried = _phoneHost.Store.RetryFailedDownloadItems(jobId);
            if (retried != null) _phoneHost.RequestUsbDownload(retried.DeviceId);
            _jobsChanged = true;
            RefreshPhoneQueue();
        }
        catch (Exception ex) { ModernMessageDialog.ShowError(this, PhoneHistory.FormatFriendlyError(ex.Message), "Tải về điện thoại"); }
    }

    void DismissPhoneDownloadJob(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || _phoneHost == null || !id.StartsWith("dl:", StringComparison.Ordinal)) return;
        try
        {
            _phoneHost.Store.DismissDownloadJob(id[3..]);
            _jobsChanged = true;
            RefreshPhoneQueue();
        }
        catch (Exception ex) { ModernMessageDialog.ShowError(this, PhoneHistory.FormatFriendlyError(ex.Message), "Tải về điện thoại"); }
    }

    void WatchUsb(PhoneHost host)
    {
        var source = (System.Windows.Interop.HwndSource)PresentationSource.FromVisual(this);
        var debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        bool closed = false, scanning = false;
        IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == 0x219) // WM_DEVICECHANGE
            {
                debounce.Stop();
                debounce.Start();
            }
            return IntPtr.Zero;
        }
        debounce.Tick += async (_, _) =>
        {
            if (scanning) return;
            scanning = true;
            try
            {
                var (locators,android) = await Task.Run(() =>
                {
                    var connected=PortableShellDemo.AttachedUsbLocators();
                    return (connected,connected.Length==0 && PortableShellDemo.HasAndroidInterface());
                });
                if (!closed)
                    {
                    host.AndroidWithoutStorage=android;
                    host.CheckPresence(locators);
                    if (locators.Length>0) _=host.DiscoverUsb();
                    UpdateConnectedPhoneBadge(host);
                    BtnPhone.Content=host.Ports.Values.Any(x=>x.Offer)?"Đồng bộ điện thoại · USB cần xác nhận":"Đồng bộ điện thoại";
                }
            }
            catch (Exception ex) { host.CheckPresence([]); host.Error = "USB · " + ex.Message; }
            finally { scanning = false; }
        };
        var control = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        control.Tick += async (_,_) => {
            if (host.Ports.Values.Any(r => r.Link is { Connected: false })) await host.DiscoverUsb();
            await host.CheckUsbConfig();
            host.CheckUsbDownloads();
        };
        control.Start();
        Closed += (_,_) => control.Stop();
        source.AddHook(OnMessage);
        Closed += (_, _) => { closed = true; debounce.Stop(); source.RemoveHook(OnMessage); };
        debounce.Start();
    }

    Task<PhoneHost> GetOrCreatePhoneHostAsync()
    {
        if (_phoneHost is { } existing)
            return Task.FromResult(existing);
        return _phoneHostInitTask ??= Task.Run(() => new PhoneHost(_session));
    }

    async void StartPhoneSync(object sender, RoutedEventArgs e)
    {
        Loaded -= StartPhoneSync;
        try
        {
            // Nhường I/O đĩa cho màn hình Thư viện hiển thị trước trên ổ HDD cơ,
            // đồng thời khởi tạo PhoneHost / SQLite / Kestrel ở luồng nền để không chặn UI thread.
            await Task.Delay(1200);
            if (_isWindowClosing || !IsLoaded) return;

            var host = await GetOrCreatePhoneHostAsync();
            if (_isWindowClosing || !IsLoaded)
            {
                if (_phoneHost == null)
                    try { host.Dispose(); } catch { }
                return;
            }
            _phoneHost = host;

            WatchUsb(host);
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
                if (!_phoneChanged || host.HasUsbWork) return;
                _phoneChanged = false;
                RefreshCurrentView(true);
                ScheduleProactiveAiAutoScan(15000);
            };
            refresh.Start();
            Closed += (_, _) => refresh.Stop();

            bool hasLan = await Task.Run(() => host.Store.HasLanProfiles);
            if (!_isWindowClosing && hasLan)
                await host.Start();
        }
        catch (Exception ex) { BtnPhone.ToolTip = ex.Message; }
    }

    async void OnPhoneClick(object sender, RoutedEventArgs e)
    {
        try
        {
            BtnPhone.IsEnabled = false;
            var host = _phoneHost ??= await GetOrCreatePhoneHostAsync();
            if (!App.UsbDemo)
            {
                bool hasLan = await Task.Run(() => host.Store.HasLanProfiles);
                if (hasLan) await host.Start();
            }
            new PhonesWindow(host, _session) { Owner = this }.ShowDialog();
            RefreshPhoneQueue();
        }
        catch (Exception ex) { ModernMessageDialog.ShowError(this, PhoneHistory.FormatFriendlyError(ex.Message), "Đồng bộ điện thoại"); }
        finally { BtnPhone.IsEnabled = true; }
    }
}

internal sealed class PhonesWindow : Window
{
    readonly PhoneHost host;
    readonly Core.VaultSession vault;
    readonly TextBlock info = new() { TextWrapping = TextWrapping.Wrap, Foreground=Brushes.IndianRed };
    readonly TextBlock diskSpace = Label("",12);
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
    readonly Dictionary<string,string> browseModeDraft = new();
    readonly Dictionary<string,HashSet<long>> browseAlbumsDraft = new();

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
        button.Click += (_, _) => { try { action(); Update(); } catch (Exception ex) { ModernMessageDialog.ShowError(this, PhoneHistory.FormatFriendlyError(ex.Message), "Đồng bộ điện thoại"); } };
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
            if (!ModernMessageDialog.ShowConfirm(this,
                title: "Lịch sử thu hồi",
                headline: title,
                subtitle: "Ảnh, cấu hình sao lưu và quyền kết nối không thay đổi.",
                kind: ModernDialogKind.Warning,
                confirmText: "Xóa",
                cancelText: "Hủy")) return;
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
        Title = App.UsbDemo ? "Đồng bộ điện thoại · Kho demo USB" : "Đồng bộ điện thoại";
        Width = Math.Min(1060,SystemParameters.WorkArea.Width); Height = Math.Min(800,SystemParameters.WorkArea.Height); MinWidth = 640; MinHeight = 450;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ApplySurface(this);
        UseLayoutRounding = true;
        Icon = new BitmapImage(new Uri("pack://application:,,,/Assets/logo.png"));
        var root = new DockPanel { Margin = new Thickness(24) };
        var head = new StackPanel();
        var add = ActionButton("Thêm thiết bị", ShowCode, ControlAppearance.Primary);
        add.Icon = new SymbolIcon(SymbolRegular.Add20);
        add.HorizontalAlignment = HorizontalAlignment.Right;
        var title = new DockPanel();
        DockPanel.SetDock(add, Dock.Right);
        title.Children.Add(add);
        add.Margin = new Thickness(12,0,0,0);
        add.Height = 36;
        add.FontSize = 14;
        add.Background = new SolidColorBrush(Color.FromRgb(0,120,196));
        add.MouseOverBackground = new SolidColorBrush(Color.FromRgb(0,102,179));
        add.Foreground = Brushes.White;
        add.BorderThickness = new Thickness(0);
        add.VerticalAlignment = VerticalAlignment.Center;
        bool darkTheme = vault.Config.Theme != "Light";
        var syncIcon = new SymbolIcon(SymbolRegular.ArrowSync24)
        {
            FontSize = 26,
            Margin = new Thickness(0, 0, 11, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = new LinearGradientBrush(
                darkTheme ? Color.FromRgb(76, 201, 240) : Color.FromRgb(14, 165, 233),
                darkTheme ? Color.FromRgb(37, 99, 235) : Color.FromRgb(29, 78, 216),
                new Point(0, 0), new Point(1, 1))
        };
        var headingText = new TextBlock
        {
            FontSize = 22,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 2)
        };
        headingText.Inlines.Add(new System.Windows.Documents.Run("Đồng bộ điện thoại") { FontWeight = FontWeights.Bold });
        if (App.UsbDemo)
        {
            var subtitleBrush = new SolidColorBrush(darkTheme ? Color.FromRgb(166, 178, 196) : Color.FromRgb(100, 116, 139));
            var demoBrush = new SolidColorBrush(darkTheme ? Color.FromRgb(208, 217, 230) : Color.FromRgb(71, 85, 105));
            headingText.Inlines.Add(new System.Windows.Documents.Run("  ·  ") { Foreground = subtitleBrush, FontWeight = FontWeights.Normal });
            headingText.Inlines.Add(new System.Windows.Documents.Run("Kho demo USB") { Foreground = demoBrush, FontWeight = FontWeights.Normal });
        }
        var titleLine = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        titleLine.Children.Add(syncIcon);
        titleLine.Children.Add(headingText);
        title.Children.Add(titleLine);
        normalHeader.Children.Add(title);

        Border HeaderPill(SymbolRegular icon, UIElement content, bool primary)
        {
            var fg = primary
                ? (darkTheme ? Color.FromRgb(77, 166, 255) : Color.FromRgb(21, 94, 199))
                : (darkTheme ? Color.FromRgb(204, 213, 225) : Color.FromRgb(51, 65, 85));
            var bg = primary
                ? (darkTheme ? Color.FromArgb(46, 29, 98, 216) : Color.FromRgb(232, 242, 255))
                : (darkTheme ? Color.FromRgb(35, 40, 49) : Color.FromRgb(241, 245, 249));
            var border = primary
                ? (darkTheme ? Color.FromRgb(38, 103, 212) : Color.FromRgb(147, 192, 249))
                : (darkTheme ? Color.FromRgb(58, 66, 80) : Color.FromRgb(203, 213, 225));
            if (content is TextBlock tb)
            {
                tb.Margin = new Thickness(0);
                tb.FontSize = 13;
                tb.FontWeight = primary ? FontWeights.SemiBold : FontWeights.Medium;
                tb.VerticalAlignment = VerticalAlignment.Center;
                tb.TextWrapping = TextWrapping.NoWrap;
            }
            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            row.Children.Add(new SymbolIcon(icon) { FontSize = 15, Margin = new Thickness(0, 0, 7, 0), VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(content);
            System.Windows.Documents.TextElement.SetForeground(row, new SolidColorBrush(fg));
            return new Border
            {
                Child = row,
                CornerRadius = new CornerRadius(18),
                Padding = new Thickness(14, 6, 14, 6),
                Margin = new Thickness(0, 4, 10, 4),
                BorderThickness = new Thickness(1),
                Background = new SolidColorBrush(bg),
                BorderBrush = new SolidColorBrush(border),
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        var badges = new WrapPanel { Margin = new Thickness(0, 8, 0, 4) };
        badges.Children.Add(HeaderPill(SymbolRegular.Globe24, Label("USB / Wi-Fi", 13, true), true));
        badges.Children.Add(HeaderPill(SymbolRegular.Desktop20, Label(Environment.MachineName, 13), false));
        badges.Children.Add(HeaderPill(SymbolRegular.HardDrive20, diskSpace, false));
        normalHeader.Children.Add(badges);
        add.Content="Ghép Wi-Fi";
        normalHeader.Children.Add(usbPanel);
        normalHeader.Children.Add(info);
        head.Children.Add(normalHeader);
        head.Children.Add(pairingHeader);
        BuildPairingPage();
        clock.Tick += (_,_) => TickCode();
        var options = new WrapPanel { Margin = new Thickness(0, 12, 0, 4) };
        var tray = new Wpf.Ui.Controls.ToggleSwitch { Content = "Chạy dưới khay khi đóng cửa sổ",
            IsChecked = vault.Config.PhoneSyncTray, Margin = new Thickness(0,0,32,6) };
        tray.Click += (_, _) => { vault.Config.PhoneSyncTray = tray.IsChecked == true; vault.Config.Save(vault.Paths.ConfigPath); };
        options.Children.Add(tray);
        const string run = @"Software\Microsoft\Windows\CurrentVersion\Run";
        string command = $"\"{Environment.ProcessPath}\" --vault-root \"{vault.Paths.VaultRoot}\"";
        var startup = new Wpf.Ui.Controls.ToggleSwitch
        {
            Margin = new Thickness(0,0,0,6),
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
            catch (Exception ex) { startup.IsChecked = false; ModernMessageDialog.ShowError(this, PhoneHistory.FormatFriendlyError(ex.Message), "Khởi động cùng Windows"); }
        };
        options.Children.Add(startup);
        if (!App.UsbDemo) head.Children.Add(options);
        head.Children.Add(new Separator { Margin=new Thickness(0,6,0,6) });
        var note = Label("Đóng cửa sổ này vẫn tiếp tục sao lưu. Theo dõi tiến độ trong Hàng đợi.",13);
        if (App.UsbDemo) note.Text = "USB và Wi-Fi dùng chung thư mục, trạng thái tạm dừng và lịch sử trong kho demo." ;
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
            root.Margin=new Thickness(compact?12:24);
            note.Visibility=ActualHeight<560?Visibility.Collapsed:Visibility.Visible;
        };
        body.Children.Add(invite);
        body.Children.Add(list);
        scroll.Content = body;
        add.Click += (_, _) => scroll.ScrollToTop();
        root.Children.Add(scroll);
        Content = root;
        host.Approve = name => Dispatcher.InvokeAsync(() => Approve(name)).Task;
        timer.Tick += (_, _) => { try { Update(); } catch (Exception ex) { info.Text = ex.Message; info.Visibility = Visibility.Visible; } };
        host.PreviewSession = Guid.NewGuid().ToString("N");
        Closed += (_, _) => { coverRead?.Cancel(); clock.Stop(); timer.Stop(); host.Approve = null; host.CancelInvite(); host.ClearPreviews(); };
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

    readonly HashSet<string> requestedCovers = new();
    CancellationTokenSource? coverRead;

    void LoadUsbCovers(Phone phone)
    {
        if (host.UsbRunning(phone.Id) || !host.AttachedUsb.Contains(phone.Id) || !IsEnabled ||
            !requestedCovers.Add(phone.Id)) return;
        var session = host.PreviewSession;
        var cancel = coverRead = new CancellationTokenSource();
        var thread = new Thread(() =>
        {
            try
            {
                using var shell = new PortableShellDemo(Path.Combine(vault.Paths.StagingDirectory,"covers"));
                var candidates = shell.FindDescriptors(cancel.Token);
                try
                {
                    foreach (var c in candidates)
                    {
                        var size = PortableShellDemo.GetSize(c.DescriptorItem);
                        var bytes = shell.ReadBytesAsync(c.DescriptorItem,size,cancel.Token).GetAwaiter().GetResult();
                        if (!host.Authorized(phone.Id,c.Locator)) continue;
                        var descriptor = host.OpenCatalog(phone.Id,c.Locator,bytes);
                        if (cancel.IsCancellationRequested || !Dispatcher.Invoke(() => !cancel.IsCancellationRequested &&
                            host.Store.MatchesUsbBinding(phone.Id,c.Locator,descriptor))) continue;
                        foreach (var album in descriptor.Catalog)
                        {
                            if (cancel.IsCancellationRequested || !host.Authorized(phone.Id,c.Locator)) return;
                            if (host.Preview(phone.Id,album.Id) != null || album.Count == 0) continue;
                            object? folder = null;
                            try
                            {
                                folder = PortableShellDemo.ResolvePath(c.DeviceFolder,descriptor.GetAlbumPath(album.Id));
                                if (folder == null) continue;
                                foreach (var item in PortableShellDemo.EnumerateEntries(folder).Where(x =>
                                    !x.IsFolder && LocalVault.Core.Media.MediaFormats.IsSupportedMedia(x.Name)).Take(4))
                                {
                                    if (cancel.IsCancellationRequested || !host.Authorized(phone.Id,c.Locator)) return;
                                    var image = ShellCover.Read(item.ShellItem, h =>
                                    {
                                        var bmp = System.Windows.Interop.Imaging.CreateBitmapSourceFromHBitmap(
                                            h,IntPtr.Zero,Int32Rect.Empty,BitmapSizeOptions.FromEmptyOptions());
                                        bmp.Freeze();
                                        return bmp;
                                    });
                                    if (image == null) continue;
                                    if (!cancel.IsCancellationRequested) Dispatcher.BeginInvoke(() =>
                                    {
                                        if (!cancel.IsCancellationRequested && host.AttachedUsb.Contains(phone.Id))
                                            host.SetUsbPreview(session,phone.Id,album.Id,image);
                                    });
                                    break;
                                }
                            }
                            catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException
                                or System.Runtime.InteropServices.COMException) { continue; }
                            finally { if (folder != null) PortableShellDemo.ReleaseAlbum(folder,[]); }
                        }
                    }
                }
                finally { foreach (var c in candidates) PortableShellDemo.ReleaseCandidate(c); }
            }
            catch (OperationCanceledException) { }
            catch (Exception) { if (!cancel.IsCancellationRequested) Dispatcher.BeginInvoke(() =>
                { if (!cancel.IsCancellationRequested) Title = "USB · Không đọc được ảnh bìa. Mở khóa và chọn Truyền tệp."; }); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    bool Dark => vault.Config.Theme!="Light";
    Brush Muted => new SolidColorBrush(Dark?Color.FromRgb(158,173,195):Color.FromRgb(80,98,122));
    Border PhoneSurface(UIElement child) => new()
    {
        Child=child,Padding=new Thickness(22,17,22,16),Margin=new Thickness(0,10,0,0),
        CornerRadius=new CornerRadius(16),BorderThickness=new Thickness(1),
        BorderBrush=new SolidColorBrush(Dark?Color.FromRgb(51,57,71):Color.FromRgb(212,221,232)),
        Background=new SolidColorBrush(Dark?Color.FromRgb(28,31,39):Colors.White)
    };

    DockPanel PhoneTitle(UIElement content)
    {
        var line=WithIcon(SymbolRegular.Phone20,content);
        var icon=(SymbolIcon)line.Children[0];
        icon.FontSize=39;
        icon.Margin=new Thickness(0,0,16,0);
        icon.Foreground=new SolidColorBrush(Dark?Color.FromRgb(13,201,239):Color.FromRgb(0,126,159));
        return line;
    }

    Border TransportBadge(string name,SymbolRegular glyph,bool connected)
    {
        var color=connected ? (Dark?Color.FromRgb(62,214,158):Color.FromRgb(0,116,77))
            : (Dark?Color.FromRgb(255,116,116):Color.FromRgb(177,44,53));
        var chip=Chip(Label("●  "+name,15,true),glyph,color);
        chip.BorderBrush=new SolidColorBrush(Color.FromArgb(178,color.R,color.G,color.B));
        chip.BorderThickness=new Thickness(1);
        chip.CornerRadius=new CornerRadius(11);
        chip.Padding=new Thickness(13,4,13,4);
        chip.ToolTip=name+(connected?" đã kết nối":" chưa kết nối");
        System.Windows.Automation.AutomationProperties.SetName(chip,(string)chip.ToolTip);
        return chip;
    }

    readonly StackPanel usbPanel=new();
    string usbView="";
    void ShowUsb()
    {
        var ports=host.Ports.OrderBy(x=>x.Key).ToArray();
        var view=host.AndroidWithoutStorage+"|"+host.Unplugged+"|"+string.Join("|",ports.Select(x=>$"{x.Key}:{x.Value.Text}:{x.Value.Name}:{x.Value.Hello?.Challenge}:{x.Value.Hello?.Fingerprint}:{x.Value.Hello?.Installation}:{x.Value.Link?.Session}"));
        if (view==usbView && usbPanel.Children.Count>0) return;
        usbView=view;
        usbPanel.Children.Clear();
        if (host.Unplugged is string notice) usbPanel.Children.Add(Label(notice,13));
        void LockedCard()
        {
            var line=new DockPanel();
            var amber=Dark?Color.FromRgb(255,197,75):Color.FromRgb(149,86,0);
            var action=Chip(Label("Cấp quyền đọc file",14,true),SymbolRegular.ArrowSync16,amber);
            action.BorderThickness=new Thickness(1);
            action.BorderBrush=new SolidColorBrush(Color.FromArgb(128,amber.R,amber.G,amber.B));
            action.Padding=new Thickness(13,4,13,4);
            DockPanel.SetDock(action,Dock.Right);
            line.Children.Add(action);
            var message=new StackPanel();
            message.Children.Add(Label("Đã phát hiện thiết bị Android",18,true));
            var text=Label("Chọn Truyền tệp trong thông báo USB để tiếp tục.",14);
            text.Foreground=Muted;
            message.Children.Add(text);
            line.Children.Add(PhoneTitle(message));
            usbPanel.Children.Add(PhoneSurface(line));
        }
        if (ports.Length==0)
        {
            if(host.AndroidWithoutStorage) LockedCard();
            else usbPanel.Children.Add(Label("Chờ kết nối USB · Hãy kiểm tra cáp dữ liệu",13));
        }
        foreach (var (port,row) in ports)
        {
            if(row.Id!=null && row.Link?.Connected==true) continue;
            if(row.Text==PhoneHost.Locked){LockedCard();continue;}
            var line=new DockPanel();
            var actions=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
            DockPanel.SetDock(actions,Dock.Right);
            line.Children.Add(actions);
            var body=new StackPanel();
            var name=Label(row.Name,19,true);
            if(row.Hello!=null)name.Inlines.Add(new System.Windows.Documents.Run("  ·  "+PhoneIdentity.Code(row.Hello.DeviceKey))
                {Foreground=Muted,FontWeight=FontWeights.Normal});
            body.Children.Add(name);
            bool waiting=row.Link is {Connected:false};
            if(waiting)
            {
                var amber=Dark?Color.FromRgb(255,186,48):Color.FromRgb(160,91,0);
                var chip=Chip(Label("Đang chờ xác nhận…",14,true),SymbolRegular.ArrowSync16,amber);
                chip.HorizontalAlignment=HorizontalAlignment.Left;
                chip.Margin=new Thickness(0,3,0,1);
                body.Children.Add(chip);
                actions.Children.Add(ActionButton("Hủy yêu cầu",()=>host.CancelRequest(port,row)));
            }
            var hint=Label(waiting?"Mở LocalVault Sync nếu không nhận được thông báo":row.Text,14);
            hint.Foreground=Muted;
            body.Children.Add(hint);
            line.Children.Add(PhoneTitle(body));
            if (row.Offer)
            {
                actions.Children.Add(ActionButton("Cho phép kết nối",()=>host.Decide(port,row,true),ControlAppearance.Primary));
                actions.Children.Add(ActionButton("Bỏ qua",()=>host.Decide(port,row,false)));
            }
            usbPanel.Children.Add(PhoneSurface(line));
        }
    }

    static Border Chip(TextBlock text, SymbolRegular symbol, Color color)
    {
        text.Margin=new Thickness(0);
        text.VerticalAlignment=VerticalAlignment.Center;
        text.TextAlignment=TextAlignment.Center;
        text.TextWrapping=TextWrapping.NoWrap;
        var content = WithIcon(symbol,text);
        content.VerticalAlignment=VerticalAlignment.Center;
        content.HorizontalAlignment=HorizontalAlignment.Center;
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
            if(DateTime.UtcNow>=expires){ModernMessageDialog.ShowInfo(this, title: "Ghép Wi-Fi", headline: "Mã kết nối đã hết hạn", kind: ModernDialogKind.Info, subtitle: "Hãy tạo mã mới để tiếp tục.");return;}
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
    async void ShowCode()
    {
        try { await host.Start(); }
        catch (Exception ex) { ModernMessageDialog.ShowError(this, PhoneHistory.FormatFriendlyError(ex.Message), "Ghép Wi-Fi"); return; }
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
        ShowUsb();
        capacity.Text=$"Còn trống {vault.ImportService.CheckAvailableDiskSpace(0).FreeBytes / 1073741824d:N1} GB";
        if (invite.Visibility == Visibility.Visible) return;
        var devices = host.Store.List().Where(d => !d.Phone.Revoked).ToList();
        var history = host.Store.Revocations();
        diskSpace.Text = capacity.Text;
        info.Text = host.Error ?? "";
        info.Visibility = string.IsNullOrWhiteSpace(info.Text) ? Visibility.Collapsed : Visibility.Visible;
        bool Wifi(string id)=>host.Activity.TryGetValue(id,out var lan) && DateTime.UtcNow-lan.Seen<TimeSpan.FromSeconds(12);
        BackupState Mode(Phone p)
        {
            var live=host.Current(p.Id);
            return host.BackupMode(p,host.UsbRunning(p.Id) || Wifi(p.Id) &&
                (host.ResumingLan(p.Id) || live.Progress!=null || live.Status=="Đang đối chiếu" || live.Status?.StartsWith("Đang sao lưu")==true));
        }
        string Status(Phone p)
        {
            var live = host.Current(p.Id);
            if(host.ConfirmingPause(p))return "Đang chờ điện thoại xác nhận tạm dừng…";
            if (p.Paused) return "Đã tạm dừng";
            var link=host.Ports.Values.FirstOrDefault(row=>row.Id==p.Id);
            if(link!=null && !host.AttachedUsb.Contains(p.Id))return link.Text;
            var mode=Mode(p);
            bool calculating=Calculating(p);
            if(mode is BackupState.NoFolders or BackupState.Empty)return mode.Caption();
            if (host.UsbStatus.TryGetValue(p.Id,out var state)) return state;
            if (Wifi(p.Id) && host.ResumingLan(p.Id) && live.Progress == null && live.Status != "Đang đối chiếu" && live.Status?.StartsWith("Đang sao lưu") != true)
                return "Đang tiếp tục sao lưu…";
            if(!Wifi(p.Id) && !host.AttachedUsb.Contains(p.Id))return "Chờ kết nối";
            if(mode==BackupState.Complete)return "Đã sao lưu hoàn thành";
            if(mode is BackupState.Unchanged or BackupState.Review)return mode.Caption();
            var label = DateTime.UtcNow - live.Seen < TimeSpan.FromSeconds(12) ? live.Status :
                host.AttachedUsb.Contains(p.Id) ? "Sẵn sàng" : "Chờ kết nối";
            return (host.PreferUsb(p.Id) ? "USB · " : "") + label;
        }
        bool Calculating(Phone p)
        {
            if (p.Paused || host.ConfirmingPause(p) || Mode(p) != BackupState.Running) return false;
            var live = host.Current(p.Id);
            return live.Progress is null or { Done: 0, Sent: 0 };
        }
        requestedCovers.RemoveWhere(id => !host.AttachedUsb.Contains(id));
        string key = usbView + "|" + host.PreviewVersion + "|" + string.Join("|", devices.Select(d => {
            var pr = host.Current(d.Phone.Id).Progress;
            var bp = host.Store.GetBrowsePermission(d.Phone.Id);
            return $"{d.Phone.Id}:{d.Phone.Revision}:{bp.Version}:{bp.Mode}:{bp.AlbumIds.Length}:{d.Count}:{d.Last}:{d.Error}:{Wifi(d.Phone.Id)}:{Mode(d.Phone)}:{Status(d.Phone)}:{Calculating(d.Phone)}:{pr?.Done}:{pr?.Sent}";
        }));
        key = $"{host.Store.FolderVersion}:{revokedTab}:{history.Length}:{history.FirstOrDefault()?.Id}:" + key;
        foreach(var log in logs.Values)if(log.IsVisible)log.Reload();
        if (key == signature && list.Children.Count > 0) return;
        if (System.Windows.Input.Keyboard.FocusedElement is Wpf.Ui.Controls.TextBox field && field.Tag as string=="folderSearch" && key!=signature && signature!="") return;
        signature = key;
        list.Children.Clear();
        tabs.Children.Clear();
        tabs.Children.Add(Tab("Kết nối", devices.Count, false));
        tabs.Children.Add(Tab("Thu hồi", history.Length, true));
        if (revokedTab) { ShowRevocations(history); return; }
        if (devices.Count == 0) list.Children.Add(Label("\nChưa có thiết bị. Chọn phương thức ghép nối lần đầu.\nSau đó chỉ cần mở cả hai ứng dụng để tự sao lưu ảnh và video."));
        foreach (var d in devices)
        {
            var p = d.Phone;
            var card = new StackPanel();
            list.Children.Add(PhoneSurface(card));
            var live = host.Current(p.Id);
            bool online=DateTime.UtcNow-live.Seen<TimeSpan.FromSeconds(12);
            bool dark=Dark;
            var blue=dark?Colors.DeepSkyBlue:Colors.SteelBlue;
            var green=dark?Colors.MediumAquamarine:Colors.SeaGreen;
            bool bound=host.Store.IsUsbBound(p.Id);
            bool connected=host.Ports.Values.Any(row=>row.Id==p.Id && row.Link?.Connected==true);
            var mode=Mode(p);
            bool calculating=Calculating(p);
            var header=new DockPanel {Margin=new Thickness(0,0,0,9)};
            var badges=new StackPanel {Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center};
            string? active = expanded.GetValueOrDefault(p.Id);
            var settingsBtn = ActionButton("", () =>
            {
                if (active == "folders") foreach (var album in p.Albums) draft.Remove((p.Id, album.Id));
                if (active == "browse") expanded.Remove(p.Id);
                else expanded[p.Id] = "browse";
                signature = "";
            }, active == "browse" ? ControlAppearance.Primary : ControlAppearance.Secondary);
            settingsBtn.Icon = new SymbolIcon(SymbolRegular.Settings20) { FontSize = 18 };
            settingsBtn.Padding = new Thickness(9, 5, 9, 5);
            settingsBtn.Margin = new Thickness(0, 0, 6, 0);
            settingsBtn.Height = 32;
            settingsBtn.CornerRadius = new CornerRadius(11);
            settingsBtn.ToolTip = "Cài đặt thiết bị · Quyền xem thư viện";
            System.Windows.Automation.AutomationProperties.SetName(settingsBtn, "Cài đặt quyền xem thư viện");
            badges.Children.Add(settingsBtn);
            badges.Children.Add(TransportBadge("Wi-Fi",SymbolRegular.Globe24,Wifi(p.Id)));
            badges.Children.Add(TransportBadge("USB",SymbolRegular.UsbStick20,connected));
            DockPanel.SetDock(badges,Dock.Right);
            header.Children.Add(badges);
            var identityBlock=new StackPanel();
            identityBlock.Children.Add(Label(p.Name,22,true));
            var code=Label("Mã thiết bị: "+PhoneIdentity.Code(p.DeviceKey??p.Id),15);
            code.Foreground=Muted;
            identityBlock.Children.Add(code);
            header.Children.Add(PhoneTitle(identityBlock));
            card.Children.Add(header);
            var statusText=Label(Status(p),17,true);
            if(p.Paused && !host.ConfirmingPause(p))
            {
                var amber=new SolidColorBrush(dark?Color.FromRgb(245,158,11):Color.FromRgb(180,83,9));
                statusText.Foreground=amber;
                var statusRow=WithIcon(SymbolRegular.PauseCircle20,statusText);
                ((SymbolIcon)statusRow.Children[0]).Foreground=amber;
                ((SymbolIcon)statusRow.Children[0]).FontSize=18;
                card.Children.Add(statusRow);
            }
            else card.Children.Add(statusText);
            if(online && !p.Paused && live.Progress is { } t)
            {
                if(calculating)
                {
                    var progress=new WrapPanel { Margin=new Thickness(0,8,0,4) };
                    progress.Children.Add(Label(t.Count>0 ? $"Đang đồng bộ · {t.Count:N0} tệp" : "Đang đồng bộ…",15,true));
                    progress.Children.Add(Chip(Label("Đang tính toán…",12,true),SymbolRegular.ArrowSync16,blue));
                    card.Children.Add(progress);
                    card.Children.Add(new ProgressBar { Height=8,IsIndeterminate=true,
                        Foreground=SyncStripe.Create() });
                }
                else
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
                    if(t.Speed>0 && !host.UsbRunning(p.Id))stats.Children.Add(Chip(Label($"Còn ~{Math.Ceiling(Math.Max(0d,(double)t.Total-t.Sent)/t.Speed):N0} s",13),SymbolRegular.Timer20,blue));
                    card.Children.Add(stats);
                }
            }
            var last = string.IsNullOrWhiteSpace(d.Last) ? "Chưa sao lưu" : $"Lần lưu cuối: {d.Last[..Math.Min(16,d.Last.Length)]}";
            var saved = new WrapPanel { Margin = new Thickness(0, 6, 0, 10), VerticalAlignment = VerticalAlignment.Center };
            void Meta(SymbolRegular glyph, string text)
            {
                var item = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                item.Children.Add(new SymbolIcon(glyph) { FontSize = 15, Foreground = Muted, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center });
                var t = Label(text, 13);
                t.Foreground = Muted;
                t.VerticalAlignment = VerticalAlignment.Center;
                item.Children.Add(t);
                saved.Children.Add(item);
            }
            void Dot()
            {
                var dot = Label("·", 13);
                dot.Foreground = Muted;
                dot.Margin = new Thickness(12, 0, 12, 0);
                dot.VerticalAlignment = VerticalAlignment.Center;
                saved.Children.Add(dot);
            }
            Meta(SymbolRegular.Document20, $"{d.Count:N0} tệp");
            Dot();
            Meta(SymbolRegular.HardDrive20, $"{d.Bytes / 1048576d:N1} MB");
            Dot();
            Meta(SymbolRegular.Clock20, last);
            Dot();
            var browsePerm = host.Store.GetBrowsePermission(p.Id);
            string browseLabel = browsePerm.Mode switch
            {
                "all" => "Xem thư viện: Toàn bộ thường",
                "albums" => $"Xem thư viện: {browsePerm.AlbumIds.Length} album",
                _ => "Xem thư viện: Tắt"
            };
            Meta(SymbolRegular.Image20, browseLabel);
            card.Children.Add(saved);
            var buttons = new WrapPanel();
            card.Children.Add(buttons);
            void Edit(Func<Phone, Phone> change) => host.Store.Save(change(host.Store.Get(p.Id)));
            void Tool(string id, string caption, Action? click = null)
            {
                if(id=="pause" && (host.ConfirmingPause(p) || calculating))
                {
                    var loading=new StackPanel {Margin=new Thickness(0,6,8,4),MinWidth=155,Height=36};
                    var captionText=Label(host.ConfirmingPause(p) ? "Đang tạm dừng…" : "Đang đồng bộ…",14,true);
                    captionText.TextAlignment=TextAlignment.Center;
                    loading.Children.Add(captionText);
                    loading.Children.Add(new ProgressBar {IsIndeterminate=true,Height=3,Foreground=Brushes.DeepSkyBlue});
                    buttons.Children.Add(loading);
                    return;
                }
                if (id=="pause" && mode is not (BackupState.Paused or BackupState.Running))
                {
                    bool success=mode is BackupState.Complete or BackupState.Unchanged;
                    var color=success?green:dark?Colors.LightSteelBlue:Colors.SlateGray;
                    var badge=Chip(Label(mode.Caption(),14,true),success?
                        SymbolRegular.CheckmarkCircle20:SymbolRegular.Folder20,color);
                    badge.Height=36;
                    badge.Margin=new Thickness(0,6,8,4);
                    buttons.Children.Add(badge);
                    return;
                }
                var tool=ActionButton(caption, () =>
                {
                    click?.Invoke();
                    if (id is "pause" or "unlink") { signature=""; return; }
                    if(active=="folders")foreach(var album in p.Albums)draft.Remove((p.Id,album.Id));
                    if (active == id && click == null) expanded.Remove(p.Id);
                    else expanded[p.Id] = id;
                    signature = "";
                }, (active??"pause")==id ? ControlAppearance.Primary : ControlAppearance.Secondary);
                tool.Icon=new SymbolIcon(id switch {
                    "pause"=>p.Paused?SymbolRegular.Play16:SymbolRegular.Pause16,
                    "scan"=>SymbolRegular.ArrowClockwise16,"folders"=>SymbolRegular.Folder20,
                    "browse"=>SymbolRegular.Image20,
                    "history"=>SymbolRegular.History20,_=>SymbolRegular.Prohibited16 });
                tool.Height=36;
                tool.FontSize=14;
                tool.VerticalContentAlignment=VerticalAlignment.Center;
                tool.Margin=new Thickness(0,6,8,4);
                bool isActive = active == id;
                bool isDanger = id is "unlink" or "revoke";
                bool isPrimary = id == "pause" && p.Paused;
                Color bg, hover, fg, border;
                if (isPrimary)
                {
                    bg = Color.FromRgb(22, 163, 74);
                    hover = Color.FromRgb(21, 128, 61);
                    fg = Colors.White;
                    border = bg;
                }
                else if (isDanger)
                {
                    if (isActive)
                    {
                        bg = Color.FromRgb(220, 38, 38);
                        hover = Color.FromRgb(185, 28, 28);
                        fg = Colors.White;
                        border = bg;
                    }
                    else
                    {
                        bg = dark ? Color.FromRgb(59, 24, 28) : Color.FromRgb(254, 242, 242);
                        hover = dark ? Color.FromRgb(76, 29, 36) : Color.FromRgb(254, 226, 226);
                        fg = dark ? Color.FromRgb(252, 165, 165) : Color.FromRgb(220, 38, 38);
                        border = dark ? Color.FromRgb(127, 29, 29) : Color.FromRgb(254, 202, 202);
                    }
                }
                else if (isActive)
                {
                    bg = dark ? Color.FromRgb(30, 58, 95) : Color.FromRgb(219, 234, 254);
                    hover = dark ? Color.FromRgb(37, 73, 118) : Color.FromRgb(191, 219, 254);
                    fg = dark ? Color.FromRgb(147, 197, 253) : Color.FromRgb(29, 78, 216);
                    border = dark ? Color.FromRgb(59, 130, 246) : Color.FromRgb(147, 197, 253);
                }
                else
                {
                    bg = dark ? Color.FromRgb(38, 44, 54) : Color.FromRgb(241, 245, 249);
                    hover = dark ? Color.FromRgb(48, 56, 70) : Color.FromRgb(226, 232, 240);
                    fg = dark ? Color.FromRgb(226, 232, 240) : Color.FromRgb(30, 41, 59);
                    border = dark ? Color.FromRgb(59, 68, 84) : Color.FromRgb(203, 213, 225);
                }
                tool.Background = new SolidColorBrush(bg);
                tool.MouseOverBackground = new SolidColorBrush(hover);
                tool.Foreground = new SolidColorBrush(fg);
                tool.CornerRadius = new CornerRadius(10);
                tool.Padding = new Thickness(14, 0, 14, 0);
                tool.BorderThickness = new Thickness(isPrimary ? 0 : 1);
                tool.BorderBrush = new SolidColorBrush(border);
                buttons.Children.Add(tool);
            }
            Tool("pause", p.Paused ? "Tiếp tục sao lưu" : "Tạm dừng", () =>
            {
                var current = host.Store.Get(p.Id);
                if (current.Revoked || current.Paused != p.Paused) return;
                if (p.Paused && draft.Keys.Any(k => k.Item1 == p.Id))
                {
                    ModernMessageDialog.ShowInfo(this, title: "Đồng bộ điện thoại", headline: "Chưa lưu lựa chọn thư mục", kind: ModernDialogKind.Warning, subtitle: "Hãy lưu lựa chọn thư mục trước khi tiếp tục sao lưu.");
                    return;
                }
                if (current.Paused) { coverRead?.Cancel(); requestedCovers.Clear(); }
                host.TogglePause(current);
            });
            Tool("scan", "Quét lại", () =>
            {
                Edit(x => x with { Scan = x.Scan + 1 });
                coverRead?.Cancel();
                requestedCovers.Clear();
                host.RequestUsb(p.Id, true);
            });
            Tool("folders", "Thư mục");
            Tool("history", "Lịch sử");
            if(bound) Tool("unlink","Quên thiết bị USB",() =>
            {
                if (!ModernMessageDialog.ShowConfirm(this,
                    title: "Quên thiết bị USB",
                    headline: $"Quên thiết bị USB với {p.Name}?",
                    subtitle: "Dữ liệu đã sao lưu và liên kết Wi-Fi sẽ được giữ nguyên.",
                    kind: ModernDialogKind.Warning,
                    confirmText: "Quên thiết bị USB",
                    cancelText: "Hủy")) return;
                host.ForgetUsb(p.Id);
            });
            Tool("revoke", "Thu hồi");

            if (active is null or "pause") continue;
            card.Children.Add(new Border { Height=1, Margin=new Thickness(0,16,0,16),
                Background=new SolidColorBrush(Color.FromArgb(55,128,135,145)) });
            if (active == "history")
            {
                card.Children.Add(ActivityPanel(p.Id));
                continue;
            }
            if (active == "browse")
            {
                card.Children.Add(BuildBrowsePermissionPanel(p, browsePerm));
                continue;
            }
            if (active == "scan")
            {
                var message = p.Paused ? "Đã yêu cầu quét lại. Chọn Tiếp tục để bắt đầu." : "Đã gửi yêu cầu đối chiếu lại các thư mục đã chọn.";
                var retry = ActionButton("Sao lưu lại tệp đã xóa", () =>
                {
                    if (!ModernMessageDialog.ShowConfirm(this,
                        title: "Sao lưu lại",
                        headline: "Sao lưu lại các tệp đã xóa vĩnh viễn trên PC?",
                        subtitle: "Ứng dụng sẽ sao lưu lại nếu bản gốc vẫn còn trong thư mục đã chọn trên điện thoại. Tệp đang nằm trong Thùng rác cần được khôi phục từ Thùng rác.",
                        kind: ModernDialogKind.Question,
                        confirmText: "Sao lưu lại",
                        cancelText: "Hủy")) return;
                    coverRead?.Cancel();
                    requestedCovers.Clear();
                    host.ReimportDeleted(p.Id);
                    expanded.Remove(p.Id);
                    signature="";

                });
                retry.Icon = new SymbolIcon(SymbolRegular.ArrowClockwise16);
                retry.Background = Brushes.Transparent;
                retry.BorderBrush = new SolidColorBrush(Color.FromArgb(90,128,140,160));
                card.Children.Add(DevicePrompt(message,retry));
                continue;
            }
            if (active == "revoke")
            {
                var confirm = ActionButton("Xác nhận thu hồi", () =>
                {
                    if (host.Store.IsUsbBound(p.Id)) host.ForgetUsb(p.Id);
                    host.Store.Save(p with { Revoked = true });
                    host.Disconnect(p.Id);
                    expanded.Remove(p.Id);
                    foreach (var a in p.Albums) draft.Remove((p.Id,a.Id));
                }, ControlAppearance.Danger);
                var cancel = ActionButton("Hủy", () => { expanded.Remove(p.Id); signature = ""; });
                card.Children.Add(DevicePrompt($"Ngắt kết nối {p.Name}? Ảnh đã lưu sẽ được giữ lại.",confirm,cancel));
                continue;
            }
            if (p.Albums.Length == 0)
            {
                card.Children.Add(Label("Đang chờ quyền đọc ảnh và video trên Android."));
                continue;
            }
            LoadUsbCovers(p);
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
            var save = ActionButton(p.Paused ? "Lưu lựa chọn" : "Lưu và sao lưu", () =>
            {
                Edit(x => x with { Albums = x.Albums.Select(a => a.Selected == Selected(a)
                    ? a : a with { Selected=Selected(a), Status=null }).ToArray() });
                foreach (var a in p.Albums) draft.Remove((p.Id,a.Id));
                coverRead?.Cancel();
                requestedCovers.Clear();
                host.RequestUsb(p.Id);
            }, ControlAppearance.Primary);
            save.IsEnabled = p.Albums.Any(a => draft.ContainsKey((p.Id,a.Id)));
            save.Icon=new SymbolIcon(SymbolRegular.CloudArrowUp20);
            commands.Children.Add(save);
            var searchBox=new Wpf.Ui.Controls.TextBox { Tag="folderSearch",Icon=new SymbolIcon(SymbolRegular.Search16),PlaceholderText="Tìm kiếm thư mục…", Width=210,Margin=new Thickness(4,6,0,6), Text=folderFilters.GetValueOrDefault(p.Id,"") };

            var remaining=host.Store.Remaining(p);
            long total=remaining.Values.Sum(r=>(long)r.Count);
            bool uncertain=remaining.Values.Any(r=>r.Estimated) && !(bound && total==0 && p.Albums.All(a=>a.Status!="Cần đối chiếu lại"));
            var summary=Label(total==0&&!uncertain?"Đã sao lưu toàn bộ":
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
                grid.Children.Add(FolderTile(p.Id,a,remaining[a.Id],bound,selected,() =>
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

    static DockPanel DevicePrompt(string message, params Button[] buttons)
    {
        var row = new DockPanel();
        var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(actions, Dock.Right);
        foreach (var button in buttons)
        {
            button.Margin = new Thickness(8,0,0,0);
            button.Height = 36;
            button.FontSize = 14;
            actions.Children.Add(button);
        }
        row.Children.Add(actions);
        var text = Label(message);
        text.Margin = new Thickness(0,0,12,0);
        text.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(text);
        return row;
    }

    UIElement BuildBrowsePermissionPanel(Phone p, BrowsePermission saved)
    {
        var panel = new StackPanel();
        var titleRow = WithIcon(SymbolRegular.Settings20, Label("Cài đặt thiết bị · Quyền xem thư viện PC", 15, true));
        panel.Children.Add(titleRow);

        var desc = Label(
            "Mặc định bật xem toàn bộ thư viện thường. Cho phép thiết bị này tìm, xem trước và tải bản gốc về album LocalVault. " +
            "Bao gồm dữ liệu Google Takeout trong phạm vi được cấp. Luôn ẩn Thư mục khóa và Thùng rác. " +
            "Quyền này độc lập với quyền sao lưu lên PC và gửi tệp từ PC.", 12);
        desc.Foreground = Muted;
        desc.Margin = new Thickness(0, 2, 0, 10);
        panel.Children.Add(desc);

        string currentMode = browseModeDraft.TryGetValue(p.Id, out var dm) ? dm : saved.Mode;
        if (!browseAlbumsDraft.TryGetValue(p.Id, out var draftSet))
        {
            draftSet = new HashSet<long>(saved.AlbumIds);
        }

        var modeGroup = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        RadioButton MakeModeRadio(string value, string caption, string sub)
        {
            var rb = new RadioButton
            {
                GroupName = "browse_mode_" + p.Id,
                IsChecked = currentMode == value,
                Margin = new Thickness(0, 4, 0, 4),
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = caption, FontSize = 14, FontWeight = FontWeights.SemiBold },
                        new TextBlock { Text = sub, FontSize = 12, Foreground = Muted, TextWrapping = TextWrapping.Wrap }
                    }
                }
            };
            rb.Checked += (_, _) =>
            {
                if (browseModeDraft.GetValueOrDefault(p.Id, saved.Mode) == value) return;
                browseModeDraft[p.Id] = value;
                if (!browseAlbumsDraft.ContainsKey(p.Id))
                    browseAlbumsDraft[p.Id] = new HashSet<long>(saved.AlbumIds);
                signature = "";
                Update();
            };
            return rb;
        }

        modeGroup.Children.Add(MakeModeRadio("all", "Toàn bộ thư viện thông thường (mặc định)", "Tất cả ảnh và video thường (gồm Google Takeout), không gồm Thư mục khóa và Thùng rác."));
        modeGroup.Children.Add(MakeModeRadio("albums", "Chỉ các album cụ thể", "Chỉ hiển thị và cho phép tải ảnh/video thuộc các album thường được chọn bên dưới."));
        modeGroup.Children.Add(MakeModeRadio("none", "Tắt", "Không cho phép thiết bị xem thư viện trên PC."));
        panel.Children.Add(modeGroup);

        var selectableAlbums = host.Store.ListSelectableVaultAlbums();
        if (currentMode == "albums")
        {
            var albumBox = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 4, 0, 10)
            };
            albumBox.SetResourceReference(Border.BorderBrushProperty, "ControlElevationBorderBrush");
            albumBox.SetResourceReference(Border.BackgroundProperty, "ControlFillColorTertiaryBrush");

            var albumContent = new StackPanel();
            if (selectableAlbums.Length == 0)
            {
                var emptyAlb = Label("Kho hiện chưa có album thường nào. Hãy tạo album hoặc chọn Toàn bộ thư viện thông thường.", 12);
                emptyAlb.Foreground = Muted;
                albumContent.Children.Add(emptyAlb);
            }
            else
            {
                albumContent.Children.Add(Label($"Chọn album được phép xem ({draftSet.Count} / {selectableAlbums.Length}):", 13, true));
                var wrap = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
                foreach (var alb in selectableAlbums)
                {
                    var cb = new CheckBox
                    {
                        Content = $"{alb.Name} ({alb.ItemCount:N0})",
                        IsChecked = draftSet.Contains(alb.Id),
                        Margin = new Thickness(0, 4, 16, 4),
                        MinWidth = 180
                    };
                    cb.Checked += (_, _) =>
                    {
                        if (!browseAlbumsDraft.TryGetValue(p.Id, out var set))
                            browseAlbumsDraft[p.Id] = set = new HashSet<long>(saved.AlbumIds);
                        set.Add(alb.Id);
                        browseModeDraft[p.Id] = "albums";
                        signature = "";
                        Update();
                    };
                    cb.Unchecked += (_, _) =>
                    {
                        if (!browseAlbumsDraft.TryGetValue(p.Id, out var set))
                            browseAlbumsDraft[p.Id] = set = new HashSet<long>(saved.AlbumIds);
                        set.Remove(alb.Id);
                        browseModeDraft[p.Id] = "albums";
                        signature = "";
                        Update();
                    };
                    wrap.Children.Add(cb);
                }
                albumContent.Children.Add(wrap);
            }
            albumBox.Child = albumContent;
            panel.Children.Add(albumBox);
        }

        bool dirty = currentMode != saved.Mode
            || (currentMode == "albums" && !draftSet.SetEquals(saved.AlbumIds));

        var actions = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var saveBtn = ActionButton("Lưu quyền xem thư viện", () =>
        {
            string modeToSave = currentMode;
            long[] albumsToSave = modeToSave == "albums" ? draftSet.ToArray() : [];
            if (modeToSave == "albums" && albumsToSave.Length == 0)
            {
                ModernMessageDialog.ShowInfo(this, title: "Quyền xem thư viện", headline: "Chưa chọn album nào", kind: ModernDialogKind.Warning, subtitle: "Hãy chọn ít nhất 1 album hoặc chuyển sang chế độ Tắt / Toàn bộ thư viện thông thường.");
                return;
            }
            var res = host.Store.SetBrowsePermission(p.Id, modeToSave, albumsToSave);
            host.NotifyBrowsePermissionChanged(p.Id, res.AffectedDownloadJobIds);
            browseModeDraft.Remove(p.Id);
            browseAlbumsDraft.Remove(p.Id);
            signature = "";
        }, ControlAppearance.Primary);
        saveBtn.Icon = new SymbolIcon(SymbolRegular.Save20);
        saveBtn.IsEnabled = dirty;
        actions.Children.Add(saveBtn);

        if (dirty)
        {
            var resetBtn = ActionButton("Hủy thay đổi", () =>
            {
                browseModeDraft.Remove(p.Id);
                browseAlbumsDraft.Remove(p.Id);
                signature = "";
            });
            actions.Children.Add(resetBtn);
        }

        if (saved.Enabled)
        {
            var disableBtn = ActionButton("Tắt quyền xem ngay", () =>
            {
                var res = host.Store.SetBrowsePermission(p.Id, "none", []);
                host.NotifyBrowsePermissionChanged(p.Id, res.AffectedDownloadJobIds);
                browseModeDraft.Remove(p.Id);
                browseAlbumsDraft.Remove(p.Id);
                signature = "";
            }, ControlAppearance.Danger);
            actions.Children.Add(disableBtn);
        }

        panel.Children.Add(actions);
        return panel;
    }

    readonly Dictionary<string,Controls.PhoneHistory> logs = new();
    Controls.PhoneHistory ActivityPanel(string id)
    {
        if (!logs.TryGetValue(id, out var panel))
            logs[id] = panel = new Controls.PhoneHistory(() => host.Store.Events(id),
                through => host.Store.ClearEvents(id,through));
        if (panel.Parent is Panel parent) parent.Children.Remove(panel);
        panel.Reload();
        return panel;
    }

    Button FolderTile(string device, Album album, PhoneStore.FolderRemaining remaining, bool usbBound, bool selected, Action toggle)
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
        bool complete=remaining.Count==0 && (!remaining.Estimated ||
            album.Status=="Đã sao lưu toàn bộ" || usbBound && album.Status!="Cần đối chiếu lại");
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
        string pending=complete?"Đã sao lưu toàn bộ":
            $"Còn {(remaining.Estimated?"≈ ":"")}{remaining.Count:N0} mục";
        bool night=vault.Config.Theme!="Light";
        if(complete)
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
            BorderThickness=new Thickness(1), ToolTip=$"{album.Id}\n{pending} · Tổng {album.Count:N0} mục · {album.Bytes/1048576d:N1} MB\n{(complete&&remaining.Estimated?"Theo ước tính từ danh sách tệp đã lưu. ":"")}{detail}",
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
