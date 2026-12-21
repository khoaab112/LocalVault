using LocalVault.Core.Models;

namespace LocalVault.Core.Media;

public static class MediaFormats
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".gif",
        ".heic", ".heif", ".avif", ".bmp", ".tif", ".tiff",
        ".dng", ".cr2", ".cr3", ".nef", ".arw", ".orf", ".rw2"
    };

    private static readonly HashSet<string> RawImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".dng", ".cr2", ".cr3", ".nef", ".arw", ".orf", ".rw2"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".mkv", ".avi", ".webm", ".m4v", ".3gp", ".mts", ".m2ts"
    };

    public static bool IsImage(string filePathOrName) =>
        ImageExtensions.Contains(Path.GetExtension(filePathOrName));

    public static bool IsRawImage(string filePathOrName) =>
        RawImageExtensions.Contains(Path.GetExtension(filePathOrName));

    public static bool IsVideo(string filePathOrName) =>
        VideoExtensions.Contains(Path.GetExtension(filePathOrName));

    public static bool IsSupportedMedia(string filePathOrName) =>
        IsImage(filePathOrName) || IsVideo(filePathOrName);

    public static bool IsSupportedArchive(string filePathOrName)
    {
        string ext = Path.GetExtension(filePathOrName);
        return ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".rar", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSupportedDropFile(string filePathOrName) =>
        IsSupportedMedia(filePathOrName) || IsSupportedArchive(filePathOrName);

    public static MediaKind? DetectKind(string filePathOrName)
    {
        if (IsImage(filePathOrName)) return MediaKind.Image;
        if (IsVideo(filePathOrName)) return MediaKind.Video;
        return null;
    }
}
