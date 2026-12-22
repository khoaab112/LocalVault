using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Forms;

namespace LocalVault.Launcher
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                string root = Path.GetPathRoot(baseDir);
                string trimmed = baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                string vaultRoot = (!string.IsNullOrEmpty(root) &&
                    string.Equals(trimmed + Path.DirectorySeparatorChar, root, StringComparison.OrdinalIgnoreCase))
                    ? root
                    : trimmed;
                string appExe = Path.Combine(vaultRoot, "app", "LocalVault.App.exe");

                if (!File.Exists(appExe))
                {
                    MessageBox.Show(
                        "Không tìm thấy tệp thực thi ứng dụng:\n" + appExe +
                        "\n\nVui lòng chạy lại LocalVault.Setup.exe để triển khai hoặc sửa chữa thư mục app\\.",
                        "LocalVault Launcher",
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                    return 2;
                }

                var sb = new StringBuilder();
                sb.Append("--vault-root ");
                sb.Append(QuoteArg(vaultRoot));

                if (args != null)
                {
                    foreach (string arg in args)
                    {
                        sb.Append(' ');
                        sb.Append(QuoteArg(arg));
                    }
                }

                var psi = new ProcessStartInfo
                {
                    FileName = appExe,
                    Arguments = sb.ToString(),
                    WorkingDirectory = Path.GetDirectoryName(appExe),
                    UseShellExecute = false
                };

                Process.Start(psi);
                return 0;
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    "Không thể khởi chạy LocalVault:\n" + ex.Message,
                    "LocalVault Launcher",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                return 1;
            }
        }

        private static string QuoteArg(string arg)
        {
            if (string.IsNullOrEmpty(arg))
                return "\"\"";

            var sb = new StringBuilder();
            sb.Append('"');
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                    backslashes = 0;
                }
                else
                {
                    if (backslashes > 0)
                    {
                        sb.Append('\\', backslashes);
                        backslashes = 0;
                    }
                    sb.Append(c);
                }
            }
            if (backslashes > 0)
                sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }
    }
}
