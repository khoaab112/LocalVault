using System.Diagnostics;
using ImageMagick;
using LocalVault.Core.Configuration;
using LocalVault.Core.Models;

namespace LocalVault.Core.Media;

/// <summary>
/// Tạo thumbnail WebP kích thước tối đa 480px theo cấu trúc sharded 2 cấp tối ưu HDD cơ.
/// Hỗ trợ đầy đủ ảnh hiện đại (gồm HEIC/WEBP/AVIF/RAW qua Magick.NET) và video (qua FFmpeg).
/// </summary>
public sealed class ThumbnailService
{
    private const uint MaxThumbEdge = 480;
    private readonly VaultPaths _paths;
    private readonly FfmpegLocator _ffmpegLocator;

    public ThumbnailService(VaultPaths paths, FfmpegLocator ffmpegLocator)
    {
        _paths = paths;
        _ffmpegLocator = ffmpegLocator;
    }

    public async Task<string?> GenerateThumbnailAsync(
        string sourceFullPath,
        string sha256,
        MediaKind kind,
        CancellationToken ct = default)
    {
        string relPath = VaultPaths.GetThumbnailRelativePath(sha256);
        string destFullPath = _paths.ToFullPath(relPath);

        if (File.Exists(destFullPath))
            return relPath;

        string? dir = Path.GetDirectoryName(destFullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tempPath = destFullPath + ".part";

        try
        {
            bool created = kind == MediaKind.Video
                ? await GenerateVideoThumbnailAsync(sourceFullPath, tempPath, ct).ConfigureAwait(false)
                : await Task.Run(() => GenerateImageThumbnail(sourceFullPath, tempPath), ct).ConfigureAwait(false);

            if (created && File.Exists(tempPath))
            {
                File.Move(tempPath, destFullPath, overwrite: true);
                return relPath;
            }
        }
        catch
        {
            // Xóa file .part nếu lỗi để không để lại rác
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }

        return null;
    }

    /// <summary>
    /// Tạo thumbnail WebP trực tiếp từ mảng byte trên RAM (tránh đọc ngược tệp ảnh từ HDD cơ).
    /// </summary>
    public async Task<string?> GenerateImageThumbnailFromMemoryAsync(
        byte[] imageBytes,
        string extension,
        string sha256,
        CancellationToken ct = default)
    {
        string relPath = VaultPaths.GetThumbnailRelativePath(sha256);
        string destFullPath = _paths.ToFullPath(relPath);

        if (File.Exists(destFullPath))
            return relPath;

        string? dir = Path.GetDirectoryName(destFullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tempPath = destFullPath + ".part";
        try
        {
            bool created = await Task.Run(() => GenerateImageThumbnailFromMemory(imageBytes, extension, tempPath), ct).ConfigureAwait(false);
            if (created && File.Exists(tempPath))
            {
                File.Move(tempPath, destFullPath, overwrite: true);
                return relPath;
            }
        }
        catch { }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }

        return null;
    }

    private static bool GenerateImageThumbnailFromMemory(byte[] imageBytes, string ext, string tempOutputPath)
    {
        var readSettings = new MagickReadSettings();
        if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            readSettings.SetDefine(MagickFormat.Jpeg, "size", $"{MaxThumbEdge * 2}x{MaxThumbEdge * 2}");
        }

        using var image = new MagickImage(imageBytes, readSettings);
        image.AutoOrient();

        if (image.Width > MaxThumbEdge || image.Height > MaxThumbEdge)
        {
            var geometry = new MagickGeometry(MaxThumbEdge, MaxThumbEdge)
            {
                IgnoreAspectRatio = false,
                Greater = true
            };
            image.Thumbnail(geometry);
        }

        image.Quality = 80;
        image.Format = MagickFormat.WebP;
        image.Write(tempOutputPath);
        return true;
    }

    private static bool GenerateImageThumbnail(string sourceFullPath, string tempOutputPath)
    {
        var readSettings = new MagickReadSettings();
        string ext = Path.GetExtension(sourceFullPath);
        if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            // Bật DCT downsampling của libjpeg: giải mã nhanh gấp 5-8x và tốn ít RAM hơn 10x cho ảnh 12-50MP
            readSettings.SetDefine(MagickFormat.Jpeg, "size", $"{MaxThumbEdge * 2}x{MaxThumbEdge * 2}");
        }

        using var image = new MagickImage(sourceFullPath, readSettings);
        image.AutoOrient();

        if (image.Width > MaxThumbEdge || image.Height > MaxThumbEdge)
        {
            var geometry = new MagickGeometry(MaxThumbEdge, MaxThumbEdge)
            {
                IgnoreAspectRatio = false,
                Greater = true
            };
            image.Thumbnail(geometry);
        }

