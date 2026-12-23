using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;

namespace LocalVault.Setup;

public partial class UpgradeCompleteDialog : Window
{
    public UpgradeCompleteDialog(string backupPath)
    {
        InitializeComponent();
        PathLabel.Text = backupPath;
    }

    private void DragTitle(object sender, MouseButtonEventArgs e) => DragMove();
    private void Confirm(object sender, RoutedEventArgs e) => Close();
    private void OpenApp(object sender, RoutedEventArgs e) => DialogResult = true;

    private void CopyPath(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(PathLabel.Text);
            CopyIcon.Symbol = Wpf.Ui.Controls.SymbolRegular.Checkmark20;
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            MessageBox.Show(this, "Chưa thể sao chép đường dẫn. Vui lòng thử lại.", Title);
        }
    }

    private void OpenFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Path.GetDirectoryName(PathLabel.Text)!) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Không thể mở thư mục. {ex.Message}", Title);
        }
    }
}
