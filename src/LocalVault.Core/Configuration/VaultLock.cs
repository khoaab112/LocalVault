using System.Diagnostics;
using System.IO;
using System.Text;

namespace LocalVault.Core.Configuration;

/// <summary>
/// Giữ khóa phiên độc quyền trên data/vault.lock để ngăn mở 2 cửa sổ vào chung 1 SQLite DB trên HDD.
/// </summary>
public sealed class VaultLock : IDisposable
{
    private FileStream? _lockStream;
    private readonly string _lockFilePath;

    private VaultLock(string lockFilePath, FileStream lockStream)
    {
        _lockFilePath = lockFilePath;
        _lockStream = lockStream;
    }

    public static VaultLock Acquire(string lockFilePath)
    {
        string? dir = Path.GetDirectoryName(lockFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        try
        {
            var stream = new FileStream(
                lockFilePath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);

            stream.SetLength(0);
            string info = $"PID={Environment.ProcessId};Machine={Environment.MachineName};StartedUtc={DateTime.UtcNow:O}";
            byte[] bytes = Encoding.UTF8.GetBytes(info);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);

            return new VaultLock(lockFilePath, stream);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(
                "Kho dữ liệu LocalVault đang được mở bởi một phiên ứng dụng khác. Vui lòng đóng cửa sổ kia trước khi mở lại.",
                ex);
        }
    }

    public void Dispose()
    {
        if (_lockStream is null)
            return;

        try
        {
            _lockStream.Dispose();
            _lockStream = null;
            if (File.Exists(_lockFilePath))
            {
                File.Delete(_lockFilePath);
            }
        }
        catch
        {
            // Bỏ qua lỗi xóa file lock khi ổ đĩa vừa bị ngắt đột ngột
        }
    }
}