        image.Quality = 80;
        image.Format = MagickFormat.WebP;
        image.Write(tempOutputPath);
        return true;
    }

    private async Task<bool> GenerateVideoThumbnailAsync(string sourceFullPath, string tempOutputPath, CancellationToken ct)
    {
        string? ffmpeg = _ffmpegLocator.FindFfmpegPath();
        if (string.IsNullOrEmpty(ffmpeg))
            return false;

        // Ưu tiên xuất trực tiếp sang WebP bằng FFmpeg (1 lượt duy nhất, không ghi JPG tạm và không qua Magick.NET)
        string tempWebp = tempOutputPath + ".webp";
        try
        {
            await RunFfmpegWebpFrameExtractAsync(ffmpeg, "00:00:00.500", sourceFullPath, tempWebp, ct).ConfigureAwait(false);
            if (!File.Exists(tempWebp) || new FileInfo(tempWebp).Length == 0)
            {
                await RunFfmpegWebpFrameExtractAsync(ffmpeg, "00:00:00", sourceFullPath, tempWebp, ct).ConfigureAwait(false);
            }

            if (File.Exists(tempWebp) && new FileInfo(tempWebp).Length > 0)
            {
                File.Move(tempWebp, tempOutputPath, overwrite: true);
                return true;
            }
        }
        finally
        {
            if (File.Exists(tempWebp))
            {
                try { File.Delete(tempWebp); } catch { }
            }
        }

        // Fallback sang JPG + Magick.NET nếu bản ffmpeg không có encoder libwebp
        string tempJpg = tempOutputPath + ".jpg";
        try
        {
            await RunFfmpegFrameExtractAsync(ffmpeg, "00:00:00.500", sourceFullPath, tempJpg, ct).ConfigureAwait(false);

            if (!File.Exists(tempJpg))
            {
                await RunFfmpegFrameExtractAsync(ffmpeg, "00:00:00", sourceFullPath, tempJpg, ct).ConfigureAwait(false);
            }

            if (!File.Exists(tempJpg))
                return false;

            return GenerateImageThumbnail(tempJpg, tempOutputPath);
        }
        finally
        {
            if (File.Exists(tempJpg))
            {
                try { File.Delete(tempJpg); } catch { }
            }
        }
    }

    private static async Task RunFfmpegWebpFrameExtractAsync(
        string ffmpegPath,
        string seekTime,
        string sourceFullPath,
        string outputWebpPath,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            ArgumentList =
            {
                "-nostdin",
                "-loglevel", "error",
                "-y",
                "-ss", seekTime,
                "-i", sourceFullPath,
                "-vframes", "1",
                "-vf", $"scale='min({MaxThumbEdge},iw)':'min({MaxThumbEdge},ih)':force_original_aspect_ratio=decrease",
                "-c:v", "libwebp",
                "-quality", "80",
                outputWebpPath
            },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi);
        if (proc is null) return;

        // LV-026: Bound ffmpeg execution time and kill the process tree on timeout/cancellation.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(timeoutCts.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) throw;
        }
    }

    private static async Task RunFfmpegFrameExtractAsync(
        string ffmpegPath,
        string seekTime,
        string sourceFullPath,
        string outputJpgPath,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            ArgumentList =
            {
                "-nostdin",
                "-loglevel", "error",
                "-y",
                "-ss", seekTime,
                "-i", sourceFullPath,
                "-vframes", "1",
                "-vf", $"scale='min({MaxThumbEdge},iw)':'min({MaxThumbEdge},ih)':force_original_aspect_ratio=decrease",
                outputJpgPath
            },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        using var proc = Process.Start(psi);
        if (proc is null) return;

        // LV-026: Bound ffmpeg execution time and kill the process tree on timeout/cancellation.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            var outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync(timeoutCts.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) throw;
        }
    }

    /// <summary>
    /// Giải mã 100% độ phân giải gốc (không resize, không nén lại JPEG) thành mảng pixel BGRA32 thô
    /// cho các định dạng HEIC/AVIF/WebP/RAW — giữ nguyên chất lượng ảnh gốc và nhanh hơn PNG gấp nhiều lần.
    /// </summary>
    public static (byte[] BgraPixels, int Width, int Height)? DecodeOriginalBgraPixels(string sourceFullPath, uint maxDimension = 0)
    {
        using var image = new MagickImage(sourceFullPath);
        image.AutoOrient();
        image.ColorSpace = ColorSpace.sRGB;

        if (maxDimension > 0 && (image.Width > maxDimension || image.Height > maxDimension))
        {
            var geometry = new MagickGeometry(maxDimension, maxDimension)
            {
                IgnoreAspectRatio = false,
                Greater = true
            };
            image.Resize(geometry);
        }

        int width = (int)image.Width;
        int height = (int)image.Height;
        if (width <= 0 || height <= 0)
            return null;

        byte[]? pixels = image.GetPixels().ToByteArray(PixelMapping.BGRA);
        if (pixels is null || pixels.Length == 0)
            return null;

        return (pixels, width, height);
    }

    /// <summary>
    /// Giải mã ảnh (HEIC/AVIF/WebP/RAW...) thành luồng JPEG chất lượng cao cực nhanh (~30-60ms thay vì PNG ~2.5s)
    /// để WPF hiển thị mượt mà.
    /// </summary>
    public static byte[] DecodeImageForViewer(string sourceFullPath, uint maxDimension = 2048)
    {
        using var image = new MagickImage(sourceFullPath);
        image.AutoOrient();

        if (image.Width > maxDimension || image.Height > maxDimension)
        {
            var geometry = new MagickGeometry(maxDimension, maxDimension)
            {
                IgnoreAspectRatio = false,
                Greater = true
            };
            image.Resize(geometry);
        }

        image.Quality = 92;
        image.Format = MagickFormat.Jpeg;
        return image.ToByteArray();
    }
}
