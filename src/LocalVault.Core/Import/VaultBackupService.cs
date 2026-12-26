using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using LocalVault.Core.Configuration;
using LocalVault.Core.Data;
using LocalVault.Core.Models;
using Microsoft.Data.Sqlite;

namespace LocalVault.Core.Import;

public sealed class BackupManifest
{
    public string BackupId { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public string AppVersion { get; set; } = "0.5.0";
    public int SchemaVersion { get; set; } = SchemaMigrator.LatestSchemaVersion;
    public string Scope { get; set; } = BackupScopeMode.FullVault.ToString();
    public string? StartDateLocal { get; set; }
    public string? EndDateLocal { get; set; }
    public int MediaCount { get; set; }
    public long TotalBytes { get; set; }
    public int PartIndex { get; set; } = 1;
    public int TotalParts { get; set; } = 1;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };
}

public enum BackupScopeMode
{
    FullVault = 0,
    RecentMonths = 1,
    RecentYears = 2,
    CustomRange = 3
}

public enum BackupOutputFormat
{
    Folder = 0,
    Zip = 1
}

public sealed record VaultBackupRequest(
    BackupScopeMode Mode,
    int Amount = 1,
    DateTime? StartDateLocal = null,
    DateTime? EndDateLocal = null)
{
    public bool IsFullVault => Mode == BackupScopeMode.FullVault;

    public (DateTime? StartUtcInclusive, DateTime? EndUtcExclusive, DateTime? DisplayStartLocal, DateTime? DisplayEndLocal) ResolveRange(DateTime? localNowOverride = null)
    {
        DateTime nowLocal = (localNowOverride ?? DateTime.Now).Date;

        return Mode switch
        {
            BackupScopeMode.FullVault => (null, null, null, null),

            // X tháng gần đây = đúng X tháng lịch tính cả tháng hiện tại (ví dụ: 3 tháng từ 12/2026 => Thg 10, 11, 12/2026)
            BackupScopeMode.RecentMonths => BuildRange(
                new DateTime(nowLocal.Year, nowLocal.Month, 1).AddMonths(-(Math.Max(1, Amount) - 1)),
                new DateTime(nowLocal.Year, nowLocal.Month, DateTime.DaysInMonth(nowLocal.Year, nowLocal.Month))),

            // X năm gần đây = đúng X năm lịch tính cả năm hiện tại (ví dụ: 1 năm từ 2026 => Năm 2026: 01/01/2026 -> 31/12/2026)
            BackupScopeMode.RecentYears => BuildRange(
                new DateTime(Math.Max(1, nowLocal.Year - (Math.Max(1, Amount) - 1)), 1, 1),
                new DateTime(nowLocal.Year, 12, 31)),

            BackupScopeMode.CustomRange => BuildRange(
                (StartDateLocal ?? nowLocal.AddMonths(-1)).Date,
                (EndDateLocal ?? nowLocal).Date),

            _ => (null, null, null, null)
        };
    }

    private static (DateTime StartUtc, DateTime EndUtcExclusive, DateTime StartLocal, DateTime EndLocal) BuildRange(
        DateTime startLocal,
        DateTime endLocal)
    {
        if (endLocal < startLocal)
            (startLocal, endLocal) = (endLocal, startLocal);

        var startUtc = DateTime.SpecifyKind(startLocal.Date, DateTimeKind.Local).ToUniversalTime();
        var endUtcExclusive = DateTime.SpecifyKind(endLocal.Date.AddDays(1), DateTimeKind.Local).ToUniversalTime();
        return (startUtc, endUtcExclusive, startLocal.Date, endLocal.Date);
    }
}

public sealed class VaultBackupPreview
{
    public required VaultBackupRequest Request { get; init; }
    public DateTime? StartLocal { get; init; }
    public DateTime? EndLocal { get; init; }
    public DateTime? VaultMinDateLocal { get; init; }
    public DateTime? VaultMaxDateLocal { get; init; }
    public bool IsFullVault => Request.IsFullVault;

    public int PhotoCount { get; init; }
    public long PhotoBytes { get; init; }

    public int VideoCount { get; init; }
    public long VideoBytes { get; init; }

    public int LivePhotoCount { get; init; }
    public long LivePhotoBytes { get; init; }

    public int ThumbnailCount { get; init; }
    public long ThumbnailBytes { get; init; }

    public int StagingCount { get; init; }
    public long StagingBytes { get; init; }

    public long DatabaseBytes { get; init; }

    public int TotalMediaCount => PhotoCount + VideoCount + LivePhotoCount;
    public long TotalMediaBytes => PhotoBytes + VideoBytes + LivePhotoBytes;
    public long TotalBytes => TotalMediaBytes + ThumbnailBytes + StagingBytes + DatabaseBytes;

    public List<BackupFileEntry> FilesToCopy { get; init; } = new();
    public HashSet<long> IncludedMediaIds { get; init; } = new();
}

public sealed record BackupFileEntry(string RelativePosixPath, long ExpectedBytes, bool ProtectReadOnly, long? MediaId = null);

