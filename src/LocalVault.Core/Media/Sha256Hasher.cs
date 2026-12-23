using System.Buffers;
using System.Security.Cryptography;

namespace LocalVault.Core.Media;

public static class Sha256Hasher
{
    private const int BufferSize = 1024 * 512; // 512 KB tối ưu đọc/ghi tuần tự tốc độ cao trên USB 3.0 / HDD
    public const long PartialHashThresholdBytes = 16L * 1024 * 1024; // >= 16 MB dùng kiểm tra 2 tầng
    private const int PartialChunkSize = 64 * 1024; // 64 KB đầu + 64 KB giữa + 64 KB cuối = 192 KB

    /// <summary>
    /// Tính mã băm tầng 1 (Partial Hash: kích thước + 64KB đầu + 64KB giữa + 64KB cuối) cho tệp lớn (video).
    /// Giúp phát hiện nhanh tệp trùng tiềm năng trong vài mili-giây mà không phải đọc/copy hàng GB trên HDD.
    /// </summary>
    public static async Task<string?> ComputePartialHashAsync(string filePath, CancellationToken ct = default)
    {
        var fi = new FileInfo(filePath);
        if (!fi.Exists || fi.Length < PartialHashThresholdBytes)
            return null;

        long fileSize = fi.Length;
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(BitConverter.GetBytes(fileSize));

        byte[] buffer = new byte[PartialChunkSize];
        long[] offsets =
        {
            0,
            Math.Max(0, (fileSize / 2) - (PartialChunkSize / 2)),
            Math.Max(0, fileSize - PartialChunkSize)
        };

        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            PartialChunkSize,
            FileOptions.Asynchronous);

        foreach (long offset in offsets)
        {
            stream.Seek(offset, SeekOrigin.Begin);
            int totalRead = 0;
            while (totalRead < PartialChunkSize)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(totalRead, PartialChunkSize - totalRead), ct).ConfigureAwait(false);
                if (read == 0) break;
                totalRead += read;
            }
            if (totalRead > 0)
                hasher.AppendData(buffer, 0, totalRead);
        }

        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    public static async Task<string> ComputeFileHashAsync(string filePath, CancellationToken ct = default)
    {
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            BufferSize,
            FileOptions.SequentialScan | FileOptions.Asynchronous);

        byte[] hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>
    /// Đọc toàn bộ stream vào RAM (dùng cho ảnh &lt;= 32 MB) đồng thời tính SHA-256 trong 1 lượt đọc duy nhất,
    /// tránh ghi/đọc ngược tệp .part trên HDD cơ.
    /// </summary>
    public static async Task<(byte[] Data, string Sha256)> ReadAndHashToMemoryAsync(
        Stream sourceStream,
        int expectedLength,
        CancellationToken ct = default)
    {
        using var ms = expectedLength > 0 ? new MemoryStream(expectedLength) : new MemoryStream();
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            int read;
            while ((read = await sourceStream.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
                ms.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        string sha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        return (ms.ToArray(), sha);
    }

    /// <summary>
    /// Sao chép từ stream nguồn ra tệp đích (.part) đồng thời tính SHA-256 trong một lượt đọc duy nhất.
    /// </summary>
    public static async Task<(string Sha256, long BytesWritten)> CopyAndHashAsync(
        Stream sourceStream,
        string destinationFilePath,
        CancellationToken ct = default)
    {
        string? dir = Path.GetDirectoryName(destinationFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        long total = 0;

        try
        {
            await using (var dest = new FileStream(
                destinationFilePath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                BufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                int read;
                while ((read = await sourceStream.ReadAsync(buffer.AsMemory(0, BufferSize), ct).ConfigureAwait(false)) > 0)
                {
                    hasher.AppendData(buffer, 0, read);
                    await dest.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    total += read;
                }
                // Không gọi Flush(flushToDisk: true) trên từng tệp nhỏ để tránh ép đĩa cơ HDD USB xả cache liên tục;
                // tệp vẫn được ghi vào .part và đổi tên atomic + kiểm tra kích thước trước khi commit DB.
                await dest.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        string sha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        return (sha, total);
    }
}
