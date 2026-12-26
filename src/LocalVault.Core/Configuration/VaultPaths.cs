using System.IO;

namespace LocalVault.Core.Configuration;

/// <summary>
/// Quản lý toàn bộ đường dẫn tương đối (POSIX '/') tính từ thư mục gốc của kho (VaultRoot).
/// Tuyệt đối không lưu ký tự ổ đĩa (D:, E:, ...) vào database để đảm bảo di động 100%.
/// </summary>
public sealed class VaultPaths
{
    public string VaultRoot { get; }

    public string AppDirectory => Path.Combine(VaultRoot, "app");
    public string CacheDirectory => Path.Combine(VaultRoot, "cache");
    public string DataDirectory => Path.Combine(VaultRoot, "data");
    public string DatabasePath => Path.Combine(DataDirectory, "vault.db");
    public string LockFilePath => Path.Combine(DataDirectory, "vault.lock");
    public string ConfigPath => Path.Combine(DataDirectory, "config.json");
    public string QueueStatePath => Path.Combine(DataDirectory, "queue_state.json");
    public string MediaDirectory => Path.Combine(VaultRoot, "media");
    public string ThumbnailsDirectory => Path.Combine(VaultRoot, "thumbnails");
    public string FaceAvatarsDirectory => Path.Combine(ThumbnailsDirectory, "faces");
    public string StagingDirectory => Path.Combine(VaultRoot, "staging");
    public string StagingDuplicatesDirectory => Path.Combine(StagingDirectory, "duplicates");
    public string StagingTempDirectory => Path.Combine(StagingDirectory, "temp");
    public string BackupsDirectory => Path.Combine(VaultRoot, "backups");
    public string ModelsDirectory => Path.Combine(VaultRoot, "models");
    public string FaceDetectorModelPath => Path.Combine(ModelsDirectory, "faces", "det_500m.onnx");
    public string FaceRecognizerModelPath => Path.Combine(ModelsDirectory, "faces", "w600k_mbf.onnx");
    public string PetDetectorModelPath => Path.Combine(ModelsDirectory, "pets", "yolov8n.onnx");
    public string OcrModelsDirectory => Path.Combine(ModelsDirectory, "ocr");
    public string SemanticModelsDirectory => Path.Combine(ModelsDirectory, "semantic");
    public string SemanticVisionModelPath => Path.Combine(SemanticModelsDirectory, "vision_model_int8.onnx");
    public string SemanticTextModelPath => Path.Combine(SemanticModelsDirectory, "text_model_int8.onnx");
    public string SemanticTokenizerPath => Path.Combine(SemanticModelsDirectory, "tokenizer.model");
    public string GeoDatabasePath => Path.Combine(ModelsDirectory, "geo", "places.tsv.gz");
    public string LogsDirectory => Path.Combine(VaultRoot, "logs");
    public string TakeoutInboxDirectory => Path.Combine(VaultRoot, "takeout_inbox");

    public VaultPaths(string vaultRoot)
    {
        if (string.IsNullOrWhiteSpace(vaultRoot))
            throw new ArgumentException("VaultRoot không được để trống.", nameof(vaultRoot));

        VaultRoot = NormalizeRootPath(vaultRoot);
    }

    public static string NormalizeRootPath(string path)
    {
        string trimmed = path.Trim();
        // Ngăn lỗi đường dẫn tương đối theo ổ đĩa của Windows ("E:" -> tự nhảy vào CWD như "E:\app")
        if (trimmed.Length == 2 && trimmed[1] == ':' && char.IsLetter(trimmed[0]))
            trimmed += Path.DirectorySeparatorChar;

        string full = Path.GetFullPath(trimmed);
        string? root = Path.GetPathRoot(full);
        if (!string.IsNullOrEmpty(root) &&
            string.Equals(
                full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar,
                root,
                StringComparison.OrdinalIgnoreCase))
        {
            return root;
        }

        return full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    public static string ResolveVaultRoot(string[] args, string baseDirectory)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--vault-root", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(args[i + 1]))
            {
                return NormalizeRootPath(args[i + 1]);
            }
        }

        string fullBase = NormalizeRootPath(baseDirectory);
        var dirInfo = new DirectoryInfo(fullBase);

        if (string.Equals(dirInfo.Name, "app", StringComparison.OrdinalIgnoreCase) && dirInfo.Parent is not null)
        {
            return NormalizeRootPath(dirInfo.Parent.FullName);
        }

