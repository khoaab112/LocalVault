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

            if (name.StartsWith("MVIMG_", StringComparison.OrdinalIgnoreCase) ||
                name.Contains(".MP.", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("_LIVE", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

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

            var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
            var stderrTask = proc.StandardError.ReadToEndAsync(ct);
            await Task.WhenAll(stdoutTask, stderrTask, proc.WaitForExitAsync(ct)).ConfigureAwait(false);
            string json = stdoutTask.Result;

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

        byte[] header = new byte[Math.Min(16, (int)fi.Length)];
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
            if ((ext == ".jpg" || ext == ".jpeg") && !inspection.IsLivePhoto && !HasJpegEoiMarkerNearEnd(filePath, fi.Length))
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
            return ext switch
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

    private static bool HasJpegEoiMarkerNearEnd(string filePath, long fileLength)
    {
        try
        {
            int tailLen = (int)Math.Min(fileLength, 65536);
            byte[] tail = new byte[tailLen];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            fs.Seek(fileLength - tailLen, SeekOrigin.Begin);
            int read = fs.Read(tail, 0, tailLen);
            for (int i = read - 2; i >= 0; i--)
            {
                if (tail[i] == 0xFF && tail[i + 1] == 0xD9)
                    return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }
}
