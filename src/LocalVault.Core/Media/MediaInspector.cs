using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using ImageMagick;
using LocalVault.Core.Models;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;

namespace LocalVault.Core.Media;

public sealed class MediaInspectionResult
{
    public int Width { get; set; }
    public int Height { get; set; }
    public long? DurationMs { get; set; }
    public int Orientation { get; set; } = 1;
    public bool IsLivePhoto { get; set; }
    public DateTime? DateTakenUtc { get; set; }
    public string DateTakenSource { get; set; } = "unknown";
    public string? CameraMake { get; set; }
    public string? CameraModel { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
}

public sealed class MediaInspector
{
    private readonly FfmpegLocator _ffmpegLocator;

    public MediaInspector(FfmpegLocator ffmpegLocator)
    {
        _ffmpegLocator = ffmpegLocator;
    }

    public async Task<MediaInspectionResult> InspectAsync(
        string filePath,
        MediaKind kind,
        string? originalFileName = null,
        CancellationToken ct = default)
    {
        var result = new MediaInspectionResult();

        if (kind == MediaKind.Image)
        {
            InspectImageMetadata(filePath, originalFileName, result);
        }
        else
        {
            await InspectVideoMetadataAsync(filePath, result, ct).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// Đọc metadata (EXIF, kích thước, Motion Photo) trực tiếp từ bộ đệm RAM (không đọc ngược từ HDD).
    /// </summary>
    public MediaInspectionResult InspectImageFromMemory(byte[] data, string originalFileName)
    {
        var result = new MediaInspectionResult();
        try
        {
            using var ms = new MemoryStream(data, writable: false);
            var dirs = ImageMetadataReader.ReadMetadata(ms);

            var subIfd = dirs.OfType<ExifSubIfdDirectory>().FirstOrDefault();
            if (subIfd is not null)
            {
                if (subIfd.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out DateTime dtOrig))
                {
                    result.DateTakenUtc = ConvertExifDateTimeToUtc(dtOrig, subIfd.GetString(0x9011) ?? subIfd.GetString(0x9010));
                    result.DateTakenSource = "exif";
                }
                else if (subIfd.TryGetDateTime(ExifDirectoryBase.TagDateTimeDigitized, out DateTime dtDig))
                {
                    result.DateTakenUtc = ConvertExifDateTimeToUtc(dtDig, subIfd.GetString(0x9012) ?? subIfd.GetString(0x9010));
                    result.DateTakenSource = "exif";
                }
            }

            var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
            if (ifd0 is not null)
            {
                result.CameraMake = ifd0.GetString(ExifDirectoryBase.TagMake)?.Trim();
                result.CameraModel = ifd0.GetString(ExifDirectoryBase.TagModel)?.Trim();
                if (ifd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out int ori))
                    result.Orientation = ori;

                if (result.DateTakenUtc is null &&
                    ifd0.TryGetDateTime(ExifDirectoryBase.TagDateTime, out DateTime dt0))
                {
                    result.DateTakenUtc = ConvertExifDateTimeToUtc(dt0, subIfd?.GetString(0x9010));
                    result.DateTakenSource = "exif";
                }
            }

            var gps = dirs.OfType<GpsDirectory>().FirstOrDefault();
            if (gps is not null && gps.TryGetGeoLocation(out var loc) && !loc.IsZero)
            {
                result.Latitude = loc.Latitude;
                result.Longitude = loc.Longitude;
            }
        }
        catch { }

        try
        {
            var info = new MagickImageInfo(data);
            result.Width = (int)info.Width;
            result.Height = (int)info.Height;
            if (result.Orientation is 5 or 6 or 7 or 8)
                (result.Width, result.Height) = (result.Height, result.Width);
        }
        catch { }

        string ext = Path.GetExtension(originalFileName);
        if (ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            int hdrLen = Math.Min(65536, data.Length);
            string ascii = System.Text.Encoding.ASCII.GetString(data, 0, hdrLen);
            if (ascii.Contains("GCamera:MotionPhoto=\"1\"", StringComparison.OrdinalIgnoreCase) ||
                ascii.Contains("GCamera:MicroVideo=\"1\"", StringComparison.OrdinalIgnoreCase) ||
                ascii.Contains("MotionPhoto>1<", StringComparison.OrdinalIgnoreCase) ||
                MotionPhotoExtractor.FindEmbeddedMp4Offset(data).HasValue)
            {
                result.IsLivePhoto = true;
            }
        }

        return result;
    }

