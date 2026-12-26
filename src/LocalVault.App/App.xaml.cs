using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using LibVLCSharp.Shared;
using LocalVault.App.Localization;
using LocalVault.Core;
using LocalVault.Core.Configuration;
using Wpf.Ui.Appearance;

namespace LocalVault.App;

public partial class App : Application
{
    internal static bool UsbDemo { get; private set; }
    public VaultSession? Session { get; private set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Giữ app sống khi đóng Splash Screen trước khi mở MainWindow
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                string logDir = Session?.Paths.LogsDirectory ?? Path.Combine(AppContext.BaseDirectory, "logs");
                Directory.CreateDirectory(logDir);
                File.AppendAllText(
                    Path.Combine(logDir, "crash.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] UI Unhandled: {args.Exception}\n\n");
            }
            catch { }

            MessageBox.Show(
                $"Đã xảy ra lỗi giao diện (ảnh & dữ liệu trong kho hoàn toàn an toàn):\n\n{args.Exception.Message}",
                "LocalVault",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            args.Handled = true;
        };

        UsbDemo = e.Args.Contains("--usb-demo", StringComparer.OrdinalIgnoreCase);
        // Demo never opens the regular vault unless an explicit demo --vault-root is specified.
        var demoId = e.Args.Length == 2 && Guid.TryParseExact(e.Args[1], "N", out var id) ? id : Guid.NewGuid();
        string vaultRoot = UsbDemo && !e.Args.Contains("--vault-root", StringComparer.OrdinalIgnoreCase)
            ? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "verified-" + demoId.ToString("N")))
            : VaultPaths.ResolveVaultRoot(e.Args, AppContext.BaseDirectory);

        // Hiện ngay Splash Screen (<150ms) để người dùng biết app đang khởi động trên ổ HDD lớn
        var splash = CreateSplashWindow(vaultRoot);
        splash.Show();

        // v1.0.0: Không nạp LibVLC lúc khởi động (cold start) để nhường 100% I/O đĩa cho Thư viện;
        // LibVLC sẽ được lazy-init ngay khi người dùng mở video hoặc Live Photo đầu tiên.

        try
        {
            Session = await Task.Run(() => VaultSession.Open(vaultRoot));

            Strings.CurrentLanguage = Session.Config.Language;
            var theme = string.Equals(Session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase)
                ? ApplicationTheme.Light
                : ApplicationTheme.Dark;
            ApplicationThemeManager.Apply(theme);

            var mainWindow = new MainWindow(Session);
            if (UsbDemo)
            {
                Session.Config.PhoneSyncTray = false;
                mainWindow.Title = "LocalVault · Kho demo USB";
            }
            MainWindow = mainWindow;
            ShutdownMode = ShutdownMode.OnMainWindowClose;
            mainWindow.Show();
            splash.Close();
        }
        catch (Exception ex)
        {
            try { splash.Close(); } catch { }
            MessageBox.Show(
                $"Không thể khởi động kho LocalVault:\n\n{ex.Message}",
                "LocalVault",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    private static Window CreateSplashWindow(string vaultRoot)
    {
        var border = new Border
        {
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.FromRgb(24, 24, 28)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(56, 56, 64)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(26, 22, 26, 22),
            Margin = new Thickness(12),
            Effect = new DropShadowEffect
            {
                BlurRadius = 22,
                ShadowDepth = 4,
                Opacity = 0.45,
                Color = Colors.Black
            }
        };

        var rootStack = new StackPanel { Orientation = Orientation.Vertical };

        var headerRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        try
        {
            var logo = new Image
            {
                Source = new BitmapImage(new Uri("pack://application:,,,/Assets/logo.png", UriKind.Absolute)),
                Width = 36,
                Height = 36,
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            headerRow.Children.Add(logo);
        }
        catch { }

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = "LocalVault",
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = $"Đang mở kho {vaultRoot}...",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(176, 184, 196)),
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 270
        });
        headerRow.Children.Add(titleStack);
        rootStack.Children.Add(headerRow);

        rootStack.Children.Add(new ProgressBar
        {
            IsIndeterminate = true,
            Height = 4,
            Margin = new Thickness(0, 18, 0, 0),
            Foreground = new SolidColorBrush(Color.FromRgb(56, 189, 248)),
            Background = new SolidColorBrush(Color.FromRgb(45, 45, 54)),
            BorderThickness = new Thickness(0)
        });

        border.Child = rootStack;

        return new Window
        {
            Title = "LocalVault",
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = true,
            Topmost = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            MinWidth = 370,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = border
        };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Session?.Dispose();
        base.OnExit(e);
    }
}
