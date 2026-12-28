using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalVault.Core.Sync;
using QRCoder;
using Wpf.Ui.Controls;

namespace LocalVault.App.Dialogs;

public partial class LanShareDialog : FluentWindow
{
    private readonly LanShareHost _host;
    private readonly long _albumId;
    private readonly string _albumName;
    private readonly long[]? _customMediaIds;
    private readonly DispatcherTimer _timer;
    private int _selectedMinutes = 30;
    private LanShareSessionInfo? _session;

    internal LanShareDialog(LanShareHost host, long albumId, string albumName)
        : this(host, albumId, albumName, existingSession: null, customMediaIds: null)
    {
    }

    internal LanShareDialog(
        LanShareHost host,
        long albumId,
        string albumName,
        LanShareSessionInfo? existingSession,
        long[]? customMediaIds = null,
        bool defaultWithoutPin = false)
    {
        InitializeComponent();
        _host = host;
        _albumId = albumId;
        _albumName = albumName;
        _customMediaIds = customMediaIds;
        TxtAlbumSubtitle.Text = albumId > 0 ? $"Album: {albumName}" : albumName;
        SetupNoPinSwitch.IsChecked = defaultWithoutPin;

        var ips = LanShareHost.GetLanIpv4Addresses();
        if (ips.Length == 0) ips = ["127.0.0.1"];
        foreach (var ip in ips) IpCombo.Items.Add(ip);
        IpCombo.SelectedIndex = 0;

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => RefreshCountdown();

        var existing = existingSession ?? (albumId > 0 ? _host.Service.GetActiveShareForAlbum(_albumId) : null);
        if (existing != null && _host.IsRunning)
        {
            ShowActiveSession(existing);
        }

        Closed += (_, _) => _timer.Stop();
    }