    /// <summary>
    /// Kiểm tra chữ ký byte, kích thước và dấu kết thúc EOI trực tiếp trên RAM (không đọc lại từ HDD).
    /// </summary>
    public bool ValidateImageMemoryBuffer(
        byte[] data,
        string extension,
        MediaInspectionResult inspection,
        out string? errorReason)
    {
        errorReason = null;
        string ext = extension.ToLowerInvariant();
        if (data.Length < 2)
        {
            errorReason = $"Tệp quá nhỏ, không phải định dạng media hợp lệ ({ext}).";
            return false;
        }

        int hdrLen = Math.Min(16, data.Length);
        if (!HasValidMagicSignature(data.AsSpan(0, hdrLen), MediaKind.Image, ext, out string sigReason))
        {
            errorReason = sigReason;
            return false;
        }

        if (MediaFormats.IsRawImage(ext))
            return true;

        if (inspection.Width <= 0 || inspection.Height <= 0)
        {
            errorReason = $"Không đọc được kích thước ảnh ({ext}); tệp có thể bị hỏng hoặc không đúng định dạng.";
            return false;
        }

        if ((ext == ".jpg" || ext == ".jpeg") && !inspection.IsLivePhoto && data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
        {
            bool hasEoi = false;
            for (int i = data.Length - 2; i >= 64; i--)
            {
                if (data[i] == 0xFF && data[i + 1] == 0xD9)
                {
                    hasEoi = true;
                    break;
                }
            }
            if (!hasEoi)
            {
                errorReason = "Tệp JPEG thiếu điểm kết thúc (EOI 0xFFD9); nghi ngờ bị cắt cụt hoặc tải lỗi.";
                return false;
            }
        }

        return true;
    }

    private static void InspectImageMetadata(string filePath, string? originalFileName, MediaInspectionResult result)
    {
        // 1. MetadataExtractor: EXIF DateTaken, Camera, GPS, Orientation
        try
        {
            var dirs = ImageMetadataReader.ReadMetadata(filePath);

            var subIfd = dirs.OfType<ExifSubIfdDirectory>().FirstOrDefault();
            if (subIfd is not null)
            {
                if (subIfd.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out DateTime dtOrig))
                {
                    result.DateTakenUtc = ConvertExifDateTimeToUtc(dtOrig, subIfd.GetString(0x9011) ?? subIfd.GetString(0x9010));
                    result.DateTakenSource = "exif";
                }
                else if (subIfd.TryGetDateTime(ExifDirectoryBase.TagDateTimeDigitized, out DateTime dtDig))
                {
                    result.DateTakenUtc = ConvertExifDateTimeToUtc(dtDig, subIfd.GetString(0x9012) ?? subIfd.GetString(0x9010));
                    result.DateTakenSource = "exif";
                }
            }

            var ifd0 = dirs.OfType<ExifIfd0Directory>().FirstOrDefault();
            if (ifd0 is not null)
            {
                result.CameraMake = ifd0.GetString(ExifDirectoryBase.TagMake)?.Trim();
                result.CameraModel = ifd0.GetString(ExifDirectoryBase.TagModel)?.Trim();
                if (ifd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out int ori))
                    result.Orientation = ori;

                if (result.DateTakenUtc is null &&
                    ifd0.TryGetDateTime(ExifDirectoryBase.TagDateTime, out DateTime dt0))
                {
                    result.DateTakenUtc = ConvertExifDateTimeToUtc(dt0, subIfd?.GetString(0x9010));
                    result.DateTakenSource = "exif";
                }
            }

            var gps = dirs.OfType<GpsDirectory>().FirstOrDefault();
            if (gps is not null && gps.TryGetGeoLocation(out var loc) && !loc.IsZero)
            {
                result.Latitude = loc.Latitude;
                result.Longitude = loc.Longitude;
            }
        }
        catch
        {
            // Một số định dạng (PNG/WEBP/HEIC đặc biệt) có thể không có EXIF chuẩn -> tiếp tục dùng MagickImageInfo
        }

