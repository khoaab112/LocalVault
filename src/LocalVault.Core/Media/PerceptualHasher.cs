using System.Globalization;
using System.Numerics;
using ImageMagick;

namespace LocalVault.Core.Media;

/// <summary>
/// Tính toán Perceptual Hash 64-bit (dHash — Difference Hash) để phát hiện ảnh tương tự:
/// - Bền vững trước thay đổi độ phân giải, nén JPEG lại, đổi định dạng (HEIC/PNG/JPG/WebP) hoặc lệch sáng nhẹ
/// - So sánh bằng khoảng cách Hamming 64-bit (BitOperations.PopCount) cực nhanh (<2 ns / cặp)
/// - Ưu tiên đọc từ thumbnail WebP có sẵn để bảo vệ ổ HDD cơ
/// </summary>
public static class PerceptualHasher
{
    public const int DefaultMaxHammingDistance = 6; // >= 90.6% tương đồng

    public static string? ComputeDHashHex(string imageFullPath)
    {
        if (string.IsNullOrWhiteSpace(imageFullPath) || !File.Exists(imageFullPath))
            return null;

        try
        {
            using var image = new MagickImage(imageFullPath);
            image.AutoOrient();
            image.ColorSpace = ColorSpace.Gray;
            image.Resize(new MagickGeometry(9, 8) { IgnoreAspectRatio = true });

            using var pixels = image.GetPixelsUnsafe();
            ulong hash = 0;
            int bit = 0;

            for (int y = 0; y < 8; y++)
            {
                for (int x = 0; x < 8; x++)
                {
                    var left = pixels.GetPixel(x, y);
                    var right = pixels.GetPixel(x + 1, y);
                    if (left is not null && right is not null && left.GetChannel(0) > right.GetChannel(0))
                    {
                        hash |= (1UL << bit);
                    }
                    bit++;
                }
            }

            return hash.ToString("x16", CultureInfo.InvariantCulture);
        }
        catch
        {
            return null;
        }
    }

    public static bool TryParseHex(string? hex, out ulong value)
    {
        if (string.IsNullOrWhiteSpace(hex) || hex.Length != 16)
        {
            value = 0;
            return false;
        }
        return ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    public static int ComputeHammingDistance(ulong hashA, ulong hashB) =>
        BitOperations.PopCount(hashA ^ hashB);

    public static int ComputeHammingDistance(string? hexA, string? hexB)
    {
        if (!TryParseHex(hexA, out ulong a) || !TryParseHex(hexB, out ulong b))
            return 64;
        return ComputeHammingDistance(a, b);
    }

    public static double ComputeSimilarityPercent(int hammingDistance) =>
        Math.Clamp((64 - hammingDistance) / 64.0 * 100.0, 0.0, 100.0);
}
