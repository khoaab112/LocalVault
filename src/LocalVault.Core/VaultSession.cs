using LocalVault.Core.AI;
using LocalVault.Core.Configuration;
using LocalVault.Core.Data;
using LocalVault.Core.Import;
using LocalVault.Core.Media;
using LocalVault.Core.Models;
using LocalVault.Core.Updates;

namespace LocalVault.Core;

/// <summary>
/// Quản lý vòng đời an toàn của một phiên làm việc với kho LocalVault:
/// Acquire Lock -> Ensure Schema -> Startup Crash Recovery -> Expose Services -> Flush WAL on Dispose.
/// </summary>
public sealed class VaultSession : IDisposable
{
    public VaultPaths Paths { get; }
    public VaultConfig Config { get; }
    public SqliteConnectionFactory ConnectionFactory { get; }
    public VaultRepository Repository { get; }
    public FfmpegLocator FfmpegLocator { get; }
    public MediaInspector MediaInspector { get; }
    public ThumbnailService Thumbnails { get; }
    public OfflineGeocoderService Geocoder { get; }
    public VaultImportService ImportService { get; }
    public DriveScannerService DriveScanner { get; }
    public ImportQueueService ImportQueue { get; }
    public TakeoutInboxWatcherService TakeoutInboxWatcher { get; }
    public DuplicateManagerService DuplicateManager { get; }
    public VaultIntegrityService IntegrityService { get; }
    public VaultBackupService BackupService { get; }
    public VaultRestoreService RestoreService { get; }
    public AppUpdateService UpdateService { get; }
    public TrashCleanupService TrashCleanup { get; }
    public LocalAiScanService AiScanner { get; }
    public DocumentOcrService DocumentScanner { get; }
    public SiglipSemanticSearchService SemanticSearch { get; }
    public RecoveryReport StartupRecoveryReport { get; }

    private readonly VaultLock _vaultLock;
    private bool _disposed;
    private int _activeUiThumbnailLoads;
    private int _activeViewerMediaOps;
    private volatile bool _isViewerVideoPlaying;

    public bool IsUiLoadingThumbnails => Volatile.Read(ref _activeUiThumbnailLoads) > 0;
    public bool IsViewerMediaActive => Volatile.Read(ref _activeViewerMediaOps) > 0 || _isViewerVideoPlaying;
    /// <summary>True khi UI đang tải thumbnail lưới, tải ảnh nét/Live Photo, hoặc đang đệm/phát video -> các luồng AI/OCR/Semantic tự nhường đầu từ HDD.</summary>
    public bool IsUiBusyWithDisk => IsUiLoadingThumbnails || IsViewerMediaActive;
    /// <summary>True khi người dùng đang chơi game hoặc mở ứng dụng toàn màn hình khác -> tự động tạm dừng quét AI/OCR/Semantic để trả 100% GPU &amp; CPU.</summary>
    public bool IsFullscreenAppActive => FullscreenGameDetector.IsExternalFullscreenActive();
    public bool ShouldYieldBackgroundAi => IsUiBusyWithDisk || IsFullscreenAppActive;

    public void BeginUiThumbnailLoad() => Interlocked.Increment(ref _activeUiThumbnailLoads);
    public void EndUiThumbnailLoad() => Interlocked.Decrement(ref _activeUiThumbnailLoads);
    public void BeginViewerMediaLoad() => Interlocked.Increment(ref _activeViewerMediaOps);
    public void EndViewerMediaLoad() => Interlocked.Decrement(ref _activeViewerMediaOps);
    public void SetViewerVideoPlaying(bool playing) => _isViewerVideoPlaying = playing;