        // 2. MagickImageInfo: đọc nhanh kích thước chính xác cho cả JPG, PNG, WEBP, HEIC, AVIF, RAW
        try
        {
            var info = new MagickImageInfo(filePath);
            result.Width = (int)info.Width;
            result.Height = (int)info.Height;

            // Đổi width/height nếu ảnh có EXIF Orientation xoay 90°/270° (5, 6, 7, 8) để tỷ lệ khung hình ngang/dọc luôn chuẩn!
            if (result.Orientation is 5 or 6 or 7 or 8)
            {
                (result.Width, result.Height) = (result.Height, result.Width);
            }
        }
        catch
        {
            // Giữ 0x0 nếu không đọc được header
        }

        // 3. Nhận diện Android/Pixel Motion Photo (MP4 nhúng trong JPG hoặc tên MVIMG_ / .MP.jpg / XMP MotionPhoto)
        result.IsLivePhoto = DetectEmbeddedMotionPhoto(filePath, originalFileName);
    }

    private static bool DetectEmbeddedMotionPhoto(string filePath, string? originalFileName)
    {
        try
        {
            string name = !string.IsNullOrWhiteSpace(originalFileName)
                ? Path.GetFileName(originalFileName)
                : Path.GetFileName(filePath);

            string ext = Path.GetExtension(name);
            if (!ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Chỉ gắn nhãn Live Photo khi chính tệp JPEG thực sự chứa XMP MotionPhoto/MicroVideo
            // hoặc luồng MP4 box "ftyp" nhúng bên trong (tránh gắn nhầm ảnh tĩnh MVIMG_* không có video!).
            // 1. Kiểm tra nhanh XMP MotionPhoto / MicroVideo
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                int toRead = (int)Math.Min(65536, fs.Length);
                byte[] header = new byte[toRead];
                int read = fs.Read(header, 0, toRead);
                string ascii = System.Text.Encoding.ASCII.GetString(header, 0, read);
                if (ascii.Contains("GCamera:MotionPhoto=\"1\"", StringComparison.OrdinalIgnoreCase) ||
                    ascii.Contains("GCamera:MicroVideo=\"1\"", StringComparison.OrdinalIgnoreCase) ||
                    ascii.Contains("MotionPhoto>1<", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            // 2. Fallback: quét tìm luồng MP4 box 'ftyp' nhúng sau ảnh JPEG (Pixel / Samsung / Xiaomi Motion Photo)
            return MotionPhotoExtractor.FindEmbeddedMp4Offset(filePath).HasValue;
        }
        catch
        {
            return false;
        }
    }

    private async Task InspectVideoMetadataAsync(string filePath, MediaInspectionResult result, CancellationToken ct)
    {
        string? ffprobe = _ffmpegLocator.FindFfprobePath();
        if (string.IsNullOrEmpty(ffprobe))
            return;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffprobe,
                ArgumentList =
                {
                    "-v", "quiet",
                    "-print_format", "json",
                    "-show_format",
                    "-show_streams",
                    filePath
                },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc is null) return;

            // LV-026: Bound ffprobe execution time and kill the process tree on timeout/cancellation to prevent orphaned processes.
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

            string json;
            try
            {
                var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                var stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
                await Task.WhenAll(stdoutTask, stderrTask, proc.WaitForExitAsync(timeoutCts.Token)).ConfigureAwait(false);
                json = stdoutTask.Result;
            }
            catch (OperationCanceledException)
            {
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                if (ct.IsCancellationRequested) throw;
                return;
            }

            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(json))
                return;

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("streams", out var streams))
            {
                foreach (var stream in streams.EnumerateArray())
                {
                    if (stream.TryGetProperty("codec_type", out var ctProp) &&
                        ctProp.GetString() == "video")
                    {
                        if (stream.TryGetProperty("width", out var w)) result.Width = w.GetInt32();
                        if (stream.TryGetProperty("height", out var h)) result.Height = h.GetInt32();

                        // Kiểm tra xoay 90° / 270° trên video điện thoại (tags.rotate hoặc side_data_list.rotation)
                        int rotation = 0;
                        if (stream.TryGetProperty("tags", out var stTags) &&
                            stTags.TryGetProperty("rotate", out var rotTag) &&
                            int.TryParse(rotTag.GetString(), out int parsedRot))
                        {
                            rotation = parsedRot;
                        }
                        else if (stream.TryGetProperty("side_data_list", out var sideData) &&
                                 sideData.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var sd in sideData.EnumerateArray())
                            {
                                if (sd.TryGetProperty("rotation", out var sdRot) && sdRot.TryGetInt32(out int parsedSdRot))
                                {
                                    rotation = parsedSdRot;
                                    break;
                                }
                            }
                        }

                        int absRot = Math.Abs(rotation) % 360;
                        if (absRot == 90 || absRot == 270)
                        {
                            (result.Width, result.Height) = (result.Height, result.Width);
                        }
                        break;
                    }
                }
            }