public sealed record VaultBackupProgress(
    int ProcessedFiles,
    int TotalFiles,
    long ProcessedBytes,
    long TotalBytes,
    string CurrentRelativePath,
    string StageText)
{
    public double Percent => TotalBytes > 0
        ? Math.Clamp((double)ProcessedBytes / TotalBytes * 100.0, 0.0, 100.0)
        : (TotalFiles > 0 ? Math.Clamp((double)ProcessedFiles / TotalFiles * 100.0, 0.0, 100.0) : 0.0);
}

public sealed class VaultBackupResult
{
    public string TargetFolder { get; set; } = string.Empty;
    public string? OutputZipPath { get; set; }
    public List<string> OutputZipPaths { get; set; } = new();
    public BackupOutputFormat OutputFormat { get; set; } = BackupOutputFormat.Folder;
    public int FilesCopied { get; set; }
    public int FilesSkippedUpToDate { get; set; }
    public int MissingSourceFiles { get; set; }
    public long BytesCopied { get; set; }
    public long TotalBackupBytes { get; set; }
    public bool WasCancelled { get; set; }
    public TimeSpan Duration { get; set; }
}

public sealed record BackupDestinationCheck(
    long FreeBytes,
    long BytesNeededToCopy,
    long BytesAlreadyPresent,
    bool HasEnoughSpace,
    bool IsSameDriveAsVault,
    bool IsInsideActiveVault);

/// <summary>
/// Sao lưu toàn bộ kho (hoặc theo khoảng thời gian) ra cấu trúc thư mục chuẩn LocalVault ({data, media, thumbnails, ...}).
/// - Không nén ZIP để hỗ trợ sao lưu cộng dồn siêu nhanh cho kho hàng trăm GB và mở trực tiếp bằng LocalVault.Setup.exe (Khôi phục phần mềm).
/// - Khi sao lưu theo khoảng thời gian, bản sao lưu data/vault.db được lọc đồng bộ với các tệp media đã chọn (không đụng DB gốc).
/// - Bỏ qua app/, models/, cache/, logs/ và staging/temp/.
/// </summary>
public sealed class VaultBackupService
{
    private readonly VaultPaths _paths;
    private readonly VaultRepository _repo;

    public VaultBackupService(VaultPaths paths, VaultRepository repo)
    {
        _paths = paths;
        _repo = repo;
    }

