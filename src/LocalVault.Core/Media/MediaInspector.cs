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
                    result.DateTakenUtc = DateTime.SpecifyKind(dtOrig, DateTimeKind.Local).ToUniversalTime();
                    result.DateTakenSource = "exif";
                }
                else if (subIfd.TryGetDateTime(ExifDirectoryBase.TagDateTimeDigitized, out DateTime dtDig))
                {
                    result.DateTakenUtc = DateTime.SpecifyKind(dtDig, DateTimeKind.Local).ToUniversalTime();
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
                    result.DateTakenUtc = DateTime.SpecifyKind(dt0, DateTimeKind.Local).ToUniversalTime();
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

            if (name.StartsWith("MVIMG_", StringComparison.OrdinalIgnoreCase) ||
                name.Contains(".MP.", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("_LIVE", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string ext = Path.GetExtension(name);
            if (!ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) &&
                !ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
            {
                return false;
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
}
