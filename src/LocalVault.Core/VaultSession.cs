using LocalVault.Core.AI;
using LocalVault.Core.Configuration;
using LocalVault.Core.Data;
using LocalVault.Core.Import;
using LocalVault.Core.Media;
using LocalVault.Core.Models;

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
    public TrashCleanupService TrashCleanup { get; }
    public LocalAiScanService AiScanner { get; }
    public DocumentOcrService DocumentScanner { get; }
    public SiglipSemanticSearchService SemanticSearch { get; }
    public RecoveryReport StartupRecoveryReport { get; }

    private readonly VaultLock _vaultLock;
    private bool _disposed;

    private VaultSession(VaultPaths paths, VaultLock vaultLock)
    {
        Paths = paths;
        _vaultLock = vaultLock;

        Paths.EnsureDirectoriesExist();
        Config = VaultConfig.Load(Paths.ConfigPath);

        ConnectionFactory = new SqliteConnectionFactory(Paths.DatabasePath);
        SchemaMigrator.EnsureSchema(ConnectionFactory);

        Repository = new VaultRepository(ConnectionFactory);
        FfmpegLocator = new FfmpegLocator(Paths);
        MediaInspector = new MediaInspector(FfmpegLocator);
        Thumbnails = new ThumbnailService(Paths, FfmpegLocator);
        Geocoder = new OfflineGeocoderService(Paths.GeoDatabasePath);
        ImportService = new VaultImportService(Paths, Config, Repository, MediaInspector, Thumbnails, Geocoder);
        DriveScanner = new DriveScannerService(Paths, Config, Repository);
        ImportQueue = new ImportQueueService(ImportService, ConnectionFactory, Paths.QueueStatePath);
        TakeoutInboxWatcher = new TakeoutInboxWatcherService(Paths, Config, ImportQueue, Repository);
        DuplicateManager = new DuplicateManagerService(Paths, Repository, Thumbnails);
        IntegrityService = new VaultIntegrityService(Paths, Repository);
        TrashCleanup = new TrashCleanupService(Paths, Repository);
        AiScanner = new LocalAiScanService(Paths, Repository);
        DocumentScanner = new DocumentOcrService(Paths, Repository);
        SemanticSearch = new SiglipSemanticSearchService(Paths, Repository);

        var recovery = new StartupRecoveryService(Paths, Repository);
        StartupRecoveryReport = recovery.RunReconciliation();

        // Tự động nhận diện & ghép cặp Live Photo cho dữ liệu đã nhập từ các phiên bản trước (chạy 1 lần cho mục chưa có live_pair_key)
        var liveBackfill = new LivePhotoBackfillService(Paths, Repository);
        liveBackfill.RunForUnindexedLegacyItems();

        // Tự động phân giải tên địa danh offline (tự nâng cấp lại 1 lần nếu vừa cập nhật places.tsv.gz lên v2)
        _ = Task.Run(() =>
        {
            try
            {
                string markerPath = Path.Combine(Paths.DataDirectory, ".geo_places_v2");
                Geocoder.EnsureUpToDate(Repository, markerPath);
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

    public VaultStorageStats GetStorageStats()
    {
        var stats = Repository.GetSummaryCounts();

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
                            stats.TrashBytes += len;
                        }
                        else
                        {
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
        long appTotal =
            ComputeDirectorySizeSafe(Paths.AppDirectory) +
            ComputeDirectorySizeSafe(Paths.ModelsDirectory) +
            ComputeDirectorySizeSafe(Paths.DataDirectory) +
            stats.ThumbnailBytes +
            stats.StagingBytes +
            ComputeDirectorySizeSafe(Paths.BackupsDirectory) +
            ComputeDirectorySizeSafe(Paths.LogsDirectory);

        try
        {
            string launcherPath = Path.Combine(Paths.VaultRoot, "LocalVault.exe");
            if (File.Exists(launcherPath))
                appTotal += new FileInfo(launcherPath).Length;
        }
        catch { }

        stats.AppBytes = appTotal;

        long driveUsed = Math.Max(0, stats.DriveTotalBytes - stats.DriveFreeBytes);
        long accounted = stats.VideoBytes + stats.PhotoBytes + stats.LivePhotoBytes + stats.AppBytes;
        stats.OtherDriveBytes = Math.Max(0, driveUsed - accounted);

        return stats;
    }

    public (long SizeBeforeBytes, long SizeAfterBytes) OptimizeDatabase()
    {
        long before = GetDatabaseTotalBytes();
        Repository.VacuumDatabase();
        long after = GetDatabaseTotalBytes();
        return (before, after);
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

    public string CreateManualBackup()
    {
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        string dest = Path.Combine(Paths.BackupsDirectory, $"manual_backup_{stamp}.db");
        Repository.BackupDatabaseTo(dest);
        return dest;
    }

    public string ExportBackupToFolder(string targetFolder)
    {
        if (string.IsNullOrWhiteSpace(targetFolder))
            throw new ArgumentException("Thư mục đích không được để trống.", nameof(targetFolder));

        Directory.CreateDirectory(targetFolder);
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        string dest = Path.Combine(targetFolder, $"LocalVault_backup_{stamp}.db");
        Repository.BackupDatabaseTo(dest);
        return dest;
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
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                try { total += new FileInfo(file).Length; } catch { }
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