    public VaultBackupPreview BuildPreview(VaultBackupRequest request, DateTime? localNowOverride = null, CancellationToken ct = default)
    {
        var (startUtc, endUtcExclusive, displayStart, displayEnd) = request.ResolveRange(localNowOverride);
        var allItems = _repo.GetAllMediaForBackup();

        int photoCount = 0, videoCount = 0, liveCount = 0;
        long photoBytes = 0, videoBytes = 0, liveBytes = 0;
        long thumbBytes = 0, stagingBytes = 0;
        int stagingCount = 0;

        var seenRelPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenThumbPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<BackupFileEntry>();
        var includedIds = new HashSet<long>();
        DateTime? vaultMinLocal = null;
        DateTime? vaultMaxLocal = null;

        foreach (var item in allItems)
        {
            ct.ThrowIfCancellationRequested();

            var effUtc = item.DateTakenUtc ?? item.ImportedAtUtc;
            var effLocalDate = effUtc.ToLocalTime().Date;
            if (!vaultMinLocal.HasValue || effLocalDate < vaultMinLocal.Value)
                vaultMinLocal = effLocalDate;
            if (!vaultMaxLocal.HasValue || effLocalDate > vaultMaxLocal.Value)
                vaultMaxLocal = effLocalDate;

            if (!request.IsFullVault)
            {
                if (startUtc.HasValue && effUtc < startUtc.Value)
                    continue;
                if (endUtcExclusive.HasValue && effUtc >= endUtcExclusive.Value)
                    continue;
            }

            includedIds.Add(item.Id);

            long primaryLen = GetFileLengthSafe(_paths.ToFullPath(item.RelativePath), item.FileSize);
            if (seenRelPaths.Add(item.RelativePath))
                files.Add(new BackupFileEntry(item.RelativePath, primaryLen, ProtectReadOnly: false, MediaId: item.Id));

            long liveLen = 0;
            if (!string.IsNullOrWhiteSpace(item.LiveVideoRelativePath))
            {
                liveLen = GetFileLengthSafe(_paths.ToFullPath(item.LiveVideoRelativePath), item.LiveVideoFileSize ?? 0);
                if (seenRelPaths.Add(item.LiveVideoRelativePath))
                    files.Add(new BackupFileEntry(item.LiveVideoRelativePath, liveLen, ProtectReadOnly: false, MediaId: item.Id));
            }

            switch (item.MediaType)
            {
                case MediaKind.Video:
                    videoCount++;
                    videoBytes += primaryLen;
                    break;
                case MediaKind.LivePhoto:
                    liveCount++;
                    liveBytes += primaryLen + liveLen;
                    break;
                default:
                    photoCount++;
                    photoBytes += primaryLen;
                    break;
            }

            if (!string.IsNullOrWhiteSpace(item.ThumbnailRelativePath) && seenThumbPaths.Add(item.ThumbnailRelativePath))
            {
                string thumbFull = _paths.ToFullPath(item.ThumbnailRelativePath);
                if (File.Exists(thumbFull))
                {
                    long tLen = GetFileLengthSafe(thumbFull, 0);
                    thumbBytes += tLen;
                    if (seenRelPaths.Add(item.ThumbnailRelativePath))
                        files.Add(new BackupFileEntry(item.ThumbnailRelativePath, tLen, ProtectReadOnly: false, MediaId: item.Id));
                }
            }
        }

        // Full backup cũng giữ lại staging/duplicates/ và staging/quarantine/ nếu đang có tệp chờ xử lý
        if (request.IsFullVault)
        {
            foreach (string subDir in new[] { _paths.StagingDuplicatesDirectory, Path.Combine(_paths.StagingDirectory, "quarantine") })
            {
                if (!Directory.Exists(subDir))
                    continue;
                foreach (string f in Directory.EnumerateFiles(subDir, "*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    string rel = _paths.ToRelativePosixPath(f);
                    long len = GetFileLengthSafe(f, 0);
                    if (seenRelPaths.Add(rel))
                    {
                        files.Add(new BackupFileEntry(rel, len, ProtectReadOnly: false));
                        stagingCount++;
                        stagingBytes += len;
                    }
                }
            }

            // Giữ ảnh đại diện khuôn mặt trong thumbnails/faces/
            if (Directory.Exists(_paths.FaceAvatarsDirectory))
            {
                foreach (string f in Directory.EnumerateFiles(_paths.FaceAvatarsDirectory, "*", SearchOption.AllDirectories))
                {
                    ct.ThrowIfCancellationRequested();
                    string rel = _paths.ToRelativePosixPath(f);
                    if (seenThumbPaths.Add(rel) && seenRelPaths.Add(rel))
                    {
                        long len = GetFileLengthSafe(f, 0);
                        thumbBytes += len;
                        files.Add(new BackupFileEntry(rel, len, ProtectReadOnly: false));
                    }
                }
            }
        }

        long dbBytes = GetFileLengthSafe(_paths.DatabasePath, 0)
                       + GetFileLengthSafe(_paths.ConfigPath, 0);

        return new VaultBackupPreview
        {
            Request = request,
            StartLocal = displayStart,
            EndLocal = displayEnd,
            VaultMinDateLocal = vaultMinLocal,
            VaultMaxDateLocal = vaultMaxLocal,
            PhotoCount = photoCount,
            PhotoBytes = photoBytes,
            VideoCount = videoCount,
            VideoBytes = videoBytes,
            LivePhotoCount = liveCount,
            LivePhotoBytes = liveBytes,
            ThumbnailCount = seenThumbPaths.Count,
            ThumbnailBytes = thumbBytes,
            StagingCount = stagingCount,
            StagingBytes = stagingBytes,
            DatabaseBytes = dbBytes,
            FilesToCopy = files,
            IncludedMediaIds = includedIds
        };
    }

    public BackupDestinationCheck CheckDestination(
        VaultBackupPreview preview,
        string targetFolder,
        BackupOutputFormat format = BackupOutputFormat.Folder)
    {
        string fullTarget = VaultPaths.NormalizeRootPath(targetFolder);
        string vaultRoot = VaultPaths.NormalizeRootPath(_paths.VaultRoot);
        string vaultRootWithSep = vaultRoot.EndsWith(Path.DirectorySeparatorChar)
            ? vaultRoot
            : vaultRoot + Path.DirectorySeparatorChar;

        bool isInsideActiveVault = string.Equals(fullTarget, vaultRoot, StringComparison.OrdinalIgnoreCase)
            || fullTarget.StartsWith(vaultRootWithSep, StringComparison.OrdinalIgnoreCase);

        string? srcRoot = Path.GetPathRoot(vaultRoot);
        string? dstRoot = Path.GetPathRoot(fullTarget);
        bool isSameDrive = !string.IsNullOrEmpty(srcRoot)
            && !string.IsNullOrEmpty(dstRoot)
            && string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase);

        long freeBytes = long.MaxValue;
        try
        {
            if (!string.IsNullOrEmpty(dstRoot))
                freeBytes = new DriveInfo(dstRoot).AvailableFreeSpace;
        }
        catch { }

        long alreadyPresent = 0;
        long bytesNeeded = preview.DatabaseBytes;

        if (format == BackupOutputFormat.Zip)
        {
            bytesNeeded = preview.TotalBytes;
        }
        else
        {
            foreach (var entry in preview.FilesToCopy)
            {
                string dstFull = Path.Combine(fullTarget, entry.RelativePosixPath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(dstFull) && GetFileLengthSafe(dstFull, -1) == entry.ExpectedBytes)
                    alreadyPresent += entry.ExpectedBytes;
                else
                    bytesNeeded += entry.ExpectedBytes;
            }
        }

        // Chừa thêm ~128 MB đệm an toàn cho file DB/ZIP tạm khi hoán đổi atomic
        const long dbHeadroom = 128L * 1024 * 1024;
        bool hasEnoughSpace = freeBytes >= bytesNeeded + Math.Min(dbHeadroom, Math.Max(preview.DatabaseBytes, 16L * 1024 * 1024));

        return new BackupDestinationCheck(
            FreeBytes: freeBytes,
            BytesNeededToCopy: bytesNeeded,
            BytesAlreadyPresent: alreadyPresent,
            HasEnoughSpace: hasEnoughSpace,
            IsSameDriveAsVault: isSameDrive,
            IsInsideActiveVault: isInsideActiveVault);
    }

