using System.IO.Compression;
using ImageMagick;
using LocalVault.Core;
using LocalVault.Core.Configuration;
using LocalVault.Core.Deployment;
using LocalVault.Core.Import;
using LocalVault.Core.Media;
using LocalVault.Core.Models;
using Xunit;

namespace LocalVault.Core.Tests;

public sealed class PocVerificationTests : IDisposable
{
    private readonly string _testRoot;

    public PocVerificationTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "LocalVault_Tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testRoot);
    }

    public void Dispose()
    {
        try
        {
            LocalVault.Core.Data.SqliteConnectionFactory.ClearAllPools();
            if (Directory.Exists(_testRoot))
                Directory.Delete(_testRoot, recursive: true);
        }
        catch { }
    }

    private static void CreateSampleImage(string path, MagickColor color, MagickFormat format = MagickFormat.Jpeg, int width = 120, int height = 90)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var img = new MagickImage(color, (uint)width, (uint)height);
        img.Format = format;
        img.Write(path);
    }

    [Fact]
    public void MagickNet_SupportsReadingPortableModernFormats_HeicAvifWebpRaw()
    {
        // Ứng dụng chỉ cần ĐỌC (decode) các định dạng hiện đại từ Google Photos mà không phụ thuộc codec Windows
        Assert.True(MagickFormatInfo.Create(MagickFormat.Heic)?.SupportsReading);
        Assert.True(MagickFormatInfo.Create(MagickFormat.Avif)?.SupportsReading);
        Assert.True(MagickFormatInfo.Create(MagickFormat.WebP)?.SupportsReading);
        Assert.True(MagickFormatInfo.Create(MagickFormat.Dng)?.SupportsReading);
    }

    [Fact]
    public async Task RelativePaths_SurviveMovingVaultToDifferentRoot_ImageAndVideo()
    {
        string srcDir = Path.Combine(_testRoot, "source_media");
        string vaultA = Path.Combine(_testRoot, "DriveD_Vault");
        string vaultB = Path.Combine(_testRoot, "DriveG_Vault_Moved");

        string jpgPath = Path.Combine(srcDir, "sample_photo.jpg");
        string webpPath = Path.Combine(srcDir, "sample_modern.webp");
        CreateSampleImage(jpgPath, MagickColors.CornflowerBlue, MagickFormat.Jpeg);
        CreateSampleImage(webpPath, MagickColors.MediumSeaGreen, MagickFormat.WebP);

        // Tạo thêm 1 video MP4 thật (1 giây) bằng FFmpeg để kiểm chứng ffprobe + thumbnail video
        int expectedCount = 2;
        string mp4Path = Path.Combine(srcDir, "sample_clip.mp4");
        string? ffmpeg = new FfmpegLocator(new VaultPaths(vaultA)).FindFfmpegPath();
        if (!string.IsNullOrEmpty(ffmpeg))
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = ffmpeg,
                ArgumentList = { "-nostdin", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "color=c=navy:s=320x240:d=1", "-pix_fmt", "yuv420p", mp4Path },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi)!;
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            await Task.WhenAll(outTask, errTask, proc.WaitForExitAsync());
            if (proc.ExitCode == 0 && File.Exists(mp4Path))
                expectedCount = 3;
        }

        string jpgHashBefore = await Sha256Hasher.ComputeFileHashAsync(jpgPath);
        string webpHashBefore = await Sha256Hasher.ComputeFileHashAsync(webpPath);

        using (var session = VaultSession.Open(vaultA))
        {
            var report = await session.ImportService.ImportFolderAsync(srcDir);
            Assert.Equal(expectedCount, report.TotalSourceMediaFiles);
            Assert.Equal(expectedCount, report.ImportedCount);
            Assert.Equal(0, report.FailedCount);

            var items = session.Repository.QueryMedia();
            Assert.Equal(expectedCount, items.Count);

            foreach (var item in items)
            {
                // Tuyệt đối không chứa ký tự ổ đĩa hay dấu gạch ngược Windows
                Assert.DoesNotContain(":", item.RelativePath);
                Assert.DoesNotContain("\\", item.RelativePath);
                Assert.False(string.IsNullOrWhiteSpace(item.ThumbnailRelativePath));
                Assert.True(File.Exists(session.Paths.ToFullPath(item.RelativePath)));
                Assert.True(File.Exists(session.Paths.ToFullPath(item.ThumbnailRelativePath!)));
            }

            if (expectedCount == 3)
            {
                var vid = items.Single(i => i.MediaType == MediaKind.Video);
                Assert.Equal(320, vid.Width);
                Assert.Equal(240, vid.Height);
                Assert.True(vid.DurationMs > 0);
            }
        }

        // Xác minh tuyệt đối không làm thay đổi tệp nguồn
        Assert.Equal(jpgHashBefore, await Sha256Hasher.ComputeFileHashAsync(jpgPath));
        Assert.Equal(webpHashBefore, await Sha256Hasher.ComputeFileHashAsync(webpPath));

        // Giả lập đổi ký tự ổ đĩa bằng cách di chuyển toàn bộ kho sang thư mục gốc mới
        Directory.Move(vaultA, vaultB);

        using (var movedSession = VaultSession.Open(vaultB))
        {
            var items = movedSession.Repository.QueryMedia();
            Assert.Equal(expectedCount, items.Count);
            foreach (var item in items)
            {
                Assert.True(File.Exists(movedSession.Paths.ToFullPath(item.RelativePath)));
                Assert.True(File.Exists(movedSession.Paths.ToFullPath(item.ThumbnailRelativePath!)));
            }
        }
    }

    [Fact]
    public void QuarterFolderCalculation_MapsAllQuartersAndUnknownDate()
    {
        Assert.Equal("media/2024/Q1", VaultPaths.GetQuarterRelativeFolder(new DateTime(2024, 1, 15, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal("media/2024/Q1", VaultPaths.GetQuarterRelativeFolder(new DateTime(2024, 3, 31, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal("media/2024/Q2", VaultPaths.GetQuarterRelativeFolder(new DateTime(2024, 4, 1, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal("media/2024/Q3", VaultPaths.GetQuarterRelativeFolder(new DateTime(2024, 8, 20, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal("media/2024/Q4", VaultPaths.GetQuarterRelativeFolder(new DateTime(2024, 12, 25, 0, 0, 0, DateTimeKind.Utc)));
        Assert.Equal("media/UnknownDate", VaultPaths.GetQuarterRelativeFolder(null));
    }

    [Fact]
    public async Task GoogleTakeout_TwoSeparateZips_DeferredMetadataMatchesMovesQuarterAndLinksAlbum()
    {
        string zip1Path = Path.Combine(_testRoot, "takeout-001.zip");
        string zip2Path = Path.Combine(_testRoot, "takeout-002.zip");
        string tempImg = Path.Combine(_testRoot, "dalat.jpg");
        string vaultDir = Path.Combine(_testRoot, "TakeoutVault");

        CreateSampleImage(tempImg, MagickColors.Coral, MagickFormat.Jpeg);

        // ZIP 1: Chỉ chứa ảnh (chưa có file JSON)
        using (var z1 = ZipFile.Open(zip1Path, ZipArchiveMode.Create))
        {
            z1.CreateEntryFromFile(tempImg, "Takeout/Google Photos/Photos from 2022/IMG_DALAT_01.jpg");
        }

        // ZIP 2: Chứa metadata JSON nằm trong thư mục Album (ngày chụp: 15/08/2022 -> 2022/Q3)
        long aug15_2022 = new DateTimeOffset(2022, 8, 15, 10, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        string rawJson = $$"""
        {
          "title": "IMG_DALAT_01.jpg",
          "description": "Hoang hon Da Lat",
          "favorited": true,
          "photoTakenTime": { "timestamp": "{{aug15_2022}}" },
          "geoDataExif": { "latitude": 11.9404, "longitude": 108.4583 }
        }
        """;

        using (var z2 = ZipFile.Open(zip2Path, ZipArchiveMode.Create))
        {
            var entry = z2.CreateEntry("Takeout/Google Photos/Da Lat 2022/IMG_DALAT_01.jpg.supplemental-metadata.json");
            using var sw = new StreamWriter(entry.Open());
            await sw.WriteAsync(rawJson);
        }

        using var session = VaultSession.Open(vaultDir);

        // Bước 1: Nhập cuốn chiếu ZIP 1 trước (như khi người dùng mới tải xong ZIP #1 và sắp xóa ZIP #1)
        var r1 = await session.ImportService.ImportTakeoutZipsAsync(new[] { zip1Path });
        Assert.Equal(1, r1.ImportedCount);
        Assert.Equal(0, r1.FailedCount);

        var afterZip1 = session.Repository.QueryMedia().Single();
        Assert.True(afterZip1.WaitingTakeoutMetadata);
        Assert.Equal("imported_at", afterZip1.DateTakenSource);
        Assert.NotNull(afterZip1.DateTakenUtc);
        Assert.StartsWith(VaultPaths.GetQuarterRelativeFolder(afterZip1.DateTakenUtc) + "/", afterZip1.RelativePath);

        // Xóa ZIP 1 trước khi nhập ZIP 2 để chứng minh Rolling Import không cần giữ ZIP cũ!
        File.Delete(zip1Path);

        // Bước 2: Nhập ZIP 2 chứa JSON -> tự động ghép trễ, dời sang media/2022/Q3/, gắn album ảo "Da Lat 2022"
        var r2 = await session.ImportService.ImportTakeoutZipsAsync(new[] { zip2Path });
        Assert.Equal(1, r2.DeferredMetadataMatchedCount);

        var afterZip2 = session.Repository.QueryMedia(onlyFavorites: true).Single();
        Assert.False(afterZip2.WaitingTakeoutMetadata);
        Assert.StartsWith("media/2022/Q3/", afterZip2.RelativePath);
        Assert.True(File.Exists(session.Paths.ToFullPath(afterZip2.RelativePath)));
        Assert.Equal("Hoang hon Da Lat", afterZip2.Description);
        Assert.True(afterZip2.IsFavorite);
        Assert.Contains("IMG_DALAT_01.jpg", afterZip2.RawTakeoutJson);
        Assert.NotNull(afterZip2.Latitude);

        var albums = session.Repository.GetAlbums();
        Assert.Single(albums);
        Assert.Equal("Da Lat 2022", albums[0].Name);
        Assert.Equal(1, albums[0].MediaCount);
    }

    [Fact]
    public async Task DuplicateDetection_RequiresUserConfirmation_EvenForRenamedExactSha256()
    {
        string folder1 = Path.Combine(_testRoot, "batch1");
        string folder2 = Path.Combine(_testRoot, "batch2");
        string vaultDir = Path.Combine(_testRoot, "DupVault");

        string originalImg = Path.Combine(folder1, "IMG_0001.jpg");
        string renamedCopy = Path.Combine(folder2, "Renamed_Same_Photo.jpg");
        CreateSampleImage(originalImg, MagickColors.Gold, MagickFormat.Jpeg);
        Directory.CreateDirectory(folder2);
        File.Copy(originalImg, renamedCopy);

        using var session = VaultSession.Open(vaultDir);

        var r1 = await session.ImportService.ImportFolderAsync(folder1);
        Assert.Equal(1, r1.ImportedCount);

        // Import lần 2 tệp trùng SHA-256 đã đổi tên -> bắt buộc đưa vào pending, không tự bỏ qua/ghi đè
        var r2 = await session.ImportService.ImportFolderAsync(folder2);
        Assert.Equal(0, r2.ImportedCount);
        Assert.Equal(1, r2.DuplicatePendingCount);

        var pending = session.Repository.GetPendingDuplicates();
        Assert.Single(pending);
        Assert.Equal("Renamed_Same_Photo.jpg", pending[0].IncomingOriginalName);
        Assert.Equal(DuplicateMatchType.ExactSha256, pending[0].MatchType);
        Assert.Equal(100.0, pending[0].SimilarityPercent);

        // Quyết định: KeepBoth -> phải tạo thêm bản sao hợp lệ và ghi nhận lịch sử quyết định
        await session.DuplicateManager.ResolveAsync(pending[0], DuplicateDecisionAction.KeepBoth);
        Assert.Empty(session.Repository.GetPendingDuplicates());
        Assert.Equal(2, session.Repository.QueryMedia().Count);
        Assert.Equal(1, session.Repository.GetDuplicateDecisionCount());
    }

    [Fact]
    public void StartupRecovery_CleansTempPartFilesAndOrphanedMovedFiles()
    {
        string vaultDir = Path.Combine(_testRoot, "CrashVault");
        string orphanRel = "media/2024/Q1/orphan_uncommitted.jpg";
        string tempPartRel = "staging/temp/interrupted_123.jpg.part";

        using (var session = VaultSession.Open(vaultDir))
        {
            long jobId = session.Repository.CreateImportJob("folder", "C:\\fake", 2);

            string partFull = session.Paths.ToFullPath(tempPartRel);
            File.WriteAllText(partFull, "partial bytes");
            long item1 = session.Repository.CreateImportItem(jobId, "src1.jpg");
            session.Repository.UpdateImportItemState(item1, ImportItemState.Copying, tempPartRelativePath: tempPartRel);

            string orphanFull = session.Paths.ToFullPath(orphanRel);
            Directory.CreateDirectory(Path.GetDirectoryName(orphanFull)!);
            File.WriteAllText(orphanFull, "orphan bytes");
            long item2 = session.Repository.CreateImportItem(jobId, "src2.jpg");
            session.Repository.UpdateImportItemState(item2, ImportItemState.MovedToVault, targetRelativePath: orphanRel);
        }

        // Khởi động lại sau "sự cố"
        using (var recovered = VaultSession.Open(vaultDir))
        {
            Assert.True(recovered.StartupRecoveryReport.DeletedTempPartFiles >= 1);
            Assert.True(recovered.StartupRecoveryReport.RecoveredOrphanedRecords >= 2);
            Assert.Equal(1, recovered.StartupRecoveryReport.InterruptedJobsMarked);
            Assert.False(File.Exists(recovered.Paths.ToFullPath(tempPartRel)));
            Assert.False(File.Exists(recovered.Paths.ToFullPath(orphanRel)));
        }
    }

    [Fact]
    public async Task TrashCleanup_PurgesOnlyItemsOlderThan30Days_PhysicallyAndInDb()
    {
        string srcDir = Path.Combine(_testRoot, "trash_src");
        string vaultDir = Path.Combine(_testRoot, "TrashVault");
        CreateSampleImage(Path.Combine(srcDir, "old_trash.jpg"), MagickColors.Red);
        CreateSampleImage(Path.Combine(srcDir, "recent_trash.jpg"), MagickColors.Blue);

        using var session = VaultSession.Open(vaultDir);
        await session.ImportService.ImportFolderAsync(srcDir);
        var items = session.Repository.QueryMedia();
        Assert.Equal(2, items.Count);

        var oldItem = items.Single(i => i.OriginalFileName == "old_trash.jpg");
        var recentItem = items.Single(i => i.OriginalFileName == "recent_trash.jpg");

        session.Repository.MoveToTrash(oldItem.Id);
        session.Repository.MoveToTrash(recentItem.Id);

        // Chỉnh mốc trashed_at_utc của oldItem lùi 31 ngày để kiểm thử
        using (var conn = session.ConnectionFactory.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE media_items SET trashed_at_utc = $dt WHERE id = $id;";
            cmd.Parameters.AddWithValue("$dt", DateTime.UtcNow.AddDays(-31).ToString("O"));
            cmd.Parameters.AddWithValue("$id", oldItem.Id);
            cmd.ExecuteNonQuery();
        }

        int purged = await session.TrashCleanup.PurgeExpiredTrashAsync(30);
        Assert.Equal(1, purged);
        Assert.False(File.Exists(session.Paths.ToFullPath(oldItem.RelativePath)));
        Assert.Null(session.Repository.GetMediaById(oldItem.Id));

        // Mục mới xóa chưa quá 30 ngày vẫn còn nguyên cả tệp lẫn DB
        Assert.True(File.Exists(session.Paths.ToFullPath(recentItem.RelativePath)));
        Assert.NotNull(session.Repository.GetMediaById(recentItem.Id));
    }

    [Fact]
    public async Task PortableDeployer_UpgradesAppSafely_BackupsDbAndPreservesMedia()
    {
        string payloadV1 = Path.Combine(_testRoot, "payload_v1");
        string payloadV2 = Path.Combine(_testRoot, "payload_v2");
        string fakeLauncher = Path.Combine(_testRoot, "LocalVault.exe");
        string targetVault = Path.Combine(_testRoot, "DeployedHDD");
        string srcMedia = Path.Combine(_testRoot, "deploy_src");

        Directory.CreateDirectory(payloadV1);
        Directory.CreateDirectory(payloadV2);
        File.WriteAllText(Path.Combine(payloadV1, "version.txt"), "1.0.0");
        File.WriteAllText(Path.Combine(payloadV2, "version.txt"), "2.0.0");
        File.WriteAllText(fakeLauncher, "launcher-stub");
        CreateSampleImage(Path.Combine(srcMedia, "keep_me.jpg"), MagickColors.Purple);

        var deployer = new PortableDeployerService();

        // 1. Triển khai mới V1
        var deploy1 = await deployer.DeployOrUpgradeAsync(payloadV1, fakeLauncher, targetVault);
        Assert.False(deploy1.IsUpgrade);
        Assert.Equal("1.0.0", File.ReadAllText(Path.Combine(targetVault, "app", "version.txt")));

        // 2. Nhập ảnh thật vào kho
        using (var session = VaultSession.Open(targetVault))
        {
            var r = await session.ImportService.ImportFolderAsync(srcMedia);
            Assert.Equal(1, r.ImportedCount);
        }

        // 3. Nâng cấp lên V2 -> phải backup DB, đổi app/ sang 2.0.0, giữ nguyên 100% ảnh!
        var deploy2 = await deployer.DeployOrUpgradeAsync(payloadV2, fakeLauncher, targetVault);
        Assert.True(deploy2.IsUpgrade);
        Assert.NotNull(deploy2.BackupDatabasePath);
        Assert.True(File.Exists(deploy2.BackupDatabasePath));
        Assert.Equal("2.0.0", File.ReadAllText(Path.Combine(targetVault, "app", "version.txt")));

        using (var sessionAfter = VaultSession.Open(targetVault))
        {
            var media = sessionAfter.Repository.QueryMedia();
            Assert.Single(media);
            Assert.True(File.Exists(sessionAfter.Paths.ToFullPath(media[0].RelativePath)));
        }
    }

    [Fact]
    public void SingleInstanceLock_PreventsOpeningTwoSessionsOnSameVault()
    {
        string vaultDir = Path.Combine(_testRoot, "LockVault");
        using var first = VaultSession.Open(vaultDir);
        Assert.Throws<InvalidOperationException>(() => VaultSession.Open(vaultDir));
    }

    [Fact]
    public async Task DragAndDrop_ValidatesMixedFilesFoldersZipsAndRejectsInvalidOrSelfVaultPaths()
    {
        string dropArea = Path.Combine(_testRoot, "drop_source");
        string subFolder = Path.Combine(dropArea, "nested_folder");
        string vaultDir = Path.Combine(_testRoot, "DropVault");

        string loosePhoto = Path.Combine(dropArea, "loose.jpg");
        string nestedPhoto = Path.Combine(subFolder, "nested.webp");
        string invalidTxt = Path.Combine(dropArea, "notes.txt");
        string emptyJpg = Path.Combine(dropArea, "empty_zero_byte.jpg");
        string brokenZip = Path.Combine(dropArea, "corrupt.zip");
        string validZip = Path.Combine(dropArea, "takeout_drop.zip");
        string zipPhotoSrc = Path.Combine(_testRoot, "inside_zip.jpg");

        CreateSampleImage(loosePhoto, MagickColors.Orange, MagickFormat.Jpeg);
        CreateSampleImage(nestedPhoto, MagickColors.Teal, MagickFormat.WebP);
        CreateSampleImage(zipPhotoSrc, MagickColors.DeepPink, MagickFormat.Jpeg);
        File.WriteAllText(invalidTxt, "not an image");
        File.WriteAllBytes(emptyJpg, Array.Empty<byte>());
        File.WriteAllText(brokenZip, "not a real zip archive");

        using (var z = ZipFile.Open(validZip, ZipArchiveMode.Create))
        {
            z.CreateEntryFromFile(zipPhotoSrc, "Takeout/Google Photos/Drop Album/inside_zip.jpg");
        }

        using var session = VaultSession.Open(vaultDir);

        // Tạo 1 tệp giả nằm ngay trong thư mục media/ của kho để kiểm chứng cơ chế chặn tự import chính mình
        string selfMediaFile = Path.Combine(session.Paths.MediaDirectory, "already_in_vault.jpg");
        CreateSampleImage(selfMediaFile, MagickColors.Gray, MagickFormat.Jpeg);

        string[] droppedItems =
        {
            loosePhoto,
            subFolder,
            invalidTxt,
            emptyJpg,
            brokenZip,
            validZip,
            selfMediaFile
        };

        var report = await session.ImportService.ImportDroppedPathsAsync(droppedItems);

        // 3 tệp hợp lệ: loose.jpg + nested.webp + inside_zip.jpg
        Assert.Equal(3, report.TotalSourceMediaFiles);
        Assert.Equal(3, report.ImportedCount);
        Assert.Equal(0, report.FailedCount);

        // 4 mục bị loại khi validate: notes.txt, empty_zero_byte.jpg, corrupt.zip, already_in_vault.jpg
        Assert.Equal(4, report.RejectedInvalidCount);

        var media = session.Repository.QueryMedia();
        Assert.Equal(3, media.Count);
        Assert.Single(session.Repository.GetAlbums());
        Assert.Equal("Drop Album", session.Repository.GetAlbums()[0].Name);
    }

    [Fact]
    public async Task ImportQueue_ProcessesMultipleConsecutiveDropsSequentially_WithPauseAndResume()
    {
        string batch1 = Path.Combine(_testRoot, "q_batch1");
        string batch2 = Path.Combine(_testRoot, "q_batch2");
        string batch3Zip = Path.Combine(_testRoot, "q_batch3.zip");
        string zipImgSrc = Path.Combine(_testRoot, "q_zip_img.jpg");
        string vaultDir = Path.Combine(_testRoot, "QueueVault");

        CreateSampleImage(Path.Combine(batch1, "p1.jpg"), MagickColors.Crimson, MagickFormat.Jpeg);
        CreateSampleImage(Path.Combine(batch2, "p2.webp"), MagickColors.ForestGreen, MagickFormat.WebP);
        File.WriteAllText(Path.Combine(batch2, "ignore_me.txt"), "invalid file");
        CreateSampleImage(zipImgSrc, MagickColors.RoyalBlue, MagickFormat.Jpeg);

        using (var z = ZipFile.Open(batch3Zip, ZipArchiveMode.Create))
        {
            z.CreateEntryFromFile(zipImgSrc, "Takeout/Google Photos/Queue Album/q_zip_img.jpg");
        }

        using var session = VaultSession.Open(vaultDir);

        int finishedCount = 0;
        var allDone = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ImportQueue.TaskFinished += _ =>
        {
            if (Interlocked.Increment(ref finishedCount) == 3)
                allDone.TrySetResult(true);
        };

        // Tạm dừng trước -> đẩy liên tiếp 3 đợt kéo thả vào hàng đợi -> xác nhận xếp hàng đủ 3 đợt -> Resume chạy tuần tự
        session.ImportQueue.Pause();
        var t1 = session.ImportQueue.EnqueuePaths(new[] { batch1 }, "Batch 1");
        var t2 = session.ImportQueue.EnqueuePaths(new[] { batch2 }, "Batch 2");
        var t3 = session.ImportQueue.EnqueuePaths(new[] { batch3Zip }, "Batch 3 ZIP");

        var pausedSnap = session.ImportQueue.GetSnapshot();
        Assert.True(pausedSnap.IsPaused);
        Assert.Equal(3, pausedSnap.Tasks.Count);

        session.ImportQueue.Resume();

        var completedTask = await Task.WhenAny(allDone.Task, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.Same(allDone.Task, completedTask);

        Assert.Equal(QueueTaskStatus.Completed, t1.Status);
        Assert.Equal(QueueTaskStatus.CompletedWithWarnings, t2.Status); // Do có 1 file .txt bị loại khi validate
        Assert.Equal(1, t2.Report!.RejectedInvalidCount);
        Assert.Equal(QueueTaskStatus.Completed, t3.Status);

        Assert.Equal(3, session.Repository.QueryMedia().Count);
        Assert.Single(session.Repository.GetAlbums());
        Assert.Equal("Queue Album", session.Repository.GetAlbums()[0].Name);
    }

    [Fact]
    public async Task LivePhotoDetection_IdentifiesMotionPhotoAndFiltersInLivePhotosTab()
    {
        string srcDir = Path.Combine(_testRoot, "live_src");
        string vaultDir = Path.Combine(_testRoot, "LiveVault");
        string mvimgPath = Path.Combine(srcDir, "MVIMG_20261215_090000.jpg");
        CreateSampleImage(mvimgPath, MagickColors.MediumPurple, MagickFormat.Jpeg, 90, 160);
        // Nhúng một box MP4 "ftypisom" hợp lệ vào cuối JPEG để giả lập đúng Motion Photo thật (>1 KiB)
        byte[] fakeMp4Box = new byte[1024];
        fakeMp4Box[3] = 24;
        System.Text.Encoding.ASCII.GetBytes("ftypisom").CopyTo(fakeMp4Box, 4);
        using (var fs = new FileStream(mvimgPath, FileMode.Append, FileAccess.Write))
            fs.Write(fakeMp4Box, 0, fakeMp4Box.Length);

        // Ảnh tĩnh mang tên MVIMG_ nhưng KHÔNG có MP4 nhúng -> phải là ảnh tĩnh, không gắn nhầm Live Photo!
        CreateSampleImage(Path.Combine(srcDir, "MVIMG_20261215_090001_static.jpg"), MagickColors.Coral, MagickFormat.Jpeg, 100, 100);
        CreateSampleImage(Path.Combine(srcDir, "Normal_Landscape.jpg"), MagickColors.SteelBlue, MagickFormat.Jpeg, 160, 90);

        using var session = VaultSession.Open(vaultDir);
        var report = await session.ImportService.ImportFolderAsync(srcDir);
        Assert.Equal(3, report.ImportedCount);

        var liveOnly = session.Repository.QueryMedia(kindFilter: MediaKind.LivePhoto);
        Assert.Single(liveOnly);
        Assert.Equal("MVIMG_20261215_090000.jpg", liveOnly[0].OriginalFileName);
        Assert.Equal(90, liveOnly[0].Width);
        Assert.Equal(160, liveOnly[0].Height);
    }

    [Fact]
    public async Task AuditFixes_AcceptsUltraHdrJpeg_WebpWithPngExt_AndParsesFilenameDate()
    {
        string srcDir = Path.Combine(_testRoot, "audit_fixes_src");
        string vaultDir = Path.Combine(_testRoot, "AuditFixesVault");
        Directory.CreateDirectory(srcDir);

        // 1. JPEG hợp lệ có thêm > 64 KiB dữ liệu sau EOI (UltraHDR / Gainmap)
        string ultraHdrJpg = Path.Combine(srcDir, "IMG_20250705_092634.jpg");
        CreateSampleImage(ultraHdrJpg, MagickColors.ForestGreen, MagickFormat.Jpeg, 120, 160);
        using (var fs = new FileStream(ultraHdrJpg, FileMode.Append, FileAccess.Write))
            fs.Write(new byte[100_000], 0, 100_000);

        // 2. Ảnh WebP nhưng mang đuôi .png
        string webpAsPng = Path.Combine(srcDir, "2025-10-06-163647439.png");
        CreateSampleImage(webpAsPng, MagickColors.Gold, MagickFormat.WebP, 110, 110);

        using var session = VaultSession.Open(vaultDir);
        var report = await session.ImportService.ImportFolderAsync(srcDir);
        Assert.Equal(2, report.ImportedCount);
        Assert.Equal(0, report.FailedCount);

        // 3. Kiểm tra parse ngày chụp từ tên tệp (không rơi về imported_at)
        var pngItem = session.Repository.QueryMedia().Single(m => m.OriginalFileName == "2025-10-06-163647439.png");
        Assert.Equal("filename", pngItem.DateTakenSource);
        Assert.Equal(2025, pngItem.DateTakenUtc!.Value.ToLocalTime().Year);
        Assert.Equal(10, pngItem.DateTakenUtc!.Value.ToLocalTime().Month);
        Assert.Equal(6, pngItem.DateTakenUtc!.Value.ToLocalTime().Day);

        // 4. Nhận diện tệp MP4 không đuôi qua magic bytes
        byte[] mp4Hdr = new byte[16];
        mp4Hdr[3] = 24;
        System.Text.Encoding.ASCII.GetBytes("ftypmp42").CopyTo(mp4Hdr, 4);
        var sniffed = MediaInspector.DetectMediaFromHeader(mp4Hdr);
        Assert.NotNull(sniffed);
        Assert.Equal(MediaKind.Video, sniffed!.Value.Kind);
        Assert.Equal(".mp4", sniffed.Value.Extension);
    }

    [Fact]
    public void VaultPaths_NormalizeRootPath_PreservesDriveRootAndFixesDriveRelative()
    {
        Assert.Equal(@"E:\", VaultPaths.NormalizeRootPath(@"E:\"));
        Assert.Equal(@"E:\", VaultPaths.NormalizeRootPath("E:"));
        Assert.Equal(@"E:\", VaultPaths.ResolveVaultRoot(new[] { "--vault-root", "E:" }, @"E:\app"));
        Assert.Equal(@"E:\", VaultPaths.ResolveVaultRoot(Array.Empty<string>(), @"E:\app"));

        var vp = new VaultPaths(@"E:\");
        Assert.Equal(@"E:\", vp.VaultRoot);
        Assert.Equal(@"E:\media\2026\Q3\a.jpg", vp.ToFullPath("media/2026/Q3/a.jpg"));
        Assert.Equal(@"E:\models", vp.ModelsDirectory);
    }

    [Fact]
    public void LivePhotoPairing_FindPairingCandidateImages_MatchesEmbeddedLivePhotoWithoutExternalVideo()
    {
        string vaultDir = Path.Combine(_testRoot, "MvimgPairVault");
        using var session = VaultSession.Open(vaultDir);

        string jpgPath = Path.Combine(vaultDir, "media", "2026", "Q3", "mvimg_test.jpg");
        string mp4Path = Path.Combine(vaultDir, "media", "2026", "Q3", "mvimg_test.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(jpgPath)!);
        CreateSampleImage(jpgPath, MagickColors.MediumPurple, MagickFormat.Jpeg, 100, 100);
        File.WriteAllBytes(mp4Path, new byte[2048]);

        var nowUtc = new DateTime(2026, 8, 13, 4, 37, 56, DateTimeKind.Utc);
        string key = VaultImportService.ComputeLivePairKey("MVIMG_20260813_113756.jpg");
        Assert.Equal("mvimg_20260813_113756", key);
        Assert.Equal("pxl_20260813_113756", VaultImportService.ComputeLivePairKey("PXL_20260813_113756.MP.jpg"));

        // Giả lập MVIMG_*.jpg (media_type=2, live_video_relative_path=null) + MVIMG_*.MP4 rời (media_type=1)
        session.Repository.InsertMedia(new MediaItem
        {
            Sha256 = "aaaa1111bbbb2222cccc3333dddd4444eeee5555ffff6666aaaa1111bbbb2222",
            RelativePath = "media/2026/Q3/mvimg_test.jpg",
            OriginalFileName = "MVIMG_20260813_113756.jpg",
            Extension = ".jpg",
            MediaType = MediaKind.LivePhoto,
            FileSize = new FileInfo(jpgPath).Length,
            DateTakenUtc = nowUtc,
            ImportedAtUtc = nowUtc,
            LivePairKey = key
        });
        session.Repository.InsertMedia(new MediaItem
        {
            Sha256 = "1111aaaa2222bbbb3333cccc4444dddd5555eeee6666ffff1111aaaa2222bbbb",
            RelativePath = "media/2026/Q3/mvimg_test.mp4",
            OriginalFileName = "MVIMG_20260813_113756.MP4",
            Extension = ".mp4",
            MediaType = MediaKind.Video,
            FileSize = 2048,
            DurationMs = 1900,
            DateTakenUtc = nowUtc.AddSeconds(2),
            ImportedAtUtc = nowUtc,
            LivePairKey = key
        });

        var candidates = session.Repository.FindPairingCandidateImages(key);
        Assert.Single(candidates);

        var backfill = new LivePhotoBackfillService(session.Paths, session.Repository);
        int repaired = backfill.RunForUnindexedLegacyItems();
        Assert.Equal(1, repaired);

        Assert.Empty(session.Repository.QueryMedia(kindFilter: MediaKind.Video));
        var lives = session.Repository.QueryMedia(kindFilter: MediaKind.LivePhoto);
        Assert.Single(lives);
        Assert.False(string.IsNullOrWhiteSpace(lives[0].LiveVideoRelativePath));
    }

    [Fact]
    public void DeployPlan_EnforcesVersionCheck_BlocksSameOrLowerVersionAndAllowsHigher()
    {
        string payload010 = Path.Combine(_testRoot, "payload_010");
        string payload020 = Path.Combine(_testRoot, "payload_020");
        string targetVault = Path.Combine(_testRoot, "VersionedVault");

        Directory.CreateDirectory(payload010);
        Directory.CreateDirectory(payload020);
        File.WriteAllText(Path.Combine(payload010, "version.json"), """{"version":"0.1.0"}""");
        File.WriteAllText(Path.Combine(payload020, "version.json"), """{"version":"0.2.0"}""");

        // 1. Chưa cài -> FreshInstall (nút sáng)
        var planFresh = PortableDeployerService.InspectDeploymentPlan(payload010, targetVault);
        Assert.Equal(DeployPlanKind.FreshInstall, planFresh.Kind);
        Assert.True(planFresh.CanExecuteDeploy);

        // Giả lập đã cài v0.1.0
        var vp = new VaultPaths(targetVault);
        vp.EnsureDirectoriesExist();
        Directory.CreateDirectory(vp.AppDirectory);
        File.WriteAllText(Path.Combine(vp.AppDirectory, "version.json"), """{"version":"0.1.0"}""");
        File.WriteAllText(Path.Combine(vp.AppDirectory, "LocalVault.App.exe"), "stub");

        // 2. Cùng version 0.1.0 -> UpToDate (nút cập nhật mờ, tránh spam!)
        var planSame = PortableDeployerService.InspectDeploymentPlan(payload010, targetVault);
        Assert.Equal(DeployPlanKind.UpToDate, planSame.Kind);
        Assert.False(planSame.CanExecuteDeploy);
        Assert.True(planSame.CanLaunchExisting);

        // 3. Setup v0.2.0 > Installed v0.1.0 -> UpgradeAvailable (nút cập nhật sáng!)
        var planUpgrade = PortableDeployerService.InspectDeploymentPlan(payload020, targetVault);
        Assert.Equal(DeployPlanKind.UpgradeAvailable, planUpgrade.Kind);
        Assert.True(planUpgrade.CanExecuteDeploy);

        // 4. Giả lập ổ đã lên v0.2.0 mà chạy Setup v0.1.0 -> DowngradeBlocked (nút mờ!)
        File.WriteAllText(Path.Combine(vp.AppDirectory, "version.json"), """{"version":"0.2.0"}""");
        var planDowngrade = PortableDeployerService.InspectDeploymentPlan(payload010, targetVault);
        Assert.Equal(DeployPlanKind.DowngradeBlocked, planDowngrade.Kind);
        Assert.False(planDowngrade.CanExecuteDeploy);
    }

    private static async Task<bool> TryCreateSampleVideoAsync(string ffmpegPath, string outputPath, int durationSeconds, string color = "blue")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = ffmpegPath,
            ArgumentList =
            {
                "-nostdin", "-loglevel", "error", "-y",
                "-f", "lavfi", "-i", $"color=c={color}:s=320x240:d={durationSeconds}",
                "-pix_fmt", "yuv420p",
                outputPath
            },
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = System.Diagnostics.Process.Start(psi)!;
        var o = proc.StandardOutput.ReadToEndAsync();
        var e = proc.StandardError.ReadToEndAsync();
        await Task.WhenAll(o, e, proc.WaitForExitAsync());
        return proc.ExitCode == 0 && File.Exists(outputPath);
    }

    [Fact]
    public async Task AppleLivePhoto_PairsBidirectionally_AndSkipsLongVideos()
    {
        string vaultDir = Path.Combine(_testRoot, "AppleLiveVault");
        string? ffmpeg = new FfmpegLocator(new VaultPaths(vaultDir)).FindFfmpegPath();
        if (string.IsNullOrEmpty(ffmpeg))
            return;

        // Cặp 1 (Chiều 1: Ảnh trước -> MOV ngắn 2s sau)
        string dir1Img = Path.Combine(_testRoot, "apple_dir1_img");
        string dir1Mov = Path.Combine(_testRoot, "apple_dir1_mov");
        CreateSampleImage(Path.Combine(dir1Img, "IMG_8888.jpg"), MagickColors.DeepSkyBlue);
        Assert.True(await TryCreateSampleVideoAsync(ffmpeg, Path.Combine(dir1Mov, "IMG_8888.mov"), 2, "dodgerblue"));

        // Cặp 2 (Chiều 2: MOV ngắn 2s trước -> Ảnh sau)
        string dir2Mov = Path.Combine(_testRoot, "apple_dir2_mov");
        string dir2Img = Path.Combine(_testRoot, "apple_dir2_img");
        Assert.True(await TryCreateSampleVideoAsync(ffmpeg, Path.Combine(dir2Mov, "IMG_9999.mov"), 2, "seagreen"));
        CreateSampleImage(Path.Combine(dir2Img, "IMG_9999.jpg"), MagickColors.MediumSeaGreen);

        // Cặp 3 (Video dài 8s cùng tên -> KHÔNG được ghép nhầm thành Live Photo!)
        string dirLong = Path.Combine(_testRoot, "apple_dir_long");
        CreateSampleImage(Path.Combine(dirLong, "VACATION.jpg"), MagickColors.OrangeRed);
        Assert.True(await TryCreateSampleVideoAsync(ffmpeg, Path.Combine(dirLong, "VACATION.mov"), 8, "orange"));

        using var session = VaultSession.Open(vaultDir);

        // Chiều 1
        await session.ImportService.ImportFolderAsync(dir1Img);
        await session.ImportService.ImportFolderAsync(dir1Mov);

        // Chiều 2
        await session.ImportService.ImportFolderAsync(dir2Mov);
        await session.ImportService.ImportFolderAsync(dir2Img);

        // Video dài 8s
        await session.ImportService.ImportFolderAsync(dirLong);

        var livePhotos = session.Repository.QueryMedia(kindFilter: MediaKind.LivePhoto);
        Assert.Equal(2, livePhotos.Count);
        foreach (var lp in livePhotos)
        {
            Assert.False(string.IsNullOrWhiteSpace(lp.LiveVideoRelativePath));
            Assert.Contains("_live.mov", lp.LiveVideoRelativePath);
            Assert.True(File.Exists(session.Paths.ToFullPath(lp.LiveVideoRelativePath!)));
        }

        // Video dài 8s vẫn đứng riêng là Video, không bị nuốt vào Live Photo
        var standaloneVideos = session.Repository.QueryMedia(kindFilter: MediaKind.Video);
        Assert.Single(standaloneVideos);
        Assert.Equal("VACATION.mov", standaloneVideos[0].OriginalFileName);
    }

    [Fact]
    public async Task AndroidMotionPhoto_DetectsAndExtractsEmbeddedMp4WithoutModifyingOriginal()
    {
        string vaultDir = Path.Combine(_testRoot, "MotionPhotoVault");
        string? ffmpeg = new FfmpegLocator(new VaultPaths(vaultDir)).FindFfmpegPath();
        if (string.IsNullOrEmpty(ffmpeg))
            return;

        string srcDir = Path.Combine(_testRoot, "motion_src");
        string plainJpg = Path.Combine(_testRoot, "base_frame.jpg");
        string rawMp4 = Path.Combine(_testRoot, "embedded_clip.mp4");
        string motionJpg = Path.Combine(srcDir, "Sunset_Motion.jpg"); // Cố tình KHÔNG đặt tên MVIMG_ để test phát hiện qua luồng MP4 nhúng

        CreateSampleImage(plainJpg, MagickColors.Violet, MagickFormat.Jpeg, 200, 150);
        Assert.True(await TryCreateSampleVideoAsync(ffmpeg, rawMp4, 1, "purple"));

        Directory.CreateDirectory(srcDir);
        byte[] jpgBytes = await File.ReadAllBytesAsync(plainJpg);
        byte[] mp4Bytes = await File.ReadAllBytesAsync(rawMp4);
        await using (var fs = File.Create(motionJpg))
        {
            await fs.WriteAsync(jpgBytes);
            await fs.WriteAsync(mp4Bytes);
        }

        string originalHash = await Sha256Hasher.ComputeFileHashAsync(motionJpg);

        using var session = VaultSession.Open(vaultDir);
        var report = await session.ImportService.ImportFolderAsync(srcDir);
        Assert.Equal(1, report.ImportedCount);

        var liveItems = session.Repository.QueryMedia(kindFilter: MediaKind.LivePhoto);
        Assert.Single(liveItems);
        Assert.Equal("Sunset_Motion.jpg", liveItems[0].OriginalFileName);

        // Trích xuất luồng MP4 nhúng để phát trong Lightbox -> phải khớp chính xác byte MP4 gốc!
        string storedImageFull = session.Paths.ToFullPath(liveItems[0].RelativePath);
        string extractedPath = Path.Combine(_testRoot, "extracted_motion.mp4");
        string? resultPath = MotionPhotoExtractor.ExtractEmbeddedMp4ToFile(storedImageFull, extractedPath);

        Assert.NotNull(resultPath);
        Assert.True(File.Exists(resultPath));
        Assert.Equal(mp4Bytes, await File.ReadAllBytesAsync(resultPath!));

        // Đảm bảo tệp ảnh gốc trong kho không bị thay đổi 1 byte nào
        Assert.Equal(originalHash, await Sha256Hasher.ComputeFileHashAsync(storedImageFull));
    }

    [Fact]
    public async Task ImportQueue_PauseThenCancelActiveTask_DoesNotBusySpinAndKeepsNextTaskPaused()
    {
        string vaultDir = Path.Combine(_testRoot, "QueuePauseCancelVault");
        string batch1Dir = Path.Combine(_testRoot, "q_batch1");
        string batch2Dir = Path.Combine(_testRoot, "q_batch2");
        for (int i = 0; i < 6; i++)
        {
            CreateSampleImage(Path.Combine(batch1Dir, $"b1_{i:00}.jpg"), MagickColors.SteelBlue, MagickFormat.Jpeg, 80 + i * 5, 60 + i * 5);
            CreateSampleImage(Path.Combine(batch2Dir, $"b2_{i:00}.jpg"), MagickColors.SeaGreen, MagickFormat.Jpeg, 90 + i * 5, 70 + i * 5);
        }

        using var session = VaultSession.Open(vaultDir);
        session.ImportQueue.Pause();

        var t1 = session.ImportQueue.EnqueuePaths(new[] { batch1Dir }, "Batch 1");
        var t2 = session.ImportQueue.EnqueuePaths(new[] { batch2Dir }, "Batch 2");

        // Khi đang Pause, hủy t1 -> t1 chuyển Cancelled, hàng đợi vẫn giữ trạng thái IsPaused = true, t2 KHÔNG tự chạy
        session.ImportQueue.CancelTask(t1.TaskId);
        await Task.Delay(250);

        Assert.Equal(QueueTaskStatus.Cancelled, t1.Status);
        Assert.True(session.ImportQueue.IsPaused);
        Assert.Equal(QueueTaskStatus.Queued, t2.Status);

        // Tiếp tục -> t2 hoàn thành sạch sẽ với đủ 6 ảnh và bắn TaskProgressDelta đủ 6 lần/tổng cộng 6 ảnh
        int deltaImportedSum = 0;
        session.ImportQueue.TaskProgressDelta += (task, addedImp, _) =>
        {
            if (task.TaskId == t2.TaskId)
                Interlocked.Add(ref deltaImportedSum, addedImp);
        };

        var t2Done = new TaskCompletionSource<QueuedImportTask>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ImportQueue.TaskFinished += finished =>
        {
            if (finished.TaskId == t2.TaskId)
                t2Done.TrySetResult(finished);
        };

        session.ImportQueue.Resume();
        var completed = await t2Done.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(QueueTaskStatus.Completed, completed.Status);
        Assert.Equal(6, completed.Report?.ImportedCount);
        Assert.Equal(6, deltaImportedSum);
        Assert.True(completed.TotalBytes > 0);
        Assert.Equal(completed.TotalBytes, completed.ProcessedBytes);
        Assert.Equal(100.0, completed.ProgressPercent);
    }

    [Fact]
    public async Task ImportQueue_DuplicateActiveBatchIsSkipped_AndRetryRequeuesCancelledTask()
    {
        string vaultDir = Path.Combine(_testRoot, "QueueDupRetryVault");
        string batchDir = Path.Combine(_testRoot, "q_dup_batch");
        CreateSampleImage(Path.Combine(batchDir, "img1.jpg"), MagickColors.Coral);
        CreateSampleImage(Path.Combine(batchDir, "img2.jpg"), MagickColors.Gold);

        using var session = VaultSession.Open(vaultDir);
        session.ImportQueue.Pause();

        bool added1 = session.ImportQueue.TryEnqueuePaths(new[] { batchDir }, out var task1, "Drop 1");
        bool added2 = session.ImportQueue.TryEnqueuePaths(new[] { batchDir }, out var task2, "Drop 1 duplicate");

        Assert.True(added1);
        Assert.False(added2);
        Assert.Equal(task1.TaskId, task2.TaskId);

        // Hủy task1 rồi thử lại bằng RetryTask
        session.ImportQueue.CancelTask(task1.TaskId);
        Assert.Equal(QueueTaskStatus.Cancelled, task1.Status);

        var retried = session.ImportQueue.RetryTask(task1.TaskId);
        Assert.NotNull(retried);
        Assert.NotEqual(task1.TaskId, retried!.TaskId);

        var doneTcs = new TaskCompletionSource<QueuedImportTask>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ImportQueue.TaskFinished += finished =>
        {
            if (finished.TaskId == retried.TaskId)
                doneTcs.TrySetResult(finished);
        };

        session.ImportQueue.Resume();
        var finishedTask = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(QueueTaskStatus.Completed, finishedTask.Status);
        Assert.Equal(2, finishedTask.Report?.ImportedCount);
    }

    [Fact]
    public async Task ImportQueue_PersistsUnfinishedQueueToDisk_AndRecoversOnNextSession()
    {
        string vaultDir = Path.Combine(_testRoot, "QueuePersistVault");
        string batchDir = Path.Combine(_testRoot, "q_persist_batch");
        CreateSampleImage(Path.Combine(batchDir, "keep1.jpg"), MagickColors.MediumPurple);
        CreateSampleImage(Path.Combine(batchDir, "keep2.jpg"), MagickColors.MediumSlateBlue);

        // Phiên 1: xếp vào hàng đợi lúc đang Pause và đóng app ngang (chưa chạy xong)
        using (var session1 = VaultSession.Open(vaultDir))
        {
            session1.ImportQueue.Pause();
            session1.ImportQueue.EnqueuePaths(new[] { batchDir }, "Đợt bị ngắt giữa chừng", new ImportTargetContext(MarkAsLocked: true));
            Assert.True(File.Exists(session1.Paths.QueueStatePath));
        }

        // Phiên 2: mở lại kho -> phải phát hiện đúng 1 đợt dang dở và giữ nguyên cờ Locked!
        using var session2 = VaultSession.Open(vaultDir);
        Assert.Single(session2.ImportQueue.RecoveredTasks);
        Assert.True(session2.ImportQueue.RecoveredTasks[0].TargetContext?.MarkAsLocked);

        var doneTcs = new TaskCompletionSource<QueuedImportTask>(TaskCreationOptions.RunContinuationsAsynchronously);
        session2.ImportQueue.TaskFinished += finished => doneTcs.TrySetResult(finished);

        int resumed = session2.ImportQueue.ResumeRecoveredTasks();
        Assert.Equal(1, resumed);

        var completed = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(QueueTaskStatus.Completed, completed.Status);
        Assert.Equal(2, completed.Report?.ImportedCount);

        // Kiểm tra cả 2 ảnh nằm trong Locked Folder và không lộ ở Thư viện chính
        Assert.Empty(session2.Repository.QueryMedia());
        Assert.Equal(2, session2.Repository.QueryMedia(onlyLocked: true).Count);
        // Sau khi chạy xong, queue_state.json phải được dọn sạch (không hỏi lại lần sau)
        Assert.False(File.Exists(session2.Paths.QueueStatePath));
    }

    [Fact]
    public void ValidateDroppedPaths_RejectsFakeRarAndUnsupportedTypes_WhileAcceptingValidMedia()
    {
        string vaultDir = Path.Combine(_testRoot, "ValidateRarVault");
        string dropDir = Path.Combine(_testRoot, "drop_mixed");
        Directory.CreateDirectory(dropDir);

        string goodImg = Path.Combine(dropDir, "valid_photo.jpg");
        string fakeRar = Path.Combine(dropDir, "broken.rar");
        string junkTxt = Path.Combine(dropDir, "notes.txt");
        string junkExe = Path.Combine(dropDir, "setup.exe");

        CreateSampleImage(goodImg, MagickColors.DodgerBlue);
        File.WriteAllText(fakeRar, "not a real rar archive header");
        File.WriteAllText(junkTxt, "plain text");
        File.WriteAllBytes(junkExe, new byte[] { 0x4D, 0x5A, 0x90, 0x00 });

        using var session = VaultSession.Open(vaultDir);
        var result = session.ImportService.ValidateDroppedPaths(new[] { dropDir });

        Assert.Single(result.ValidMediaFiles);
        Assert.Empty(result.ValidRarFiles);
        Assert.Equal(3, result.RejectedReasons.Count);
        Assert.Contains(result.RejectedReasons, r => r.Contains("broken.rar"));
        Assert.Contains(result.RejectedReasons, r => r.Contains("notes.txt"));
        Assert.Contains(result.RejectedReasons, r => r.Contains("setup.exe"));
    }

    [Fact]
    public async Task LocalAi_FaceClusteringAndManualEdits_RenameMergeHideAndPetDismissWorkCorrectly()
    {
        string vaultDir = Path.Combine(_testRoot, "AiClusterVault");
        string srcDir = Path.Combine(_testRoot, "ai_src");
        CreateSampleImage(Path.Combine(srcDir, "p1.jpg"), MagickColors.Red, MagickFormat.Jpeg, 120, 120);
        CreateSampleImage(Path.Combine(srcDir, "p2.jpg"), MagickColors.Blue, MagickFormat.Jpeg, 130, 130);
        CreateSampleImage(Path.Combine(srcDir, "p3.jpg"), MagickColors.Green, MagickFormat.Jpeg, 140, 140);

        using var session = VaultSession.Open(vaultDir);
        await session.ImportService.ImportFolderAsync(srcDir);
        var items = session.Repository.QueryMedia();
        Assert.Equal(3, items.Count);

        // Tạo 2 vector gần giống nhau (Person A) và 1 vector trực giao (Person B)
        var embA1 = new float[512]; embA1[0] = 0.98f; embA1[1] = 0.19f;
        var embA2 = new float[512]; embA2[0] = 0.96f; embA2[1] = 0.28f;
        var embB1 = new float[512]; embB1[10] = 1.0f;

        session.Repository.InsertMediaFace(new MediaFaceRecord { MediaId = items[0].Id, BboxW = 0.3f, BboxH = 0.3f, Confidence = 0.95f, Embedding = LocalVault.Core.AI.ArcFaceRecognizer.L2Normalize(embA1) });
        session.Repository.InsertMediaFace(new MediaFaceRecord { MediaId = items[1].Id, BboxW = 0.3f, BboxH = 0.3f, Confidence = 0.92f, Embedding = LocalVault.Core.AI.ArcFaceRecognizer.L2Normalize(embA2) });
        session.Repository.InsertMediaFace(new MediaFaceRecord { MediaId = items[2].Id, BboxW = 0.3f, BboxH = 0.3f, Confidence = 0.90f, Embedding = LocalVault.Core.AI.ArcFaceRecognizer.L2Normalize(embB1) });

        int clustered = session.AiScanner.ClusterUnassignedFaces();
        Assert.Equal(3, clustered);

        var groups = session.Repository.GetPeopleGroups();
        Assert.Equal(2, groups.Count);
        Assert.Equal(2, groups[0].MediaCount);
        Assert.Equal(1, groups[1].MediaCount);

        // Đổi tên -> Gộp -> Ẩn
        session.Repository.RenamePerson(groups[0].Id, "Khoa");
        session.Repository.MergePeople(groups[1].Id, groups[0].Id);
        var merged = session.Repository.GetPeopleGroups();
        Assert.Single(merged);
        Assert.Equal("Khoa", merged[0].Name);
        Assert.Equal(3, merged[0].MediaCount);

        // Gỡ 1 ảnh khỏi người này
        session.Repository.RemoveMediaFromPerson(merged[0].Id, items[2].Id);
        Assert.Equal(2, session.Repository.QueryMediaByPerson(merged[0].Id).Count);

        // Ẩn người
        session.Repository.SetPersonHidden(merged[0].Id, true);
        Assert.Empty(session.Repository.GetPeopleGroups(includeHidden: false));
        Assert.Single(session.Repository.GetPeopleGroups(includeHidden: true));

        // Thú cưng: thêm & loại trừ (không bị ghi đè lại)
        session.Repository.InsertMediaPets(items[0].Id, new[] { new MediaPetRecord { MediaId = items[0].Id, PetKind = "cat", Confidence = 0.88f } });
        Assert.Single(session.Repository.QueryMediaByPets("cat"));
        session.Repository.DismissPetForMedia(items[0].Id);
        Assert.Empty(session.Repository.QueryMediaByPets("cat"));
        session.Repository.InsertMediaPets(items[0].Id, new[] { new MediaPetRecord { MediaId = items[0].Id, PetKind = "cat", Confidence = 0.95f } });
        Assert.Empty(session.Repository.QueryMediaByPets("cat"));
    }

    [Fact]
    public void LocalAi_RealOnnxModelsLoadAndRunInferenceWithoutTensorErrors()
    {
        string modelsDir = @"D:\coding\LocalVault\models";
        string detPath = Path.Combine(modelsDir, "faces", "det_500m.onnx");
        string recPath = Path.Combine(modelsDir, "faces", "w600k_mbf.onnx");
        string petPath = Path.Combine(modelsDir, "pets", "yolov8n.onnx");
        if (!File.Exists(detPath) || !File.Exists(recPath) || !File.Exists(petPath))
            return;

        byte[] dummyRgb = new byte[320 * 240 * 3];
        using (var det = new LocalVault.Core.AI.ScrfdFaceDetector(detPath, preferGpu: true))
        {
            var faces = det.Detect(dummyRgb, 320, 240);
            Assert.NotNull(faces);
        }

        using (var rec = new LocalVault.Core.AI.ArcFaceRecognizer(recPath, preferGpu: true))
        {
            var emb = rec.ExtractEmbedding(dummyRgb, 320, 240, new LocalVault.Core.AI.DetectedFace { X1 = 50, Y1 = 50, X2 = 150, Y2 = 150 });
            Assert.Equal(512, emb.Length);
        }

        using (var pet = new LocalVault.Core.AI.YoloPetDetector(petPath, preferGpu: true))
        {
            var pets = pet.Detect(dummyRgb, 320, 240);
            Assert.NotNull(pets);
        }
    }

    [Fact]
    public async Task OfflineGeocoder_ResolvesVietnamAndWorldPlaces_AndGroupsByPlaceCorrectly()
    {
        string geoGz = @"D:\coding\LocalVault\models\geo\places.tsv.gz";
        if (!File.Exists(geoGz))
            return;

        var geocoder = new OfflineGeocoderService(geoGz);
        var hanoi = geocoder.Lookup(21.0285, 105.8542);
        var hcm = geocoder.Lookup(10.7769, 106.7009);
        var tokyo = geocoder.Lookup(35.6762, 139.6503);
        var binhGiang = geocoder.Lookup(20.876582, 106.203117);
        var thanhThuy = geocoder.Lookup(21.047202, 105.291781);
        var tuLiem = geocoder.Lookup(21.045890, 105.748570);

        Assert.NotNull(hanoi);
        Assert.Equal("VN", hanoi!.Value.CountryCode);
        Assert.Contains("Việt Nam", hanoi.Value.CountryName);

        Assert.NotNull(hcm);
        Assert.Equal("VN", hcm!.Value.CountryCode);

        Assert.NotNull(tokyo);
        Assert.Equal("JP", tokyo!.Value.CountryCode);

        // Kiểm chứng không còn trả tên thôn/xóm cũ (Phú Cu, Xuân Trùng, Văn Trì)
        Assert.NotNull(binhGiang);
        Assert.NotEqual("Phú Cu", binhGiang!.Value.PlaceName);
        Assert.Equal("Bình Giang", binhGiang.Value.PlaceName);
        Assert.Equal("Hải Phòng, Việt Nam", binhGiang.Value.CountryName);

        Assert.NotNull(thanhThuy);
        Assert.NotEqual("Xuân Trùng", thanhThuy!.Value.PlaceName);
        Assert.Equal("Thanh Thủy", thanhThuy.Value.PlaceName);
        Assert.Equal("Phú Thọ, Việt Nam", thanhThuy.Value.CountryName);

        Assert.NotNull(tuLiem);
        Assert.NotEqual("Văn Trì", tuLiem!.Value.PlaceName);
        Assert.Equal("Hà Nội, Việt Nam", tuLiem.Value.CountryName);

        // Kiểm tra nhóm địa điểm & truy vấn ảnh theo địa điểm trong DB
        string vaultDir = Path.Combine(_testRoot, "PlacesVault");
        string srcDir = Path.Combine(_testRoot, "places_src");
        CreateSampleImage(Path.Combine(srcDir, "hn1.jpg"), MagickColors.Crimson, MagickFormat.Jpeg, 120, 120);
        CreateSampleImage(Path.Combine(srcDir, "hn2.jpg"), MagickColors.Navy, MagickFormat.Jpeg, 130, 130);

        using var session = VaultSession.Open(vaultDir);
        await session.ImportService.ImportFolderAsync(srcDir);
        var items = session.Repository.QueryMedia();

        // Gán tọa độ GPS & tên địa danh cho 2 ảnh
        using (var conn = session.ConnectionFactory.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE media_items SET latitude = 21.0285, longitude = 105.8542, place_city = NULL WHERE id IN ($a, $b);";
            cmd.Parameters.AddWithValue("$a", items[0].Id);
            cmd.Parameters.AddWithValue("$b", items[1].Id);
            cmd.ExecuteNonQuery();
        }

        int backfilled = geocoder.BackfillMissingPlaces(session.Repository);
        Assert.Equal(2, backfilled);

        var placeGroups = session.Repository.GetPlaceGroups();
        Assert.Single(placeGroups);
        Assert.Equal(2, placeGroups[0].MediaCount);

        var placeMedia = session.Repository.QueryMediaByPlace(placeGroups[0].PlaceKey);
        Assert.Equal(2, placeMedia.Count);
    }

    [Fact]
    public async Task TakeoutInboxWatcher_IgnoresTempDownloads_EnqueuesValidZip_AndAutoDeletesOnlyWhenEnabled()
    {
        string vaultDir = Path.Combine(_testRoot, "InboxWatcherVault");
        using var session = VaultSession.Open(vaultDir);
        string inbox = session.TakeoutInboxWatcher.InboxDirectory;
        Directory.CreateDirectory(inbox);

        // 1. Tạo file tải dở (.crdownload) và file ZIP giả/hỏng -> PHẢI bỏ qua hoàn toàn
        File.WriteAllBytes(Path.Combine(inbox, "takeout-001.zip.crdownload"), new byte[] { 1, 2, 3, 4 });
        File.WriteAllText(Path.Combine(inbox, "corrupt.zip"), "not a valid zip");

        // 2. Tạo 1 gói ZIP Takeout hợp lệ chứa ảnh thật
        string sampleImg = Path.Combine(_testRoot, "inbox_sample.jpg");
        CreateSampleImage(sampleImg, MagickColors.Teal, MagickFormat.Jpeg, 140, 100);
        string validZip = Path.Combine(inbox, "takeout-2026-001.zip");
        using (var za = System.IO.Compression.ZipFile.Open(validZip, System.IO.Compression.ZipArchiveMode.Create))
        {
            za.CreateEntryFromFile(sampleImg, "Takeout/Google Photos/Photos from 2026/inbox_sample.jpg");
        }

        var doneTcs = new TaskCompletionSource<QueuedImportTask>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ImportQueue.TaskFinished += t => doneTcs.TrySetResult(t);

        // Mặc định AutoDeleteVerifiedTakeoutZip = false -> giữ nguyên ZIP sau khi nhập xong
        Assert.False(session.Config.AutoDeleteVerifiedTakeoutZip);
        int enqueued = session.TakeoutInboxWatcher.ScanNow(requireTwoCycleStability: false);
        Assert.Equal(1, enqueued);

        var finished = await doneTcs.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(QueueTaskStatus.Completed, finished.Status);
        Assert.Equal(1, finished.Report?.ImportedCount);
        Assert.True(File.Exists(validZip));
        // Quét lại lần 2 không xếp trùng ZIP đã xử lý
        Assert.Equal(0, session.TakeoutInboxWatcher.ScanNow(requireTwoCycleStability: false));

        // 3. Khi bật AutoDeleteVerifiedTakeoutZip = true -> ZIP hợp lệ thứ 2 tự xóa sau khi xác minh SHA-256 0 lỗi
        session.Config.AutoDeleteVerifiedTakeoutZip = true;
        string sampleImg2 = Path.Combine(_testRoot, "inbox_sample2.jpg");
        CreateSampleImage(sampleImg2, MagickColors.Orange, MagickFormat.Jpeg, 160, 110);
        string validZip2 = Path.Combine(inbox, "takeout-2026-002.zip");
        using (var za = System.IO.Compression.ZipFile.Open(validZip2, System.IO.Compression.ZipArchiveMode.Create))
        {
            za.CreateEntryFromFile(sampleImg2, "Takeout/Google Photos/Photos from 2026/inbox_sample2.jpg");
        }

        var doneTcs2 = new TaskCompletionSource<QueuedImportTask>(TaskCreationOptions.RunContinuationsAsynchronously);
        session.ImportQueue.TaskFinished += t =>
        {
            if (t.Title.Contains("takeout-2026-002.zip"))
                doneTcs2.TrySetResult(t);
        };

        Assert.Equal(1, session.TakeoutInboxWatcher.ScanNow(requireTwoCycleStability: false));
        var finished2 = await doneTcs2.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(QueueTaskStatus.Completed, finished2.Status);
        Assert.Equal(1, finished2.Report?.ImportedCount);
        Assert.False(File.Exists(validZip2));
    }

    [Fact]
    public async Task DocumentOcr_RealTesseractReadsText_Fts5SearchesUnaccentedVietnamese_AndRespectsManualOverride()
    {
        // 1. Kiểm thử chuẩn hóa dấu tiếng Việt
        Assert.Equal("hoa don dien nuoc da thanh toan",
            LocalVault.Core.AI.VietnameseTextNormalizer.NormalizeForSearch("Hóa đơn  điện nước   Đã thanh toán"));

        // 2. Kiểm thử SQLite FTS5 & manual override
        string vaultDir = Path.Combine(_testRoot, "DocsOcrVault");
        string srcDir = Path.Combine(_testRoot, "docs_src");
        Directory.CreateDirectory(srcDir);

        string receiptImg = Path.Combine(srcDir, "receipt_test.png");
        // Tạo ảnh hóa đơn rõ nét chữ đen trên nền trắng để Tesseract 5 đọc thật!
        using (var img = new MagickImage(MagickColors.White, 900, 420))
        {
            new ImageMagick.Drawing.Drawables()
                .Font("Arial")
                .FontPointSize(38)
                .FillColor(MagickColors.Black)
                .Text(40, 90, "INVOICE / RECEIPT #2026")
                .Text(40, 165, "Customer: Nguyen Van Khoa")
                .Text(40, 240, "Total Amount: 450,000 VND")
                .Text(40, 315, "Payment: Vietcombank Transfer")
                .Draw(img);
            img.Write(receiptImg, MagickFormat.Png);
        }

        using var session = VaultSession.Open(vaultDir);
        await session.ImportService.ImportFolderAsync(srcDir);
        var items = session.Repository.QueryMedia();
        Assert.Single(items);

        string ocrDir = @"D:\coding\LocalVault\models\ocr";
        if (File.Exists(Path.Combine(ocrDir, "vie.traineddata")) && File.Exists(Path.Combine(ocrDir, "eng.traineddata")))
        {
            using var engine = new Tesseract.TesseractEngine(ocrDir, "vie+eng", Tesseract.EngineMode.Default);
            var (cleaned, normalized, conf) = LocalVault.Core.AI.DocumentOcrService.ExtractTextFromImage(engine, receiptImg);
            bool isDoc = LocalVault.Core.AI.DocumentOcrService.ClassifyAsDocument(cleaned, normalized, conf, "receipt_test.png");

            Assert.Contains("invoice", normalized);
            Assert.Contains("vietcombank", normalized);
            Assert.True(isDoc);

            session.Repository.SaveMediaOcrResult(items[0].Id, cleaned, normalized, isDoc);
        }
        else
        {
            session.Repository.SaveMediaOcrResult(
                items[0].Id,
                "Hóa đơn tiền điện 450.000 VNĐ Vietcombank",
                LocalVault.Core.AI.VietnameseTextNormalizer.NormalizeForSearch("Hóa đơn tiền điện 450.000 VNĐ Vietcombank"),
                isDocument: true);
        }

        // Tìm kiếm không dấu trên tab Documents & thanh tìm kiếm chính
        Assert.Single(session.Repository.QueryDocuments("docs", searchQuery: "vietcombank"));
        Assert.Single(session.Repository.QueryMedia(searchQuery: "vietcombank"));

        // Ghi đè thủ công: gỡ khỏi Documents -> quét OCR lại KHÔNG được ghi đè lại thành tài liệu!
        session.Repository.SetMediaDocumentManualOverride(items[0].Id, isDocument: false);
        Assert.Empty(session.Repository.QueryDocuments("docs"));
        session.Repository.SaveMediaOcrResult(items[0].Id, "INVOICE Vietcombank", "invoice vietcombank", isDocument: true);
        Assert.Empty(session.Repository.QueryDocuments("docs"));
        // Nhưng vẫn tìm thấy trong "Mọi ảnh có chữ OCR"
        Assert.Single(session.Repository.QueryDocuments("has_text"));
    }

    [Fact]
    public async Task LockedFolder_DragDropIsolation_KeepsFilesFoldersZipsAndDuplicatesStrictlyInsideLocked()
    {
        string srcDir = Path.Combine(_testRoot, "locked_drop_src");
        string subDir = Path.Combine(srcDir, "secret_folder");
        string vaultDir = Path.Combine(_testRoot, "LockedIsolationVault");

        string looseSecret = Path.Combine(srcDir, "secret_loose.jpg");
        string folderSecret = Path.Combine(subDir, "secret_folder_img.png");
        string zipSrc = Path.Combine(_testRoot, "secret_zip_img.jpg");
        string secretZip = Path.Combine(srcDir, "secret_takeout.zip");
        string sharedDupFile = Path.Combine(srcDir, "shared_same_bytes.jpg");

        CreateSampleImage(looseSecret, MagickColors.DarkRed, MagickFormat.Jpeg);
        CreateSampleImage(folderSecret, MagickColors.DarkBlue, MagickFormat.Png);
        CreateSampleImage(zipSrc, MagickColors.DarkGreen, MagickFormat.Jpeg);
        CreateSampleImage(sharedDupFile, MagickColors.Gold, MagickFormat.Jpeg);

        using (var z = ZipFile.Open(secretZip, ZipArchiveMode.Create))
        {
            z.CreateEntryFromFile(zipSrc, "Takeout/Google Photos/SecretAlbumName/secret_zip_img.jpg");
        }

        using var session = VaultSession.Open(vaultDir);
        var lockedCtx = new ImportTargetContext(MarkAsLocked: true);

        // 1. Kéo file lẻ + thư mục + .zip vào Locked Folder
        var lockedReport = await session.ImportService.ImportDroppedPathsAsync(
            new[] { looseSecret, subDir, secretZip, sharedDupFile },
            targetContext: lockedCtx);
        Assert.Equal(4, lockedReport.ImportedCount);
        Assert.Equal(0, lockedReport.FailedCount);

        // 2. Chỉ hiển thị trong Locked Folder, hoàn toàn ẩn khỏi Library, Album, Search, Duplicates
        Assert.Equal(4, session.Repository.QueryMedia(onlyLocked: true).Count);
        Assert.Empty(session.Repository.QueryMedia());
        Assert.Empty(session.Repository.QueryMedia(searchQuery: "secret"));
        Assert.Empty(session.Repository.GetAlbums()); // Không tạo album công khai từ tên thư mục trong ZIP!
        Assert.Empty(session.Repository.GetPendingDuplicates());
        Assert.Equal(0, session.Repository.GetSummaryCounts().PendingDuplicateCount);

        // 3. Nhập cùng tệp đó vào Thư viện công khai -> KHÔNG rò rỉ / KHÔNG đụng vào Locked Folder
        var publicReport = await session.ImportService.ImportDroppedPathsAsync(new[] { sharedDupFile });
        Assert.Equal(1, publicReport.ImportedCount);
        Assert.Equal(0, publicReport.DuplicatePendingCount);
        Assert.Single(session.Repository.QueryMedia());
        Assert.Equal(4, session.Repository.QueryMedia(onlyLocked: true).Count);
        Assert.Empty(session.Repository.GetPendingDuplicates());

        // 4. Kéo lặp lại file đã có trong Locked Folder -> KHÔNG rò rỉ sang màn Trùng lặp công khai
        var lockedDupReport = await session.ImportService.ImportDroppedPathsAsync(
            new[] { looseSecret },
            targetContext: lockedCtx);
        Assert.Equal(1, lockedDupReport.DuplicatePendingCount);
        Assert.Empty(session.Repository.GetPendingDuplicates());
        Assert.Equal(0, session.Repository.GetSummaryCounts().PendingDuplicateCount);

        // 5. Ghép cặp Live Photo không được xuyên biên Locked <-> Public
        string pairKey = VaultImportService.ComputeLivePairKey("secret_loose.jpg");
        Assert.Empty(session.Repository.FindPairingCandidateImages(pairKey, isLocked: false));
        Assert.Single(session.Repository.FindPairingCandidateImages(pairKey, isLocked: true));
    }

    [Fact]
    public async Task DismissScreenshotAndRemoveAlbumMembership_PreserveOriginalAndOtherAlbums()
    {
        string image = Path.Combine(_testRoot, "shots", "Screenshot_2026.jpg");
        string vault = Path.Combine(_testRoot, "shots-vault");
        CreateSampleImage(image, MagickColors.Purple, MagickFormat.Jpeg);
        using (var session = VaultSession.Open(vault))
        {
            await session.ImportService.ImportDroppedPathsAsync(new[] { image });
            var repo = session.Repository;
            long id = Assert.Single(repo.QueryMedia(onlyScreenshotsHeuristic: true)).Id;
            repo.DismissScreenshots(new[] { id });
            foreach (bool locked in new[] { false, true })
            {
                repo.SetLocked(id, locked);
                long first = repo.CreateAlbumStrict($"First-{locked}", locked);
                long second = repo.CreateAlbumStrict($"Second-{locked}", locked);
                repo.AddMediaToAlbum(first, id);
                repo.AddMediaToAlbum(second, id);
                repo.RemoveFromAlbum(first, new[] { id });
                Assert.Empty(repo.QueryMedia(albumId: first, onlyLocked: locked));
                Assert.Equal(id, Assert.Single(repo.QueryMedia(albumId: second, onlyLocked: locked)).Id);
                Assert.Single(repo.QueryMedia(onlyLocked: locked));
            }
            repo.SetLocked(id, false);
        }
        using var reopened = VaultSession.Open(vault);
        Assert.Empty(reopened.Repository.QueryMedia(onlyScreenshotsHeuristic: true));
        var original = Assert.Single(reopened.Repository.QueryMedia());
        Assert.True(File.Exists(reopened.Paths.ToFullPath(original.RelativePath)));
    }

    [Fact]
    public void UpgradeBackup_RotatesTwoSnapshotsAndOptimizationTrimsLegacyFiles()
    {
        using var session = VaultSession.Open(Path.Combine(_testRoot, "upgrades"));
        string dir = session.Paths.BackupsDirectory;
        string old = Path.Combine(dir, "pre_upgrade_20260101_010101.db");
        var repo = session.Repository;
        repo.BackupDatabaseTo(old);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        string manual = Path.Combine(dir, "pre_upgrade_manual.db");
        File.WriteAllText(manual, "keep");
        File.SetLastWriteTimeUtc(manual, DateTime.UtcNow.AddDays(-3));
        string legacy = Path.Combine(dir, "pre_upgrade_20260102_010101.db");
        repo.BackupDatabaseTo(legacy);
        File.SetLastWriteTimeUtc(legacy, DateTime.UtcNow.AddDays(-1));
        long oldSize = new FileInfo(old).Length;
        string latest = repo.BackupBeforeUpgrade(dir);
        var first = session.OptimizeDatabase();
        Assert.Equal(1, first.Deleted);
        Assert.Equal(oldSize, first.BackupBytes);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(legacy));
        Assert.True(File.Exists(latest));
        Assert.Equal(0, session.OptimizeDatabase().Deleted);

        repo.CreateAlbumStrict("Updated", false);
        Assert.Equal(latest, repo.BackupBeforeUpgrade(dir));
        Assert.Equal(latest, repo.BackupBeforeUpgrade(dir));
        Assert.True(File.Exists(legacy));
        var result = session.OptimizeDatabase();
        Assert.Equal(1, result.Deleted);
        Assert.Equal(0, result.Failed);
        Assert.False(File.Exists(legacy));
        Assert.True(File.Exists(Path.Combine(dir, "pre_upgrade_previous.db")));
        Assert.Equal("keep", File.ReadAllText(manual));
        Assert.Equal(0, session.OptimizeDatabase().Deleted);
        using var db = new Microsoft.Data.Sqlite.SqliteConnection(
            new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = latest, Pooling = false,
                Mode = Microsoft.Data.Sqlite.SqliteOpenMode.ReadOnly }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT name FROM albums;";
        Assert.Equal("Updated", cmd.ExecuteScalar());
    }

    [Fact]
    public async Task AlbumLock_RoundTripsAndRequiresFolderMembership()
    {
        string image = Path.Combine(_testRoot, "src", "lock.jpg");
        CreateSampleImage(image, MagickColors.Purple, MagickFormat.Jpeg);
        using var session = VaultSession.Open(Path.Combine(_testRoot, "album_lock"));
        await session.ImportService.ImportDroppedPathsAsync(new[] { image });
        var repo = session.Repository;
        var media = Assert.Single(repo.QueryMedia());
        long album = repo.CreateAlbumStrict("Trip", isLocked: false);
        long other = repo.CreateAlbumStrict("Private", isLocked: true);
        repo.AddMediaToAlbum(other, media.Id);
        Assert.Empty(repo.QueryMedia(albumId: other));
        repo.AddMediaToAlbum(album, media.Id);
        repo.SetAlbumLocked(album, true);
        Assert.Empty(repo.GetAlbums());
        Assert.Empty(repo.QueryMedia());
        Assert.Single(repo.QueryMedia(onlyLocked: true, albumId: album));
        Assert.Empty(repo.QueryMedia(onlyLocked: true, albumId: other));
        repo.SetAlbumLocked(album, false);
        Assert.Equal(album, Assert.Single(repo.GetAlbums()).Id);
        Assert.Equal(media.Id, Assert.Single(repo.QueryMedia(albumId: album)).Id);
        Assert.Empty(repo.QueryMedia(onlyLocked: true));
    }

    [Fact]
    public async Task LockedAlbums_StayCompletelyHiddenFromPublicAlbumsAndLibrary()
    {
        string srcDir = Path.Combine(_testRoot, "locked_album_src");
        string vaultDir = Path.Combine(_testRoot, "LockedAlbumVault");
        string imgPath = Path.Combine(srcDir, "private_trip.jpg");
        string zipPath = Path.Combine(srcDir, "private_pack.zip");
        string zipImgSrc = Path.Combine(srcDir, "inside_locked_zip.png");

        CreateSampleImage(imgPath, MagickColors.MediumVioletRed, MagickFormat.Jpeg);
        CreateSampleImage(zipImgSrc, MagickColors.MidnightBlue, MagickFormat.Png);
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            z.CreateEntryFromFile(zipImgSrc, "Takeout/Google Photos/IgnoredSubAlbum/inside_locked_zip.png");
        }

        using var session = VaultSession.Open(vaultDir);
        long pubAlbumId = session.Repository.CreateAlbumStrict("PublicTrip", isLocked: false);
        long lockedAlbumId = session.Repository.CreateAlbumStrict("PrivateTrip", isLocked: true);

        // Danh sách Album công khai & Albums Locked tách biệt hoàn toàn
        Assert.Single(session.Repository.GetAlbums(isLocked: false));
        Assert.Equal(pubAlbumId, session.Repository.GetAlbums(isLocked: false)[0].Id);
        Assert.Single(session.Repository.GetAlbums(isLocked: true));
        Assert.Equal(lockedAlbumId, session.Repository.GetAlbums(isLocked: true)[0].Id);

        // Dragging onto a locked album imports into Folder and links only that album.
        var ctx = new ImportTargetContext(TargetAlbumId: lockedAlbumId, TargetAlbumName: "PrivateTrip", MarkAsLocked: true);
        var report = await session.ImportService.ImportDroppedPathsAsync(new[] { imgPath, zipPath }, targetContext: ctx);
        Assert.Equal(2, report.ImportedCount);

        // Chỉ hiển thị trong album locked & Locked Folder
        Assert.Equal(2, session.Repository.QueryMedia(onlyLocked: true, albumId: lockedAlbumId).Count);
        Assert.Equal(2, session.Repository.QueryMedia(onlyLocked: true).Count);
        Assert.Equal(2, session.Repository.GetAlbums(isLocked: true)[0].MediaCount);

        // Ẩn hoàn toàn khỏi Thư viện, Album công khai, Tìm kiếm
        Assert.Empty(session.Repository.QueryMedia());
        Assert.Empty(session.Repository.QueryMedia(albumId: lockedAlbumId)); // không có onlyLocked
        Assert.Empty(session.Repository.QueryMedia(searchQuery: "private_trip"));
        Assert.Single(session.Repository.GetAlbums(isLocked: false)); // Không tạo album từ thư mục ZIP

        // GetOrCreateAlbum công khai KHÔNG được trả về id của album locked cùng tên
        Assert.Throws<InvalidOperationException>(() => session.Repository.GetOrCreateAlbum("PrivateTrip", isLocked: false));
    }

    [Fact]
    public async Task DriveScanner_ExcludesVaultAndSystemFolders_AndEstimatesDuplicates()
    {
        string simDrive = Path.Combine(_testRoot, "SimDriveScan");
        string vaultDir = Path.Combine(simDrive, "LocalVault");
        string familyDir = Path.Combine(simDrive, "Family_2025");
        string recycleDir = Path.Combine(simDrive, "$RECYCLE.BIN");
        string winDir = Path.Combine(simDrive, "Windows");

        Directory.CreateDirectory(familyDir);
        Directory.CreateDirectory(recycleDir);
        Directory.CreateDirectory(winDir);

        string existingPhoto = Path.Combine(familyDir, "already_in_vault.jpg");
        string newPhoto = Path.Combine(familyDir, "brand_new_photo.png");
        string ignoredRecycle = Path.Combine(recycleDir, "deleted.jpg");
        string ignoredWin = Path.Combine(winDir, "wallpaper.jpg");

        CreateSampleImage(existingPhoto, MagickColors.SteelBlue, MagickFormat.Jpeg);
        CreateSampleImage(newPhoto, MagickColors.Coral, MagickFormat.Png);
        CreateSampleImage(ignoredRecycle, MagickColors.Gray, MagickFormat.Jpeg);
        CreateSampleImage(ignoredWin, MagickColors.Black, MagickFormat.Jpeg);

        using var session = VaultSession.Open(vaultDir);
        var seedReport = await session.ImportService.ImportDroppedPathsAsync(new[] { existingPhoto });
        Assert.Equal(1, seedReport.ImportedCount);

        var scan = await session.DriveScanner.ScanAsync(simDrive);

        Assert.True(scan.IsSameVolumeAsVault);
        Assert.Single(scan.Folders);
        Assert.Equal(familyDir, scan.Folders[0].FolderPath);
        Assert.Equal(2, scan.TotalFiles);
        Assert.Equal(1, scan.EstimatedDuplicateCount);
        Assert.True(scan.SkippedSystemFolderCount >= 3); // LocalVault + $RECYCLE.BIN + Windows
    }

    [Fact]
    public async Task DriveScanner_SameVolumeMove_MovesAtomicallyWritesJournal_AndPreservesDuplicates()
    {
        string simDrive = Path.Combine(_testRoot, "SimDriveMove");
        string vaultDir = Path.Combine(simDrive, "LocalVault");
        string srcDir = Path.Combine(simDrive, "OldCameraRoll");
        Directory.CreateDirectory(srcDir);

        string photoMove = Path.Combine(srcDir, "trip_move_me.jpg");
        string photoDup = Path.Combine(srcDir, "trip_dup_keep_source.jpg");
        CreateSampleImage(photoMove, MagickColors.MediumSeaGreen, MagickFormat.Jpeg);
        CreateSampleImage(photoDup, MagickColors.OrangeRed, MagickFormat.Jpeg);

        using var session = VaultSession.Open(vaultDir);

        // Nhập trước bản photoDup theo chế độ Copy để tạo bản gốc trong kho
        var preReport = await session.ImportService.ImportDroppedPathsAsync(new[] { photoDup });
        Assert.Equal(1, preReport.ImportedCount);
        Assert.True(File.Exists(photoDup));

        // Chạy Move cùng ổ đĩa cho cả 2 file
        var moveCtx = new ImportTargetContext(MoveSourceOnSameVolume: true);
        var moveReport = await session.ImportService.ImportDroppedPathsAsync(
            new[] { photoMove, photoDup },
            targetContext: moveCtx);

        Assert.Equal(1, moveReport.ImportedCount);
        Assert.Equal(1, moveReport.DuplicatePendingCount);
        Assert.Equal(0, moveReport.FailedCount);

        // File mới phải đã di chuyển khỏi nguồn vào media/ và bật ReadOnly
        Assert.False(File.Exists(photoMove));
        var items = session.Repository.QueryMedia();
        var movedItem = Assert.Single(items, i => i.OriginalFileName == "trip_move_me.jpg");
        string movedFull = session.Paths.ToFullPath(movedItem.RelativePath);
        Assert.True(File.Exists(movedFull));

        // File trùng SHA-256 TUYỆT ĐỐI KHÔNG bị di chuyển hay xóa khỏi thư mục gốc!
        Assert.True(File.Exists(photoDup));
        Assert.Single(session.Repository.GetPendingDuplicates());

        // Nhật ký di chuyển logs/drive_move_journal.jsonl phải ghi nhận đường dẫn nguồn -> đích
        string journalPath = Path.Combine(session.Paths.LogsDirectory, "drive_move_journal.jsonl");
        Assert.True(File.Exists(journalPath));
        string journalText = await File.ReadAllTextAsync(journalPath);
        Assert.Contains("trip_move_me.jpg", journalText);
        Assert.Contains(movedItem.RelativePath, journalText);
    }

    [Fact]
    public void StartupRecovery_SameVolumeMoveUncommitted_RestoresSourceInsteadOfDeleting()
    {
        string simDrive = Path.Combine(_testRoot, "SimDriveCrashMove");
        string vaultDir = Path.Combine(simDrive, "LocalVault");
        string srcDir = Path.Combine(simDrive, "OriginalPhotos");
        Directory.CreateDirectory(srcDir);

        string originalPath = Path.Combine(srcDir, "precious_photo.jpg");

        using (var session = VaultSession.Open(vaultDir))
        {
            // Giả lập sự cố mất điện NGAY SAU KHI File.Move vào media/ nhưng CHƯA kịp InsertMedia vào DB
            string orphanRel = "media/2026/Q4/20261221_precious_uncommitted.jpg";
            string orphanFull = session.Paths.ToFullPath(orphanRel);
            Directory.CreateDirectory(Path.GetDirectoryName(orphanFull)!);
            CreateSampleImage(orphanFull, MagickColors.RoyalBlue, MagickFormat.Jpeg);

            long jobId = session.Repository.CreateImportJob("drive_scan_move", srcDir, 1);
            long itemId = session.Repository.CreateImportItem(jobId, originalPath);
            session.Repository.UpdateImportItemState(
                itemId,
                ImportItemState.MovedToVault,
                tempPartRelativePath: VaultImportService.SameVolumeMoveMarker,
                targetRelativePath: orphanRel,
                sha256: "abc123");
        }

        // Mở lại kho -> StartupRecoveryService phải KHÔI PHỤC tệp về originalPath thay vì xóa mất!
        using (var recoveredSession = VaultSession.Open(vaultDir))
        {
            Assert.True(File.Exists(originalPath));
            Assert.False(File.Exists(recoveredSession.Paths.ToFullPath("media/2026/Q4/20261221_precious_uncommitted.jpg")));
            Assert.True(recoveredSession.StartupRecoveryReport.RecoveredOrphanedRecords >= 1);
        }
    }

    [Fact]
    public async Task PerceptualHasher_AndSimilarScan_DetectsResizedPhotos_AndSafelyTrashesOnResolve()
    {
        string srcDir = Path.Combine(_testRoot, "phash_src");
        string vaultDir = Path.Combine(_testRoot, "PhashVault");
        Directory.CreateDirectory(srcDir);

        string hiResPath = Path.Combine(srcDir, "sunset_hires.jpg");
        string loResPath = Path.Combine(srcDir, "sunset_resized.png");
        string differentPath = Path.Combine(srcDir, "different_scene.jpg");

        // Tạo ảnh cảnh quan có độ tương phản/bố cục rõ nét (trời sáng trên, núi tối dưới, mặt trời góc trái)
        using (var img = new MagickImage(MagickColors.LightSkyBlue, 800, 600))
        {
            new ImageMagick.Drawing.Drawables()
                .FillColor(MagickColors.DarkSlateGray)
                .Rectangle(0, 320, 800, 600)
                .FillColor(MagickColors.Gold)
                .Circle(160, 140, 230, 140)
                .FillColor(MagickColors.Black)
                .Rectangle(520, 180, 720, 480)
                .Draw(img);
            img.Quality = 95;
            img.Write(hiResPath, MagickFormat.Jpeg);

            // Tạo bản nén lại / thu nhỏ độ phân giải 50% (SHA-256 hoàn toàn khác nhưng mắt nhìn giống hệt!)
            using var resized = img.Clone();
            resized.Resize(400, 300);
            resized.Write(loResPath, MagickFormat.Png);
        }

        // Tạo 1 ảnh hoàn toàn khác (bố cục đảo ngược dọc)
        using (var diff = new MagickImage(MagickColors.Black, 800, 600))
        {
            new ImageMagick.Drawing.Drawables()
                .FillColor(MagickColors.White)
                .Rectangle(0, 0, 380, 600)
                .FillColor(MagickColors.Crimson)
                .Rectangle(420, 40, 760, 260)
                .Draw(diff);
            diff.Write(differentPath, MagickFormat.Jpeg);
        }

        using var session = VaultSession.Open(vaultDir);
        var importReport = await session.ImportService.ImportDroppedPathsAsync(new[] { hiResPath, loResPath, differentPath });
        Assert.Equal(3, importReport.ImportedCount);

        // Quét tìm ảnh tương tự lần 1 -> phải tìm đúng 1 cặp (hiRes vs loRes), KHÔNG ghép với differentPath
        var scan1 = await session.DuplicateManager.ScanLibraryForSimilarPhotosAsync();
        Assert.Equal(1, scan1.NewPairsFound);

        var pending = session.Repository.GetPendingDuplicates();
        var pair = Assert.Single(pending);
        Assert.Equal(DuplicateMatchType.SimilarPerceptual, pair.MatchType);
        Assert.True(pair.SimilarityPercent >= 90.0);
        // Bản chất lượng cao hơn (800x600) phải được ưu tiên làm bản 1 (ExistingMedia)
        Assert.Equal("sunset_hires.jpg", pair.ExistingMedia?.OriginalFileName);
        Assert.Equal("sunset_resized.png", pair.IncomingOriginalName);

        // Quét lại lần 2 -> không được tạo trùng bản ghi cho cùng cặp đó
        var scan2 = await session.DuplicateManager.ScanLibraryForSimilarPhotosAsync();
        Assert.Equal(0, scan2.NewPairsFound);

        // Chọn Giữ bản 1 -> bản 2 phải được chuyển vào Thùng rác (có thể khôi phục), bản 1 còn nguyên
        await session.DuplicateManager.ResolveAsync(pair, DuplicateDecisionAction.KeepExisting);
        Assert.Empty(session.Repository.GetPendingDuplicates());
        Assert.Equal(2, session.Repository.QueryMedia().Count);
        var trashed = session.Repository.QueryMedia(onlyTrashed: true);
        Assert.Single(trashed);
        Assert.Equal("sunset_resized.png", trashed[0].OriginalFileName);
    }

    [Fact]
    public async Task TwoStagePartialHash_DetectsExactMatchAndMiddleByteChange_ForLargeFiles()
    {
        string dir = Path.Combine(_testRoot, "partial_hash_test");
        Directory.CreateDirectory(dir);

        // Tạo 2 tệp lớn 17 MB (>= ngưỡng 16 MB) giống nhau, và 1 tệp chỉ đổi 1 byte ở chính giữa
        string fileA = Path.Combine(dir, "big_a.bin");
        string fileB = Path.Combine(dir, "big_b.bin");
        string fileDiffMid = Path.Combine(dir, "big_mid_diff.bin");

        const int size = 17 * 1024 * 1024;
        byte[] data = new byte[size];
        new Random(42).NextBytes(data);

        await File.WriteAllBytesAsync(fileA, data);
        await File.WriteAllBytesAsync(fileB, data);
        data[size / 2] ^= 0xFF;
        await File.WriteAllBytesAsync(fileDiffMid, data);

        string? hashA = await Sha256Hasher.ComputePartialHashAsync(fileA);
        string? hashB = await Sha256Hasher.ComputePartialHashAsync(fileB);
        string? hashMid = await Sha256Hasher.ComputePartialHashAsync(fileDiffMid);

        Assert.False(string.IsNullOrWhiteSpace(hashA));
        Assert.Equal(hashA, hashB);
        Assert.NotEqual(hashA, hashMid);
    }

    [Fact]
    public async Task DuplicateManager_BulkResolveExactDuplicates_ResolvesAllAndAttachesAlbum()
    {
        string srcDir = Path.Combine(_testRoot, "bulk_dup_src");
        string vaultDir = Path.Combine(_testRoot, "BulkDupVault");
        Directory.CreateDirectory(srcDir);

        string orig = Path.Combine(srcDir, "orig.jpg");
        string dup1 = Path.Combine(srcDir, "dup1.jpg");
        string dup2 = Path.Combine(srcDir, "dup2.jpg");
        CreateSampleImage(orig, MagickColors.Teal, MagickFormat.Jpeg);
        File.Copy(orig, dup1);
        File.Copy(orig, dup2);

        using var session = VaultSession.Open(vaultDir);
        Assert.Equal(1, (await session.ImportService.ImportDroppedPathsAsync(new[] { orig })).ImportedCount);

        // Nhập 2 bản trùng lặp (1 bản có kèm tên Album mới)
        var r1 = await session.ImportService.ImportDroppedPathsAsync(new[] { dup1 });
        var r2 = await session.ImportService.ImportDroppedPathsAsync(
            new[] { dup2 },
            targetContext: new ImportTargetContext(TargetAlbumName: "DuLich2026"));

        Assert.Equal(1, r1.DuplicatePendingCount);
        Assert.Equal(1, r2.DuplicatePendingCount);

        var pending = session.Repository.GetPendingDuplicates();
        Assert.Equal(2, pending.Count);

        int resolved = await session.DuplicateManager.ResolveBulkAsync(pending, DuplicateDecisionAction.KeepExisting);
        Assert.Equal(2, resolved);
        Assert.Empty(session.Repository.GetPendingDuplicates());
        Assert.Single(session.Repository.QueryMedia());

        // Bản gốc trong kho vẫn phải được gắn vào Album mới từ bản trùng
        var albums = session.Repository.GetAlbums();
        var alb = Assert.Single(albums);
        Assert.Equal("DuLich2026", alb.Name);
        Assert.Equal(1, alb.MediaCount);
    }

    [Fact]
    public void VaultRepository_CombinedStructuredFilters_FilterByYearCameraPlaceKindAndFavorite()
    {
        string vaultDir = Path.Combine(_testRoot, "FilterFacetsVault");
        using var session = VaultSession.Open(vaultDir);

        session.Repository.InsertMedia(new MediaItem
        {
            Sha256 = new string('1', 64),
            RelativePath = "media/2024/Q2/a.jpg",
            OriginalFileName = "danang_2024.jpg",
            MediaType = MediaKind.Image,
            Extension = ".jpg",
            FileSize = 1000,
            DateTakenUtc = new DateTime(2024, 5, 10, 10, 0, 0, DateTimeKind.Utc),
            ImportedAtUtc = DateTime.UtcNow,
            CameraModel = "Pixel 9 Pro",
            PlaceCity = "Da Nang",
            IsFavorite = true
        });

        session.Repository.InsertMedia(new MediaItem
        {
            Sha256 = new string('2', 64),
            RelativePath = "media/2025/Q1/b.mp4",
            OriginalFileName = "hanoi_2025.mp4",
            MediaType = MediaKind.Video,
            Extension = ".mp4",
            FileSize = 5000,
            DateTakenUtc = new DateTime(2025, 2, 14, 10, 0, 0, DateTimeKind.Utc),
            ImportedAtUtc = DateTime.UtcNow,
            CameraModel = "iPhone 16 Pro",
            PlaceCity = "Hanoi",
            IsFavorite = false
        });

        var (years, cameras, places) = session.Repository.GetFilterFacets();
        Assert.Equal(new[] { 2025, 2024 }, years);
        Assert.Contains("Pixel 9 Pro", cameras);
        Assert.Contains("iPhone 16 Pro", cameras);
        Assert.Contains("Da Nang", places);
        Assert.Contains("Hanoi", places);

        var filtered1 = session.Repository.QueryMedia(
            kindFilter: MediaKind.Image,
            onlyFavorites: true,
            yearFilter: 2024,
            cameraFilter: "Pixel 9 Pro",
            placeFilter: "Da Nang");
        Assert.Single(filtered1);
        Assert.Equal("danang_2024.jpg", filtered1[0].OriginalFileName);

        var filteredEmpty = session.Repository.QueryMedia(yearFilter: 2024, placeFilter: "Hanoi");
        Assert.Empty(filteredEmpty);
    }

    [Fact]
    public async Task VaultIntegrityService_DetectsMissingAndBitRotCorruptedFiles()
    {
        string srcDir = Path.Combine(_testRoot, "integrity_src");
        string vaultDir = Path.Combine(_testRoot, "IntegrityVault");
        Directory.CreateDirectory(srcDir);

        string healthy = Path.Combine(srcDir, "ok.jpg");
        string toCorrupt = Path.Combine(srcDir, "bitrot.jpg");
        string toDelete = Path.Combine(srcDir, "missing.jpg");
        CreateSampleImage(healthy, MagickColors.ForestGreen, MagickFormat.Jpeg);
        CreateSampleImage(toCorrupt, MagickColors.Crimson, MagickFormat.Jpeg);
        CreateSampleImage(toDelete, MagickColors.Navy, MagickFormat.Jpeg);

        using var session = VaultSession.Open(vaultDir);
        var imp = await session.ImportService.ImportDroppedPathsAsync(new[] { healthy, toCorrupt, toDelete });
        Assert.Equal(3, imp.ImportedCount);

        // Chạy kiểm tra lần 1 -> 100% nguyên vẹn
        var cleanReport = await session.IntegrityService.RunCheckAsync(verifySha256: true);
        Assert.True(cleanReport.IsHealthy);
        Assert.Equal(3, cleanReport.HealthyCount);
        Assert.Empty(cleanReport.Issues);
        Assert.True(!string.IsNullOrWhiteSpace(cleanReport.LogFilePath) && File.Exists(cleanReport.LogFilePath));

        // Giả lập bit-rot (đổi đúng 1 byte giữ nguyên kích thước file) và mất 1 tệp vật lý
        var all = session.Repository.QueryMedia();
        var corruptItem = all.Single(m => m.OriginalFileName == "bitrot.jpg");
        var missingItem = all.Single(m => m.OriginalFileName == "missing.jpg");

        string corruptFull = session.Paths.ToFullPath(corruptItem.RelativePath);
        File.SetAttributes(corruptFull, FileAttributes.Normal);
        byte[] bytes = await File.ReadAllBytesAsync(corruptFull);
        bytes[bytes.Length / 2] ^= 0x5A;
        await File.WriteAllBytesAsync(corruptFull, bytes);

        string missingFull = session.Paths.ToFullPath(missingItem.RelativePath);
        File.SetAttributes(missingFull, FileAttributes.Normal);
        File.Delete(missingFull);

        // Chạy kiểm tra sâu SHA-256 -> phải bắt chính xác 1 tệp healthy, 1 missing, 1 sha256_mismatch!
        var badReport = await session.IntegrityService.RunCheckAsync(verifySha256: true);
        Assert.False(badReport.IsHealthy);
        Assert.Equal(1, badReport.HealthyCount);
        Assert.Equal(1, badReport.MissingCount);
        Assert.Equal(1, badReport.CorruptedCount);
        Assert.Contains(badReport.Issues, i => i.Kind == "sha256_mismatch" && i.OriginalFileName == "bitrot.jpg");
        Assert.Contains(badReport.Issues, i => i.Kind == "missing" && i.OriginalFileName == "missing.jpg");
    }

    [Fact]
    public async Task VaultBackupService_FullAndPartialRangeBackups_AreSelfContainedAndSetupRepairable()
    {
        string vaultDir = Path.Combine(_testRoot, "FullBakVault");
        string fullBakDir = Path.Combine(_testRoot, "ExternalDrive_FullBak");
        string partialBakDir = Path.Combine(_testRoot, "ExternalDrive_PartialBak");
        string srcDir = Path.Combine(_testRoot, "full_bak_src");
        Directory.CreateDirectory(srcDir);

        string imgOld = Path.Combine(srcDir, "old_2022.jpg");
        string imgRecent = Path.Combine(srcDir, "recent_2026.jpg");
        CreateSampleImage(imgOld, MagickColors.CornflowerBlue, MagickFormat.Jpeg);
        CreateSampleImage(imgRecent, MagickColors.SeaGreen, MagickFormat.Jpeg);

        using var session = VaultSession.Open(vaultDir);
        await session.ImportService.ImportDroppedPathsAsync(new[] { imgOld, imgRecent });

        var items = session.Repository.QueryMedia();
        var oldItem = items.Single(m => m.OriginalFileName == "old_2022.jpg");
        var recentItem = items.Single(m => m.OriginalFileName == "recent_2026.jpg");

        // Set explicit dates: oldItem in 2022-05-10, recentItem in 2026-11-20
        oldItem.DateTakenUtc = new DateTime(2022, 5, 10, 10, 0, 0, DateTimeKind.Utc);
        recentItem.DateTakenUtc = new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc);
        session.Repository.UpdateMediaAfterDeferredTakeout(oldItem);
        session.Repository.UpdateMediaAfterDeferredTakeout(recentItem);

        // 1. Block backing up inside active vault
        var insideCheck = session.BackupService.CheckDestination(
            session.BackupService.BuildPreview(new VaultBackupRequest(BackupScopeMode.FullVault)),
            Path.Combine(vaultDir, "sub_backup"));
        Assert.True(insideCheck.IsInsideActiveVault);

        // 2. Full Vault Backup -> copies both photos, thumbnails, vault.db & config.json (no app/models/cache/logs)
        var fullPreview = session.BackupService.BuildPreview(new VaultBackupRequest(BackupScopeMode.FullVault));
        Assert.Equal(2, fullPreview.PhotoCount);
        Assert.Equal(2, fullPreview.TotalMediaCount);

        var fullResult = await session.BackupService.ExecuteBackupAsync(fullPreview, fullBakDir);
        Assert.False(fullResult.WasCancelled);
        Assert.True(File.Exists(Path.Combine(fullBakDir, "data", "vault.db")));
        Assert.True(File.Exists(Path.Combine(fullBakDir, "data", "config.json")));
        Assert.False(Directory.Exists(Path.Combine(fullBakDir, "app")));

        // Verify Setup detects the backup folder as RepairRequired (install app without overwriting data!)
        string fakePayloadApp = Path.Combine(_testRoot, "FakePayloadForBak", "app");
        Directory.CreateDirectory(fakePayloadApp);
        File.WriteAllText(Path.Combine(fakePayloadApp, "version.json"), """{"version":"0.5.0"}""");
        var plan = PortableDeployerService.InspectDeploymentPlan(fakePayloadApp, fullBakDir);
        Assert.Equal(DeployPlanKind.RepairRequired, plan.Kind);

        // Re-running full backup is incremental -> skips existing synced files
        var fullResult2 = await session.BackupService.ExecuteBackupAsync(fullPreview, fullBakDir);
        Assert.Equal(0, fullResult2.FilesCopied);
        Assert.True(fullResult2.FilesSkippedUpToDate >= 2);

        // Open full backup directly as a vault -> both items healthy with SHA-256!
        using (var restoredFull = VaultSession.Open(fullBakDir))
        {
            Assert.Equal(2, restoredFull.Repository.QueryMedia().Count);
            var check = await restoredFull.IntegrityService.RunCheckAsync(verifySha256: true);
            Assert.True(check.IsHealthy);
        }

        // 3. Partial Backup (Recent 3 months from 2026-12-22 = Oct, Nov, Dec 2026!) -> ONLY recent_2026.jpg + pruned DB!
        var simNow = new DateTime(2026, 12, 22, 12, 0, 0, DateTimeKind.Local);
        var (yStart, yEnd, yDispStart, yDispEnd) = new VaultBackupRequest(BackupScopeMode.RecentYears, Amount: 1).ResolveRange(simNow);
        Assert.Equal(new DateTime(2026, 1, 1), yDispStart);
        Assert.Equal(new DateTime(2026, 12, 31), yDispEnd);

        var partialPreview = session.BackupService.BuildPreview(
            new VaultBackupRequest(BackupScopeMode.RecentMonths, Amount: 3),
            localNowOverride: simNow);
        Assert.Equal(new DateTime(2026, 10, 1), partialPreview.StartLocal);
        Assert.Equal(new DateTime(2026, 12, 31), partialPreview.EndLocal);
        Assert.Equal(1, partialPreview.PhotoCount);
        Assert.Equal(1, partialPreview.TotalMediaCount);

        var partialResult = await session.BackupService.ExecuteBackupAsync(partialPreview, partialBakDir);
        Assert.False(partialResult.WasCancelled);

        // Live vault MUST still have both items!
        Assert.Equal(2, session.Repository.QueryMedia().Count);

        // Partial backup MUST open cleanly with 1 item and 0 missing files!
        using (var restoredPartial = VaultSession.Open(partialBakDir))
        {
            var pItems = restoredPartial.Repository.QueryMedia();
            Assert.Single(pItems);
            Assert.Equal("recent_2026.jpg", pItems[0].OriginalFileName);
            var pCheck = await restoredPartial.IntegrityService.RunCheckAsync(verifySha256: true);
            Assert.True(pCheck.IsHealthy);
        }

        // 4. Custom Range Backup preview matches 2022 only
        var customPreview = session.BackupService.BuildPreview(
            new VaultBackupRequest(
                BackupScopeMode.CustomRange,
                StartDateLocal: new DateTime(2022, 1, 1),
                EndDateLocal: new DateTime(2022, 12, 31)));
        Assert.Equal(1, customPreview.PhotoCount);
        Assert.Contains(oldItem.Id, customPreview.IncludedMediaIds);

        // 5. ZIP Backup mode keeps exact folder structure inside archive & restores cleanly
        string zipOutDir = Path.Combine(_testRoot, "ExternalDrive_ZipBak");
        string zipExtractDir = Path.Combine(_testRoot, "ExternalDrive_ZipExtracted");
        var zipResult = await session.BackupService.ExecuteBackupAsync(fullPreview, zipOutDir, BackupOutputFormat.Zip);
        Assert.False(zipResult.WasCancelled);
        Assert.Equal(BackupOutputFormat.Zip, zipResult.OutputFormat);
        Assert.False(string.IsNullOrEmpty(zipResult.OutputZipPath));
        Assert.True(File.Exists(zipResult.OutputZipPath!));
        Assert.True(zipResult.TotalBackupBytes > 0);

        using (var archive = ZipFile.OpenRead(zipResult.OutputZipPath!))
        {
            var names = archive.Entries.Select(e => e.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.Contains("data/vault.db", names);
            Assert.Contains("data/config.json", names);
            Assert.Contains(names, n => n.StartsWith("media/", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(names, n => n.StartsWith("app/", StringComparison.OrdinalIgnoreCase));
        }

        ZipFile.ExtractToDirectory(zipResult.OutputZipPath!, zipExtractDir);
        using (var restoredZip = VaultSession.Open(zipExtractDir))
        {
            Assert.Equal(2, restoredZip.Repository.QueryMedia().Count);
            var zCheck = await restoredZip.IntegrityService.RunCheckAsync(verifySha256: true);
            Assert.True(zCheck.IsHealthy);
        }

        // Also check partial ZIP backup (only recent_2026.jpg)
        string partialZipOutDir = Path.Combine(_testRoot, "ExternalDrive_PartialZipBak");
        string partialZipExtractDir = Path.Combine(_testRoot, "ExternalDrive_PartialZipExtracted");
        var partialZipResult = await session.BackupService.ExecuteBackupAsync(partialPreview, partialZipOutDir, BackupOutputFormat.Zip);
        Assert.False(partialZipResult.WasCancelled);
        Assert.True(File.Exists(partialZipResult.OutputZipPath!));

        ZipFile.ExtractToDirectory(partialZipResult.OutputZipPath!, partialZipExtractDir);
        using (var restoredPartialZip = VaultSession.Open(partialZipExtractDir))
        {
            var pzItems = restoredPartialZip.Repository.QueryMedia();
            Assert.Single(pzItems);
            Assert.Equal("recent_2026.jpg", pzItems[0].OriginalFileName);
            var pzCheck = await restoredPartialZip.IntegrityService.RunCheckAsync(verifySha256: true);
            Assert.True(pzCheck.IsHealthy);
        }
    }

    [Fact]
    public async Task VaultRestoreService_HandlesIdempotencyOverlapHealLockedConflictAndTakeoutGuard()
    {
        string srcVaultDir = Path.Combine(_testRoot, "RstSrcVault");
        string dstVaultDir = Path.Combine(_testRoot, "RstDstVault");
        string zipADir = Path.Combine(_testRoot, "RstZipA");
        string zipBDir = Path.Combine(_testRoot, "RstZipB");
        string imgDir = Path.Combine(_testRoot, "RstImgs");
        Directory.CreateDirectory(imgDir);

        string p1 = Path.Combine(imgDir, "p1.jpg");
        string p2 = Path.Combine(imgDir, "p2.jpg");
        string p3 = Path.Combine(imgDir, "p3.jpg");
        CreateSampleImage(p1, MagickColors.Crimson, MagickFormat.Jpeg);
        CreateSampleImage(p2, MagickColors.Goldenrod, MagickFormat.Jpeg);
        CreateSampleImage(p3, MagickColors.RoyalBlue, MagickFormat.Jpeg);

        string zipAPath;
        string zipBPath;
        using (var src = VaultSession.Open(srcVaultDir))
        {
            await src.ImportService.ImportDroppedPathsAsync(new[] { p1, p2 });
            var itemsA = src.Repository.QueryMedia();
            var m1 = itemsA.Single(m => m.OriginalFileName == "p1.jpg");
            var m2 = itemsA.Single(m => m.OriginalFileName == "p2.jpg");
            m1.DateTakenUtc = new DateTime(2025, 1, 10, 10, 0, 0, DateTimeKind.Utc);
            m2.DateTakenUtc = new DateTime(2025, 6, 15, 10, 0, 0, DateTimeKind.Utc);
            src.Repository.UpdateMediaAfterDeferredTakeout(m1);
            src.Repository.UpdateMediaAfterDeferredTakeout(m2);
            src.Repository.UpdateDescription(m2.Id, "Old desc in A");
            long pubHoliday = src.Repository.GetOrCreateAlbum("Holiday", isLocked: false);
            src.Repository.AddMediaToAlbum(pubHoliday, m1.Id);

            // Create ZIP A (2025: p1 + p2)
            var prevA = src.BackupService.BuildPreview(new VaultBackupRequest(
                BackupScopeMode.CustomRange,
                StartDateLocal: new DateTime(2025, 1, 1),
                EndDateLocal: new DateTime(2025, 12, 31)));
            var resA = await src.BackupService.ExecuteBackupAsync(prevA, zipADir, BackupOutputFormat.Zip);
            zipAPath = resA.OutputZipPath!;

            // Verify manifest written into ZIP A
            using (var arch = ZipFile.OpenRead(zipAPath))
                Assert.NotNull(arch.GetEntry("data/backup_manifest.json"));

            // Advance time briefly so ZIP B manifest has a strictly newer timestamp, update p2 metadata & add p3
            await Task.Delay(50);
            src.Repository.UpdateDescription(m2.Id, "Updated desc in B");
            src.Repository.SetFavorite(m2.Id, true);
            await src.ImportService.ImportDroppedPathsAsync(new[] { p3 });
            var m3 = src.Repository.QueryMedia().Single(m => m.OriginalFileName == "p3.jpg");
            m3.DateTakenUtc = new DateTime(2026, 2, 10, 10, 0, 0, DateTimeKind.Utc);
            src.Repository.UpdateMediaAfterDeferredTakeout(m3);

            // Create ZIP B (2025-06 -> 2026-12: overlaps p2 + adds p3)
            var prevB = src.BackupService.BuildPreview(new VaultBackupRequest(
                BackupScopeMode.CustomRange,
                StartDateLocal: new DateTime(2025, 6, 1),
                EndDateLocal: new DateTime(2026, 12, 31)));
            var resB = await src.BackupService.ExecuteBackupAsync(prevB, zipBDir, BackupOutputFormat.Zip);
            zipBPath = resB.OutputZipPath!;
        }

        // Create a fake Google Takeout ZIP and verify guard rejects it cleanly
        string fakeTakeoutZip = Path.Combine(_testRoot, "takeout-fake.zip");
        using (var fs = File.Create(fakeTakeoutZip))
        using (var arch = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            var e = arch.CreateEntry("Takeout/Google Photos/Photos from 2025/a.jpg.supplemental-metadata.json");
            using var w = new StreamWriter(e.Open());
            w.Write("{}");
        }

        using var dst = VaultSession.Open(dstVaultDir);

        var takeoutPlan = await dst.RestoreService.InspectZipFilesAsync(new[] { fakeTakeoutZip });
        Assert.Equal(BackupZipValidationKind.LooksLikeTakeout, takeoutPlan.ZipInspections[0].ValidationKind);
        Assert.False(takeoutPlan.CanRestore);

        // Pre-create a Locked album named "Holiday" in dst to verify Locked scope isolation
        long lockedHolidayId = dst.Repository.GetOrCreateAlbum("Holiday", isLocked: true);

        // 1. Restore overlapping ZIP A + ZIP B together (passed intentionally out of order: B then A)
        var planAB = await dst.RestoreService.InspectZipFilesAsync(new[] { zipBPath, zipAPath });
        Assert.Equal(2, planAB.ValidZipsOldestFirst.Count);
        Assert.Equal(3, planAB.TotalNewMediaCount); // p1, p2 (deduplicated!), p3
        Assert.Equal(1, planAB.LockedAlbumConflictCount);

        var execAB = await dst.RestoreService.ExecuteRestoreAsync(planAB, RestoreConflictPolicy.PreferNewerBackup);
        Assert.False(execAB.WasCancelled);
        Assert.Equal(3, execAB.TotalNewAdded);
        Assert.Equal(1, execAB.LockedAlbumConflicts);
        Assert.True(File.Exists(execAB.PreRestoreDbBackupPath!));

        // Ensure p1 was NOT cross-linked into Locked album "Holiday"
        using (var conn = dst.ConnectionFactory.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM album_media WHERE album_id = $aid;";
            cmd.Parameters.AddWithValue("$aid", lockedHolidayId);
            Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar()));
        }

        var dstP2 = dst.Repository.QueryMedia().Single(m => m.OriginalFileName == "p2.jpg");
        Assert.Equal("Updated desc in B", dstP2.Description);
        Assert.True(dstP2.IsFavorite);

        // 2. Re-importing ZIP A + ZIP B again is completely idempotent & detected via restore_history.txt
        var planRepeat = await dst.RestoreService.InspectZipFilesAsync(new[] { zipAPath, zipBPath });
        Assert.Equal(2, planRepeat.AlreadyRestoredZipCount);
        Assert.Equal(0, planRepeat.TotalNewMediaCount);
        Assert.Equal(3, planRepeat.AlreadyPresentCount);

        // 3. Preserve Trash & Locked state even under PreferNewerBackup
        dst.Repository.SetLocked(dstP2.Id, true);
        dst.Repository.MoveToTrash(dstP2.Id);
        var planPreserve = await dst.RestoreService.InspectZipFilesAsync(new[] { zipBPath });
        Assert.Equal(1, planPreserve.ExistingInTrashCount);
        Assert.Equal(1, planPreserve.ExistingLockedCount);
        await dst.RestoreService.ExecuteRestoreAsync(planPreserve, RestoreConflictPolicy.PreferNewerBackup);
        var dstP2After = dst.Repository.GetAllMediaForBackup()
            .Single(m => m.OriginalFileName == "p2.jpg");
        Assert.True(dstP2After.IsLocked);
        Assert.NotNull(dstP2After.TrashedAtUtc);

        // 4. Heal a 1-byte-corrupted file on disk using ZIP A
        var dstP1 = dst.Repository.GetAllMediaForBackup()
            .Single(m => m.OriginalFileName == "p1.jpg");
        string dstP1Full = dst.Paths.ToFullPath(dstP1.RelativePath);
        ClearReadOnlyForTest(dstP1Full);
        byte[] bytes = File.ReadAllBytes(dstP1Full);
        bytes[0] ^= 0xFF;
        File.WriteAllBytes(dstP1Full, bytes);

        var brokenCheck = await dst.IntegrityService.RunCheckAsync(verifySha256: true);
        Assert.False(brokenCheck.IsHealthy);

        var healRes = await dst.RestoreService.ExecuteRestoreAsync(
            await dst.RestoreService.InspectZipFilesAsync(new[] { zipAPath }),
            RestoreConflictPolicy.KeepExisting,
            verifyExistingHashes: true);
        Assert.Equal(1, healRes.FilesHealed);

        var healedCheck = await dst.IntegrityService.RunCheckAsync(verifySha256: true);
        Assert.True(healedCheck.IsHealthy);
    }

    private static void ClearReadOnlyForTest(string path)
    {
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
    }

    [Fact]
    public async Task SiglipSemanticSearch_IndexesAndRanksVietnameseAndEnglishQueries_OfflineOnnx()
    {
        string semanticModelDir = @"D:\coding\LocalVault\models\semantic";
        if (!File.Exists(Path.Combine(semanticModelDir, "vision_model_int8.onnx")) ||
            !File.Exists(Path.Combine(semanticModelDir, "text_model_int8.onnx")) ||
            !File.Exists(Path.Combine(semanticModelDir, "tokenizer.model")))
        {
            return;
        }

        string srcDir = Path.Combine(_testRoot, "semantic_src");
        string vaultDir = Path.Combine(_testRoot, "SemanticVault");
        Directory.CreateDirectory(srcDir);

        // Tạo 2 ảnh có nội dung thị giác rất khác nhau: 1 ảnh mặt trời/biển hoàng hôn & 1 ảnh tờ hóa đơn chữ trắng đen
        string sunsetImg = Path.Combine(srcDir, "a_scene_1.jpg");
        using (var img = new MagickImage(MagickColors.OrangeRed, 512, 384))
        {
            new ImageMagick.Drawing.Drawables()
                .FillColor(MagickColors.Gold)
                .Circle(256, 150, 320, 150)
                .FillColor(MagickColors.DarkBlue)
                .Rectangle(0, 220, 512, 384)
                .FillColor(MagickColors.Orange)
                .Rectangle(200, 225, 312, 370)
                .Draw(img);
            img.Write(sunsetImg, MagickFormat.Jpeg);
        }

        string invoiceImg = Path.Combine(srcDir, "b_scene_2.png");
        using (var img = new MagickImage(MagickColors.White, 640, 480))
        {
            new ImageMagick.Drawing.Drawables()
                .Font("Arial")
                .FontPointSize(36)
                .FillColor(MagickColors.Black)
                .Text(40, 90, "INVOICE #2026")
                .Text(40, 170, "TOTAL: 500,000 VND")
                .Text(40, 250, "PAID BY BANK")
                .Draw(img);
            img.Write(invoiceImg, MagickFormat.Png);
        }

        // Tạo directory junction trỏ tới models/semantic (không tốn copy 360MB);
        // nếu Windows chặn untrusted mount point trong %TEMP%, tự chuyển sang copy tạm trong vòng đời test.
        Directory.CreateDirectory(Path.Combine(vaultDir, "models"));
        string semanticLink = Path.Combine(vaultDir, "models", "semantic");
        using (var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c mklink /J \"{semanticLink}\" \"{semanticModelDir}\"",
            CreateNoWindow = true,
            UseShellExecute = false
        }))
        {
            proc?.WaitForExit();
        }

        if (!File.Exists(Path.Combine(semanticLink, "vision_model_int8.onnx")))
        {
            if (Directory.Exists(semanticLink))
                Directory.Delete(semanticLink, recursive: false);
            Directory.CreateDirectory(semanticLink);
            foreach (string name in new[] { "vision_model_int8.onnx", "text_model_int8.onnx", "tokenizer.model" })
                File.Copy(Path.Combine(semanticModelDir, name), Path.Combine(semanticLink, name), overwrite: true);
        }

        using var session = VaultSession.Open(vaultDir);
        Assert.True(session.SemanticSearch.HasModels);

        var imp = await session.ImportService.ImportDroppedPathsAsync(new[] { sunsetImg, invoiceImg });
        Assert.Equal(2, imp.ImportedCount);

        var items = session.Repository.QueryMedia();
        int indexed = session.SemanticSearch.IndexItemsSynchronously(items);
        Assert.Equal(2, indexed);

        var (idxCount, totalCount) = session.SemanticSearch.GetIndexCounts();
        Assert.Equal(2, idxCount);
        Assert.Equal(2, totalCount);

        // Truy vấn Tiếng Anh & Tiếng Việt — ảnh tương ứng phải đứng HẠNG 1!
        var enSunsetHits = session.SemanticSearch.Search("orange sunset over ocean", minScore: -1.0f);
        Assert.Equal(2, enSunsetHits.Count);
        var sunsetItem = items.Single(m => m.OriginalFileName == "a_scene_1.jpg");
        var invoiceItem = items.Single(m => m.OriginalFileName == "b_scene_2.png");
        Assert.Equal(sunsetItem.Id, enSunsetHits[0].MediaId);

        var viInvoiceHits = session.SemanticSearch.Search("hóa đơn văn bản chữ đen nền trắng", minScore: -1.0f);
        Assert.Equal(2, viInvoiceHits.Count);
        Assert.Equal(invoiceItem.Id, viInvoiceHits[0].MediaId);

        var viSunsetHits = session.SemanticSearch.Search("mặt trời hoàng hôn trên biển", minScore: -1.0f);
        Assert.Equal(2, viSunsetHits.Count);
        Assert.Equal(sunsetItem.Id, viSunsetHits[0].MediaId);

        // Xác minh điểm matching cao hơn hẳn điểm non-matching
        Assert.True(viSunsetHits[0].Score > viSunsetHits[1].Score);
        Assert.True(viInvoiceHits[0].Score > viInvoiceHits[1].Score);
    }

    [Fact]
    public void VaultRepository_QueryMemoriesOnThisDay_ReturnsPastYearsOnlyAndExcludesPrivateAndTrashed()
    {
        string vaultDir = Path.Combine(_testRoot, "MemoriesVault");
        using var session = VaultSession.Open(vaultDir);

        var simulatedToday = new DateTime(2026, 12, 21, 10, 30, 0, DateTimeKind.Local);

        MediaItem MakeItem(string hash, string name, DateTime localTaken, bool isLocked = false, bool isArchived = false, DateTime? trashedUtc = null)
        {
            var utc = localTaken.ToUniversalTime();
            return new MediaItem
            {
                Sha256 = hash,
                OriginalFileName = name,
                RelativePath = $"media/{localTaken.Year}/Q4/{name}",
                FileSize = 1024,
                MediaType = MediaKind.Image,
                DateTakenUtc = utc,
                ImportedAtUtc = utc,
                IsLocked = isLocked,
                IsArchived = isArchived,
                TrashedAtUtc = trashedUtc
            };
        }

        // 2025 & 2023 on-this-day (should appear, ordered newest year first)
        session.Repository.InsertMedia(MakeItem("h_2023", "mem_2023.jpg", new DateTime(2023, 12, 21, 9, 0, 0, DateTimeKind.Local)));
        session.Repository.InsertMedia(MakeItem("h_2025", "mem_2025.jpg", new DateTime(2025, 12, 21, 18, 0, 0, DateTimeKind.Local)));

        // Current year 2026 (should NOT appear)
        session.Repository.InsertMedia(MakeItem("h_2026", "today_2026.jpg", new DateTime(2026, 12, 21, 8, 0, 0, DateTimeKind.Local)));

        // Different day in past year (should NOT appear)
        session.Repository.InsertMedia(MakeItem("h_other", "other_day.jpg", new DateTime(2024, 12, 20, 12, 0, 0, DateTimeKind.Local)));

        // Locked, Archived, and Trashed on-this-day (should NEVER leak into Memories)
        session.Repository.InsertMedia(MakeItem("h_locked", "locked_2024.jpg", new DateTime(2024, 12, 21, 14, 0, 0, DateTimeKind.Local), isLocked: true));
        session.Repository.InsertMedia(MakeItem("h_arch", "archived_2024.jpg", new DateTime(2024, 12, 21, 15, 0, 0, DateTimeKind.Local), isArchived: true));
        session.Repository.InsertMedia(MakeItem("h_trash", "trashed_2024.jpg", new DateTime(2024, 12, 21, 16, 0, 0, DateTimeKind.Local), trashedUtc: DateTime.UtcNow));

        var allMemories = session.Repository.QueryMemoriesOnThisDay(localNowOverride: simulatedToday);
        Assert.Equal(2, allMemories.Count);
        Assert.Equal("mem_2025.jpg", allMemories[0].OriginalFileName);
        Assert.Equal("mem_2023.jpg", allMemories[1].OriginalFileName);

        var only2023 = session.Repository.QueryMemoriesOnThisDay(localNowOverride: simulatedToday, filterYear: 2023);
        Assert.Single(only2023);
        Assert.Equal("mem_2023.jpg", only2023[0].OriginalFileName);
    }

    [Fact]
    public async Task TakeoutInbox_BlocksAutoDeleteAndKeepsStaging_WhenVaultPhysicalFileMissingOrCorrupt()
    {
        string vaultDir = Path.Combine(_testRoot, "Audit1_MissingVaultFile");
        string srcImg = Path.Combine(_testRoot, "audit1_photo.jpg");
        CreateSampleImage(srcImg, MagickColors.Crimson, MagickFormat.Jpeg);

        using var session = VaultSession.Open(vaultDir);
        session.Config.AutoDeleteVerifiedTakeoutZip = true;
        session.Config.ProtectOriginalMediaReadOnly = false;

        var first = await session.ImportService.ImportDroppedPathsAsync(new[] { srcImg });
        Assert.Equal(1, first.ImportedCount);

        var stored = session.Repository.QueryMedia().Single();
        string storedFull = session.Paths.ToFullPath(stored.RelativePath);
        File.Delete(storedFull); // Simulate physical file missing while SQLite row still exists!

        // Put a Takeout ZIP with the same image into takeout_inbox
        Directory.CreateDirectory(session.TakeoutInboxWatcher.InboxDirectory);
        string inboxZip = Path.Combine(session.TakeoutInboxWatcher.InboxDirectory, "takeout-audit1.zip");
        using (var z = ZipFile.Open(inboxZip, ZipArchiveMode.Create))
        {
            z.CreateEntryFromFile(srcImg, "Takeout/Google Photos/Photos from 2026/audit1_photo.jpg");
        }

        int queued = session.TakeoutInboxWatcher.ScanNow(requireTwoCycleStability: false);
        Assert.Equal(1, queued);

        // Wait for queue to finish
        for (int i = 0; i < 60 && session.ImportQueue.GetSnapshot().IsBusy; i++)
            await Task.Delay(100);

        var finishedTask = session.ImportQueue.GetSnapshot().Tasks.Single();
        Assert.NotNull(finishedTask.Report);
        Assert.Equal(1, finishedTask.Report!.FailedCount);
        Assert.True(File.Exists(inboxZip), "ZIP nguồn KHÔNG được phép bị xóa khi tệp vật lý trong kho bị thiếu!");
        string quarantineDir = Path.Combine(session.Paths.StagingDirectory, "quarantine");
        Assert.True(Directory.Exists(quarantineDir) && Directory.GetFiles(quarantineDir).Length >= 1,
            "Bản cứu hộ phải được cất vào staging/quarantine/ để StartupRecoveryService không xóa khi mở lại app!");

        // DATA-005: Chạy StartupRecoveryService vẫn phải giữ nguyên bản cứu hộ trong quarantine!
        new StartupRecoveryService(session.Paths, session.Repository).RunReconciliation();
        Assert.True(Directory.GetFiles(quarantineDir).Length >= 1);
    }

    [Fact]
    public async Task TakeoutInbox_BlocksAutoDelete_WhenZipContainsMalformedSidecarJson()
    {
        string vaultDir = Path.Combine(_testRoot, "Audit2_MalformedJson");
        string srcImg = Path.Combine(_testRoot, "audit2_photo.jpg");
        CreateSampleImage(srcImg, MagickColors.Teal, MagickFormat.Jpeg);

        using var session = VaultSession.Open(vaultDir);
        session.Config.AutoDeleteVerifiedTakeoutZip = true;

        Directory.CreateDirectory(session.TakeoutInboxWatcher.InboxDirectory);
        string inboxZip = Path.Combine(session.TakeoutInboxWatcher.InboxDirectory, "takeout-audit2.zip");
        using (var z = ZipFile.Open(inboxZip, ZipArchiveMode.Create))
        {
            z.CreateEntryFromFile(srcImg, "Takeout/Google Photos/Photos from 2026/audit2_photo.jpg");
            var badJson = z.CreateEntry("Takeout/Google Photos/Photos from 2026/audit2_photo.jpg.json");
            using var sw = new StreamWriter(badJson.Open());
            await sw.WriteAsync("{ broken json ::: not valid");
        }

        int queued = session.TakeoutInboxWatcher.ScanNow(requireTwoCycleStability: false);
        Assert.Equal(1, queued);

        for (int i = 0; i < 60 && session.ImportQueue.GetSnapshot().IsBusy; i++)
            await Task.Delay(100);

        var finishedTask = session.ImportQueue.GetSnapshot().Tasks.Single();
        Assert.NotNull(finishedTask.Report);
        Assert.Equal(1, finishedTask.Report!.ImportedCount);
        Assert.Equal(1, finishedTask.Report.MalformedMetadataCount);
        Assert.False(finishedTask.Report.IsFullyVerifiedWithoutErrors);
        Assert.True(File.Exists(inboxZip), "ZIP có sidecar JSON lỗi cú pháp KHÔNG được phép tự xóa!");
    }

    [Fact]
    public async Task TakeoutImport_SameFilenameInTwoFolders_DoesNotApplyFolderAJsonToFolderB()
    {
        string vaultDir = Path.Combine(_testRoot, "Audit3_SameFilenameFolders");
        string imgA = Path.Combine(_testRoot, "audit3_a.jpg");
        string imgB = Path.Combine(_testRoot, "audit3_b.jpg");
        CreateSampleImage(imgA, MagickColors.Gold, MagickFormat.Jpeg);
        CreateSampleImage(imgB, MagickColors.Indigo, MagickFormat.Jpeg);

        string zipPath = Path.Combine(_testRoot, "takeout-audit3.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            z.CreateEntryFromFile(imgA, "Takeout/Google Photos/FolderA/local.jpg");
            var jsonA = z.CreateEntry("Takeout/Google Photos/FolderA/local.jpg.json");
            using (var sw = new StreamWriter(jsonA.Open()))
            {
                await sw.WriteAsync("""
                    {
                      "title": "local.jpg",
                      "description": "ONLY_FOR_FOLDER_A",
                      "photoTakenTime": { "timestamp": "1704067200" }
                    }
                    """);
            }
            // FolderB has a different photo with the same filename 'local.jpg' and NO sidecar JSON
            z.CreateEntryFromFile(imgB, "Takeout/Google Photos/FolderB/local.jpg");
        }

        using var session = VaultSession.Open(vaultDir);
        var report = await session.ImportService.ImportTakeoutZipsAsync(new[] { zipPath });

        Assert.Equal(2, report.ImportedCount);
        Assert.True(report.AmbiguousMetadataCount >= 1);

        var items = session.Repository.QueryMedia();
        Assert.Equal(2, items.Count);
        Assert.Single(items, m => m.Description == "ONLY_FOR_FOLDER_A");
        Assert.Single(items, m => string.IsNullOrEmpty(m.Description));
    }

    [Fact]
    public async Task VaultIntegrity_DetectsCorruptedLivePhotoCompanion_AndExportCopiesBothFiles()
    {
        string vaultDir = Path.Combine(_testRoot, "Audit4_5_LivePhoto");
        string? ffmpeg = new FfmpegLocator(new VaultPaths(vaultDir)).FindFfmpegPath();
        if (string.IsNullOrEmpty(ffmpeg))
            return;

        string imgPath = Path.Combine(_testRoot, "IMG_4599.jpg");
        string movPath = Path.Combine(_testRoot, "IMG_4599.mov");
        CreateSampleImage(imgPath, MagickColors.SkyBlue, MagickFormat.Jpeg);
        Assert.True(await TryCreateSampleVideoAsync(ffmpeg, movPath, 2, "dodgerblue"));
        long originalMovLen = new FileInfo(movPath).Length;

        using var session = VaultSession.Open(vaultDir);
        session.Config.ProtectOriginalMediaReadOnly = false;

        var report = await session.ImportService.ImportDroppedPathsAsync(new[] { imgPath, movPath });
        Assert.Equal(2, report.ImportedCount);

        var liveItem = session.Repository.QueryMedia().Single();
        Assert.Equal(MediaKind.LivePhoto, liveItem.MediaType);
        Assert.False(string.IsNullOrWhiteSpace(liveItem.LiveVideoRelativePath));
        Assert.False(string.IsNullOrWhiteSpace(liveItem.LiveVideoSha256));
        Assert.Equal(originalMovLen, liveItem.LiveVideoFileSize);

        // #5: ExportMediaItem must copy BOTH still image AND companion .mov
        string exportDir = Path.Combine(_testRoot, "Audit5_Export");
        string primaryExport = Path.Combine(exportDir, "IMG_4599.jpg");
        var (exportedPrimary, exportedLive) = session.ExportMediaItem(liveItem, primaryExport, overwrite: true);
        Assert.True(File.Exists(exportedPrimary));
        Assert.NotNull(exportedLive);
        Assert.True(File.Exists(exportedLive!));
        Assert.Equal(originalMovLen, new FileInfo(exportedLive!).Length);

        // #4: Healthy deep integrity check first
        var healthyCheck = await session.IntegrityService.RunCheckAsync(verifySha256: true);
        Assert.True(healthyCheck.IsHealthy);

        // Corrupt ONLY the companion .mov (truncate to 1 byte) -> Deep Integrity MUST catch it!
        string liveFull = session.Paths.ToFullPath(liveItem.LiveVideoRelativePath!);
        await File.WriteAllBytesAsync(liveFull, new byte[] { 0xFF });

        var corruptCheck = await session.IntegrityService.RunCheckAsync(verifySha256: true);
        Assert.False(corruptCheck.IsHealthy);
        Assert.True(corruptCheck.CorruptedCount >= 1);
        Assert.Contains(corruptCheck.Issues, i => i.Kind is "live_video_size_mismatch" or "live_video_sha256_mismatch");

        // DATA-003: Export Live Photo MUST NOT overwrite an unrelated .mov file with the same stem!
        string collideDir = Path.Combine(_testRoot, "AuditData003_Collide");
        Directory.CreateDirectory(collideDir);
        string existingUnrelatedMov = Path.Combine(collideDir, "IMG_4599.mov");
        await File.WriteAllTextAsync(existingUnrelatedMov, "UNRELATED_USER_VIDEO");
        Assert.Throws<IOException>(() =>
            session.ExportMediaItem(liveItem, Path.Combine(collideDir, "IMG_4599.jpg"), overwrite: true));
        Assert.Equal("UNRELATED_USER_VIDEO", await File.ReadAllTextAsync(existingUnrelatedMov));
    }

    [Fact]
    public void LockedFolderPrivacy_ExcludesLockedCoverFaceAndLockedSimilarDuplicate()
    {
        string vaultDir = Path.Combine(_testRoot, "Audit8_LockedPrivacy");
        using var session = VaultSession.Open(vaultDir);

        var pubItem = new MediaItem
        {
            Sha256 = "pub_sha_8",
            OriginalFileName = "public.jpg",
            RelativePath = "media/2026/Q1/public.jpg",
            FileSize = 1000,
            MediaType = MediaKind.Image,
            ImportedAtUtc = DateTime.UtcNow
        };
        var lockedItem = new MediaItem
        {
            Sha256 = "locked_sha_8",
            OriginalFileName = "secret.jpg",
            RelativePath = "media/2026/Q1/secret.jpg",
            FileSize = 1000,
            MediaType = MediaKind.Image,
            ImportedAtUtc = DateTime.UtcNow,
            IsLocked = false
        };
        long pubId = session.Repository.InsertMedia(pubItem);
        long secId = session.Repository.InsertMedia(lockedItem);

        // 1. People cover face points to secFaceId, then secId is moved to Locked Folder
        long pubFaceId = session.Repository.InsertMediaFace(new MediaFaceRecord
        {
            MediaId = pubId, BboxW = 0.2f, BboxH = 0.2f, Confidence = 0.9f,
            Embedding = new float[4], AvatarRelativePath = "thumbnails/faces/pub.webp", CreatedAtUtc = DateTime.UtcNow
        });
        long secFaceId = session.Repository.InsertMediaFace(new MediaFaceRecord
        {
            MediaId = secId, BboxW = 0.4f, BboxH = 0.4f, Confidence = 0.95f,
            Embedding = new float[4], AvatarRelativePath = "thumbnails/faces/secret.webp", CreatedAtUtc = DateTime.UtcNow
        });
        long personId = session.Repository.CreatePerson(null, coverFaceId: secFaceId);
        session.Repository.AssignFaceToPerson(pubFaceId, personId);
        session.Repository.AssignFaceToPerson(secFaceId, personId);

        // 2. Similar duplicate pair references secId as secondary
        session.Repository.InsertDuplicateCandidate(new DuplicateCandidate
        {
            ExistingMediaId = pubId,
            IncomingOriginalName = "secret.jpg",
            IncomingSourceDisplay = DuplicateManagerService.BuildVaultMediaSourceTag(secId),
            IncomingSha256 = "locked_sha_8",
            IncomingFileSize = 1000,
            StagingRelativePath = "media/2026/Q1/secret.jpg",
            MatchType = DuplicateMatchType.SimilarPerceptual,
            SimilarityPercent = 96.0
        });

        // Move secId into Locked Folder!
        session.Repository.SetLocked(secId, true);

        // People cover avatar MUST fall back to pub.webp, NEVER secret.webp!
        var people = session.Repository.GetPeopleGroups();
        Assert.Single(people);
        Assert.Equal("thumbnails/faces/pub.webp", people[0].CoverAvatarRelativePath);

        // Duplicate list & count MUST exclude any pair whose secondary item is now Locked!
        Assert.Empty(session.Repository.GetPendingDuplicates());
        Assert.Equal(0, session.Repository.GetPendingDuplicateCount());
    }

    [Fact]
    public async Task PortableDeployer_BlocksOverwritingForeignAppFolder_AndDetectsMissingExeRepair()
    {
        string payloadDir = Path.Combine(_testRoot, "Audit7_Payload");
        string payloadApp = Path.Combine(payloadDir, "app");
        Directory.CreateDirectory(payloadApp);
        await File.WriteAllTextAsync(Path.Combine(payloadApp, "version.json"), """{"version":"0.5.0"}""");
        await File.WriteAllTextAsync(Path.Combine(payloadApp, "LocalVault.App.exe"), "fake-exe");

        // 1. Foreign directory containing an unrelated app/ folder
        string foreignTarget = Path.Combine(_testRoot, "Audit7_ForeignDir");
        string foreignApp = Path.Combine(foreignTarget, "app");
        Directory.CreateDirectory(foreignApp);
        string foreignFile = Path.Combine(foreignApp, "important_other_software.dat");
        await File.WriteAllTextAsync(foreignFile, "DO_NOT_DELETE");

        var deployer = new PortableDeployerService();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            deployer.DeployOrUpgradeAsync(payloadApp, Path.Combine(payloadDir, "LocalVault.exe"), foreignTarget));
        Assert.True(File.Exists(foreignFile), "Thư mục app/ của phần mềm khác phải còn nguyên vẹn!");

        // 2. Broken LocalVault install (has DB + version.json, but LocalVault.App.exe is missing) -> MUST require Repair!
        string brokenVault = Path.Combine(_testRoot, "Audit11_BrokenVault");
        using (var s = VaultSession.Open(brokenVault)) { }
        string brokenApp = Path.Combine(brokenVault, "app");
        Directory.CreateDirectory(brokenApp);
        await File.WriteAllTextAsync(Path.Combine(brokenApp, "version.json"), """{"version":"0.5.0"}""");

        var plan = PortableDeployerService.InspectDeploymentPlan(payloadApp, brokenVault);
        Assert.Equal(DeployPlanKind.RepairRequired, plan.Kind);
    }

    [Fact]
    public void AiOcrCursorPagination_AdvancesPastFirstBatchWithoutLooping()
    {
        string vaultDir = Path.Combine(_testRoot, "AuditPerf001_Cursor");
        using var session = VaultSession.Open(vaultDir);

        for (int i = 0; i < 12; i++)
        {
            session.Repository.InsertMedia(new MediaItem
            {
                Sha256 = $"cursor_sha_{i:D4}",
                OriginalFileName = $"img_{i:D4}.jpg",
                RelativePath = $"media/2026/Q1/img_{i:D4}.jpg",
                FileSize = 512,
                MediaType = MediaKind.Image,
                ImportedAtUtc = DateTime.UtcNow
            });
        }

        // Paginate with limit=5 using afterId cursor across all 3 unscanned queries
        var seenFaces = new HashSet<long>();
        long lastId = 0;
        while (true)
        {
            var batch = session.Repository.GetUnscannedMediaForFaces(limit: 5, afterId: lastId);
            if (batch.Count == 0) break;
            foreach (var item in batch) Assert.True(seenFaces.Add(item.Id));
            lastId = batch[^1].Id;
            if (batch.Count < 5) break;
        }
        Assert.Equal(12, seenFaces.Count);

        var seenDocs = new HashSet<long>();
        lastId = 0;
        while (true)
        {
            var batch = session.Repository.GetUnscannedMediaForDocuments(limit: 5, afterId: lastId);
            if (batch.Count == 0) break;
            foreach (var item in batch) Assert.True(seenDocs.Add(item.Id));
            lastId = batch[^1].Id;
            if (batch.Count < 5) break;
        }
        Assert.Equal(12, seenDocs.Count);
    }

    [Fact]
    public async Task TakeoutInbox_BlocksAutoDeleteOnUnsupportedEntry_AndRemembersProcessedZipAcrossRestart()
    {
        string vaultDir = Path.Combine(_testRoot, "AuditData001_Bug001");
        string srcImg = Path.Combine(_testRoot, "audit_d1.jpg");
        CreateSampleImage(srcImg, MagickColors.Coral, MagickFormat.Jpeg);

        using (var session1 = VaultSession.Open(vaultDir))
        {
            session1.Config.AutoDeleteVerifiedTakeoutZip = true;
            Directory.CreateDirectory(session1.TakeoutInboxWatcher.InboxDirectory);

            // ZIP with 1 JPG + 1 unsupported .mpg file -> MUST NOT auto-delete ZIP!
            string mixedZip = Path.Combine(session1.TakeoutInboxWatcher.InboxDirectory, "mixed-unsupported.zip");
            using (var z = ZipFile.Open(mixedZip, ZipArchiveMode.Create))
            {
                z.CreateEntryFromFile(srcImg, "Takeout/Google Photos/Photos from 2026/audit_d1.jpg");
                var mpg = z.CreateEntry("Takeout/Google Photos/Photos from 2026/old_clip.mpg");
                using var sw = new StreamWriter(mpg.Open());
                await sw.WriteAsync("fake-mpg-bytes");
            }

            Assert.Equal(1, session1.TakeoutInboxWatcher.ScanNow(requireTwoCycleStability: false));
            for (int i = 0; i < 60 && session1.ImportQueue.GetSnapshot().IsBusy; i++)
                await Task.Delay(100);

            var task = session1.ImportQueue.GetSnapshot().Tasks.Single();
            Assert.Equal(QueueTaskStatus.CompletedWithWarnings, task.Status);
            Assert.Equal(1, task.Report!.SkippedUnsupportedCount);
            Assert.True(File.Exists(mixedZip), "ZIP có tệp không hỗ trợ bị bỏ qua KHÔNG được phép tự xóa!");
        }

        // BUG-001: Reopen vault -> unchanged ZIP in takeout_inbox MUST NOT be re-enqueued!
        using (var session2 = VaultSession.Open(vaultDir))
        {
            Assert.Equal(0, session2.TakeoutInboxWatcher.ScanNow(requireTwoCycleStability: false));
        }
    }

    [Fact]
    public async Task TrashCleanup_DoesNotPurgeRestoredItem_AndCleansFtsOcrRow()
    {
        string vaultDir = Path.Combine(_testRoot, "AuditData004_Priv002");
        string img1 = Path.Combine(_testRoot, "restore_me.jpg");
        string img2 = Path.Combine(_testRoot, "purge_me_ocr.jpg");
        CreateSampleImage(img1, MagickColors.ForestGreen, MagickFormat.Jpeg);
        CreateSampleImage(img2, MagickColors.Navy, MagickFormat.Jpeg);

        using var session = VaultSession.Open(vaultDir);
        session.Config.ProtectOriginalMediaReadOnly = false;
        await session.ImportService.ImportDroppedPathsAsync(new[] { img1, img2 });

        var all = session.Repository.QueryMedia();
        var item1 = all.Single(m => m.OriginalFileName == "restore_me.jpg");
        var item2 = all.Single(m => m.OriginalFileName == "purge_me_ocr.jpg");

        // Attach OCR text to item2
        session.Repository.SaveMediaOcrResult(item2.Id, "HOA DON 99999", "hoa don 99999", isDocument: true);
        Assert.Single(session.Repository.QueryDocuments("all", searchQuery: "99999"));

        // Move both to Trash, snapshot Trash list, then RESTORE item1 before purging snapshot!
        session.Repository.MoveToTrash(item1.Id);
        session.Repository.MoveToTrash(item2.Id);
        var staleSnapshot = session.Repository.QueryMedia(onlyTrashed: true);
        session.Repository.RestoreFromTrash(item1.Id);

        int purged = await session.TrashCleanup.PurgeItemsPermanentlyAsync(staleSnapshot);
        Assert.Equal(1, purged);

        // item1 MUST still exist in DB and on disk!
        Assert.NotNull(session.Repository.GetMediaById(item1.Id));
        Assert.True(File.Exists(session.Paths.ToFullPath(item1.RelativePath)));

        // item2 AND its FTS5 OCR row MUST be completely gone!
        Assert.Null(session.Repository.GetMediaById(item2.Id));
        Assert.Empty(session.Repository.QueryDocuments("all", searchQuery: "99999"));
    }

    [Fact]
    public async Task PortableDeployer_RejectsForeignAppWithVersionJson_AndRollsBackOnModelError()
    {
        string payloadDir = Path.Combine(_testRoot, "AuditData002_Payload");
        string payloadApp = Path.Combine(payloadDir, "app");
        Directory.CreateDirectory(payloadApp);
        await File.WriteAllTextAsync(Path.Combine(payloadApp, "version.json"), """{"version":"0.5.0"}""");
        await File.WriteAllTextAsync(Path.Combine(payloadApp, "LocalVault.App.exe"), "new-exe");

        // Foreign app that happens to have its own version.json (no LocalVault.App.exe, no vault.db)
        string foreignDir = Path.Combine(_testRoot, "AuditData002_ForeignWithVersion");
        string foreignApp = Path.Combine(foreignDir, "app");
        Directory.CreateDirectory(foreignApp);
        await File.WriteAllTextAsync(Path.Combine(foreignApp, "version.json"), """{"version":"0.4.0"}""");
        string sentinel = Path.Combine(foreignApp, "other_app_sentinel.bin");
        await File.WriteAllTextAsync(sentinel, "KEEP_ME");

        var deployer = new PortableDeployerService();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            deployer.DeployOrUpgradeAsync(payloadApp, null, foreignDir));
        Assert.True(File.Exists(sentinel));
    }

    [Fact]
    public async Task TakeoutImport_RejectsZeroByteMedia_AndDetectsConflictingDeferredJsons()
    {
        string vaultDir = Path.Combine(_testRoot, "AuditTB02_TB03");
        string validImg = Path.Combine(_testRoot, "tb02_valid.jpg");
        CreateSampleImage(validImg, MagickColors.Olive, MagickFormat.Jpeg);

        // TB-02: ZIP containing 0-byte empty.jpg -> FailedCount == 1, IsFullyVerifiedWithoutErrors == false
        string zip1 = Path.Combine(_testRoot, "tb02_empty.zip");
        using (var z = ZipFile.Open(zip1, ZipArchiveMode.Create))
        {
            z.CreateEntryFromFile(validImg, "Takeout/Google Photos/Photos from 2026/tb02_valid.jpg");
            z.CreateEntry("Takeout/Google Photos/Photos from 2026/empty.jpg"); // 0 bytes!
        }

        // TB-03: ZIP 2 has TWO conflicting JSONs for tb02_valid.jpg (different timestamps) -> must NOT apply either!
        string zip2 = Path.Combine(_testRoot, "tb03_conflict_deferred.zip");
        using (var z = ZipFile.Open(zip2, ZipArchiveMode.Create))
        {
            var j1 = z.CreateEntry("Takeout/Google Photos/A/tb02_valid.jpg.json");
            using (var sw = new StreamWriter(j1.Open()))
                await sw.WriteAsync("""{"title":"tb02_valid.jpg","description":"ONE","photoTakenTime":{"timestamp":"1704067200"}}""");
            var j2 = z.CreateEntry("Takeout/Google Photos/B/tb02_valid.jpg.json");
            using (var sw = new StreamWriter(j2.Open()))
                await sw.WriteAsync("""{"title":"tb02_valid.jpg","description":"TWO","photoTakenTime":{"timestamp":"1706745600"}}""");
        }

        using var session = VaultSession.Open(vaultDir);
        var r1 = await session.ImportService.ImportTakeoutZipsAsync(new[] { zip1 });
        Assert.Equal(1, r1.ImportedCount);
        Assert.Equal(1, r1.FailedCount);
        Assert.False(r1.IsFullyVerifiedWithoutErrors);

        var r2 = await session.ImportService.ImportTakeoutZipsAsync(new[] { zip2 });
        Assert.True(r2.AmbiguousMetadataCount >= 1);
        Assert.False(r2.IsFullyVerifiedWithoutErrors);

        var stored = session.Repository.QueryMedia().Single();
        Assert.Null(stored.Description);
    }

    [Fact]
    public async Task TrashCleanup_AtomicLivePhotoPurge_RollsBackPrimaryWhenCompanionLocked()
    {
        string vaultDir = Path.Combine(_testRoot, "AuditTB04_AtomicPurge");
        string? ffmpeg = new FfmpegLocator(new VaultPaths(vaultDir)).FindFfmpegPath();
        if (string.IsNullOrEmpty(ffmpeg))
            return;

        string imgPath = Path.Combine(_testRoot, "IMG_7704.jpg");
        string movPath = Path.Combine(_testRoot, "IMG_7704.mov");
        CreateSampleImage(imgPath, MagickColors.Plum, MagickFormat.Jpeg);
        Assert.True(await TryCreateSampleVideoAsync(ffmpeg, movPath, 2, "purple"));

        using var session = VaultSession.Open(vaultDir);
        session.Config.ProtectOriginalMediaReadOnly = false;
        await session.ImportService.ImportDroppedPathsAsync(new[] { imgPath, movPath });

        var liveItem = session.Repository.QueryMedia().Single();
        session.Repository.MoveToTrash(liveItem.Id);

        string primaryFull = session.Paths.ToFullPath(liveItem.RelativePath);
        string liveFull = session.Paths.ToFullPath(liveItem.LiveVideoRelativePath!);

        // Lock ONLY the companion .mov file exclusively while purging -> Purge MUST throw AND restore primary JPG!
        using (var lockStream = new FileStream(liveFull, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await Assert.ThrowsAnyAsync<IOException>(() =>
                session.TrashCleanup.PurgeItemsPermanentlyAsync(new[] { liveItem }));
        }

        Assert.True(File.Exists(primaryFull), "Ảnh chính phải được hoàn trả nguyên vẹn khi video đi kèm bị khóa!");
        Assert.True(File.Exists(liveFull));
        Assert.NotNull(session.Repository.GetMediaById(liveItem.Id));
    }

    [Fact]
    public async Task ImportRollback_DeletesInsertedRowAndFile_WhenAlbumAttachmentFails()
    {
        string vaultDir = Path.Combine(_testRoot, "AuditTB05_AlbumRollback");
        string imgPath = Path.Combine(_testRoot, "tb05_photo.jpg");
        CreateSampleImage(imgPath, MagickColors.Tomato, MagickFormat.Jpeg);

        using var session = VaultSession.Open(vaultDir);
        // Create a LOCKED album named "Holiday", then import a public Takeout ZIP with folder "Holiday" -> GetOrCreateAlbum throws
        session.Repository.GetOrCreateAlbum("Holiday", isLocked: true);

        string zipPath = Path.Combine(_testRoot, "tb05_holiday.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            z.CreateEntryFromFile(imgPath, "Takeout/Google Photos/Holiday/tb05_photo.jpg");
        }

        var report = await session.ImportService.ImportTakeoutZipsAsync(new[] { zipPath });
        Assert.Equal(1, report.FailedCount);
        Assert.Equal(0, report.ImportedCount);
        Assert.Empty(session.Repository.QueryMedia());
    }

    [Fact]
    public async Task DuplicateResolve_IsIdempotent_AndCarriesOverMetadataAndAlbumsOnReplace()
    {
        string vaultDir = Path.Combine(_testRoot, "AuditTB06_TB10");
        string imgPath = Path.Combine(_testRoot, "tb06_photo.jpg");
        CreateSampleImage(imgPath, MagickColors.DarkCyan, MagickFormat.Jpeg);

        using var session = VaultSession.Open(vaultDir);
        await session.ImportService.ImportDroppedPathsAsync(new[] { imgPath });

        var orig = session.Repository.QueryMedia().Single();
        session.Repository.SetFavorite(orig.Id, true);
        session.Repository.UpdateDescription(orig.Id, "Important memory");
        long albId = session.Repository.GetOrCreateAlbum("Family");
        session.Repository.AddMediaToAlbum(albId, orig.Id);

        // Re-import -> creates 1 pending exact duplicate
        await session.ImportService.ImportDroppedPathsAsync(new[] { imgPath });
        var dup = session.Repository.GetPendingDuplicates().Single();

        // Resolve Replace twice -> MUST be idempotent (only 1 active replacement, carrying over favorite + description + album!)
        await session.DuplicateManager.ResolveAsync(dup, DuplicateDecisionAction.ReplaceExisting);
        await session.DuplicateManager.ResolveAsync(dup, DuplicateDecisionAction.ReplaceExisting);

        var active = session.Repository.QueryMedia();
        Assert.Single(active);
        Assert.NotEqual(orig.Id, active[0].Id);
        Assert.True(active[0].IsFavorite);
        Assert.Equal("Important memory", active[0].Description);
        Assert.Contains(albId, session.Repository.GetAlbumIdsForMedia(active[0].Id));

        // TB-10: Storage summary duplicate count MUST match GetPendingDuplicateCount()
        Assert.Equal(session.Repository.GetPendingDuplicateCount(), session.Repository.GetSummaryCounts().PendingDuplicateCount);
    }

    [Fact]
    public async Task QueryMedia_YearFilterRespectsLocalTimezone_AndLivePhotoReimportDetectsCompanionDuplicate()
    {
        string vaultDir = Path.Combine(_testRoot, "AuditTB07_TB09");
        using var session = VaultSession.Open(vaultDir);

        // TB-09: Local 2024-01-01 01:00:00 (which is 2023-12-31 18:00:00Z in UTC+7) MUST match yearFilter: 2024!
        var localNewYear = new DateTime(2024, 1, 1, 1, 0, 0, DateTimeKind.Local);
        session.Repository.InsertMedia(new MediaItem
        {
            Sha256 = "tz_ny_2024",
            OriginalFileName = "new_year_2024.jpg",
            RelativePath = "media/2024/Q1/new_year_2024.jpg",
            FileSize = 1024,
            MediaType = MediaKind.Image,
            DateTakenUtc = localNewYear.ToUniversalTime(),
            ImportedAtUtc = localNewYear.ToUniversalTime()
        });

        Assert.Single(session.Repository.QueryMedia(yearFilter: 2024));
        Assert.Empty(session.Repository.QueryMedia(yearFilter: 2023));

        // TB-07: Re-importing an Apple Live Photo pair must detect BOTH JPG and MOV as duplicates (no 3rd standalone video!)
        string? ffmpeg = new FfmpegLocator(new VaultPaths(vaultDir)).FindFfmpegPath();
        if (string.IsNullOrEmpty(ffmpeg))
            return;

        string imgPath = Path.Combine(_testRoot, "IMG_7707.jpg");
        string movPath = Path.Combine(_testRoot, "IMG_7707.mov");
        CreateSampleImage(imgPath, MagickColors.Coral, MagickFormat.Jpeg);
        Assert.True(await TryCreateSampleVideoAsync(ffmpeg, movPath, 2, "coral"));

        var r1 = await session.ImportService.ImportDroppedPathsAsync(new[] { imgPath, movPath });
        Assert.Equal(2, r1.ImportedCount);

        var r2 = await session.ImportService.ImportDroppedPathsAsync(new[] { imgPath, movPath });
        Assert.Equal(0, r2.ImportedCount);
        Assert.Equal(2, r2.DuplicatePendingCount);
    }

    [Fact]
    public async Task ExportMediaItem_VerifiesSha256AndPreservesExistingDestOnLockedCompanion()
    {
        string vaultDir = Path.Combine(_testRoot, "AuditIO02_IO04");
        string? ffmpeg = new FfmpegLocator(new VaultPaths(vaultDir)).FindFfmpegPath();
        if (string.IsNullOrEmpty(ffmpeg))
            return;

        string imgPath = Path.Combine(_testRoot, "IMG_8002.jpg");
        string movPath = Path.Combine(_testRoot, "IMG_8002.mov");
        CreateSampleImage(imgPath, MagickColors.SteelBlue, MagickFormat.Jpeg);
        Assert.True(await TryCreateSampleVideoAsync(ffmpeg, movPath, 2, "steelblue"));

        using var session = VaultSession.Open(vaultDir);
        session.Config.ProtectOriginalMediaReadOnly = false;
        await session.ImportService.ImportDroppedPathsAsync(new[] { imgPath, movPath });

        var liveItem = session.Repository.QueryMedia().Single();
        string liveFull = session.Paths.ToFullPath(liveItem.LiveVideoRelativePath!);

        // IO-02: Existing JPG at destination must remain untouched if companion MOV source is locked!
        string outDir = Path.Combine(_testRoot, "AuditIO02_Out");
        Directory.CreateDirectory(outDir);
        string existingDestJpg = Path.Combine(outDir, "IMG_8002.jpg");
        await File.WriteAllTextAsync(existingDestJpg, "ORIGINAL_DEST_JPG");

        using (var lockMov = new FileStream(liveFull, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() =>
                session.ExportMediaItem(liveItem, existingDestJpg, overwrite: true));
        }
        Assert.Equal("ORIGINAL_DEST_JPG", await File.ReadAllTextAsync(existingDestJpg));

        // IO-04: Corrupt 1 byte in vault primary JPG -> ExportMediaItem MUST refuse to export corrupted file!
        string primaryFull = session.Paths.ToFullPath(liveItem.RelativePath);
        byte[] bytes = await File.ReadAllBytesAsync(primaryFull);
        bytes[0] ^= 0xFF;
        await File.WriteAllBytesAsync(primaryFull, bytes);

        Assert.ThrowsAny<IOException>(() =>
            session.ExportMediaItem(liveItem, existingDestJpg, overwrite: true));
        Assert.Equal("ORIGINAL_DEST_JPG", await File.ReadAllTextAsync(existingDestJpg));
    }

    [Fact]
    public async Task CommittedTargetsQuery_UsesIntegerEnumState_AndExifOffsetConvertsExactUtc()
    {
        // IO-01: GetCommittedTargetsForJob must match integer ImportItemState.Committed (4), NOT string 'committed'!
        string vaultDir = Path.Combine(_testRoot, "AuditIO01_IO06");
        string imgPath = Path.Combine(_testRoot, "io01_photo.jpg");
        CreateSampleImage(imgPath, MagickColors.DarkGreen, MagickFormat.Jpeg);

        using var session = VaultSession.Open(vaultDir);
        var rep = await session.ImportService.ImportDroppedPathsAsync(new[] { imgPath });
        Assert.Equal(1, rep.ImportedCount);
        Assert.True(rep.JobId > 0);

        var targets = session.Repository.GetCommittedTargetsForJob(rep.JobId);
        Assert.Single(targets);
        Assert.False(string.IsNullOrWhiteSpace(targets[0].TargetRelativePath));
        Assert.False(string.IsNullOrWhiteSpace(targets[0].Sha256));

        // IO-06: EXIF 2020-01-01 00:30 with offset -05:00 MUST equal 2020-01-01 05:30:00Z!
        var utc = MediaInspector.ConvertExifDateTimeToUtc(new DateTime(2020, 1, 1, 0, 30, 0), "-05:00");
        Assert.Equal(new DateTime(2020, 1, 1, 5, 30, 0, DateTimeKind.Utc), utc);

        // IO-07: RejectedInvalidCount > 0 makes IsFullyVerifiedWithoutErrors == false
        var invalidReport = new ImportReport { RejectedInvalidCount = 1 };
        Assert.False(invalidReport.IsFullyVerifiedWithoutErrors);
    }

    [Fact]
    public async Task MediaFormatValidation_RejectsFakeTruncatedAndMismatchedFiles_WhileKeepingValidRaw()
    {
        string vaultDir = Path.Combine(_testRoot, "AuditIO03");
        string fakeDir = Path.Combine(_testRoot, "AuditIO03_Fake");
        Directory.CreateDirectory(fakeDir);

        // 15-byte plain text disguised as .jpg and .mp4
        string fakeJpg = Path.Combine(fakeDir, "fake.jpg");
        string fakeMp4 = Path.Combine(fakeDir, "fake.mp4");
        await File.WriteAllTextAsync(fakeJpg, "not a real file");
        await File.WriteAllTextAsync(fakeMp4, "not a real file");

        // Real JPEG renamed to .mp4
        string realJpg = Path.Combine(fakeDir, "real.jpg");
        CreateSampleImage(realJpg, MagickColors.SteelBlue, MagickFormat.Jpeg);
        string jpgAsMp4 = Path.Combine(fakeDir, "mismatch.mp4");
        File.Copy(realJpg, jpgAsMp4);

        // Truncated JPEG (missing EOI FF D9)
        byte[] realJpgBytes = await File.ReadAllBytesAsync(realJpg);
        string truncatedJpg = Path.Combine(fakeDir, "truncated.jpg");
        await File.WriteAllBytesAsync(truncatedJpg, realJpgBytes[..(realJpgBytes.Length / 2)]);

        // Minimal valid TIFF-based DNG magic header (should NOT be rejected solely for lacking decoder)
        string validRawHeader = Path.Combine(fakeDir, "sample.dng");
        await File.WriteAllBytesAsync(validRawHeader, new byte[] { 0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00 });

        using var session = VaultSession.Open(vaultDir);
        var rep = await session.ImportService.ImportDroppedPathsAsync(new[] { fakeJpg, fakeMp4, jpgAsMp4, truncatedJpg, validRawHeader });

        Assert.Equal(1, rep.ImportedCount);
        Assert.Equal(4, rep.FailedCount);
        Assert.False(rep.IsFullyVerifiedWithoutErrors);

        var imported = session.Repository.QueryMedia().Single();
        Assert.Equal("sample.dng", imported.OriginalFileName);
    }

    [Fact]
    public async Task LivePhotoPairing_DoesNotPairDifferentZipFolders_AndSidecarExportRoundTripsMetadata()
    {
        string vaultDir = Path.Combine(_testRoot, "AuditIO05");
        string? ffmpeg = new FfmpegLocator(new VaultPaths(vaultDir)).FindFfmpegPath();
        if (string.IsNullOrEmpty(ffmpeg))
            return;

        string imgPath = Path.Combine(_testRoot, "io05_a.jpg");
        string movPath = Path.Combine(_testRoot, "io05_a.mov");
        CreateSampleImage(imgPath, MagickColors.Goldenrod, MagickFormat.Jpeg);
        Assert.True(await TryCreateSampleVideoAsync(ffmpeg, movPath, 2, "gold"));

        // IO-05 part 1: ZIP with 1/a.jpg and 2/a.mov (different folders, no EXIF timestamps) MUST NOT pair into Live Photo!
        string zipPath = Path.Combine(_testRoot, "io05_cross_folder.zip");
        using (var z = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            z.CreateEntryFromFile(imgPath, "Takeout/Google Photos/1/a.jpg");
            var j = z.CreateEntry("Takeout/Google Photos/1/a.jpg.json");
            using (var sw = new StreamWriter(j.Open()))
                await sw.WriteAsync("""{"title":"a.jpg","description":"Trip note","photoTakenTime":{"timestamp":"1704067200"}}""");
            z.CreateEntryFromFile(movPath, "Takeout/Google Photos/2/a.mov");
        }

        using var session = VaultSession.Open(vaultDir);
        var rep = await session.ImportService.ImportTakeoutZipsAsync(new[] { zipPath });
        Assert.Equal(2, rep.ImportedCount);

        var items = session.Repository.QueryMedia();
        Assert.Equal(2, items.Count);
        Assert.DoesNotContain(items, m => m.MediaType == MediaKind.LivePhoto);

        // IO-05 part 2: exportSidecarJson writes a.jpg.json containing the exact Takeout metadata
        var imgItem = items.Single(m => m.OriginalFileName == "a.jpg");
        string exportOut = Path.Combine(_testRoot, "AuditIO05_Export", "a.jpg");
        session.ExportMediaItem(imgItem, exportOut, overwrite: true, exportSidecarJson: true);
        Assert.True(File.Exists(exportOut));
        Assert.True(File.Exists(exportOut + ".json"));
        string exportedJson = await File.ReadAllTextAsync(exportOut + ".json");
        Assert.Contains("Trip note", exportedJson);
        Assert.Contains("1704067200", exportedJson);
    }

    [Fact]
    public void AppUpdateService_ParsesReleaseJson_PrefersUpdateZipAndDigest()
    {
        const string sampleJson = """
            {
              "tag_name": "v0.6.0",
              "name": "LocalVault v0.6.0",
              "body": "- Full backup dialog\n- Self update",
              "html_url": "https://github.com/khoaab112/LocalVault/releases/tag/v0.6.0",
              "published_at": "2026-12-22T05:00:00Z",
              "assets": [
                {
                  "name": "LocalVault-full-v0.6.0.zip",
                  "browser_download_url": "https://example.com/full.zip",
                  "size": 900000000
                },
                {
                  "name": "LocalVault-v0.6.0-update.zip",
                  "browser_download_url": "https://example.com/update.zip",
                  "size": 85000000,
                  "digest": "sha256:abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789"
                }
              ]
            }
            """;

        var current = new Version(0, 5, 0);
        var info = LocalVault.Core.Updates.AppUpdateService.ParseReleaseJson(sampleJson, current);
        Assert.NotNull(info);
        Assert.Equal(new Version(0, 6, 0), info!.LatestVersion);
        Assert.Equal("LocalVault-v0.6.0-update.zip", info.DownloadAssetName);
        Assert.Equal("https://example.com/update.zip", info.DownloadUrl);
        Assert.Equal(85_000_000, info.DownloadSizeBytes);
        Assert.Equal("abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789", info.ExpectedSha256);
        Assert.True(LocalVault.Core.Updates.AppUpdateService.CompareThreePart(info.LatestVersion, current) > 0);
        Assert.True(LocalVault.Core.Updates.AppUpdateService.CompareThreePart(current, new Version(0, 5, 0)) == 0);
    }

    [Fact]
    public async Task ConcurrentWritersAndReaders_DoNotThrowDatabaseIsLocked()
    {
        string vaultRoot = Path.Combine(_testRoot, "concurrent_vault");
        using var session = VaultSession.Open(vaultRoot);
        var repo = session.Repository;

        long jobId = repo.CreateImportJob("takeout_zip", "concurrent_stress.zip", 120);
        var insertedIds = new System.Collections.Concurrent.ConcurrentBag<long>();

        // 4 writer threads simulating Takeout producer + workers + AI/OCR/Places + WAL checkpoint concurrently
        var writers = Enumerable.Range(0, 4).Select(workerIdx => Task.Run(() =>
        {
            for (int i = 0; i < 30; i++)
            {
                string tag = $"w{workerIdx}_{i}";
                long itemId = repo.CreateImportItem(jobId, $"takeout.zip!/{tag}.jpg");
                repo.UpdateImportItemState(itemId, ImportItemState.Copying);

                long mediaId = repo.InsertMedia(new MediaItem
                {
                    Sha256 = $"{workerIdx:D2}{i:D4}".PadRight(64, 'a'),
                    RelativePath = $"media/2026/Q4/{tag}.jpg",
                    OriginalFileName = $"{tag}.jpg",
                    MediaType = MediaKind.Image,
                    Extension = ".jpg",
                    FileSize = 1024 + i,
                    Width = 800,
                    Height = 600,
                    ImportedAtUtc = DateTime.UtcNow,
                    DateTakenUtc = DateTime.UtcNow,
                    DateTakenSource = "test"
                });
                insertedIds.Add(mediaId);

                repo.UpdateImportItemState(itemId, ImportItemState.Committed, targetRelativePath: $"media/2026/Q4/{tag}.jpg");
                repo.InsertMediaPets(mediaId, new[]
                {
                    new MediaPetRecord { MediaId = mediaId, PetKind = "cat", Confidence = 0.9f }
                });
                repo.SaveMediaOcrResult(mediaId, $"Receipt {tag}", $"receipt {tag}", isDocument: true);
                repo.UpdateMediaPlace(mediaId, "Ho Chi Minh City", "Vietnam");

                if (i % 10 == 0)
                    session.ConnectionFactory.CheckpointAndFlush(truncate: false);
            }
        })).ToArray();

        // 2 concurrent reader threads simulating UI timeline / stats queries
        var readers = Enumerable.Range(0, 2).Select(readerIdx => Task.Run(() =>
        {
            for (int i = 0; i < 40; i++)
            {
                _ = repo.QueryMedia();
                _ = repo.GetSummaryCounts();
            }
        })).ToArray();

        await Task.WhenAll(writers.Concat(readers));

        Assert.Equal(120, insertedIds.Count);
        Assert.Equal(120, repo.QueryMedia().Count);
    }

    [Fact]
    public void SchemaMigrator_UpgradesV11ToV12_CreatesAutoBackupAndAddsIndexes()
    {
        string vaultDir = Path.Combine(_testRoot, "MigrateV11ToV12");
        using (var initial = VaultSession.Open(vaultDir))
        {
            // Giả lập DB thật đang ở phiên bản Schema V11 (chưa có V12 và chưa có 3 index mới)
            initial.ConnectionFactory.ExecuteWrite(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    DROP INDEX IF EXISTS idx_dup_existing_source;
                    DROP INDEX IF EXISTS idx_dup_incoming_source;
                    DROP INDEX IF EXISTS idx_import_items_job_state;
                    DELETE FROM schema_migrations WHERE version >= 12;
                    """;
                cmd.ExecuteNonQuery();
            });
        }

        // Mở lại kho -> phải tự động chụp pre_upgrade_latest.db trước khi nâng lên V12!
        using var upgraded = VaultSession.Open(vaultDir);
        string backupLatest = Path.Combine(upgraded.Paths.BackupsDirectory, "pre_upgrade_latest.db");
        Assert.True(File.Exists(backupLatest), "Phải tự động tạo bản sao lưu DB trước khi migrate từ V11 lên V12.");

        using var conn2 = upgraded.ConnectionFactory.OpenConnection();
        using var verCmd = conn2.CreateCommand();
        verCmd.CommandText = "SELECT MAX(version) FROM schema_migrations;";
        Assert.Equal(LocalVault.Core.Data.SchemaMigrator.LatestSchemaVersion, Convert.ToInt32(verCmd.ExecuteScalar()));

        using var idxCmd = conn2.CreateCommand();
        idxCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name IN ('idx_dup_existing_source','idx_dup_incoming_source','idx_import_items_job_state');";
        Assert.Equal(3L, Convert.ToInt64(idxCmd.ExecuteScalar()));
    }

    [Fact]
    public void StartupRecovery_RestoresInterruptedPurgingFileIfDbRowStillExists_AndDeletesOtherwise()
    {
        string vaultDir = Path.Combine(_testRoot, "PurgingRecoveryVault");
        long mediaId;
        string mediaRel;
        string purgingDir;

        using (var session = VaultSession.Open(vaultDir))
        {
            session.Config.ProtectOriginalMediaReadOnly = false;
            mediaRel = "media/2026/Q4/recover_me.jpg";
            mediaId = session.Repository.InsertMedia(new MediaItem
            {
                Sha256 = new string('b', 64),
                RelativePath = mediaRel,
                OriginalFileName = "recover_me.jpg",
                MediaType = MediaKind.Image,
                Extension = ".jpg",
                FileSize = 12,
                ImportedAtUtc = DateTime.UtcNow,
                TrashedAtUtc = DateTime.UtcNow
            });

            purgingDir = Path.Combine(session.Paths.StagingDirectory, "purging");
            Directory.CreateDirectory(purgingDir);

            // File 1: DB row vẫn tồn tại -> phải khôi phục về media/2026/Q4/recover_me.jpg
            File.WriteAllText(Path.Combine(purgingDir, $"{mediaId}_primary_{Guid.NewGuid():N}.jpg"), "primary-data");
            // File 2: DB row không còn (ID 999999) -> phải xóa sạch file tạm
            File.WriteAllText(Path.Combine(purgingDir, $"999999_primary_{Guid.NewGuid():N}.jpg"), "orphan-data");
        }

        using var recovered = VaultSession.Open(vaultDir);
        string restoredFull = recovered.Paths.ToFullPath(mediaRel);
        Assert.True(File.Exists(restoredFull));
        Assert.Equal("primary-data", File.ReadAllText(restoredFull));
        Assert.Empty(Directory.GetFiles(purgingDir));
    }

    [Fact]
    public async Task AppUpdateService_RejectsMissingSha256_AndConsumesLastUpdateError()
    {
        string vaultDir = Path.Combine(_testRoot, "UpdaterGuardVault");
        using var session = VaultSession.Open(vaultDir);

        var unsignedUpdate = new LocalVault.Core.Updates.AppUpdateInfo(
            CurrentVersion: new Version(1, 0, 0),
            LatestVersion: new Version(2, 0, 0),
            TagName: "v2.0.0",
            ReleaseTitle: "v2.0.0",
            ReleaseNotes: "notes",
            ReleasePageUrl: "https://example.com",
            DownloadAssetName: "LocalVault-update.zip",
            DownloadUrl: "https://example.com/update.zip",
            DownloadSizeBytes: 1024,
            ExpectedSha256: null,
            PublishedAtUtc: DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.UpdateService.DownloadAndStageUpdateAsync(unsignedUpdate));

        string errLog = Path.Combine(session.Paths.LogsDirectory, "update_error.log");
        File.WriteAllText(errLog, "[2026-12-25] Update failed: locked");
        string? consumed = session.UpdateService.ConsumeLastUpdateError();
        Assert.Contains("Update failed", consumed);
        Assert.False(File.Exists(errLog));
        Assert.Null(session.UpdateService.ConsumeLastUpdateError());
    }

    [Fact]
    public async Task DuplicateManager_MultiIndexHashScan_FindsSimilarPairsInLargeLibrary()
    {
        string vaultDir = Path.Combine(_testRoot, "MultiIndexSimilarVault");
        using var session = VaultSession.Open(vaultDir);

        // Tạo 70 ảnh với dHash hoàn toàn khác nhau + 1 cặp có khoảng cách Hamming = 5 (<= 6, vượt ngưỡng kích hoạt Multi-Index Hashing >= 64 ảnh)
        for (int i = 0; i < 70; i++)
        {
            ulong distinctHash = (ulong)(i + 1) * 0x9E3779B97F4A7C15UL;
            session.Repository.InsertMedia(new MediaItem
            {
                Sha256 = $"a{i:D63}",
                PerceptualHash = distinctHash.ToString("x16"),
                RelativePath = $"media/2026/Q4/img_{i:D3}.jpg",
                OriginalFileName = $"img_{i:D3}.jpg",
                MediaType = MediaKind.Image,
                Extension = ".jpg",
                FileSize = 1000 + i,
                Width = 800,
                Height = 600,
                ImportedAtUtc = DateTime.UtcNow
            });
        }

        ulong baseHash = 0x123456789ABCDEF0UL;
        ulong nearHash = baseHash ^ 0b101010101UL; // 5 bit khác nhau (Hamming distance = 5)
        session.Repository.InsertMedia(new MediaItem
        {
            Sha256 = new string('c', 64),
            PerceptualHash = baseHash.ToString("x16"),
            RelativePath = "media/2026/Q4/pair_a.jpg",
            OriginalFileName = "pair_a.jpg",
            MediaType = MediaKind.Image,
            Extension = ".jpg",
            FileSize = 2000,
            Width = 1000,
            Height = 1000,
            ImportedAtUtc = DateTime.UtcNow
        });
        session.Repository.InsertMedia(new MediaItem
        {
            Sha256 = new string('d', 64),
            PerceptualHash = nearHash.ToString("x16"),
            RelativePath = "media/2026/Q4/pair_b.jpg",
            OriginalFileName = "pair_b.jpg",
            MediaType = MediaKind.Image,
            Extension = ".jpg",
            FileSize = 1500,
            Width = 800,
            Height = 800,
            ImportedAtUtc = DateTime.UtcNow
        });

        var scan1 = await session.DuplicateManager.ScanLibraryForSimilarPhotosAsync();
        Assert.Equal(1, scan1.NewPairsFound);

        // Chạy lại lần 2 -> không sinh thêm cặp trùng
        var scan2 = await session.DuplicateManager.ScanLibraryForSimilarPhotosAsync();
        Assert.Equal(0, scan2.NewPairsFound);
    }

    [Fact]
    public void PhoneStore_PrunesExcessEventsOnReopen_WhilePreservingLifecycleMarkers()
    {
        string vaultDir = Path.Combine(_testRoot, "PhoneEventPruneVault");
        string phoneId;
        using (var session = VaultSession.Open(vaultDir))
        {
            var store = new LocalVault.Core.Sync.PhoneStore(session);
            var token = store.Pair("TestPhone");
            phoneId = store.Authenticate(token)!.Id;
            store.Log(phoneId, "Đã quên thiết bị USB");

            // Chèn 550 dòng trạng thái thường
            session.ConnectionFactory.ExecuteWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO phone_events VALUES($id, datetime('now','localtime'), $msg, 0);";
                cmd.Parameters.AddWithValue("$id", phoneId);
                var pMsg = cmd.Parameters.Add("$msg", Microsoft.Data.Sqlite.SqliteType.Text);
                for (int i = 0; i < 550; i++)
                {
                    pMsg.Value = $"status #{i}";
                    cmd.ExecuteNonQuery();
                }
            });
        }

        // Mở lại PhoneStore -> tự động thu gọn xuống tối đa 500 sự kiện thường + giữ nguyên mốc vòng đời!
        using var reopened = VaultSession.Open(vaultDir);
        var store2 = new LocalVault.Core.Sync.PhoneStore(reopened);
        Assert.True(store2.WasUsbForgotten(phoneId));
        var remaining = store2.Events(phoneId);
        Assert.True(remaining.Length <= 505, $"Số sự kiện còn lại ({remaining.Length}) phải được thu gọn quanh ngưỡng 500.");
    }
}
