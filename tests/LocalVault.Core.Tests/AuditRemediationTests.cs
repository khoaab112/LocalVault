using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using ImageMagick;
using LocalVault.Core.Data;
using LocalVault.Core.Import;
using LocalVault.Core.Media;
using LocalVault.Core.Models;
using LocalVault.Core.Sync;
using Xunit;

namespace LocalVault.Core.Tests;

public sealed class AuditRemediationTests : IDisposable
{
    private readonly string _root;

    public AuditRemediationTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "LocalVault_AuditFix_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            SqliteConnectionFactory.ClearAllPools();
            if (Directory.Exists(_root))
            {
                foreach (string f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_root, recursive: true);
            }
        }
        catch { }
    }

    private VaultSession OpenVault(string name)
    {
        string dir = Path.Combine(_root, name);
        return VaultSession.Open(dir);
    }

    private static byte[] MakeSampleJpegBytes(MagickColor color)
    {
        using var img = new MagickImage(color, 64, 48);
        img.Format = MagickFormat.Jpeg;
        return img.ToByteArray();
    }

    [Fact]
    public void LV002_StartupRecovery_DoesNotDeleteCommittedLivePhotoCompanionVideo()
    {
        using var session = OpenVault("lv002");

        string photoRel = "media/2026/Q4/20261225_080000_aaaaaaaa.heic";
        string videoRel = "media/2026/Q4/20261225_080000_bbbbbbbb.mov";
        string photoFull = session.Paths.ToFullPath(photoRel);
        string videoFull = session.Paths.ToFullPath(videoRel);
        Directory.CreateDirectory(Path.GetDirectoryName(photoFull)!);
        File.WriteAllBytes(photoFull, [1, 2, 3, 4]);
        File.WriteAllBytes(videoFull, [5, 6, 7, 8, 9]);

        var item = new MediaItem
        {
            Sha256 = new string('a', 64),
            RelativePath = photoRel,
            OriginalFileName = "IMG_0001.HEIC",
            Extension = ".heic",
            FileSize = 4,
            MediaType = MediaKind.LivePhoto,
            LiveVideoRelativePath = videoRel,
            LiveVideoSha256 = new string('b', 64),
            LiveVideoFileSize = 5,
            DateTakenUtc = DateTime.UtcNow,
            ImportedAtUtc = DateTime.UtcNow
        };
        session.Repository.InsertMedia(item);

        // Simulate a crash right after moving companion video into vault and pairing it,
        // before marking its import_item Committed.
        long jobId = session.Repository.CreateImportJob("folder", "C:\\test", 1);
        long importItemId = session.Repository.CreateImportItem(jobId, "C:\\test\\IMG_0001.MOV", ImportItemState.Pending);
        session.Repository.UpdateImportItemState(importItemId, ImportItemState.MovedToVault, targetRelativePath: videoRel);

        Assert.True(session.Repository.MediaExistsByRelativePath(videoRel));

        var recovery = new StartupRecoveryService(session.Paths, session.Repository);
        var report = recovery.RunReconciliation();

        Assert.True(File.Exists(videoFull));
        Assert.Equal(1, report.RecoveredOrphanedRecords);
    }

    [Fact]
    public void LV003_DeleteMediaRecordPermanently_RequireTrashed_RefusesRestoredItem()
    {
        using var session = OpenVault("lv003");
        string rel = "media/2026/Q4/active_photo.jpg";
        string full = session.Paths.ToFullPath(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, [10, 20, 30]);

        long id = session.Repository.InsertMedia(new MediaItem
        {
            Sha256 = new string('c', 64),
            RelativePath = rel,
            OriginalFileName = "active_photo.jpg",
            Extension = ".jpg",
            FileSize = 3,
            MediaType = MediaKind.Image,
            DateTakenUtc = DateTime.UtcNow,
            ImportedAtUtc = DateTime.UtcNow
        });

        // Active (restored) item MUST NOT be deleted when requireTrashed: true
        bool deletedWhileActive = session.Repository.DeleteMediaRecordPermanently(id, requireTrashed: true);
        Assert.False(deletedWhileActive);
        Assert.NotNull(session.Repository.GetMediaById(id));

        // Once trashed, requireTrashed: true succeeds
        session.Repository.MoveToTrash(id);
        bool deletedWhileTrashed = session.Repository.DeleteMediaRecordPermanently(id, requireTrashed: true);
        Assert.True(deletedWhileTrashed);
        Assert.Null(session.Repository.GetMediaById(id));
    }

    [Fact]
    public void LV010_V13IndexesExist_And_FindActiveBySha256_MatchesLiveVideoSha256()
    {
        using var session = OpenVault("lv010");
        Assert.True(SchemaMigrator.LatestSchemaVersion >= 13);

        using (var conn = session.ConnectionFactory.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index';";
            var indexes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                indexes.Add(reader.GetString(0));

            Assert.Contains("idx_media_live_video_sha256", indexes);
            Assert.Contains("idx_media_live_video_path", indexes);
            Assert.Contains("idx_album_media_media_id", indexes);
        }

        string photoSha = new string('1', 64);
        string videoSha = new string('2', 64);
        long id = session.Repository.InsertMedia(new MediaItem
        {
            Sha256 = photoSha,
            RelativePath = "media/2026/Q4/p.heic",
            OriginalFileName = "p.heic",
            Extension = ".heic",
            FileSize = 100,
            MediaType = MediaKind.LivePhoto,
            LiveVideoRelativePath = "media/2026/Q4/p.mov",
            LiveVideoSha256 = videoSha,
            LiveVideoFileSize = 200,
            DateTakenUtc = DateTime.UtcNow,
            ImportedAtUtc = DateTime.UtcNow
        });

        Assert.Equal(id, session.Repository.FindActiveBySha256(photoSha)?.Id);
        Assert.Equal(id, session.Repository.FindActiveBySha256(videoSha)?.Id);
    }

    [Fact]
    public void LV012_PendingDuplicatesBatchAndSummaryCounts_RespectLockedExclusion()
    {
        using var session = OpenVault("lv012");

        long activeId = session.Repository.InsertMedia(new MediaItem
        {
            Sha256 = new string('d', 64),
            RelativePath = "media/2026/Q4/dup_base.jpg",
            OriginalFileName = "dup_base.jpg",
            Extension = ".jpg",
            FileSize = 50,
            MediaType = MediaKind.Image,
            DateTakenUtc = DateTime.UtcNow,
            ImportedAtUtc = DateTime.UtcNow
        });

        session.Repository.InsertDuplicateCandidate(new DuplicateCandidate
        {
            ExistingMediaId = activeId,
            IncomingSourceDisplay = "C:\\incoming\\dup_copy.jpg",
            IncomingOriginalName = "dup_copy.jpg",
            IncomingSha256 = new string('d', 64),
            IncomingFileSize = 50,
            MatchType = DuplicateMatchType.ExactSha256,
            SimilarityPercent = 100.0,
            DetectedAtUtc = DateTime.UtcNow
        });

        var pending = session.Repository.GetPendingDuplicates();
        Assert.Single(pending);
        Assert.NotNull(pending[0].ExistingMedia);
        Assert.Equal(activeId, pending[0].ExistingMedia!.Id);
        Assert.Equal(1, session.Repository.GetSummaryCounts().PendingDuplicateCount);

        // Locking the referenced media hides it from summary pending duplicates (TB-10)
        session.Repository.SetLocked(activeId, true);
        Assert.Equal(0, session.Repository.GetSummaryCounts().PendingDuplicateCount);
    }

    [Fact]
    public async Task LV014_KeepBoth_OnLiveVideoCompanionSha_CopiesVideoBytesAsVideo()
    {
        using var session = OpenVault("lv014");

        byte[] photoBytes = MakeSampleJpegBytes(MagickColors.SteelBlue);
        byte[] videoBytes = Encoding.ASCII.GetBytes("FAKE_MOV_COMPANION_PAYLOAD_1234567890");
        string photoSha = Convert.ToHexStringLower(SHA256.HashData(photoBytes));
        string videoSha = Convert.ToHexStringLower(SHA256.HashData(videoBytes));

        string photoRel = "media/2026/Q4/live_img.jpg";
        string videoRel = "media/2026/Q4/live_vid.mov";
        string photoFull = session.Paths.ToFullPath(photoRel);
        string videoFull = session.Paths.ToFullPath(videoRel);
        Directory.CreateDirectory(Path.GetDirectoryName(photoFull)!);
        File.WriteAllBytes(photoFull, photoBytes);
        File.WriteAllBytes(videoFull, videoBytes);

        long existingId = session.Repository.InsertMedia(new MediaItem
        {
            Sha256 = photoSha,
            RelativePath = photoRel,
            OriginalFileName = "IMG_LIVE.JPG",
            Extension = ".jpg",
            FileSize = photoBytes.Length,
            MediaType = MediaKind.LivePhoto,
            LiveVideoRelativePath = videoRel,
            LiveVideoSha256 = videoSha,
            LiveVideoFileSize = videoBytes.Length,
            DateTakenUtc = DateTime.UtcNow,
            ImportedAtUtc = DateTime.UtcNow
        });

        long dupId = session.Repository.InsertDuplicateCandidate(new DuplicateCandidate
        {
            ExistingMediaId = existingId,
            IncomingSourceDisplay = "C:\\incoming\\IMG_LIVE.MOV",
            IncomingOriginalName = "IMG_LIVE.MOV",
            IncomingSha256 = videoSha,
            IncomingFileSize = videoBytes.Length,
            MatchType = DuplicateMatchType.ExactSha256,
            SimilarityPercent = 100.0,
            DetectedAtUtc = DateTime.UtcNow
        });

        var dupCandidate = session.Repository.GetPendingDuplicates().Single(d => d.Id == dupId);
        await session.DuplicateManager.ResolveAsync(dupCandidate, DuplicateDecisionAction.KeepBoth);

        var allItems = session.Repository.GetAllActiveMediaForIntegrityCheck();
        var copied = Assert.Single(allItems, m => m.Id != existingId);
        Assert.Equal(MediaKind.Video, copied.MediaType);
        Assert.Equal(".mov", copied.Extension);
        byte[] copiedBytes = File.ReadAllBytes(session.Paths.ToFullPath(copied.RelativePath));
        Assert.Equal(videoBytes, copiedBytes);
    }

    [Fact]
    public async Task LV004_LV016_VaultRestore_TimestampedBackup_BlocksCrossDomainAlbum_PreservesDescription()
    {
        // Build source vault containing 1 locked photo linked into a public album (simulating tampered/corrupt backup)
        // plus a photo with empty description.
        string zipPath = Path.Combine(_root, "backup_test.zip");
        byte[] lockedBytes = MakeSampleJpegBytes(MagickColors.Crimson);
        byte[] descBytes = MakeSampleJpegBytes(MagickColors.ForestGreen);
        string lockedSha = Convert.ToHexStringLower(SHA256.HashData(lockedBytes));
        string descSha = Convert.ToHexStringLower(SHA256.HashData(descBytes));

        using (var src = OpenVault("lv004_src"))
        {
            string rel1 = "media/2026/Q4/locked_pic.jpg";
            string rel2 = "media/2026/Q4/desc_pic.jpg";
            Directory.CreateDirectory(Path.GetDirectoryName(src.Paths.ToFullPath(rel1))!);
            File.WriteAllBytes(src.Paths.ToFullPath(rel1), lockedBytes);
            File.WriteAllBytes(src.Paths.ToFullPath(rel2), descBytes);

            long id1 = src.Repository.InsertMedia(new MediaItem
            {
                Sha256 = lockedSha,
                RelativePath = rel1,
                OriginalFileName = "locked_pic.jpg",
                Extension = ".jpg",
                FileSize = lockedBytes.Length,
                MediaType = MediaKind.Image,
                IsLocked = true,
                DateTakenUtc = DateTime.UtcNow,
                ImportedAtUtc = DateTime.UtcNow
            });
            src.Repository.InsertMedia(new MediaItem
            {
                Sha256 = descSha,
                RelativePath = rel2,
                OriginalFileName = "desc_pic.jpg",
                Extension = ".jpg",
                FileSize = descBytes.Length,
                MediaType = MediaKind.Image,
                Description = "",
                DateTakenUtc = DateTime.UtcNow,
                ImportedAtUtc = DateTime.UtcNow
            });

            // Intentionally link locked item into a PUBLIC album in the backup DB
            long pubAlbId = src.Repository.GetOrCreateAlbum("PublicTrip", isLocked: false);
            src.Repository.AddMediaToAlbum(pubAlbId, id1);

            // Package backup ZIP (data/vault.db + media files)
            SqliteConnectionFactory.ClearAllPools();
            using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            zip.CreateEntryFromFile(src.Paths.DatabasePath, "data/vault.db");
            zip.CreateEntryFromFile(src.Paths.ToFullPath(rel1), rel1);
            zip.CreateEntryFromFile(src.Paths.ToFullPath(rel2), rel2);
        }

        // Prepare target vault already having desc_pic with a user-authored description
        using var dst = OpenVault("lv004_dst");
        string dstRel2 = "media/2026/Q4/desc_pic.jpg";
        Directory.CreateDirectory(Path.GetDirectoryName(dst.Paths.ToFullPath(dstRel2))!);
        File.WriteAllBytes(dst.Paths.ToFullPath(dstRel2), descBytes);
        long dstDescId = dst.Repository.InsertMedia(new MediaItem
        {
            Sha256 = descSha,
            RelativePath = dstRel2,
            OriginalFileName = "desc_pic.jpg",
            Extension = ".jpg",
            FileSize = descBytes.Length,
            MediaType = MediaKind.Image,
            Description = "Ghi chú quan trọng của người dùng",
            DateTakenUtc = DateTime.UtcNow,
            ImportedAtUtc = DateTime.UtcNow
        });

        var restore = new VaultRestoreService(dst.Paths, dst.ConnectionFactory, dst.Repository);
        var plan = await restore.InspectZipFilesAsync([zipPath]);
        Assert.True(plan.CanRestore);

        var result1 = await restore.ExecuteRestoreAsync(plan, RestoreConflictPolicy.PreferNewerBackup);
        Assert.NotNull(result1.PreRestoreDbBackupPath);
        Assert.True(File.Exists(result1.PreRestoreDbBackupPath));
        Assert.Contains("pre_restore_", Path.GetFileName(result1.PreRestoreDbBackupPath));

        // Existing non-empty description must NOT be wiped by empty backup description
        var refreshedDesc = dst.Repository.GetMediaById(dstDescId);
        Assert.Equal("Ghi chú quan trọng của người dùng", refreshedDesc?.Description);

        // Locked item MUST NOT be linked into PublicTrip album!
        var lockedRestored = dst.Repository.FindActiveBySha256(lockedSha);
        Assert.NotNull(lockedRestored);
        var pubAlbum = dst.Repository.GetAlbums(isLocked: false).FirstOrDefault(a => a.Name == "PublicTrip");
        if (pubAlbum is not null)
        {
            var albumIds = dst.Repository.GetAlbumIdsForMedia(lockedRestored!.Id);
            Assert.DoesNotContain(pubAlbum.Id, albumIds);
        }

        // Running a second restore creates a distinct timestamped backup (never overwrites first)
        await Task.Delay(50);
        var result2 = await restore.ExecuteRestoreAsync(plan, RestoreConflictPolicy.KeepExisting);
        Assert.NotNull(result2.PreRestoreDbBackupPath);
        Assert.NotEqual(result1.PreRestoreDbBackupPath, result2.PreRestoreDbBackupPath);
        Assert.True(File.Exists(result1.PreRestoreDbBackupPath));
        Assert.True(File.Exists(result2.PreRestoreDbBackupPath));
    }

    [Fact]
    public async Task LV018_PhoneStore_ImportUsbStream_AtomicSpoolMoveAndDedup()
    {
        using var session = OpenVault("lv018");
        var store = new PhoneStore(session);
        string token = store.Pair("Pixel USB", null, new string('9', 64), "Pixel 9");
        var phone = store.Authenticate(token)!;

        byte[] jpeg = MakeSampleJpegBytes(MagickColors.OrangeRed);
        phone = store.Configure(phone, [new LocalVault.Core.Sync.Album("Camera", "Camera", 1, jpeg.Length, true)], phone.Revision, "Camera", true, false, false);
        var srcMeta = new Source("usb:1", "Camera", "IMG_USB.JPG", jpeg.Length, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        await using (var ms1 = new MemoryStream(jpeg))
        {
            var plan1 = await store.ImportUsbStream(phone, srcMeta, ms1);
            Assert.Equal("saved", plan1.State);
            Assert.False(plan1.AlreadyStored);
        }

        // Second import with identical bytes deduplicates cleanly
        await using (var ms2 = new MemoryStream(jpeg))
        {
            var plan2 = await store.ImportUsbStream(phone, srcMeta with { Id = "usb:2" }, ms2);
            Assert.Equal("saved", plan2.State);
            Assert.True(plan2.AlreadyStored);
        }

        // Spool directory should not leak leftover .part files
        string usbReadDir = Path.Combine(session.Paths.StagingDirectory, "phone", "usb-read");
        Assert.Empty(Directory.EnumerateFiles(usbReadDir));
    }

    [Fact]
    public async Task LV026_OfflineGeocoder_ConcurrentLookup_NeverSeesUninitializedGrid()
    {
        string gzPath = Path.Combine(_root, "places_test.tsv.gz");
        using (var fs = File.Create(gzPath))
        using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
        using (var sw = new StreamWriter(gz, Encoding.UTF8))
        {
            for (int i = 0; i < 2000; i++)
            {
                double lat = 10.0 + (i % 50) * 0.1;
                double lon = 100.0 + (i / 50) * 0.1;
                sw.WriteLine($"{lat:F4}\t{lon:F4}\tCity{i}\tVN\tRegion{i}\t1000\t2");
            }
            sw.WriteLine("21.0285\t105.8542\tHà Nội\tVN\tHà Nội\t8000000\t1");
        }

        var geocoder = new OfflineGeocoderService(gzPath);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            await startGate.Task;
            return geocoder.Lookup(21.0285, 105.8542);
        })).ToArray();

        startGate.SetResult();
        var results = await Task.WhenAll(tasks);

        foreach (var r in results)
        {
            Assert.NotNull(r);
            Assert.Equal("Hà Nội", r!.Value.PlaceName);
        }
    }
}