    public static string BuildBackupZipFileName(VaultBackupPreview preview, DateTime? nowLocal = null)
    {
        var stamp = (nowLocal ?? DateTime.Now).ToString("yyyyMMdd_HHmm");
        if (preview.IsFullVault)
            return $"LocalVault_Backup_Full_{stamp}.zip";

        string startPart = preview.StartLocal?.ToString("yyyyMMdd") ?? "start";
        string endPart = preview.EndLocal?.ToString("yyyyMMdd") ?? "end";
        return $"LocalVault_Backup_{startPart}-{endPart}_{stamp}.zip";
    }

    public Task<VaultBackupResult> ExecuteBackupAsync(
        VaultBackupPreview preview,
        string targetFolder,
        IProgress<VaultBackupProgress>? progress = null,
        CancellationToken ct = default) =>
        ExecuteBackupAsync(preview, targetFolder, BackupOutputFormat.Folder, 0, progress, ct);

    public Task<VaultBackupResult> ExecuteBackupAsync(
        VaultBackupPreview preview,
        string targetFolder,
        BackupOutputFormat format,
        IProgress<VaultBackupProgress>? progress = null,
        CancellationToken ct = default) =>
        ExecuteBackupAsync(preview, targetFolder, format, 0, progress, ct);

    public async Task<VaultBackupResult> ExecuteBackupAsync(
        VaultBackupPreview preview,
        string targetFolder,
        BackupOutputFormat format,
        long maxZipPartBytes,
        IProgress<VaultBackupProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (format == BackupOutputFormat.Zip)
            return await ExecuteZipBackupAsync(preview, targetFolder, maxZipPartBytes, progress, ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(targetFolder))
            throw new ArgumentException("Thư mục sao lưu không được để trống.", nameof(targetFolder));

        var check = CheckDestination(preview, targetFolder, BackupOutputFormat.Folder);
        if (check.IsInsideActiveVault)
        {
            throw new InvalidOperationException(
                "Không thể chọn thư mục sao lưu nằm bên trong chính kho LocalVault đang dùng. Vui lòng chọn một thư mục hoặc ổ đĩa khác.");
        }
        if (!check.HasEnoughSpace)
        {
            throw new IOException(
                $"Ổ đĩa đích không đủ dung lượng trống. Cần tối thiểu {FormatSize(check.BytesNeededToCopy)}, hiện còn {FormatSize(check.FreeBytes)}.");
        }

        var sw = Stopwatch.StartNew();
        var result = new VaultBackupResult
        {
            TargetFolder = Path.GetFullPath(targetFolder)
        };

        var destPaths = new VaultPaths(result.TargetFolder);
        Directory.CreateDirectory(destPaths.DataDirectory);
        Directory.CreateDirectory(destPaths.MediaDirectory);
        Directory.CreateDirectory(destPaths.ThumbnailsDirectory);

        int totalFiles = preview.FilesToCopy.Count + 1; // +1 for vault.db
        long totalBytes = preview.TotalBytes;
        int processedFiles = 0;
        long processedBytes = 0;

        try
        {
            // Bước 1: Sao chép cộng dồn toàn bộ media/, thumbnails/ (và staging cần thiết nếu full backup)
            foreach (var entry in preview.FilesToCopy)
            {
                ct.ThrowIfCancellationRequested();

                string srcFull = _paths.ToFullPath(entry.RelativePosixPath);
                string dstFull = Path.Combine(result.TargetFolder, entry.RelativePosixPath.Replace('/', Path.DirectorySeparatorChar));

                if (!File.Exists(srcFull))
                {
                    result.MissingSourceFiles++;
                    processedFiles++;
                    processedBytes += entry.ExpectedBytes;
                    continue;
                }

                bool alreadySynced = File.Exists(dstFull) && GetFileLengthSafe(dstFull, -1) == entry.ExpectedBytes;
                if (alreadySynced)
                {
                    result.FilesSkippedUpToDate++;
                    processedFiles++;
                    processedBytes += entry.ExpectedBytes;
                    if (processedFiles % 25 == 0 || processedFiles == preview.FilesToCopy.Count)
                    {
                        progress?.Report(new VaultBackupProgress(
                            processedFiles, totalFiles, processedBytes, totalBytes,
                            entry.RelativePosixPath, "Đang kiểm tra tệp đã có..."));
                    }
                    continue;
                }

                string? dstDir = Path.GetDirectoryName(dstFull);
                if (!string.IsNullOrEmpty(dstDir))
                    Directory.CreateDirectory(dstDir);

                string tmpDst = dstFull + ".lv_bak_tmp";
                try
                {
                    await CopyFileStreamingAsync(srcFull, tmpDst, ct).ConfigureAwait(false);
                    ClearReadOnlySafe(dstFull);
                    File.Move(tmpDst, dstFull, overwrite: true);
                    ClearReadOnlySafe(dstFull);
                }
                finally
                {
                    if (File.Exists(tmpDst))
                    {
                        try { ClearReadOnlySafe(tmpDst); File.Delete(tmpDst); } catch { }
                    }
                }

                result.FilesCopied++;
                result.BytesCopied += entry.ExpectedBytes;
                processedFiles++;
                processedBytes += entry.ExpectedBytes;

                progress?.Report(new VaultBackupProgress(
                    processedFiles, totalFiles, processedBytes, totalBytes,
                    entry.RelativePosixPath, "Đang sao lưu ảnh & video..."));
            }

            // Bước 2: Sao lưu nhất quán data/vault.db bằng SQLite Online Backup API (an toàn ngay cả khi app đang chạy)
            ct.ThrowIfCancellationRequested();
            progress?.Report(new VaultBackupProgress(
                processedFiles, totalFiles, processedBytes, totalBytes,
                "data/vault.db", "Đang sao lưu cơ sở dữ liệu thư viện..."));

            string tmpDb = destPaths.DatabasePath + ".lv_bak_tmp";
            try
            {
                if (File.Exists(tmpDb))
                    File.Delete(tmpDb);

                await Task.Run(() =>
                {
                    _repo.BackupDatabaseTo(tmpDb);
                    if (!preview.IsFullVault)
                        PruneBackupDatabaseToMediaIds(tmpDb, preview.IncludedMediaIds);
                }, ct).ConfigureAwait(false);

                ClearReadOnlySafe(destPaths.DatabasePath);
                File.Move(tmpDb, destPaths.DatabasePath, overwrite: true);

                // Dọn tệp -wal / -shm cũ (nếu có ở đích từ phiên trước) để bản backup mở sạch sẽ
                TryDeleteFile(destPaths.DatabasePath + "-wal");
                TryDeleteFile(destPaths.DatabasePath + "-shm");
            }
            finally
            {
                TryDeleteFile(tmpDb);
            }

            // Sao chép config.json (& lịch sử Inbox nếu full backup)
            if (File.Exists(_paths.ConfigPath))
            {
                File.Copy(_paths.ConfigPath, destPaths.ConfigPath, overwrite: true);
                ClearReadOnlySafe(destPaths.ConfigPath);
            }
            if (preview.IsFullVault)
            {
                string inboxHist = Path.Combine(_paths.DataDirectory, "inbox_processed_zips.txt");
                if (File.Exists(inboxHist))
                {
                    string dstHist = Path.Combine(destPaths.DataDirectory, "inbox_processed_zips.txt");
                    File.Copy(inboxHist, dstHist, overwrite: true);
                    ClearReadOnlySafe(dstHist);
                }
            }

            // Ghi data/backup_manifest.json để khi khôi phục nhận diện trùng bản & sắp xếp cũ -> mới
            var manifest = BuildManifest(preview);
            string manifestJson = JsonSerializer.Serialize(manifest, BackupManifest.JsonOptions);
            string manifestPath = Path.Combine(destPaths.DataDirectory, "backup_manifest.json");
            File.WriteAllText(manifestPath, manifestJson);
            ClearReadOnlySafe(manifestPath);

            processedFiles++;
            processedBytes = totalBytes;
            result.TotalBackupBytes = preview.TotalBytes;
            progress?.Report(new VaultBackupProgress(
                totalFiles, totalFiles, totalBytes, totalBytes,
                "data/vault.db", "Hoàn tất sao lưu!"));
        }
        catch (OperationCanceledException)
        {
            result.WasCancelled = true;
        }
        finally
        {
            sw.Stop();
            result.Duration = sw.Elapsed;
        }

        return result;
    }