    private void OnSelectDurationClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Wpf.Ui.Controls.Button btn || !int.TryParse(btn.Tag?.ToString(), out int mins))
            return;
        _selectedMinutes = mins;
        BtnDur15.Appearance = mins == 15 ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnDur30.Appearance = mins == 30 ? ControlAppearance.Primary : ControlAppearance.Secondary;
        BtnDur60.Appearance = mins == 60 ? ControlAppearance.Primary : ControlAppearance.Secondary;
    }

    private async void OnStartShareClick(object sender, RoutedEventArgs e)
    {
        BtnStartShare.IsEnabled = false;
        HideFeedback();
        try
        {
            var duration = TimeSpan.FromMinutes(_selectedMinutes);
            bool requirePin = SetupNoPinSwitch.IsChecked != true;
            var session = _customMediaIds is { Length: > 0 }
                ? await _host.StartCustomShareAsync(_albumName, _customMediaIds, duration, requirePin)
                : await _host.StartAlbumShareAsync(_albumId, duration, requirePin);
            ShowActiveSession(session);
        }
        catch (Exception ex)
        {
            ShowFeedback($"Không thể bắt đầu chia sẻ LAN: {ex.Message}", isError: true);
        }
        finally
        {
            BtnStartShare.IsEnabled = true;
        }
    }

    private void ShowActiveSession(LanShareSessionInfo session)
    {
        _session = session;
        SetupPanel.Visibility = Visibility.Collapsed;
        ActivePanel.Visibility = Visibility.Visible;
        ActiveFooter.Visibility = Visibility.Visible;

        UpdatePinVisual(session);
        UpdateUrlAndQr();
        RefreshCountdown();
        _timer.Start();
    }

    private void UpdatePinVisual(LanShareSessionInfo session)
    {
        if (!session.RequirePin)
        {
            TxtPin.Text = "Không cần mã";
            TxtPin.FontSize = 21;
            TxtPin.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 185, 129));
            BtnCopyPin.Visibility = Visibility.Collapsed;
            BtnToggleNoPin.Content = "Bật mã PIN";
            BtnToggleNoPin.Appearance = ControlAppearance.Primary;
        }
        else
        {
            string pin = session.Pin;
            TxtPin.Text = pin.Length == 6 ? $"{pin[..3]} {pin[3..]}" : pin;
            TxtPin.FontSize = 26;
            TxtPin.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(37, 99, 235));
            BtnCopyPin.Visibility = Visibility.Visible;
            BtnToggleNoPin.Content = "Không cần mã";
            BtnToggleNoPin.Appearance = ControlAppearance.Secondary;
        }
    }

    private void OnToggleActiveNoPinClick(object sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        bool nextRequirePin = !_session.RequirePin;
        var updated = _host.Service.SetRequirePin(_session.Token, nextRequirePin);
        if (updated != null)
        {
            _session = updated;
            UpdatePinVisual(updated);
            ShowFeedback(
                nextRequirePin
                    ? "Đã bật yêu cầu nhập mã PIN 6 số cho phiên chia sẻ này."
                    : "Đã tắt mã PIN — người cùng mạng LAN quét QR là xem được ngay.",
                isError: false);
        }
    }

    private void UpdateUrlAndQr()
    {
        if (_session == null || !_host.IsRunning) return;
        string ip = IpCombo.SelectedItem?.ToString() ?? "127.0.0.1";
        string url = _host.BuildShareUrl(ip, _session.Token);
        TxtUrl.Text = url;

        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data);
        byte[] bytes = png.GetGraphic(8);
        using var ms = new MemoryStream(bytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        QrImage.Source = bmp;
    }

    private void RefreshCountdown()
    {
        if (_session == null) return;
        var latest = _host.Service.GetActiveShare(_session.Token);
        if (latest == null)
        {
            _timer.Stop();
            _session = null;
            ActivePanel.Visibility = Visibility.Collapsed;
            ActiveFooter.Visibility = Visibility.Collapsed;
            SetupPanel.Visibility = Visibility.Visible;
            ShowFeedback("Phiên chia sẻ đã hết hạn và máy chủ LAN tạm thời đã tự tắt.", isError: false);
            return;
        }

        _session = latest;
        var rem = latest.Remaining;
        TxtCountdown.Text = $"Còn lại: {(int)rem.TotalMinutes:D2}:{rem.Seconds:D2}";
        TxtStats.Text = $"{latest.MediaCount} mục · {latest.ViewCount} lượt mở · {latest.DownloadCount} lượt tải";
    }

    private void OnIpChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        UpdateUrlAndQr();
    }

    private void OnCopyUrlClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(TxtUrl.Text)) return;
        if (TryCopyToClipboard(TxtUrl.Text))
            ShowFeedback("Đã sao chép liên kết LAN.", isError: false);
        else
            ShowFeedback("Clipboard đang bận bởi ứng dụng khác. Hãy bôi đen link và nhấn Ctrl+C.", isError: true);
    }

    private void OnCopyPinClick(object sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        if (TryCopyToClipboard(_session.Pin))
            ShowFeedback("Đã sao chép mã PIN 6 số.", isError: false);
        else
            ShowFeedback("Clipboard đang bận bởi ứng dụng khác. Vui lòng nhập trực tiếp mã PIN.", isError: true);
    }

    private static bool TryCopyToClipboard(string text)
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

    private void OnExtendClick(object sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        var extended = _host.Service.ExtendShare(_session.Token, TimeSpan.FromMinutes(15));
        if (extended != null)
        {
            _session = extended;
            RefreshCountdown();
            ShowFeedback("Đã gia hạn thêm 15 phút.", isError: false);
        }
    }

    private async void OnStopShareClick(object sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        string token = _session.Token;
        _timer.Stop();
        await _host.StopShareAsync(token);
        _session = null;
        ActivePanel.Visibility = Visibility.Collapsed;
        ActiveFooter.Visibility = Visibility.Collapsed;
        SetupPanel.Visibility = Visibility.Visible;
        ShowFeedback("Đã dừng chia sẻ album ngay lập tức.", isError: false);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void ShowFeedback(string text, bool isError)
    {
        TxtFeedback.Text = text;
        TxtFeedback.Foreground = new System.Windows.Media.SolidColorBrush(
            isError ? System.Windows.Media.Color.FromRgb(239, 68, 68) : System.Windows.Media.Color.FromRgb(34, 197, 94));
        TxtFeedback.Visibility = Visibility.Visible;
    }

    private void HideFeedback() => TxtFeedback.Visibility = Visibility.Collapsed;
}
