using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using LocalVault.Core.Models;

namespace LocalVault.Core.Import;

public sealed class ParsedTakeoutJson
{
    public string Title { get; set; } = string.Empty;
    public string MatchKey { get; set; } = string.Empty;
    public string EntryDirectory { get; set; } = string.Empty;
    public string RawJson { get; set; } = string.Empty;
    public DateTime? PhotoTakenTimeUtc { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    public string? Description { get; set; }
    public bool IsFavorite { get; set; }
    public bool IsArchived { get; set; }
    public bool IsTrashed { get; set; }
    public string? AlbumName { get; set; }
}

/// <summary>
/// Phân tích metadata JSON từ Google Takeout một cách linh hoạt, không phụ thuộc cứng độ dài cắt tên.
/// </summary>
public static partial class TakeoutMetadataParser
{
    private static readonly Regex YearFolderRegex = BuildYearFolderRegex();
    private static readonly Regex TrailingCounterRegex = BuildTrailingCounterRegex();

    public static bool IsTakeoutJsonEntry(string entryPath)
    {
        if (!entryPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return false;

        string fileName = Path.GetFileName(entryPath);
        // Bỏ qua các file metadata cấp thư mục/hệ thống của Google Takeout
        if (fileName.Equals("metadata.json", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("archive_browser.html", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("print-subscriptions.json", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("shared_album_comments.json", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("user-generated-memory-titles.json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public static string NormalizeArchiveDirectory(string entryPathInArchive)
    {
        if (string.IsNullOrWhiteSpace(entryPathInArchive))
            return string.Empty;

        string normalized = entryPathInArchive.Replace('\\', '/');
        int lastSlash = normalized.LastIndexOf('/');
        return lastSlash > 0 ? normalized[..lastSlash].Trim('/') : string.Empty;
    }

    public static ParsedTakeoutJson? Parse(string rawJson, string entryPathInArchive)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return null;

            // File JSON media của Google Takeout luôn có trường "title" hoặc "photoTakenTime"
            string? title = TryGetString(root, "title");
            if (string.IsNullOrWhiteSpace(title))
            {
                title = InferMediaNameFromJsonFileName(Path.GetFileName(entryPathInArchive));
            }

            if (string.IsNullOrWhiteSpace(title))
                return null;

            var parsed = new ParsedTakeoutJson
            {
                Title = title.Trim(),
                EntryDirectory = NormalizeArchiveDirectory(entryPathInArchive),
                RawJson = rawJson,
                Description = TryGetString(root, "description"),
                IsFavorite = TryGetBool(root, "favorited"),
                IsArchived = TryGetBool(root, "archived"),
                IsTrashed = TryGetBool(root, "trashed"),
                AlbumName = ExtractAlbumName(entryPathInArchive)
            };

            if (root.TryGetProperty("photoTakenTime", out var ptt) &&
                ptt.ValueKind == JsonValueKind.Object &&
                ptt.TryGetProperty("timestamp", out var tsProp) &&
                long.TryParse(tsProp.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long unixSeconds) &&
                unixSeconds > 0)
            {
                parsed.PhotoTakenTimeUtc = DateTimeOffset.FromUnixTimeSeconds(unixSeconds).UtcDateTime;
            }
            else if (root.TryGetProperty("creationTime", out var ct) &&
                     ct.ValueKind == JsonValueKind.Object &&
                     ct.TryGetProperty("timestamp", out var ctProp) &&
                     long.TryParse(ctProp.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long ctUnix) &&
                     ctUnix > 0)
            {
                parsed.PhotoTakenTimeUtc = DateTimeOffset.FromUnixTimeSeconds(ctUnix).UtcDateTime;
            }

            // Ưu tiên geoDataExif, fallback sang geoData
            if (!TryExtractGeo(root, "geoDataExif", out double? lat, out double? lon))
            {
                TryExtractGeo(root, "geoData", out lat, out lon);
            }
            parsed.Latitude = lat;
            parsed.Longitude = lon;

            // Tính khóa ghép từ title thực (chính xác hơn tên JSON bị cắt ngắn!)
            parsed.MatchKey = ComputeMatchKey(parsed.Title);
            return parsed;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Chuẩn hóa tên tệp media thành khóa đối chiếu linh hoạt:
    /// xử lý trùng chữ hoa/thường, hậu tố "-edited", và đánh số (1) lệch vị trí.
    /// </summary>
    public static string ComputeMatchKey(string fileName)
    {
        string name = Path.GetFileName(fileName).Trim();
        string ext = Path.GetExtension(name);
        string stem = Path.GetFileNameWithoutExtension(name);

        // Xử lý hậu tố -edited của Google Photos (ví dụ IMG_1234-edited.jpg -> IMG_1234.jpg)
        if (stem.EndsWith("-edited", StringComparison.OrdinalIgnoreCase))
        {
            stem = stem[..^"-edited".Length];
        }

        // Chuẩn hóa số thứ tự (1) ở cuối tên gốc để tránh lệch giữa IMG(1).jpg và IMG.jpg(1).json
        string counterSuffix = string.Empty;
        var m = TrailingCounterRegex.Match(stem);
        if (m.Success)
        {
            counterSuffix = m.Value;
            stem = stem[..m.Index];
        }

        return (stem + counterSuffix + ext).Trim().ToLowerInvariant();
    }

    /// <summary>
    /// Suy ra tên album ảo nếu tệp nằm trong thư mục album (không phải "Photos from YYYY", "Trash", "Archive").
    /// </summary>
    public static string? ExtractAlbumName(string entryPath)
    {
        string normalized = entryPath.Replace('\\', '/');
        string[] parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
            return null;

        string parentFolder = parts[^2].Trim();
        if (string.IsNullOrWhiteSpace(parentFolder))
            return null;

        if (YearFolderRegex.IsMatch(parentFolder))
            return null;

        if (parentFolder.Equals("Google Photos", StringComparison.OrdinalIgnoreCase) ||
            parentFolder.Equals("Takeout", StringComparison.OrdinalIgnoreCase) ||
            parentFolder.Equals("Trash", StringComparison.OrdinalIgnoreCase) ||
            parentFolder.Equals("Bin", StringComparison.OrdinalIgnoreCase) ||
            parentFolder.Equals("Archive", StringComparison.OrdinalIgnoreCase) ||
            parentFolder.Equals("Failed Videos", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return parentFolder;
    }

    private static string InferMediaNameFromJsonFileName(string jsonFileName)
    {
        string name = jsonFileName;
        if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            name = name[..^5];

        // Loại bỏ hậu tố .supplemental-metadata hoặc các bản bị Google cắt ngắn (.supplemental-metada, .suppl, ...)
        int supplIdx = name.LastIndexOf(".suppl", StringComparison.OrdinalIgnoreCase);
        if (supplIdx > 0)
            name = name[..supplIdx];

        return name;
    }

    private static string? TryGetString(JsonElement root, string prop)
    {
        if (root.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
        {
            string? val = el.GetString();
            return string.IsNullOrWhiteSpace(val) ? null : val;
        }
        return null;
    }

    private static bool TryGetBool(JsonElement root, string prop)
    {
        return root.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.True;
    }

    private static bool TryExtractGeo(JsonElement root, string prop, out double? lat, out double? lon)
    {
        lat = null;
        lon = null;

        if (!root.TryGetProperty(prop, out var geo) || geo.ValueKind != JsonValueKind.Object)
            return false;

        if (geo.TryGetProperty("latitude", out var latEl) &&
            geo.TryGetProperty("longitude", out var lonEl) &&
            latEl.TryGetDouble(out double la) &&
            lonEl.TryGetDouble(out double lo))
        {
            if (Math.Abs(la) > 0.00001 || Math.Abs(lo) > 0.00001)
            {
                lat = la;
                lon = lo;
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"^Photos from \d{4}$", RegexOptions.IgnoreCase)]
    private static partial Regex BuildYearFolderRegex();

    [GeneratedRegex(@"\(\d+\)$")]
    private static partial Regex BuildTrailingCounterRegex();
}