    private sealed record ZipPartBatch(List<BackupFileEntry> Entries, HashSet<long> MediaIds, long TotalBytes);

    public static List<int> EstimateZipPartCountAndSizes(VaultBackupPreview preview, long maxZipPartBytes)
    {
        var batches = PartitionEntriesForZipParts(preview, maxZipPartBytes);
        return batches.Select(b => b.MediaIds.Count).ToList();
    }

    private static List<ZipPartBatch> PartitionEntriesForZipParts(VaultBackupPreview preview, long maxZipPartBytes)
    {
        if (maxZipPartBytes <= 0 || preview.TotalBytes <= maxZipPartBytes)
        {
            return new List<ZipPartBatch>
            {
                new(preview.FilesToCopy.ToList(), new HashSet<long>(preview.IncludedMediaIds), preview.TotalBytes)
            };
        }

        // Gom theo MediaId để ảnh gốc + video Live Photo + thumbnail của cùng 1 mục luôn nằm chung 1 phần .zip
        var groups = new List<(long? MediaId, List<BackupFileEntry> Files, long Bytes)>();
        var byMedia = new Dictionary<long, int>();

        foreach (var entry in preview.FilesToCopy)
        {
            if (entry.MediaId is { } mid)
            {
                if (byMedia.TryGetValue(mid, out int idx))
                {
                    var g = groups[idx];
                    g.Files.Add(entry);
                    groups[idx] = (mid, g.Files, g.Bytes + entry.ExpectedBytes);
                }
                else
                {
                    byMedia[mid] = groups.Count;
                    groups.Add((mid, new List<BackupFileEntry> { entry }, entry.ExpectedBytes));
                }
            }
            else
            {
                groups.Add((null, new List<BackupFileEntry> { entry }, entry.ExpectedBytes));
            }
        }

        var parts = new List<ZipPartBatch>();
        var curFiles = new List<BackupFileEntry>();
        var curIds = new HashSet<long>();
        long curBytes = 0;

        foreach (var g in groups)
        {
            if (curFiles.Count > 0 && curBytes + g.Bytes > maxZipPartBytes)
            {
                parts.Add(new ZipPartBatch(curFiles, curIds, curBytes));
                curFiles = new List<BackupFileEntry>();
                curIds = new HashSet<long>();
                curBytes = 0;
            }

            curFiles.AddRange(g.Files);
            if (g.MediaId is { } mid)
                curIds.Add(mid);
            curBytes += g.Bytes;
        }

        if (curFiles.Count > 0 || parts.Count == 0)
            parts.Add(new ZipPartBatch(curFiles, curIds, curBytes));

        return parts;
    }

