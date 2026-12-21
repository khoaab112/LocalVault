using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LocalVault.Core.Media;

/// <summary>
/// Phát hiện và trích xuất đoạn video MP4 nhúng bên trong tệp Android/Pixel/Samsung Motion Photo (.jpg).
/// Tuyệt đối chỉ đọc (read-only), không bao giờ chỉnh sửa tệp ảnh gốc.
/// </summary>
public static partial class MotionPhotoExtractor
{
    private static readonly byte[] FtypMarker = Encoding.ASCII.GetBytes("ftyp");

    /// <summary>
    /// Tìm vị trí bắt đầu (byte offset) của luồng MP4 nhúng bên trong tệp JPEG Motion Photo.
    /// Trả về null nếu tệp không chứa video nhúng.
    /// </summary>
    public static long? FindEmbeddedMp4Offset(string imageFilePath)
    {
        if (!File.Exists(imageFilePath))
            return null;

        try
        {
            var fi = new FileInfo(imageFilePath);
            if (fi.Length < 1024)
                return null;

            using var fs = new FileStream(imageFilePath, FileMode.Open, FileAccess.Read, FileShare.Read);

            // 1. Đọc tối đa 128 KB đầu để kiểm tra XMP Motion Photo (Pixel v1 MicroVideoOffset / v2 Container Item:Length)
            int headerLen = (int)Math.Min(131072, fi.Length);
            byte[] headerBuf = new byte[headerLen];
            int read = fs.Read(headerBuf, 0, headerLen);
            string headerAscii = Encoding.ASCII.GetString(headerBuf, 0, read);

            long? xmpOffset = TryParseXmpVideoOffset(headerAscii, fi.Length);
            if (xmpOffset.HasValue && IsValidMp4BoxAt(fs, xmpOffset.Value))
            {
                return xmpOffset.Value;
            }

            // 2. Fallback chuẩn cho Samsung/Xiaomi/Google Motion Photo:
            // Tìm chữ ký MP4 box "ftyp" (4 byte size + "ftyp") ở nửa sau tệp (sau ảnh JPEG)
            return ScanForEmbeddedFtypBox(fs, fi.Length);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Trích xuất đoạn video MP4 nhúng ra một tệp tạm để LibVLC phát mượt trong Lightbox.
    /// </summary>
    public static string? ExtractEmbeddedMp4ToFile(string imageFilePath, string outputMp4Path)
    {
        long? offset = FindEmbeddedMp4Offset(imageFilePath);
        if (!offset.HasValue)
            return null;

        string? dir = Path.GetDirectoryName(outputMp4Path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tempOut = outputMp4Path + ".part";
        try
        {
            using (var src = new FileStream(imageFilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var dst = new FileStream(tempOut, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                src.Seek(offset.Value, SeekOrigin.Begin);
                src.CopyTo(dst);
                dst.Flush(flushToDisk: true);
            }

            File.Move(tempOut, outputMp4Path, overwrite: true);
            return outputMp4Path;
        }
        catch
        {
            if (File.Exists(tempOut))
            {
                try { File.Delete(tempOut); } catch { }
            }
            return null;
        }
    }

    private static long? TryParseXmpVideoOffset(string headerAscii, long totalFileLength)
    {
        // Chuẩn Pixel v1: GCamera:MicroVideoOffset="123456" (tính ngược từ cuối file)
        var m1 = MicroVideoOffsetRegex().Match(headerAscii);
        if (m1.Success && long.TryParse(m1.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long fromEnd))
        {
            long offset = totalFileLength - fromEnd;
            if (offset > 64 && offset < totalFileLength - 64)
                return offset;
        }

        // Chuẩn Google Motion Photo v2: Item:Mime="video/mp4" ... Item:Length="123456" (tính ngược từ cuối file)
        if (headerAscii.Contains("MotionPhoto", StringComparison.OrdinalIgnoreCase) &&
            headerAscii.Contains("video/mp4", StringComparison.OrdinalIgnoreCase))
        {
            var m2 = MotionPhotoV2LengthRegex().Match(headerAscii);
            if (m2.Success && long.TryParse(m2.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long videoLen))
            {
                long offset = totalFileLength - videoLen;
                if (offset > 64 && offset < totalFileLength - 64)
                    return offset;
            }
        }

        return null;
    }

    private static bool IsValidMp4BoxAt(FileStream fs, long offset)
    {
        if (offset < 0 || offset + 12 > fs.Length)
            return false;

        fs.Seek(offset, SeekOrigin.Begin);
        Span<byte> probe = stackalloc byte[8];
        if (fs.Read(probe) < 8)
            return false;

        return probe[4] == (byte)'f' && probe[5] == (byte)'t' && probe[6] == (byte)'y' && probe[7] == (byte)'p';
    }

    private static long? ScanForEmbeddedFtypBox(FileStream fs, long totalLength)
    {
        // Chỉ quét file tối đa 40 MB để tránh đọc nhầm tệp bất thường
        if (totalLength > 40L * 1024 * 1024)
            return null;

        fs.Seek(0, SeekOrigin.Begin);
        // Xác nhận đúng đầu JPEG (FF D8)
        int b0 = fs.ReadByte();
        int b1 = fs.ReadByte();
        if (b0 != 0xFF || b1 != 0xD8)
            return null;

        const int chunkSize = 256 * 1024;
        const int overlap = 16;
        byte[] buffer = new byte[chunkSize + overlap];
        long filePos = 0;

        fs.Seek(0, SeekOrigin.Begin);
        int carry = 0;

        while (true)
        {
            int read = fs.Read(buffer, carry, chunkSize);
            if (read <= 0)
                break;

            int validLen = carry + read;
            var span = buffer.AsSpan(0, validLen);
            int searchStart = 0;

            while (searchStart < validLen - 8)
            {
                int idx = span[searchStart..].IndexOf(FtypMarker);
                if (idx < 0)
                    break;

                int markerPos = searchStart + idx;
                long boxStart = filePos - carry + markerPos - 4;
                if (boxStart > 64 && markerPos >= 4 && markerPos + 8 <= validLen)
                {
                    // Kiểm tra kích thước box ftyp (big-endian uint32 hợp lệ thường 16..64 bytes)
                    uint boxSize = ((uint)buffer[markerPos - 4] << 24) |
                                   ((uint)buffer[markerPos - 3] << 16) |
                                   ((uint)buffer[markerPos - 2] << 8) |
                                   buffer[markerPos - 1];
                    if (boxSize >= 16 && boxSize <= 128)
                    {
                        return boxStart;
                    }
                }

                searchStart = markerPos + 4;
            }

            filePos += read;
            carry = Math.Min(overlap, validLen);
            Array.Copy(buffer, validLen - carry, buffer, 0, carry);
        }

        return null;
    }

    [GeneratedRegex(@"MicroVideoOffset\s*=\s*""(\d+)""", RegexOptions.IgnoreCase)]
    private static partial Regex MicroVideoOffsetRegex();

    [GeneratedRegex(@"Item:Length\s*=\s*""(\d+)""", RegexOptions.IgnoreCase)]
    private static partial Regex MotionPhotoV2LengthRegex();
}