            if (doc.RootElement.TryGetProperty("format", out var format))
            {
                if (format.TryGetProperty("duration", out var durProp) &&
                    double.TryParse(durProp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
                {
                    result.DurationMs = (long)(seconds * 1000);
                }

                if (format.TryGetProperty("tags", out var tags) &&
                    tags.TryGetProperty("creation_time", out var ctTime) &&
                    DateTime.TryParse(ctTime.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime dt))
                {
                    result.DateTakenUtc = dt.ToUniversalTime();
                    result.DateTakenSource = "video_metadata";
                }
            }
        }
        catch
        {
            // Bỏ qua lỗi ffprobe để không chặn quá trình import
        }
    }

    public static DateTime ConvertExifDateTimeToUtc(DateTime exifDateTime, string? offsetRaw)
    {
        // IO-06: Ưu tiên OffsetTimeOriginal / OffsetTimeDigitized / OffsetTime trong EXIF (ví dụ "-05:00", "+07:00", "Z")
        if (!string.IsNullOrWhiteSpace(offsetRaw))
        {
            string trimmed = offsetRaw.Trim();
            if (trimmed.Equals("Z", StringComparison.OrdinalIgnoreCase))
                return DateTime.SpecifyKind(exifDateTime, DateTimeKind.Utc);

            if (TryParseExifOffset(trimmed, out TimeSpan offset))
            {
                var dto = new DateTimeOffset(DateTime.SpecifyKind(exifDateTime, DateTimeKind.Unspecified), offset);
                return dto.UtcDateTime;
            }
        }

        return DateTime.SpecifyKind(exifDateTime, DateTimeKind.Local).ToUniversalTime();
    }

    private static bool TryParseExifOffset(string s, out TimeSpan offset)
    {
        offset = TimeSpan.Zero;
        if (s.Length < 5 || (s[0] != '+' && s[0] != '-'))
            return false;

        int sign = s[0] == '-' ? -1 : 1;
        string rest = s[1..].Replace(":", string.Empty);
        if (rest.Length != 4 || !int.TryParse(rest[..2], out int hours) || !int.TryParse(rest[2..4], out int minutes))
            return false;
        if (hours > 14 || minutes >= 60)
            return false;

        offset = new TimeSpan(sign * hours, sign * minutes, 0);
        return true;
    }

    public bool HasFfprobe => !string.IsNullOrEmpty(_ffmpegLocator.FindFfprobePath());

