using System.IO;
using LocalVault.Core.Configuration;
using LocalVault.Core.Data;
using LocalVault.Core.Media;
using LocalVault.Core.Models;

namespace LocalVault.Core.Import;

public sealed record DriveScanProgress(
    int ScannedFolders,
    int FoundFiles,
    long FoundBytes,
    string CurrentFolder);

public sealed class DriveScanFolderGroup
{
    public string FolderPath { get; init; } = string.Empty;
    public string RelativeDisplayPath { get; init; } = string.Empty;
    public int PhotoCount { get; set; }
    public int VideoCount { get; set; }
    public int TotalFiles => PhotoCount + VideoCount;
    public long TotalBytes { get; set; }
    public int EstimatedDuplicateCount { get; set; }
    public long EstimatedDuplicateBytes { get; set; }
    public List<string> FilePaths { get; } = new();
}

public sealed class DriveScanResult
{
    public string RootPath { get; init; } = string.Empty;
    public bool IsSameVolumeAsVault { get; init; }
    public long VaultDriveTotalBytes { get; init; }
    public long VaultDriveFreeBytes { get; init; }
    public long MinimumFreeSpaceReserveBytes { get; init; }
    public List<DriveScanFolderGroup> Folders { get; } = new();
    public int TotalFiles { get; set; }
    public int TotalPhotoCount { get; set; }
    public int TotalVideoCount { get; set; }
    public long TotalBytes { get; set; }
    public int EstimatedDuplicateCount { get; set; }
    public long EstimatedDuplicateBytes { get; set; }
    public int SkippedSystemFolderCount { get; set; }
    public int AccessDeniedFolderCount { get; set; }
    public bool WasCancelled { get; set; }

    public bool HasEnoughSpaceForCopy(long selectedBytes)
    {
        if (VaultDriveTotalBytes <= 0)
            return true;
        return VaultDriveFreeBytes >= selectedBytes + MinimumFreeSpaceReserveBytes;
    }

    public bool HasEnoughSpaceForSameVolumeMove(long selectedBytes)
    {
        if (VaultDriveTotalBytes <= 0)
            return true;
        // Move cùng phân vùng không nhân đôi tệp gốc, chỉ cần dư chỗ cho thumbnail (~3%) + vùng đệm an toàn
        long overhead = Math.Max(32L * 1024 * 1024, selectedBytes / 32);
        return VaultDriveFreeBytes >= overhead + Math.Min(MinimumFreeSpaceReserveBytes, 256L * 1024 * 1024);
    }
}