    private VaultSession(VaultPaths paths, VaultLock vaultLock)
    {
        Paths = paths;
        _vaultLock = vaultLock;

        Paths.EnsureDirectoriesExist();
        Config = VaultConfig.Load(Paths.ConfigPath);

        ConnectionFactory = new SqliteConnectionFactory(Paths.DatabasePath);
        SchemaMigrator.EnsureSchema(ConnectionFactory, Paths.BackupsDirectory);

        Repository = new VaultRepository(ConnectionFactory);
        FfmpegLocator = new FfmpegLocator(Paths);
        MediaInspector = new MediaInspector(FfmpegLocator);
        Thumbnails = new ThumbnailService(Paths, FfmpegLocator);
        Geocoder = new OfflineGeocoderService(Paths.GeoDatabasePath);
        ImportService = new VaultImportService(Paths, Config, Repository, MediaInspector, Thumbnails, Geocoder);
        DriveScanner = new DriveScannerService(Paths, Config, Repository);
        ImportQueue = new ImportQueueService(ImportService, ConnectionFactory, Paths.QueueStatePath);
        TakeoutInboxWatcher = new TakeoutInboxWatcherService(Paths, Config, ImportQueue, Repository);
        DuplicateManager = new DuplicateManagerService(Paths, Repository, Thumbnails, Config);
        IntegrityService = new VaultIntegrityService(Paths, Repository);
        BackupService = new VaultBackupService(Paths, Repository);
        RestoreService = new VaultRestoreService(Paths, ConnectionFactory, Repository, Config);
        UpdateService = new AppUpdateService(Paths, Config);
        TrashCleanup = new TrashCleanupService(Paths, Repository, Config);
        AiScanner = new LocalAiScanService(Paths, Repository, () => ShouldYieldBackgroundAi);
        DocumentScanner = new DocumentOcrService(Paths, Repository, () => ShouldYieldBackgroundAi);
        SemanticSearch = new SiglipSemanticSearchService(Paths, Repository, () => ShouldYieldBackgroundAi);

        var recovery = new StartupRecoveryService(Paths, Repository);
        StartupRecoveryReport = recovery.RunReconciliation();

        // v1.0.0: Lùi rà soát Live Photo & địa danh offline 12 giây để nhường 100% I/O đĩa lúc cold start cho Thư viện!
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(12_000).ConfigureAwait(false); } catch { return; }
            if (_disposed) return;
            try
            {
                var liveBackfill = new LivePhotoBackfillService(Paths, Repository);
                liveBackfill.RunForUnindexedLegacyItems();
            }
            catch { }

            if (_disposed) return;
            try
            {
                string markerPath = Path.Combine(Paths.DataDirectory, ".geo_places_v2");
                Geocoder.EnsureUpToDate(Repository, markerPath);
            }
            catch { }