    /// <summary>
    /// IO-03: Kiểm tra chữ ký byte (magic bytes), khả năng đọc kích thước/metadata và phát hiện tệp cắt cụt/giả đuôi.
    /// Riêng ảnh RAW (.dng/.cr2/.cr3/.nef/.arw/.orf/.rw2): chỉ cần chữ ký hợp lệ, KHÔNG từ chối nếu thiếu decoder!
    /// </summary>
    public bool ValidateMediaFormatAndReadability(
        string filePath,
        MediaKind kind,
        string extension,
        MediaInspectionResult inspection,
        out string? errorReason)
    {
        errorReason = null;
        string ext = extension.ToLowerInvariant();

        FileInfo fi;
        try
        {
            fi = new FileInfo(filePath);
            if (!fi.Exists || fi.Length <= 0)
            {
                errorReason = $"Tệp rỗng hoặc không tồn tại ({ext}).";
                return false;
            }
        }
        catch (Exception ex)
        {
            errorReason = $"Không đọc được tệp: {ex.Message}";
            return false;
        }

        byte[] header = new byte[(int)Math.Min(16L, fi.Length)];
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            int read = fs.Read(header, 0, header.Length);
            if (read < 2)
            {
                errorReason = $"Tệp quá nhỏ, không phải định dạng media hợp lệ ({ext}).";
                return false;
            }

            if (!HasValidMagicSignature(header.AsSpan(0, read), kind, ext, out string sigReason))
            {
                errorReason = sigReason;
                return false;
            }
        }
        catch (Exception ex)
        {
            errorReason = $"Lỗi đọc phần đầu tệp: {ex.Message}";
            return false;
        }

        if (kind == MediaKind.Image)
        {
            // Giữ ảnh RAW nếu chữ ký định dạng đúng (tránh loại bỏ RAW chỉ vì thiếu decoder)
            if (MediaFormats.IsRawImage(ext))
                return true;

            if (inspection.Width <= 0 || inspection.Height <= 0)
            {
                errorReason = $"Không đọc được kích thước ảnh ({ext}); tệp có thể bị hỏng hoặc không đúng định dạng.";
                return false;
            }

            // Phát hiện JPEG bị cắt cụt giữa chừng (nếu không phải Motion Photo có MP4 nối đuôi)
            // Chỉ kiểm tra EOI khi chữ ký thực sự là JPEG (tránh báo lỗi khi ảnh WebP mang đuôi .jpg)
            if ((ext == ".jpg" || ext == ".jpeg") && !inspection.IsLivePhoto && header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF && !HasJpegEoiMarker(filePath, fi.Length))
            {
                errorReason = "Tệp JPEG thiếu điểm kết thúc (EOI 0xFFD9); nghi ngờ bị cắt cụt hoặc tải lỗi.";
                return false;
            }

            return true;
        }

        // Video: nếu có ffprobe mà không đọc được cả kích thước lẫn thời lượng -> video bị cắt cụt/hỏng
        if (HasFfprobe && inspection.Width <= 0 && (!inspection.DurationMs.HasValue || inspection.DurationMs.Value <= 0))
        {
            errorReason = $"Không đọc được luồng video ({ext}) bằng ffprobe; tệp có thể bị cắt cụt hoặc sai định dạng.";
            return false;
        }

