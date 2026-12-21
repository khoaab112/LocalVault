using System.Security.Cryptography;

namespace LocalVault.Core.Media;

public static class Sha256Hasher
{
    private const int BufferSize = 1024 * 128; // 128 KB tối ưu đọc tuần tự HDD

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
        byte[] buffer = new byte[BufferSize];
        long total = 0;

        await using (var dest = new FileStream(
            destinationFilePath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            BufferSize,
            FileOptions.Asynchronous))
        {
            int read;
            while ((read = await sourceStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
            {
                hasher.AppendData(buffer, 0, read);
                await dest.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                total += read;
            }
            await dest.FlushAsync(ct).ConfigureAwait(false);
            dest.Flush(flushToDisk: true);
        }

        string sha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        return (sha, total);
    }
}