            if (_disposed) return;
            try
            {
                CleanupOrphanTempFiles(aggressive: false);
            }
            catch { }
        });
    }

    public static VaultSession Open(string vaultRoot)
    {
        var paths = new VaultPaths(vaultRoot);
        paths.EnsureDirectoriesExist();
        var vaultLock = VaultLock.Acquire(paths.LockFilePath);
        try
        {
            return new VaultSession(paths, vaultLock);
        }
        catch
        {
            vaultLock.Dispose();
            throw;
        }
    }

    private sealed record CachedDiskFolderSizes(
        long ThumbnailBytes,
        long StagingBytes,
        long AppOtherBytes,
        long LiveCompanionActiveBytes,
        long LiveCompanionTrashBytes,
        DateTime ComputedAtUtc);

    private volatile CachedDiskFolderSizes? _cachedDiskSizes;

    public bool HasCachedDiskStorageSizes => _cachedDiskSizes is not null;

    public void InvalidateStorageStatsCache() => _cachedDiskSizes = null;

    /// <summary>
    /// Trả về tức thì (&lt; 20 ms) thống kê dung lượng từ SQLite + DriveInfo (kết hợp cache thư mục nếu đã tính trước đó),
    /// không quét đệ quy ổ cứng cơ để giao diện Quản lý dung lượng hiện ngay lập tức.
    /// </summary>
    public VaultStorageStats GetStorageStatsFast()
    {
        var stats = Repository.GetSummaryCounts();
        PopulateDriveInfoSafe(stats);
        stats.DatabaseBytes = GetDatabaseTotalBytes();

        var cached = _cachedDiskSizes;
        if (cached is not null)
        {
            stats.LivePhotoBytes += cached.LiveCompanionActiveBytes;
            stats.MediaBytes += cached.LiveCompanionActiveBytes;
            stats.TrashBytes += cached.LiveCompanionTrashBytes;
            stats.ThumbnailBytes = cached.ThumbnailBytes;
            stats.StagingBytes = cached.StagingBytes;
            stats.AppBytes = cached.AppOtherBytes + stats.DatabaseBytes + cached.ThumbnailBytes + cached.StagingBytes;
        }

        long driveUsed = Math.Max(0, stats.DriveTotalBytes - stats.DriveFreeBytes);
        long accounted = stats.VideoBytes + stats.PhotoBytes + stats.LivePhotoBytes + stats.AppBytes;
        stats.OtherDriveBytes = Math.Max(0, driveUsed - accounted);
        return stats;
    }

    public VaultStorageStats GetStorageStats(bool forceDiskRescan = false)
    {
        if (!forceDiskRescan && _cachedDiskSizes is not null)
            return GetStorageStatsFast();

        var stats = Repository.GetSummaryCounts();
        PopulateDriveInfoSafe(stats);

        long liveActiveExtra = 0;
        long liveTrashExtra = 0;

        // Cộng thêm dung lượng video đi kèm của Apple Live Photo (.mov)
        try
        {
            foreach (var (relPath, isTrashed) in Repository.GetLiveCompanionVideoPaths())
            {
                try
                {
                    string full = Paths.ToFullPath(relPath);
                    if (File.Exists(full))
                    {
                        long len = new FileInfo(full).Length;
                        if (isTrashed)
                        {
                            liveTrashExtra += len;
                            stats.TrashBytes += len;
                        }
                        else
                        {
                            liveActiveExtra += len;
                            stats.LivePhotoBytes += len;
                            stats.MediaBytes += len;
                        }
                    }
                }
                catch { }
            }
        }
        catch { }

        stats.ThumbnailBytes = ComputeDirectorySizeSafe(Paths.ThumbnailsDirectory);
        stats.StagingBytes = ComputeDirectorySizeSafe(Paths.StagingDirectory);
        stats.DatabaseBytes = GetDatabaseTotalBytes();

        // Tính tổng dung lượng ứng dụng & dữ liệu hệ thống (app, models, data, thumbnails, staging, backups, logs, launcher)
        long appOther =
            ComputeDirectorySizeSafe(Paths.AppDirectory) +
            ComputeDirectorySizeSafe(Paths.ModelsDirectory) +
            ComputeDirectorySizeSafe(Paths.BackupsDirectory) +
            ComputeDirectorySizeSafe(Paths.LogsDirectory);

        try
        {
            string launcherPath = Path.Combine(Paths.VaultRoot, "LocalVault.exe");
            if (File.Exists(launcherPath))
                appOther += new FileInfo(launcherPath).Length;
        }
        catch { }

        _cachedDiskSizes = new CachedDiskFolderSizes(
            ThumbnailBytes: stats.ThumbnailBytes,
            StagingBytes: stats.StagingBytes,
            AppOtherBytes: appOther,
            LiveCompanionActiveBytes: liveActiveExtra,
            LiveCompanionTrashBytes: liveTrashExtra,
            ComputedAtUtc: DateTime.UtcNow);

        stats.AppBytes = appOther + stats.DatabaseBytes + stats.ThumbnailBytes + stats.StagingBytes;

        long driveUsed = Math.Max(0, stats.DriveTotalBytes - stats.DriveFreeBytes);
        long accounted = stats.VideoBytes + stats.PhotoBytes + stats.LivePhotoBytes + stats.AppBytes;
        stats.OtherDriveBytes = Math.Max(0, driveUsed - accounted);

        return stats;
    }

    private void PopulateDriveInfoSafe(VaultStorageStats stats)
    {
        try
        {
            string? root = Path.GetPathRoot(Paths.VaultRoot);
            if (!string.IsNullOrEmpty(root))
            {
                stats.DriveRoot = root;
                var drive = new DriveInfo(root);
                stats.DriveType = drive.DriveType;
                if (drive.IsReady)
                {
                    stats.IsDriveReady = true;
                    stats.DriveFormat = drive.DriveFormat;
                    stats.DriveTotalBytes = drive.TotalSize;
                    stats.DriveFreeBytes = drive.AvailableFreeSpace;
                }
            }
        }
        catch
        {
            // Bỏ qua nếu không đọc được thông tin phân vùng
        }
    }

    public (long SizeBeforeBytes, long SizeAfterBytes, int Deleted, int Failed, long BackupBytes) OptimizeDatabase()
    {
        long before = GetDatabaseTotalBytes();
        Repository.VacuumDatabase();
        long after = GetDatabaseTotalBytes();
        var cleanup = VaultRepository.TrimUpgradeBackups(Paths.BackupsDirectory);
        return (before, after, cleanup.Deleted, cleanup.Failed, cleanup.Bytes);
    }

    /// <summary>
    /// Dọn các tệp tạm / staging mồ côi không còn sử dụng (staging/phone/*.part, usb-read, *.damaged, staging/temp, pre_upgrade_*.tmp).
    /// Tuyệt đối giữ nguyên .nomedia và không xóa tệp vừa được ghi trong vòng 2 phút để tránh đụng phiên đang chạy.
    /// </summary>
    public (int DeletedFiles, int FailedFiles, long FreedBytes) CleanupOrphanTempFiles(bool aggressive)
    {
        int deleted = 0, failed = 0;
        long freed = 0;
        DateTime now = DateTime.UtcNow;

        void TryDeleteFile(string filePath, TimeSpan minAge)
        {
            try
            {
                var fi = new FileInfo(filePath);
                if (!fi.Exists) return;
                if (fi.Name.Equals(".nomedia", StringComparison.OrdinalIgnoreCase)) return;
                if (now - fi.LastWriteTimeUtc < minAge) return;
                long len = fi.Length;
                if (fi.IsReadOnly) fi.IsReadOnly = false;
                fi.Delete();
                deleted++;
                freed += len;
            }
            catch
            {
                failed++;
            }
        }

        string phoneStaging = Path.Combine(Paths.StagingDirectory, "phone");
        if (Directory.Exists(phoneStaging))
        {
            TimeSpan partAge = aggressive ? TimeSpan.FromMinutes(2) : TimeSpan.FromDays(7);
            foreach (string f in Directory.EnumerateFiles(phoneStaging, "*.part", SearchOption.TopDirectoryOnly))
                TryDeleteFile(f, partAge);

            TimeSpan damagedAge = aggressive ? TimeSpan.Zero : TimeSpan.FromDays(30);
            foreach (string f in Directory.EnumerateFiles(phoneStaging, "*.damaged", SearchOption.TopDirectoryOnly))
                TryDeleteFile(f, damagedAge);

            string usbReadDir = Path.Combine(phoneStaging, "usb-read");
            if (Directory.Exists(usbReadDir))
            {
                TimeSpan usbAge = aggressive ? TimeSpan.FromMinutes(2) : TimeSpan.FromHours(1);
                foreach (string f in Directory.EnumerateFiles(usbReadDir, "*", SearchOption.TopDirectoryOnly))
                    TryDeleteFile(f, usbAge);
            }
        }

        if (Directory.Exists(Paths.StagingTempDirectory))
        {
            TimeSpan tempAge = aggressive ? TimeSpan.FromMinutes(2) : TimeSpan.FromHours(24);
            foreach (string f in Directory.EnumerateFiles(Paths.StagingTempDirectory, "*", SearchOption.AllDirectories))
                TryDeleteFile(f, tempAge);
            foreach (string dir in Directory.EnumerateDirectories(Paths.StagingTempDirectory, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(dir).Any()
                        && now - Directory.GetLastWriteTimeUtc(dir) >= tempAge)
                        Directory.Delete(dir, recursive: false);
                }
                catch { }
            }
        }

        if (Directory.Exists(Paths.BackupsDirectory))
        {
            TimeSpan tmpBackupAge = aggressive ? TimeSpan.Zero : TimeSpan.FromHours(1);
            foreach (string f in Directory.EnumerateFiles(Paths.BackupsDirectory, "pre_upgrade_*.tmp", SearchOption.TopDirectoryOnly))
                TryDeleteFile(f, tmpBackupAge);
        }

        return (deleted, failed, freed);
    }

    private long GetDatabaseTotalBytes()
    {
        long total = 0;
        foreach (string path in new[]
        {
            Paths.DatabasePath,
            Paths.DatabasePath + "-wal",
            Paths.DatabasePath + "-shm"
        })
        {
            try
            {
                if (File.Exists(path))
                    total += new FileInfo(path).Length;
            }
            catch { }
        }
        return total;
    }

    /// <summary>
    /// Xuất bản gốc của một mục media ra đường dẫn đích.
    /// Với Apple Live Photo có tệp video đi kèm (.mov/.mp4), tự động xuất cả cặp ảnh + video cùng tên gốc,
    /// tuyệt đối không ghi đè tệp video cùng tên đã có sẵn ngoài ý muốn (DATA-003), và hoàn tác sạch nếu nửa cặp lỗi.
    /// </summary>
    public (string PrimaryDestPath, string? LiveVideoDestPath) ExportMediaItem(
        MediaItem item,
        string primaryDestFullPath,
        bool overwrite = false,
        bool overwriteCompanion = false,
        bool exportSidecarJson = false)
    {
        string primarySrc = Paths.ToFullPath(item.RelativePath);
        if (!File.Exists(primarySrc))
            throw new FileNotFoundException($"Không tìm thấy tệp gốc trong kho: {item.RelativePath}", primarySrc);

        if (!overwrite && File.Exists(primaryDestFullPath))
            throw new IOException($"Tệp đích đã tồn tại: {primaryDestFullPath}");

        string? liveSrc = null;
        string? liveDest = null;
        if (!string.IsNullOrWhiteSpace(item.LiveVideoRelativePath))
        {
            liveSrc = Paths.ToFullPath(item.LiveVideoRelativePath);
            if (!File.Exists(liveSrc))
                throw new FileNotFoundException($"Thiếu tệp video đi kèm của Live Photo: {item.LiveVideoRelativePath}", liveSrc);

            string destDir = Path.GetDirectoryName(primaryDestFullPath) ?? string.Empty;
            string destStem = Path.GetFileNameWithoutExtension(primaryDestFullPath);
            string liveExt = Path.GetExtension(liveSrc);
            if (string.IsNullOrWhiteSpace(liveExt))
                liveExt = ".mov";
            liveDest = Path.Combine(destDir, $"{destStem}{liveExt}");

            if (!overwriteCompanion && File.Exists(liveDest))
            {
                throw new IOException(
                    $"Tệp video đi kèm '{Path.GetFileName(liveDest)}' đã tồn tại ở thư mục đích; đã chặn xuất để không ghi đè video có sẵn.");
            }
        }

        string? parentDir = Path.GetDirectoryName(primaryDestFullPath);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        // IO-02 & IO-04: Chuẩn bị cả cặp (+ sidecar JSON nếu chọn) ra tệp tạm và xác minh SHA-256 trước khi động vào tệp đích!
        // Nếu tệp nguồn bị khóa, hỏng bit-rot, hoặc move bước 2 lỗi -> tự hoàn tác bản gốc ở đích cũ.
        string token = Guid.NewGuid().ToString("N");
        string tmpPrimary = $"{primaryDestFullPath}.{token}.lv_export_tmp";
        string? tmpLive = liveDest is not null ? $"{liveDest}.{token}.lv_export_tmp" : null;
        string? backupPrimary = null;
        string? sidecarDest = exportSidecarJson ? $"{primaryDestFullPath}.json" : null;
        string? tmpSidecar = sidecarDest is not null ? $"{sidecarDest}.{token}.lv_export_tmp" : null;
        bool movedPrimary = false;

        try
        {
            File.Copy(primarySrc, tmpPrimary, overwrite: true);
            ClearReadOnlySafe(tmpPrimary);

            if (!string.IsNullOrWhiteSpace(item.Sha256))
            {
                string actualPrimarySha = Media.Sha256Hasher.ComputeFileHashAsync(tmpPrimary).GetAwaiter().GetResult();
                if (!string.Equals(actualPrimarySha, item.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException($"Tệp gốc trong kho không khớp SHA-256 ({item.OriginalFileName}); đã hủy xuất để không bàn giao tệp hỏng.");
            }

            if (liveSrc is not null && tmpLive is not null)
            {
                File.Copy(liveSrc, tmpLive, overwrite: true);
                ClearReadOnlySafe(tmpLive);

                if (!string.IsNullOrWhiteSpace(item.LiveVideoSha256))
                {
                    string actualLiveSha = Media.Sha256Hasher.ComputeFileHashAsync(tmpLive).GetAwaiter().GetResult();
                    if (!string.Equals(actualLiveSha, item.LiveVideoSha256, StringComparison.OrdinalIgnoreCase))
                        throw new IOException($"Video đi kèm Live Photo không khớp SHA-256 ({item.OriginalFileName}); đã hủy xuất để không bàn giao tệp hỏng.");
                }
            }

            if (tmpSidecar is not null)
            {
                string json = BuildSidecarJsonForExport(item);
                File.WriteAllText(tmpSidecar, json);
            }

            if (overwrite && File.Exists(primaryDestFullPath))
            {
                backupPrimary = $"{primaryDestFullPath}.{token}.lv_export_bak";
                File.Copy(primaryDestFullPath, backupPrimary, overwrite: true);
            }

            File.Move(tmpPrimary, primaryDestFullPath, overwrite);
            tmpPrimary = string.Empty;
            movedPrimary = true;

            if (tmpLive is not null && liveDest is not null)
            {
                File.Move(tmpLive, liveDest, overwriteCompanion);
                tmpLive = null;
            }

            if (tmpSidecar is not null && sidecarDest is not null)
            {
                File.Move(tmpSidecar, sidecarDest, overwrite: true);
                tmpSidecar = null;
            }
        }
        catch
        {
            if (movedPrimary && !string.IsNullOrEmpty(backupPrimary) && File.Exists(backupPrimary))
            {
                try { ClearReadOnlySafe(primaryDestFullPath); File.Move(backupPrimary, primaryDestFullPath, overwrite: true); backupPrimary = null; } catch { }
            }
            else if (movedPrimary && File.Exists(primaryDestFullPath) && string.IsNullOrEmpty(backupPrimary))
            {
                try { ClearReadOnlySafe(primaryDestFullPath); File.Delete(primaryDestFullPath); } catch { }
            }
            throw;
        }
        finally
        {
            if (!string.IsNullOrEmpty(tmpPrimary) && File.Exists(tmpPrimary))
            {
                try { ClearReadOnlySafe(tmpPrimary); File.Delete(tmpPrimary); } catch { }
            }
            if (!string.IsNullOrEmpty(tmpLive) && File.Exists(tmpLive))
            {
                try { ClearReadOnlySafe(tmpLive); File.Delete(tmpLive); } catch { }
            }
            if (!string.IsNullOrEmpty(tmpSidecar) && File.Exists(tmpSidecar))
            {
                try { ClearReadOnlySafe(tmpSidecar); File.Delete(tmpSidecar); } catch { }
            }
            if (!string.IsNullOrEmpty(backupPrimary) && File.Exists(backupPrimary))
            {
                try { ClearReadOnlySafe(backupPrimary); File.Delete(backupPrimary); } catch { }
            }
        }

        return (primaryDestFullPath, liveDest);
    }

    private static string BuildSidecarJsonForExport(MediaItem item)
    {
        if (!string.IsNullOrWhiteSpace(item.RawTakeoutJson))
            return item.RawTakeoutJson;

        long? unixTs = item.DateTakenUtc.HasValue
            ? new DateTimeOffset(DateTime.SpecifyKind(item.DateTakenUtc.Value, DateTimeKind.Utc)).ToUnixTimeSeconds()
            : null;

        var payload = new Dictionary<string, object?>
        {
            ["title"] = item.OriginalFileName,
            ["description"] = item.Description ?? string.Empty,
            ["favorited"] = item.IsFavorite,
            ["archived"] = item.IsArchived,
            ["trashed"] = item.TrashedAtUtc.HasValue
        };

        if (unixTs.HasValue)
        {
            payload["photoTakenTime"] = new Dictionary<string, object?>
            {
                ["timestamp"] = unixTs.Value.ToString()
            };
        }

        if (item.Latitude.HasValue && item.Longitude.HasValue)
        {
            payload["geoData"] = new Dictionary<string, object?>
            {
                ["latitude"] = item.Latitude.Value,
                ["longitude"] = item.Longitude.Value
            };
        }

        return System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    private static void ClearReadOnlySafe(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch { }
    }

    public void SaveConfig() => Config.Save(Paths.ConfigPath);

    private static long ComputeDirectorySizeSafe(string dir)
    {
        if (!Directory.Exists(dir))
            return 0;

        long total = 0;
        try
        {
            // Dùng DirectoryInfo.EnumerateFiles để đọc Length trực tiếp từ WIN32_FIND_DATA (nhanh hơn 5-10x trên HDD cơ)
            var opts = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                ReturnSpecialDirectories = false
            };
            foreach (var fi in new DirectoryInfo(dir).EnumerateFiles("*", opts))
            {
                try { total += fi.Length; } catch { }
            }
        }
        catch { }

        return total;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            TakeoutInboxWatcher.Dispose();
            DocumentScanner.Dispose();
            SemanticSearch.Dispose();
            AiScanner.Dispose();
            ImportQueue.Dispose();
            ConnectionFactory.CheckpointAndFlush();
            SqliteConnectionFactory.ClearAllPools();
        }
        catch
        {
            // Bỏ qua lỗi khi ổ cứng đã bị rút nóng
        }
        finally
        {
            _vaultLock.Dispose();
        }
    }
}