        return true;
    }

    private static bool HasValidMagicSignature(ReadOnlySpan<byte> h, MediaKind kind, string ext, out string reason)
    {
        reason = $"Chữ ký tệp không khớp định dạng {ext}.";

        static bool IsAsciiAt(ReadOnlySpan<byte> span, int offset, string text)
        {
            if (span.Length < offset + text.Length) return false;
            for (int i = 0; i < text.Length; i++)
            {
                if (span[offset + i] != (byte)text[i]) return false;
            }
            return true;
        }

        if (kind == MediaKind.Image)
        {
            bool exactMatch = ext switch
            {
                ".jpg" or ".jpeg" => h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF,
                ".png" => h.Length >= 8 && h[0] == 0x89 && h[1] == 0x50 && h[2] == 0x4E && h[3] == 0x47
                          && h[4] == 0x0D && h[5] == 0x0A && h[6] == 0x1A && h[7] == 0x0A,
                ".gif" => IsAsciiAt(h, 0, "GIF87a") || IsAsciiAt(h, 0, "GIF89a"),
                ".bmp" => h.Length >= 2 && h[0] == 0x42 && h[1] == 0x4D,
                ".webp" => h.Length >= 12 && IsAsciiAt(h, 0, "RIFF") && IsAsciiAt(h, 8, "WEBP"),
                ".tif" or ".tiff" => h.Length >= 4
                                     && ((h[0] == 0x49 && h[1] == 0x49 && h[2] == 0x2A && h[3] == 0x00)
                                         || (h[0] == 0x4D && h[1] == 0x4D && h[2] == 0x00 && h[3] == 0x2A)),
                ".heic" or ".heif" or ".avif" or ".cr3" => h.Length >= 8 && IsAsciiAt(h, 4, "ftyp"),
                // RAW TIFF-based (.dng, .cr2, .nef, .arw, .orf, .rw2)
                ".dng" or ".cr2" or ".nef" or ".arw" or ".orf" or ".rw2" =>
                    h.Length >= 4 && ((h[0] == 0x49 && h[1] == 0x49) || (h[0] == 0x4D && h[1] == 0x4D)),
                _ => true
            };

            if (exactMatch)
                return true;

            // Chấp nhận ảnh hợp lệ bị đổi nhầm đuôi (ví dụ ảnh WebP mang đuôi .png hoặc JPEG mang đuôi .png)
            var detected = DetectMediaFromHeader(h);
            return detected.HasValue && detected.Value.Kind == MediaKind.Image;
        }

        // Video containers
        return ext switch
        {
            ".mp4" or ".mov" or ".m4v" or ".3gp" =>
                h.Length >= 8 && (IsAsciiAt(h, 4, "ftyp") || IsAsciiAt(h, 4, "moov") || IsAsciiAt(h, 4, "mdat")
                                  || IsAsciiAt(h, 4, "wide") || IsAsciiAt(h, 4, "free") || IsAsciiAt(h, 4, "skip")
                                  || IsAsciiAt(h, 4, "pnot") || IsAsciiAt(h, 4, "uuid")),
            ".mkv" or ".webm" => h.Length >= 4 && h[0] == 0x1A && h[1] == 0x45 && h[2] == 0xDF && h[3] == 0xA3,
            ".avi" => h.Length >= 12 && IsAsciiAt(h, 0, "RIFF") && IsAsciiAt(h, 8, "AVI "),
            ".mts" or ".m2ts" => (h.Length >= 1 && h[0] == 0x47) || (h.Length >= 5 && h[4] == 0x47),
            _ => true
        };
    }

    /// <summary>
    /// Nhận diện loại media và phần mở rộng thực tế từ magic bytes đầu tệp (dùng cho tệp thiếu đuôi hoặc bị đổi nhầm đuôi).
    /// </summary>
    public static (MediaKind Kind, string Extension)? DetectMediaFromHeader(ReadOnlySpan<byte> h)
    {
        static bool IsAsciiAt(ReadOnlySpan<byte> span, int offset, string text)
        {
            if (span.Length < offset + text.Length) return false;
            for (int i = 0; i < text.Length; i++)
            {
                if (span[offset + i] != (byte)text[i]) return false;
            }
            return true;
        }

        if (h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF)
            return (MediaKind.Image, ".jpg");

        if (h.Length >= 8 && h[0] == 0x89 && h[1] == 0x50 && h[2] == 0x4E && h[3] == 0x47
            && h[4] == 0x0D && h[5] == 0x0A && h[6] == 0x1A && h[7] == 0x0A)
            return (MediaKind.Image, ".png");

        if (h.Length >= 12 && IsAsciiAt(h, 0, "RIFF") && IsAsciiAt(h, 8, "WEBP"))
            return (MediaKind.Image, ".webp");

        if (IsAsciiAt(h, 0, "GIF87a") || IsAsciiAt(h, 0, "GIF89a"))
            return (MediaKind.Image, ".gif");

        if (h.Length >= 12 && IsAsciiAt(h, 0, "RIFF") && IsAsciiAt(h, 8, "AVI "))
            return (MediaKind.Video, ".avi");

        if (h.Length >= 4 && h[0] == 0x1A && h[1] == 0x45 && h[2] == 0xDF && h[3] == 0xA3)
            return (MediaKind.Video, ".mkv");

        if (h.Length >= 12 && IsAsciiAt(h, 4, "ftyp"))
        {
            // Phân biệt HEIC/AVIF với MP4/MOV qua major brand ở byte 8..12
            if (IsAsciiAt(h, 8, "heic") || IsAsciiAt(h, 8, "heix") || IsAsciiAt(h, 8, "hevc")
                || IsAsciiAt(h, 8, "mif1") || IsAsciiAt(h, 8, "msf1"))
                return (MediaKind.Image, ".heic");
            if (IsAsciiAt(h, 8, "avif") || IsAsciiAt(h, 8, "avis"))
                return (MediaKind.Image, ".avif");
            if (IsAsciiAt(h, 8, "qt  "))
                return (MediaKind.Video, ".mov");
            return (MediaKind.Video, ".mp4");
        }

        if (h.Length >= 8 && (IsAsciiAt(h, 4, "moov") || IsAsciiAt(h, 4, "mdat") || IsAsciiAt(h, 4, "wide") || IsAsciiAt(h, 4, "free")))
            return (MediaKind.Video, ".mp4");

        return null;
    }

    public static (MediaKind Kind, string Extension)? DetectMediaFromFileHeader(string filePath)
    {
        try
        {
            Span<byte> buf = stackalloc byte[16];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            int read = fs.Read(buf);
            return read >= 4 ? DetectMediaFromHeader(buf[..read]) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Trích xuất ngày chụp dự phòng từ tên tệp (ví dụ: 2025-10-06-163647439.mp4, MVIMG_20251015_122233, IMG_20250910_165235.jpg)
    /// khi không có EXIF / video metadata / JSON sidecar (tránh rơi về ngày import).
    /// </summary>
    public static DateTime? TryParseDateFromFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return null;

        string stem = Path.GetFileNameWithoutExtension(Path.GetFileName(fileName));
        if (string.IsNullOrWhiteSpace(stem))
            return null;

        // 1. YYYY-MM-DD[-_ .]HH[-_.]?mm[-_.]?ss  (vd: 2025-10-06-163647439, 2025-10-06_16-36-47)
        var mDash = System.Text.RegularExpressions.Regex.Match(
            stem,
            @"(?<!\d)(199\d|20[0-3]\d)-([01]\d)-([0-3]\d)(?:[-_ T]([0-2]\d)[-._]?([0-5]\d)[-._]?([0-5]\d))?(?!\d)");
        if (mDash.Success && TryBuildLocalUtcDate(
            mDash.Groups[1].Value, mDash.Groups[2].Value, mDash.Groups[3].Value,
            mDash.Groups[4].Success ? mDash.Groups[4].Value : "12",
            mDash.Groups[5].Success ? mDash.Groups[5].Value : "00",
            mDash.Groups[6].Success ? mDash.Groups[6].Value : "00",
            out var dtDash))
        {
            return dtDash;
        }

        // 2. YYYYMMDD[-_ ]HHmmss  (vd: MVIMG_20251015_122233, IMG_20250910_165235, 20250910_165235)
        var mCompact = System.Text.RegularExpressions.Regex.Match(
            stem,
            @"(?<!\d)(199\d|20[0-3]\d)([01]\d)([0-3]\d)[-_ ]([0-2]\d)([0-5]\d)([0-5]\d)(?!\d)");
        if (mCompact.Success && TryBuildLocalUtcDate(
            mCompact.Groups[1].Value, mCompact.Groups[2].Value, mCompact.Groups[3].Value,
            mCompact.Groups[4].Value, mCompact.Groups[5].Value, mCompact.Groups[6].Value,
            out var dtCompact))
        {
            return dtCompact;
        }

        // 3. YYYYMMDDHHmmss  (vd: 20250221183739839_...)
        var mDense = System.Text.RegularExpressions.Regex.Match(
            stem,
            @"(?<!\d)(199\d|20[0-3]\d)([01]\d)([0-3]\d)([0-2]\d)([0-5]\d)([0-5]\d)(?:\d{0,3})(?!\d)");
        if (mDense.Success && TryBuildLocalUtcDate(
            mDense.Groups[1].Value, mDense.Groups[2].Value, mDense.Groups[3].Value,
            mDense.Groups[4].Value, mDense.Groups[5].Value, mDense.Groups[6].Value,
            out var dtDense))
        {
            return dtDense;
        }

        return null;
    }

    private static bool TryBuildLocalUtcDate(
        string yStr, string mStr, string dStr,
        string hStr, string minStr, string sStr,
        out DateTime utc)
    {
        utc = default;
        if (!int.TryParse(yStr, out int y) || !int.TryParse(mStr, out int mo) || !int.TryParse(dStr, out int d) ||
            !int.TryParse(hStr, out int h) || !int.TryParse(minStr, out int mi) || !int.TryParse(sStr, out int s))
            return false;

        if (y < 1995 || y > 2035 || mo < 1 || mo > 12 || d < 1 || d > DateTime.DaysInMonth(y, mo) ||
            h < 0 || h > 23 || mi < 0 || mi > 59 || s < 0 || s > 59)
            return false;

        var local = new DateTime(y, mo, d, h, mi, s, DateTimeKind.Local);
        utc = local.ToUniversalTime();
        return true;
    }

    /// <summary>
    /// Kiểm tra dấu kết thúc JPEG (EOI 0xFFD9):
    /// - Ưu tiên quét nhanh 64 KiB cuối (khớp 99% ảnh JPEG thường).
    /// - Nếu ảnh UltraHDR / Gainmap / Depthmap có thêm >64 KiB dữ liệu sau EOI, tiếp tục quét ngược theo khối 256 KiB.
    /// </summary>
    private static bool HasJpegEoiMarker(string filePath, long fileLength)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);

            // Bước 1: Quét nhanh 64 KiB cuối
            int tailLen = (int)Math.Min(fileLength, 65536);
            byte[] tail = new byte[tailLen];
            fs.Seek(fileLength - tailLen, SeekOrigin.Begin);
            int read = fs.Read(tail, 0, tailLen);
            for (int i = read - 2; i >= 0; i--)
            {
                if (tail[i] == 0xFF && tail[i + 1] == 0xD9)
                    return true;
            }

            if (fileLength <= 65536)
                return false;

            // Bước 2: Quét ngược phần còn lại (chỉ quét tới vị trí >= 64 byte sau header) cho ảnh UltraHDR / Gainmap
            const int chunkSize = 256 * 1024;
            byte[] buf = new byte[chunkSize + 1];
            long endPos = fileLength - tailLen + 1; // +1 byte overlap tránh đứt cặp FF|D9 ở ranh giới

            while (endPos > 64)
            {
                long startPos = Math.Max(64, endPos - chunkSize);
                int toRead = (int)(endPos - startPos);
                fs.Seek(startPos, SeekOrigin.Begin);
                int got = fs.Read(buf, 0, toRead);
                for (int i = got - 2; i >= 0; i--)
                {
                    if (buf[i] == 0xFF && buf[i + 1] == 0xD9)
                        return true;
                }
                endPos = startPos + 1;
                if (startPos == 64) break;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }
}