    private async Task<VaultBackupResult> ExecuteZipBackupAsync(
        VaultBackupPreview preview,
        string targetFolder,
        long maxZipPartBytes,
        IProgress<VaultBackupProgress>? progress,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(targetFolder))
            throw new ArgumentException("Thư mục sao lưu không được để trống.", nameof(targetFolder));

        var check = CheckDestination(preview, targetFolder, BackupOutputFormat.Zip);
        if (check.IsInsideActiveVault)
        {
            throw new InvalidOperationException(
                "Không thể chọn thư mục sao lưu nằm bên trong chính kho LocalVault đang dùng. Vui lòng chọn một thư mục hoặc ổ đĩa khác.");
        }
        if (!check.HasEnoughSpace)
        {
            throw new IOException(
                $"Ổ đĩa đích không đủ dung lượng trống. Cần tối thiểu {FormatSize(check.BytesNeededToCopy)}, hiện còn {FormatSize(check.FreeBytes)}.");
        }

        var sw = Stopwatch.StartNew();
        string fullTargetDir = Path.GetFullPath(targetFolder);
        Directory.CreateDirectory(fullTargetDir);

        var batches = PartitionEntriesForZipParts(preview, maxZipPartBytes);
        int totalParts = batches.Count;
        string baseZipName = BuildBackupZipFileName(preview);
        string baseNameNoExt = Path.GetFileNameWithoutExtension(baseZipName);

        string masterDbPath = Path.Combine(fullTargetDir, $".lv_master_{Guid.NewGuid():N}.db.tmp");
        string? currentTmpZipPath = null;
        string? currentPartDbPath = null;

        var result = new VaultBackupResult
        {
            TargetFolder = fullTargetDir,
            OutputFormat = BackupOutputFormat.Zip
        };

        int totalFiles = preview.FilesToCopy.Count + totalParts;
        long totalBytes = preview.TotalBytes;
        int processedFiles = 0;
        long processedBytes = 0;

