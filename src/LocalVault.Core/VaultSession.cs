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
    public ImportQueueService ImportQueue { get; }
    public TakeoutInboxWatcherService TakeoutInboxWatcher { get; }
    public DuplicateManagerService DuplicateManager { get; }
    public TrashCleanupService TrashCleanup { get; }
    public LocalAiScanService AiScanner { get; }
    public DocumentOcrService DocumentScanner { get; }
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
        ImportQueue = new ImportQueueService(ImportService, ConnectionFactory, Paths.QueueStatePath);
        TakeoutInboxWatcher = new TakeoutInboxWatcherService(Paths, Config, ImportQueue);
        DuplicateManager = new DuplicateManagerService(Paths, Repository, Thumbnails);
        TrashCleanup = new TrashCleanupService(Paths, Repository);
        AiScanner = new LocalAiScanService(Paths, Repository);
        DocumentScanner = new DocumentOcrService(Paths, Repository);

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
                var drive = new DriveInfo(root);
                if (drive.IsReady)
                {
                    stats.DriveTotalBytes = drive.TotalSize;
                    stats.DriveFreeBytes = drive.AvailableFreeSpace;
                }
            }
        }
        catch
        {
            // Bỏ qua nếu không đọc được thông tin phân vùng
        }

        stats.ThumbnailBytes = ComputeDirectorySizeSafe(Paths.ThumbnailsDirectory);
        stats.StagingBytes = ComputeDirectorySizeSafe(Paths.StagingDirectory);
        stats.DatabaseBytes = File.Exists(Paths.DatabasePath) ? new FileInfo(Paths.DatabasePath).Length : 0;

        return stats;
    }

    public string CreateManualBackup()
    {
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
        string dest = Path.Combine(Paths.BackupsDirectory, $"manual_backup_{stamp}.db");
        Repository.BackupDatabaseTo(dest);
        return dest;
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
