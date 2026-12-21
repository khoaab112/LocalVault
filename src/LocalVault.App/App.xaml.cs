using System.IO;
using System.Windows;
using LibVLCSharp.Shared;
using LocalVault.App.Localization;
using LocalVault.Core;
using LocalVault.Core.Configuration;
using Wpf.Ui.Appearance;

namespace LocalVault.App;

public partial class App : Application
{
    public VaultSession? Session { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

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

        try
        {
            LibVLCSharp.Shared.Core.Initialize();
        }
        catch
        {
            // Cho phép app vẫn chạy mượt phần ảnh nếu máy đích thiếu thư viện video tạm thời
        }

        try
        {
            string vaultRoot = VaultPaths.ResolveVaultRoot(e.Args, AppContext.BaseDirectory);
            Session = VaultSession.Open(vaultRoot);

            Strings.CurrentLanguage = Session.Config.Language;
            var theme = string.Equals(Session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase)
                ? ApplicationTheme.Light
                : ApplicationTheme.Dark;
            ApplicationThemeManager.Apply(theme);

            var mainWindow = new MainWindow(Session);
            MainWindow = mainWindow;
            mainWindow.Show();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Không thể khởi động kho LocalVault:\n\n{ex.Message}",
                "LocalVault",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        Session?.Dispose();
        base.OnExit(e);
    }
}