        try
        {
            // Tạo 1 bản snapshot nhất quán của vault.db trước để chia nhanh cho các phần
            progress?.Report(new VaultBackupProgress(
                0, totalFiles, 0, totalBytes,
                "data/vault.db", "Đang chuẩn bị bản sao cơ sở dữ liệu nhất quán..."));

            await Task.Run(() => _repo.BackupDatabaseTo(masterDbPath), ct).ConfigureAwait(false);

            for (int partIdx = 0; partIdx < totalParts; partIdx++)
            {
                ct.ThrowIfCancellationRequested();
                var batch = batches[partIdx];
                int partNum = partIdx + 1;
                string partFileName = totalParts == 1
                    ? baseZipName
                    : $"{baseNameNoExt}_part{partNum:D3}.zip";
                string finalZipPath = Path.Combine(fullTargetDir, partFileName);
                currentTmpZipPath = finalZipPath + ".lv_bak_tmp";

                string partLabel = totalParts > 1 ? $" (Phần {partNum}/{totalParts})" : string.Empty;

                using (var zipStream = new FileStream(currentTmpZipPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 128, useAsync: true))
                using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: false))
                {
                    foreach (var entry in batch.Entries)
                    {
                        ct.ThrowIfCancellationRequested();
                        string srcFull = _paths.ToFullPath(entry.RelativePosixPath);
                        if (!File.Exists(srcFull))
                        {
                            result.MissingSourceFiles++;
                            processedFiles++;
                            processedBytes += entry.ExpectedBytes;
                            continue;
                        }

                        var zipEntry = archive.CreateEntry(entry.RelativePosixPath, CompressionLevel.NoCompression);
                        await using (var srcStream = new FileStream(srcFull, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, FileOptions.SequentialScan | FileOptions.Asynchronous))
                        await using (var dstStream = zipEntry.Open())
                        {
                            await srcStream.CopyToAsync(dstStream, ct).ConfigureAwait(false);
                        }

                        result.FilesCopied++;
                        result.BytesCopied += entry.ExpectedBytes;
                        processedFiles++;
                        processedBytes += entry.ExpectedBytes;

                        progress?.Report(new VaultBackupProgress(
                            processedFiles, totalFiles, processedBytes, totalBytes,
                            entry.RelativePosixPath, $"Đang đóng gói ảnh & video vào .zip{partLabel}..."));
                    }

                    ct.ThrowIfCancellationRequested();
                    progress?.Report(new VaultBackupProgress(
                        processedFiles, totalFiles, processedBytes, totalBytes,
                        "data/vault.db", $"Đang thêm cơ sở dữ liệu vào .zip{partLabel}..."));

                    currentPartDbPath = Path.Combine(fullTargetDir, $".lv_partdb_{Guid.NewGuid():N}.db.tmp");
                    bool needsPrune = !preview.IsFullVault || totalParts > 1;
                    await Task.Run(() =>
                    {
                        File.Copy(masterDbPath, currentPartDbPath, overwrite: true);
                        if (needsPrune)
                            PruneBackupDatabaseToMediaIds(currentPartDbPath, batch.MediaIds);
                    }, ct).ConfigureAwait(false);

                    archive.CreateEntryFromFile(currentPartDbPath, "data/vault.db", CompressionLevel.Optimal);
                    TryDeleteFile(currentPartDbPath);
                    currentPartDbPath = null;

                    if (File.Exists(_paths.ConfigPath))
                        archive.CreateEntryFromFile(_paths.ConfigPath, "data/config.json", CompressionLevel.Optimal);

                    if (preview.IsFullVault && partNum == 1)
                    {
                        string inboxHist = Path.Combine(_paths.DataDirectory, "inbox_processed_zips.txt");
                        if (File.Exists(inboxHist))
                            archive.CreateEntryFromFile(inboxHist, "data/inbox_processed_zips.txt", CompressionLevel.Optimal);
                    }

                    var manifest = BuildManifest(preview);
                    manifest.BackupId = Guid.NewGuid().ToString("N");
                    manifest.MediaCount = batch.MediaIds.Count;
                    manifest.TotalBytes = batch.TotalBytes;
                    manifest.PartIndex = partNum;
                    manifest.TotalParts = totalParts;

                    string manifestJson = JsonSerializer.Serialize(manifest, BackupManifest.JsonOptions);
                    var manifestEntry = archive.CreateEntry("data/backup_manifest.json", CompressionLevel.Optimal);
                    await using (var ms = manifestEntry.Open())
                    await using (var writer = new StreamWriter(ms, new System.Text.UTF8Encoding(false)))
                    {
                        await writer.WriteAsync(manifestJson).ConfigureAwait(false);
                    }
                }

