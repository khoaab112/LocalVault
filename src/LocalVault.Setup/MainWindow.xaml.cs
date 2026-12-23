using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LocalVault.Core.Configuration;
using LocalVault.Core.Deployment;
using Microsoft.Win32;
using Wpf.Ui.Controls;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;

namespace LocalVault.Setup;

public partial class MainWindow : FluentWindow
{
    private readonly PortableDeployerService _deployer = new();
    private string? _lastDeployedVaultRoot;

    public MainWindow()
    {
        InitializeComponent();
        LoadDrives();
    }

    private void LoadDrives()
    {
        var drives = PortableDeployerService.ListAvailableDrives();
        DriveComboBox.ItemsSource = drives;
        if (drives.Count > 0)
            DriveComboBox.SelectedIndex = drives.Count - 1;
    }

    private void OnRefreshDrivesClick(object sender, RoutedEventArgs e) => LoadDrives();

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

    private void DriveComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DriveComboBox.SelectedItem is DriveCandidateInfo drive)
        {
            double freePct = drive.FreePercent;
            SelectedDriveCapacityText.Text = drive.CapacityText;
            SelectedDrivePercentText.Text = $"{freePct:F0}%";

            FreeBarFilledCol.Width = new GridLength(freePct, GridUnitType.Star);
            FreeBarEmptyCol.Width = new GridLength(Math.Max(0.0001, 100.0 - freePct), GridUnitType.Star);

            // Đổi màu trực quan theo mức dung lượng còn trống
            var accentColor = freePct < 10
                ? Color.FromRgb(239, 68, 68)   // Đỏ: gần hết chỗ
                : freePct < 20
                    ? Color.FromRgb(245, 158, 11) // Cam: còn ít
                    : Color.FromRgb(56, 189, 248); // Xanh: rộng rãi

            FreeBarFill.Background = new SolidColorBrush(accentColor);
            SelectedDrivePercentText.Foreground = new SolidColorBrush(accentColor);

            TargetPathBox.Text = Path.Combine(drive.RootPath, "LocalVault");
            UpdateModePreview();
        }
    }

    private void OnBrowseTargetClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Chọn thư mục lưu ứng dụng LocalVault" };
        if (dlg.ShowDialog() == true)
        {
            TargetPathBox.Text = dlg.FolderName;
            UpdateModePreview();
        }
    }

    private void TargetPathBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateModePreview();

    private string PayloadAppDir => Path.Combine(AppContext.BaseDirectory, "payload", "app");
    private string PayloadLauncherPath => Path.Combine(AppContext.BaseDirectory, "payload", "LocalVault.exe");

    private void UpdateModePreview()
    {
        string path = TargetPathBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            ModeTitleText.Text = "Chưa chọn vị trí";
            ModeDescText.Text = "Vui lòng chọn ổ cứng hoặc thư mục lưu ứng dụng.";
            ModeSafetyText.Text = string.Empty;
            BtnDeploy.IsEnabled = false;
            BtnLaunchNow.Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            var vp = new VaultPaths(path);
            var plan = PortableDeployerService.InspectDeploymentPlan(PayloadAppDir, vp.VaultRoot);
            string payloadVer = $"v{plan.PayloadVersion.ToString(3)}";
            string installedVer = plan.InstalledVersion is not null ? $"v{plan.InstalledVersion.ToString(3)}" : string.Empty;

            _lastDeployedVaultRoot = plan.CanLaunchExisting ? vp.VaultRoot : null;
            BtnLaunchNow.Visibility = plan.CanLaunchExisting ? Visibility.Visible : Visibility.Collapsed;
            BtnDeploy.IsEnabled = plan.CanExecuteDeploy || plan.Kind == DeployPlanKind.UpToDate;
            BtnDeploy.Appearance = plan.Kind == DeployPlanKind.UpToDate ? ControlAppearance.Secondary : ControlAppearance.Primary;
            BtnDeploy.Icon = new SymbolIcon(plan.Kind == DeployPlanKind.UpToDate ? SymbolRegular.ArrowClockwise20 : SymbolRegular.Rocket20);

            switch (plan.Kind)
            {
                case DeployPlanKind.FreshInstall:
                    ModeTitleText.Text = $"Cài mới ({payloadVer}) tại {vp.VaultRoot}";
                    ModeDescText.Text = "Tự tạo thư mục kho ảnh và ứng dụng chạy trực tiếp trên ổ đĩa này.";
                    ModeSafetyText.Text = "✓ Chạy độc lập trên ổ cứng, không cài vào Windows và có thể mang sang mọi máy tính.";
                    BtnDeploy.Content = $"Cài đặt ({payloadVer})";
                    break;

                case DeployPlanKind.UpgradeAvailable:
                    string verDiff = plan.InstalledVersion is not null && plan.InstalledVersion > new Version(0, 0, 0)
                        ? $"{installedVer} → {payloadVer}"
                        : payloadVer;
                    ModeTitleText.Text = $"Có bản cập nhật mới ({verDiff}) tại {vp.VaultRoot}";
                    ModeDescText.Text = "Chỉ cập nhật phần mềm — tự sao lưu dữ liệu và giữ nguyên toàn bộ ảnh, video.";
                    ModeSafetyText.Text = "✓ Giữ hai bản sao cơ sở dữ liệu gần nhất. Ảnh và video được giữ nguyên.";
                    BtnDeploy.Content = $"Cập nhật ({payloadVer})";
                    break;

                case DeployPlanKind.UpToDate:
                    ModeTitleText.Text = $"Đã là phiên bản mới nhất ({installedVer})";
                    ModeDescText.Text = $"Thư mục {vp.VaultRoot} đang chạy cùng phiên bản với bộ cài này. Bạn có thể bấm 'Nạp lại' nếu muốn cập nhật bản vá/tối ưu mới nhất.";
                    ModeSafetyText.Text = "✓ Nạp lại sẽ giữ hai bản sao cơ sở dữ liệu gần nhất và giữ nguyên ảnh, video.";
                    BtnDeploy.Content = $"Nạp lại ({payloadVer})";
                    break;

                case DeployPlanKind.DowngradeBlocked:
                    ModeTitleText.Text = $"Ổ cứng đang có phiên bản mới hơn ({installedVer} > {payloadVer})";
                    ModeDescText.Text = "Không cho phép ghi đè phiên bản cũ hơn lên kho đang có để đảm bảo an toàn dữ liệu.";
                    ModeSafetyText.Text = "✓ Hãy dùng bộ cài phiên bản mới hơn nếu muốn cập nhật.";
                    BtnDeploy.Content = "Bản trên ổ mới hơn";
                    break;

                case DeployPlanKind.RepairRequired:
                    ModeTitleText.Text = $"Khôi phục phần mềm ({payloadVer}) tại {vp.VaultRoot}";
                    ModeDescText.Text = "Phát hiện kho dữ liệu đã có nhưng thiếu tệp chạy ứng dụng. Sẽ chép lại phần mềm và giữ nguyên dữ liệu.";
                    ModeSafetyText.Text = "✓ Tự động sao lưu cơ sở dữ liệu trước khi khôi phục.";
                    BtnDeploy.Content = "Khôi phục ứng dụng";
                    break;
            }
        }
        catch (Exception ex)
        {
            ModeTitleText.Text = "Đường dẫn không hợp lệ";
            ModeDescText.Text = ex.Message;
            ModeSafetyText.Text = string.Empty;
            BtnDeploy.IsEnabled = false;
            BtnLaunchNow.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnDeployClick(object sender, RoutedEventArgs e)
    {
        string targetRoot = TargetPathBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(targetRoot))
            return;

        string payloadDir = PayloadAppDir;
        string launcherPath = PayloadLauncherPath;

        if (!Directory.Exists(payloadDir))
        {
            MessageBox.Show(
                $"Không tìm thấy gói ứng dụng tại:\n{payloadDir}\n\nHãy chạy scripts\\build-local.ps1 để tạo gói phát hành đầy đủ.",
                "Cài đặt LocalVault", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        var plan = PortableDeployerService.InspectDeploymentPlan(payloadDir, targetRoot);
        if (!plan.CanExecuteDeploy && plan.Kind != DeployPlanKind.UpToDate)
        {
            UpdateModePreview();
            return;
        }

        BtnDeploy.IsEnabled = false;
        BtnCancel.IsEnabled = false;
        BtnLaunchNow.Visibility = Visibility.Collapsed;
        ProgressPanel.Visibility = Visibility.Visible;

        try
        {
            var progress = new Progress<(int Done, int Total, string Message)>(p =>
            {
                DeployProgressBar.Maximum = Math.Max(1, p.Total);
                DeployProgressBar.Value = p.Done;
                ProgressLabel.Text = p.Message;
            });

            var result = await _deployer.DeployOrUpgradeAsync(payloadDir, launcherPath, targetRoot, progress);
            _lastDeployedVaultRoot = result.TargetVaultRoot;
            BtnLaunchNow.Visibility = Visibility.Visible;

            ProgressLabel.Text = "Hoàn tất!";
            if (result.IsUpgrade && result.BackupDatabasePath is string backupPath)
            {
                var dialog = new UpgradeCompleteDialog(backupPath) { Owner = this };
                if (dialog.ShowDialog() == true)
                    LaunchInstalledApp();
            }
            else
                MessageBox.Show($"Cài đặt LocalVault hoàn tất tại:\n{result.TargetVaultRoot}",
                    "Cài đặt LocalVault", MessageBoxButton.OK, MessageBoxImage.Information);
            UpdateModePreview();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Lỗi cài đặt:\n{ex.Message}", "Cài đặt LocalVault", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            BtnCancel.IsEnabled = true;
            UpdateModePreview();
        }
    }

    private void OnLaunchNowClick(object sender, RoutedEventArgs e) => LaunchInstalledApp();

    private void LaunchInstalledApp()
    {
        if (string.IsNullOrWhiteSpace(_lastDeployedVaultRoot))
            return;

        string launcher = Path.Combine(_lastDeployedVaultRoot, "LocalVault.exe");
        string directApp = Path.Combine(_lastDeployedVaultRoot, "app", "LocalVault.App.exe");
        string exeToRun = File.Exists(launcher) ? launcher : directApp;

        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = exeToRun,
                WorkingDirectory = Path.GetDirectoryName(exeToRun),
                UseShellExecute = false
            });
            if (process is not null)
                Close();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            MessageBox.Show(this, $"Không thể mở LocalVault. {ex.Message}", "Cài đặt LocalVault",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