        return fullBase;
    }

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(VaultRoot);
        Directory.CreateDirectory(CacheDirectory);
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(MediaDirectory);
        Directory.CreateDirectory(ThumbnailsDirectory);
        Directory.CreateDirectory(FaceAvatarsDirectory);
        Directory.CreateDirectory(StagingDuplicatesDirectory);
        Directory.CreateDirectory(StagingTempDirectory);
        Directory.CreateDirectory(BackupsDirectory);
        Directory.CreateDirectory(ModelsDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(TakeoutInboxDirectory);
        EnsureNoMediaMarkers();
    }

    /// <summary>
    /// Đặt tệp rỗng .nomedia vào mọi thư mục nội bộ (không phải media/) để khi cắm ổ cứng trực tiếp
    /// vào điện thoại Android, MediaScanner bỏ qua toàn bộ icon ứng dụng (VLC), bản đồ (cache/map_tiles),
    /// thumbnail, staging... và chỉ hiển thị ảnh/video thật trong media/.
    /// Tuyệt đối không đặt .nomedia ở VaultRoot hoặc trong media/.
    /// </summary>
    public void EnsureNoMediaMarkers()
    {
        string[] internalDirs =
        [
            AppDirectory,
            CacheDirectory,
            DataDirectory,
            ThumbnailsDirectory,
            StagingDirectory,
            BackupsDirectory,
            ModelsDirectory,
            LogsDirectory,
            TakeoutInboxDirectory
        ];

        foreach (string dir in internalDirs)
        {
            if (!Directory.Exists(dir)) continue;
            try
            {
                string marker = Path.Combine(dir, ".nomedia");
                if (!File.Exists(marker))
                    File.WriteAllBytes(marker, []);
            }
            catch { }
        }
    }

    public string ToRelativePosixPath(string fullPath)
    {
        string normalizedFull = Path.GetFullPath(fullPath);
        string relative = Path.GetRelativePath(VaultRoot, normalizedFull);

        if (Path.IsPathRooted(relative) || relative.StartsWith("..", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Đường dẫn '{fullPath}' nằm ngoài thư mục kho '{VaultRoot}'.");
        }

        return relative.Replace('\\', '/');
    }

    public string ToFullPath(string relativePosixPath)
    {
        if (string.IsNullOrWhiteSpace(relativePosixPath))
            throw new ArgumentException("Đường dẫn tương đối không được rỗng.", nameof(relativePosixPath));

        if (Path.IsPathRooted(relativePosixPath))
            throw new InvalidOperationException($"Đường dẫn trong DB không được chứa ký tự ổ đĩa: '{relativePosixPath}'.");

        string normalized = relativePosixPath.Replace('/', Path.DirectorySeparatorChar);
        string full = Path.GetFullPath(Path.Combine(VaultRoot, normalized));

        string rootWithSep = VaultRoot.EndsWith(Path.DirectorySeparatorChar)
            ? VaultRoot
            : VaultRoot + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(full, VaultRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Phát hiện đường dẫn vượt phạm vi kho: '{relativePosixPath}'.");
        }

        return full;
    }

    /// <summary>
    /// Chia thư mục media theo Năm -> Quý (3 tháng / thư mục): media/2024/Q1..Q4 hoặc media/UnknownDate.
    /// </summary>
    public static string GetQuarterRelativeFolder(DateTime? dateTakenUtc)
    {
        if (dateTakenUtc is null || dateTakenUtc.Value.Year < 1970 || dateTakenUtc.Value.Year > 2100)
        {
            return "media/UnknownDate";
        }

        int quarter = ((dateTakenUtc.Value.Month - 1) / 3) + 1;
        return $"media/{dateTakenUtc.Value.Year:D4}/Q{quarter}";
    }

    /// <summary>
    /// Cấu trúc sharded 2 cấp tối ưu cho HDD cơ: thumbnails/ab/cd/<sha256>.webp
    /// </summary>
    public static string GetThumbnailRelativePath(string sha256)
    {
        string clean = sha256.Trim().ToLowerInvariant();
        if (clean.Length < 4)
            throw new ArgumentException("SHA-256 không hợp lệ.", nameof(sha256));

        return $"thumbnails/{clean[..2]}/{clean[2..4]}/{clean}.webp";
    }
}