                File.Move(currentTmpZipPath, finalZipPath, overwrite: true);
                currentTmpZipPath = null;
                result.OutputZipPaths.Add(finalZipPath);
                result.OutputZipPath ??= finalZipPath;
                result.TotalBackupBytes += GetFileLengthSafe(finalZipPath, batch.TotalBytes);
                processedFiles++;
            }

            progress?.Report(new VaultBackupProgress(
                totalFiles, totalFiles, totalBytes, totalBytes,
                totalParts > 1 ? $"{totalParts} tệp .zip" : baseZipName,
                "Hoàn tất đóng gói .zip!"));
        }
        catch (OperationCanceledException)
        {
            result.WasCancelled = true;
            if (currentTmpZipPath is not null) TryDeleteFile(currentTmpZipPath);
        }
        catch
        {
            if (currentTmpZipPath is not null) TryDeleteFile(currentTmpZipPath);
            throw;
        }
        finally
        {
            TryDeleteFile(masterDbPath);
            if (currentPartDbPath is not null) TryDeleteFile(currentPartDbPath);
            result.Duration = sw.Elapsed;
        }

        return result;
    }

    private static void PruneBackupDatabaseToMediaIds(string backupDbPath, HashSet<long> keepIds)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = backupDbPath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        };

        using var conn = new SqliteConnection(builder.ToString());
        conn.Open();

        using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA foreign_keys = ON;";
            pragma.ExecuteNonQuery();
        }

        using var tx = conn.BeginTransaction();

        using (var createTemp = conn.CreateCommand())
        {
            createTemp.Transaction = tx;
            createTemp.CommandText = "CREATE TEMP TABLE _lv_keep_ids (id INTEGER PRIMARY KEY);";
            createTemp.ExecuteNonQuery();
        }

        using (var insertCmd = conn.CreateCommand())
        {
            insertCmd.Transaction = tx;
            insertCmd.CommandText = "INSERT INTO _lv_keep_ids(id) VALUES ($id);";
            var p = insertCmd.Parameters.Add("$id", SqliteType.Integer);
            foreach (long id in keepIds)
            {
                p.Value = id;
                insertCmd.ExecuteNonQuery();
            }
        }

        // Xóa dữ liệu FTS5 OCR của các mục nằm ngoài khoảng sao lưu
        try
        {
            using var delFts = conn.CreateCommand();
            delFts.Transaction = tx;
            delFts.CommandText = "DELETE FROM media_ocr_fts WHERE media_id NOT IN (SELECT id FROM _lv_keep_ids);";
            delFts.ExecuteNonQuery();
        }
        catch { }

        // Xóa media_items nằm ngoài khoảng sao lưu (CASCADE tự dọn album_media, media_faces, media_pets, duplicate_candidates, semantic embeddings)
        using (var delMedia = conn.CreateCommand())
        {
            delMedia.Transaction = tx;
            delMedia.CommandText = "DELETE FROM media_items WHERE id NOT IN (SELECT id FROM _lv_keep_ids);";
            delMedia.ExecuteNonQuery();
        }

        // Dọn các album / nhóm người / quyết định trùng lặp không còn mục nào trong bản sao lưu từng phần
        using (var cleanup = conn.CreateCommand())
        {
            cleanup.Transaction = tx;
            cleanup.CommandText = """
                DELETE FROM duplicate_decisions WHERE candidate_id NOT IN (SELECT id FROM duplicate_candidates);
                DELETE FROM albums WHERE id NOT IN (SELECT DISTINCT album_id FROM album_media);
                DELETE FROM people WHERE id NOT IN (SELECT DISTINCT person_id FROM media_faces WHERE person_id IS NOT NULL);
                DELETE FROM import_items;
                DELETE FROM import_jobs;
                DELETE FROM pending_takeout_metadata;
                """;
            cleanup.ExecuteNonQuery();
        }

        // Nếu bản gốc có các bảng Phone Sync, đồng bộ hóa phone_sources & xóa trạng thái hàng đợi tạm trên bản sao lưu từng phần
        var existingTables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var tblCmd = conn.CreateCommand())
        {
            tblCmd.Transaction = tx;
            tblCmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name LIKE 'phone%';";
            using var r = tblCmd.ExecuteReader();
            while (r.Read())
                existingTables.Add(r.GetString(0));
        }

        if (existingTables.Contains("phone_sources"))
        {
            string embeddedCheck = existingTables.Contains("phone_embedded")
                ? "OR hash IN (SELECT hash FROM phone_embedded)"
                : string.Empty;
            using var cleanSources = conn.CreateCommand();
            cleanSources.Transaction = tx;
            cleanSources.CommandText = $"""
                DELETE FROM phone_sources
                WHERE hash NOT IN (SELECT sha256 FROM media_items)
                  AND hash NOT IN (SELECT live_video_sha256 FROM media_items WHERE live_video_sha256 IS NOT NULL)
                  {embeddedCheck};
                """;
            cleanSources.ExecuteNonQuery();
        }

        foreach (string transientPhoneTable in new[] { "phone_inventory", "phone_moves", "phone_thumbs", "phone_queue" })
        {
            if (!existingTables.Contains(transientPhoneTable))
                continue;
            using var cleanTransient = conn.CreateCommand();
            cleanTransient.Transaction = tx;
            cleanTransient.CommandText = $"DELETE FROM {transientPhoneTable};";
            cleanTransient.ExecuteNonQuery();
        }

        tx.Commit();

        // Thu gọn DB bản sao cho nhẹ
        using (var vac = conn.CreateCommand())
        {
            vac.CommandText = "VACUUM;";
            vac.ExecuteNonQuery();
        }
    }

    private static async Task CopyFileStreamingAsync(string src, string dst, CancellationToken ct)
    {
        await using var input = new FileStream(
            src, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128,
            FileOptions.SequentialScan | FileOptions.Asynchronous);
        await using var output = new FileStream(
            dst, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 128,
            FileOptions.Asynchronous);
        await input.CopyToAsync(output, ct).ConfigureAwait(false);
        await output.FlushAsync(ct).ConfigureAwait(false);
    }

    private static long GetFileLengthSafe(string path, long fallback)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.Length : fallback;
        }
        catch
        {
            return fallback;
        }
    }

    private static void ClearReadOnlySafe(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch { }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                ClearReadOnlySafe(path);
                File.Delete(path);
            }
        }
        catch { }
    }

    public static BackupManifest BuildManifest(VaultBackupPreview preview)
    {
        var asmVer = typeof(VaultBackupService).Assembly.GetName().Version;
        string appVer = asmVer is not null
            ? $"{asmVer.Major}.{asmVer.Minor}.{Math.Max(0, asmVer.Build)}"
            : "0.5.0";

        return new BackupManifest
        {
            BackupId = Guid.NewGuid().ToString("N"),
            CreatedAtUtc = DateTime.UtcNow,
            AppVersion = appVer,
            SchemaVersion = SchemaMigrator.LatestSchemaVersion,
            Scope = preview.Request.Mode.ToString(),
            StartDateLocal = preview.StartLocal?.ToString("yyyy-MM-dd"),
            EndDateLocal = preview.EndLocal?.ToString("yyyy-MM-dd"),
            MediaCount = preview.TotalMediaCount,
            TotalBytes = preview.TotalBytes
        };
    }

    public static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024)
            return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
        if (bytes >= 1024L * 1024)
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        if (bytes >= 1024L)
            return $"{bytes / 1024.0:F0} KB";
        return $"{Math.Max(0, bytes)} B";
    }
}