/// <summary>
/// Quét và lập báo cáo xem trước (Dry-run Preview) toàn bộ ảnh/video sẵn có trên ổ cứng hoặc thư mục nguồn:
/// - Tự động bỏ qua thư mục hệ thống Windows, $RECYCLE.BIN, System Volume Information, symlink/junction và chính thư mục kho LocalVault
/// - Ước tính nhanh số tệp dự kiến trùng với kho dựa trên cặp (kích thước, tên tệp) mà không cần đọc nội dung gây nghẽn HDD
/// - Kiểm tra cùng phân vùng với kho để mở khóa tùy chọn Move an toàn khi cần tiết kiệm dung lượng
/// </summary>
public sealed class DriveScannerService
{
    private static readonly HashSet<string> ExcludedDirectoryNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "$recycle.bin",
        "system volume information",
        "windows",
        "program files",
        "program files (x86)",
        "programdata",
        "recovery",
        "perflogs",
        "msocache",
        "config.msi",
        "$winreagent",
        "$sysreset",
        "windows.old",
        "appdata",
        "node_modules",
        ".git",
        ".vs",
        "__pycache__",
        "onedrivetemp"
    };

    private readonly VaultPaths _paths;
    private readonly VaultConfig _config;
    private readonly VaultRepository _repo;

    public DriveScannerService(VaultPaths paths, VaultConfig config, VaultRepository repo)
    {
        _paths = paths;
        _config = config;
        _repo = repo;
    }

    public bool IsSameVolumeAsVault(string targetPath)
    {
        try
        {
            string? targetRoot = Path.GetPathRoot(Path.GetFullPath(targetPath));
            string? vaultRoot = Path.GetPathRoot(_paths.VaultRoot);
            return !string.IsNullOrEmpty(targetRoot)
                && !string.IsNullOrEmpty(vaultRoot)
                && string.Equals(targetRoot, vaultRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public bool IsInsideVault(string fullPath)
    {
        try
        {
            string norm = Path.GetFullPath(fullPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string vaultRoot = _paths.VaultRoot
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            return string.Equals(norm, vaultRoot, StringComparison.OrdinalIgnoreCase)
                || norm.StartsWith(vaultRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public Task<DriveScanResult> ScanAsync(
        string rootPath,
        IProgress<DriveScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(rootPath))
            throw new ArgumentException("Đường dẫn quét không được để trống.", nameof(rootPath));

        string normalizedRoot = Path.GetFullPath(rootPath);
        if (!Directory.Exists(normalizedRoot))
            throw new DirectoryNotFoundException($"Không tìm thấy thư mục hoặc ổ đĩa: '{normalizedRoot}'.");

        return Task.Run(() => ScanInternal(normalizedRoot, progress, ct), ct);
    }

    private DriveScanResult ScanInternal(
        string normalizedRoot,
        IProgress<DriveScanProgress>? progress,
        CancellationToken ct)
    {
        long vaultTotal = 0;
        long vaultFree = 0;
        try
        {
            string? vr = Path.GetPathRoot(_paths.VaultRoot);
            if (!string.IsNullOrEmpty(vr))
            {
                var d = new DriveInfo(vr);
                if (d.IsReady)
                {
                    vaultTotal = d.TotalSize;
                    vaultFree = d.AvailableFreeSpace;
                }
            }
        }
        catch { }

        var result = new DriveScanResult
        {
            RootPath = normalizedRoot,
            IsSameVolumeAsVault = IsSameVolumeAsVault(normalizedRoot),
            VaultDriveTotalBytes = vaultTotal,
            VaultDriveFreeBytes = vaultFree,
            MinimumFreeSpaceReserveBytes = _config.MinimumFreeSpaceReserveBytes
        };

        // Nạp chỉ mục nhanh (file_size, original_file_name) để ước tính trùng ngay lúc quét không tốn I/O đọc file
        var existingSizeNameSet = _repo.GetActiveFileSizeNameIndex();
        var folderMap = new Dictionary<string, DriveScanFolderGroup>(StringComparer.OrdinalIgnoreCase);

        var stack = new Stack<string>();
        stack.Push(normalizedRoot);

        int scannedFolders = 0;
        long lastProgressTick = Environment.TickCount64;

        while (stack.Count > 0)
        {
            if (ct.IsCancellationRequested)
            {
                result.WasCancelled = true;
                break;
            }

            string currentDir = stack.Pop();
            if (IsInsideVault(currentDir))
            {
                result.SkippedSystemFolderCount++;
                continue;
            }

            scannedFolders++;

            // Báo tiến trình theo nhịp ~120ms để không spam UI thread
            long nowTick = Environment.TickCount64;
            if (progress is not null && (nowTick - lastProgressTick >= 120 || scannedFolders <= 3))
            {
                lastProgressTick = nowTick;
                progress.Report(new DriveScanProgress(scannedFolders, result.TotalFiles, result.TotalBytes, currentDir));
            }

            // 1. Duyệt thư mục con (lọc hệ thống, ẩn+hệ thống, symlink/junction, thư mục kho)
            try
            {
                foreach (string subDir in Directory.EnumerateDirectories(currentDir))
                {
                    if (ct.IsCancellationRequested)
                    {
                        result.WasCancelled = true;
                        break;
                    }

                    if (ShouldSkipDirectory(subDir))
                    {
                        result.SkippedSystemFolderCount++;
                        continue;
                    }

                    stack.Push(subDir);
                }
            }
            catch (UnauthorizedAccessException)
            {
                result.AccessDeniedFolderCount++;
                continue;
            }
            catch (IOException)
            {
                result.AccessDeniedFolderCount++;
                continue;
            }

            if (result.WasCancelled)
                break;

            // 2. Duyệt tệp media trực tiếp trong thư mục hiện tại
            try
            {
                foreach (string filePath in Directory.EnumerateFiles(currentDir))
                {
                    if (ct.IsCancellationRequested)
                    {
                        result.WasCancelled = true;
                        break;
                    }

                    MediaKind? kind = MediaFormats.DetectKind(filePath);
                    if (kind is null)
                        continue;

                    FileInfo fi;
                    try
                    {
                        fi = new FileInfo(filePath);
                        if (!fi.Exists || fi.Length <= 0)
                            continue;
                        if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                            continue;
                    }
                    catch
                    {
                        continue;
                    }

                    if (!folderMap.TryGetValue(currentDir, out var group))
                    {
                        string rel = BuildRelativeDisplayPath(normalizedRoot, currentDir);
                        group = new DriveScanFolderGroup
                        {
                            FolderPath = currentDir,
                            RelativeDisplayPath = rel
                        };
                        folderMap[currentDir] = group;
                    }

                    group.FilePaths.Add(filePath);
                    group.TotalBytes += fi.Length;
                    if (kind.Value == MediaKind.Video)
                    {
                        group.VideoCount++;
                        result.TotalVideoCount++;
                    }
                    else
                    {
                        group.PhotoCount++;
                        result.TotalPhotoCount++;
                    }

                    result.TotalFiles++;
                    result.TotalBytes += fi.Length;

                    if (existingSizeNameSet.Contains((fi.Length, fi.Name)))
                    {
                        group.EstimatedDuplicateCount++;
                        group.EstimatedDuplicateBytes += fi.Length;
                        result.EstimatedDuplicateCount++;
                        result.EstimatedDuplicateBytes += fi.Length;
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
                result.AccessDeniedFolderCount++;
            }
            catch (IOException)
            {
                result.AccessDeniedFolderCount++;
            }
        }

        result.Folders.AddRange(folderMap.Values
            .OrderByDescending(g => g.TotalBytes)
            .ThenBy(g => g.RelativeDisplayPath, StringComparer.OrdinalIgnoreCase));

        progress?.Report(new DriveScanProgress(scannedFolders, result.TotalFiles, result.TotalBytes, normalizedRoot));
        return result;
    }

    private bool ShouldSkipDirectory(string dirPath)
    {
        if (IsInsideVault(dirPath))
            return true;

        string dirName = Path.GetFileName(dirPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrEmpty(dirName))
            return false;

        if (ExcludedDirectoryNames.Contains(dirName))
            return true;

        // Bỏ qua các thư mục bắt đầu bằng '$' ở gốc ổ đĩa (như $WinREAgent, $RECYCLE.BIN...)
        if (dirName.StartsWith('$'))
            return true;

        try
        {
            var attrs = File.GetAttributes(dirPath);
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                return true;
            if ((attrs & (FileAttributes.Hidden | FileAttributes.System)) == (FileAttributes.Hidden | FileAttributes.System))
                return true;
        }
        catch
        {
            return true;
        }

        return false;
    }

    private static string BuildRelativeDisplayPath(string rootPath, string folderPath)
    {
        string normRoot = rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normFolder = folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(normRoot, normFolder, StringComparison.OrdinalIgnoreCase))
            return rootPath;

        string rel = Path.GetRelativePath(rootPath, folderPath);
        return string.IsNullOrWhiteSpace(rel) || rel == "." ? rootPath : rel;
    }
}
