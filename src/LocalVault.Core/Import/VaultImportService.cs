using System.IO.Compression;
using System.Text.Json;
using System.Threading.Channels;
using LocalVault.Core.Configuration;
using LocalVault.Core.Data;
using LocalVault.Core.Media;
using LocalVault.Core.Models;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Readers;

namespace LocalVault.Core.Import;

public sealed record ImportProgressInfo(
    int Processed,
    int Total,
    string CurrentItemName,
    long ProcessedBytes = 0,
    long TotalBytes = 0,
    int ImportedCount = 0,
    int DuplicateCount = 0);

public sealed class DroppedValidationResult
{
    public List<string> ValidMediaFiles { get; } = new();
    public List<string> ValidZipFiles { get; } = new();
    public List<string> ValidRarFiles { get; } = new();
    public List<string> RejectedReasons { get; } = new();
    public long EstimatedTotalBytes { get; set; }
    public bool HasValidItems => ValidMediaFiles.Count > 0 || ValidZipFiles.Count > 0 || ValidRarFiles.Count > 0;
}

/// <summary>
/// Dịch vụ nhập media chuẩn an toàn:
/// - Kiểm tra dung lượng trống trước khi nhập
/// - Ghi nhật ký trạng thái PENDING -> COPYING (.part) -> VERIFIED (SHA-256) -> MOVED_TO_VAULT -> COMMITTED
/// - Hỗ trợ nhập từ thư mục và nhập trực tiếp từ 1 hoặc nhiều gói ZIP Google Takeout (streaming, không giải nén cả cục)
/// - Hỗ trợ Ghép Metadata Trễ (Deferred Metadata Matching) xuyên nhiều file ZIP
/// - Không bao giờ tự bỏ qua/xóa/ghi đè ảnh trùng lặp hoặc sửa đổi tệp nguồn
/// </summary>
public sealed class VaultImportService
{
    public const string SameVolumeMoveMarker = "__same_volume_move__";
    private readonly object _moveJournalLock = new();

    private readonly VaultPaths _paths;
    private readonly VaultConfig _config;
    private readonly VaultRepository _repo;
    private readonly MediaInspector _inspector;
    private readonly ThumbnailService _thumbnails;
    private readonly OfflineGeocoderService? _geocoder;

    public VaultImportService(
        VaultPaths paths,
        VaultConfig config,
        VaultRepository repo,
        MediaInspector inspector,
        ThumbnailService thumbnails,
        OfflineGeocoderService? geocoder = null)
    {
        _paths = paths;
        _config = config;
        _repo = repo;
        _inspector = inspector;
        _thumbnails = thumbnails;
        _geocoder = geocoder;
    }

    public bool IsSameVolumeAsVault(string fullPath)
    {
        try
        {
            string? srcRoot = Path.GetPathRoot(Path.GetFullPath(fullPath));
            string? vaultRoot = Path.GetPathRoot(_paths.VaultRoot);
            return !string.IsNullOrEmpty(srcRoot)
                && !string.IsNullOrEmpty(vaultRoot)
                && string.Equals(srcRoot, vaultRoot, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public (bool HasEnoughSpace, long FreeBytes, long RequiredBytes) CheckAvailableDiskSpace(long estimatedIncomingBytes)
    {
        string? root = Path.GetPathRoot(_paths.VaultRoot);
        if (string.IsNullOrEmpty(root))
            return (true, long.MaxValue, estimatedIncomingBytes);

        var drive = new DriveInfo(root);
        long free = drive.AvailableFreeSpace;
        long required = estimatedIncomingBytes + _config.MinimumFreeSpaceReserveBytes;
        return (free >= required, free, required);
    }

    /// <summary>
    /// Kiểm tra và phân loại danh sách tệp/thư mục người dùng kéo thả vào ứng dụng:
    /// - Chặn tự import dữ liệu nằm bên trong kho LocalVault (trừ takeout_inbox/)
    /// - Loại bỏ tệp không thuộc định dạng hỗ trợ, tệp 0 byte, tệp ZIP hỏng/chưa tải xong
    /// - Tính tổng dung lượng ước tính để kiểm tra dung lượng trống trước khi ghi
    /// </summary>
    public DroppedValidationResult ValidateDroppedPaths(IReadOnlyList<string> droppedPaths)
    {
        var result = new DroppedValidationResult();
        var seenFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string rawPath in droppedPaths)
        {
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(rawPath);
            }
            catch
            {
                result.RejectedReasons.Add($"Đường dẫn không hợp lệ: '{rawPath}'");
                continue;
            }

            if (IsInsideProtectedVaultArea(fullPath))
            {
                result.RejectedReasons.Add($"Bỏ qua (nằm sẵn trong thư mục kho LocalVault): '{Path.GetFileName(fullPath)}'");
                continue;
            }

            if (Directory.Exists(fullPath))
            {
                try
                {
                    foreach (string file in Directory.EnumerateFiles(fullPath, "*.*", SearchOption.AllDirectories))
                    {
                        ValidateSingleCandidateFile(file, seenFiles, result);
                    }
                }
                catch (Exception ex)
                {
                    result.RejectedReasons.Add($"Không thể đọc thư mục '{fullPath}': {ex.Message}");
                }
            }
            else if (File.Exists(fullPath))
            {
                ValidateSingleCandidateFile(fullPath, seenFiles, result);
            }
            else
            {
                result.RejectedReasons.Add($"Không tìm thấy tệp/thư mục: '{rawPath}'");
            }
        }

        return result;
    }

    /// <summary>
    /// Nhập hỗn hợp các tệp lẻ, thư mục và tệp ZIP Google Takeout từ thao tác kéo thả
    /// sau khi đã validate đầy đủ theo quy tắc hệ thống.
    /// </summary>
    public async Task<ImportReport> ImportDroppedPathsAsync(
        IReadOnlyList<string> droppedPaths,
        IProgress<ImportProgressInfo>? progress = null,
        Func<CancellationToken, Task>? waitIfPausedAsync = null,
        ImportTargetContext? targetContext = null,
        CancellationToken ct = default)
    {
        var validation = ValidateDroppedPaths(droppedPaths);
        var combinedReport = new ImportReport
        {
            RejectedInvalidCount = validation.RejectedReasons.Count
        };
        combinedReport.Warnings.AddRange(validation.RejectedReasons);

        if (!validation.HasValidItems)
        {
            return combinedReport;
        }

        bool moveOnSameVolume = targetContext?.MoveSourceOnSameVolume == true;
        long bytesRequiringCopy = validation.EstimatedTotalBytes;
        if (moveOnSameVolume && validation.ValidMediaFiles.Count > 0)
        {
            long movableBytes = 0;
            foreach (string file in validation.ValidMediaFiles)
            {
                if (IsSameVolumeAsVault(file))
                {
                    try { movableBytes += new FileInfo(file).Length; } catch { }
                }
            }
            // Move cùng ổ không nhân đôi tệp gốc -> chỉ cần dư chỗ nhỏ cho thumbnail (~3%) + dữ liệu DB
            bytesRequiringCopy = Math.Max(0, validation.EstimatedTotalBytes - movableBytes) + Math.Max(16L * 1024 * 1024, movableBytes / 32);
        }

        var (okSpace, freeBytes, reqBytes) = CheckAvailableDiskSpace(bytesRequiringCopy);
        if (!okSpace)
        {
            throw new IOException(
                $"Không đủ dung lượng trống trên ổ đĩa kho. Cần tối thiểu {FormatGb(reqBytes)} (đã gồm dự phòng), hiện còn {FormatGb(freeBytes)}.");
        }

        // 1. Nhập toàn bộ các tệp media lẻ & tệp trong thư mục được kéo thả
        long overallTotalBytes = validation.EstimatedTotalBytes;
        long looseMediaBytes = 0;
        if (validation.ValidMediaFiles.Count > 0)
        {
            string jobType = moveOnSameVolume ? "drive_scan_move" : "drag_drop";
            long jobId = _repo.CreateImportJob(jobType, string.Join(";", droppedPaths.Take(5)), validation.ValidMediaFiles.Count);
            combinedReport.JobId = jobId;
            combinedReport.TotalSourceMediaFiles += validation.ValidMediaFiles.Count;

            int processed = 0;
            try
            {
                foreach (string file in validation.ValidMediaFiles)
                {
                    if (waitIfPausedAsync is not null)
                        await waitIfPausedAsync(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                    processed++;
                    string origName = Path.GetFileName(file);
                    var fi = new FileInfo(file);
                    long fileLen = fi.Exists ? fi.Length : 0;
                    progress?.Report(new ImportProgressInfo(
                        processed,
                        validation.ValidMediaFiles.Count,
                        origName,
                        looseMediaBytes,
                        overallTotalBytes,
                        combinedReport.ImportedCount,
                        combinedReport.DuplicatePendingCount));

                    if (moveOnSameVolume && IsSameVolumeAsVault(file))
                    {
                        await ProcessSameVolumeMoveAsync(
                            jobId: jobId,
                            sourceFullPath: file,
                            originalFileName: origName,
                            sourceModifiedUtc: fi.LastWriteTimeUtc,
                            fileSizeBytes: fileLen,
                            report: combinedReport,
                            targetContext: targetContext,
                            ct: ct).ConfigureAwait(false);
                    }
                    else
                    {
                        // Tầng 1+2 cho video/tệp lớn (>= 16 MB): kiểm tra FileSize + PartialHash (192 KB) -> xác minh SHA-256
                        // Nếu đã trùng trong kho -> ghi nhận Duplicate ngay mà KHÔNG cần sao chép hàng GB vào staging/temp/!
                        bool handledFastLargeDup = fileLen >= Sha256Hasher.PartialHashThresholdBytes &&
                            await TryFastDetectLargeDuplicateAsync(
                                jobId: jobId,
                                sourceFullPath: file,
                                originalFileName: origName,
                                fileSizeBytes: fileLen,
                                report: combinedReport,
                                targetContext: targetContext,
                                ct: ct).ConfigureAwait(false);

                        if (!handledFastLargeDup)
                        {
                            await using var stream = new FileStream(
                                file, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128,
                                FileOptions.SequentialScan | FileOptions.Asynchronous);

                            await ProcessSingleStreamAsync(
                                jobId: jobId,
                                sourceStream: stream,
                                sourceIdentifier: file,
                                originalFileName: origName,
                                sourceModifiedUtc: fi.LastWriteTimeUtc,
                                isFromTakeout: false,
                                takeoutAlbumName: null,
                                matchedTakeoutJson: null,
                                report: combinedReport,
                                targetContext: targetContext,
                                ct: ct).ConfigureAwait(false);
                        }
                    }

                    looseMediaBytes += fileLen;
                    progress?.Report(new ImportProgressInfo(
                        processed,
                        validation.ValidMediaFiles.Count,
                        origName,
                        looseMediaBytes,
                        overallTotalBytes,
                        combinedReport.ImportedCount,
                        combinedReport.DuplicatePendingCount));
                }

                _repo.UpdateImportJob(jobId, "completed", combinedReport);
            }
            catch (OperationCanceledException)
            {
                _repo.UpdateImportJob(jobId, "paused", combinedReport);
                throw;
            }
            catch
            {
                _repo.UpdateImportJob(jobId, "failed", combinedReport);
                throw;
            }
        }

        // 2. Nhập trực tiếp các tệp ZIP Google Takeout (nếu người dùng kéo thả file .zip vào)
        int processedFileOffset = validation.ValidMediaFiles.Count;
        long processedByteOffset = looseMediaBytes;

        if (validation.ValidZipFiles.Count > 0)
        {
            int fileOffset = processedFileOffset;
            long byteOffset = processedByteOffset;
            int importedOffset = combinedReport.ImportedCount;
            int duplicateOffset = combinedReport.DuplicatePendingCount;
            long lastZipBytes = 0;
            int lastZipFiles = 0;
            IProgress<ImportProgressInfo>? combinedZipProgress = progress is null
                ? null
                : new Progress<ImportProgressInfo>(p =>
                {
                    lastZipBytes = Math.Max(lastZipBytes, p.ProcessedBytes);
                    lastZipFiles = Math.Max(lastZipFiles, p.Total);
                    long totalB = Math.Max(overallTotalBytes, byteOffset + p.TotalBytes);
                    progress.Report(new ImportProgressInfo(
                        fileOffset + p.Processed,
                        fileOffset + p.Total,
                        p.CurrentItemName,
                        byteOffset + p.ProcessedBytes,
                        totalB,
                        importedOffset + p.ImportedCount,
                        duplicateOffset + p.DuplicateCount));
                });

            var zipReport = await ImportTakeoutZipsAsync(validation.ValidZipFiles, combinedZipProgress, waitIfPausedAsync, targetContext, ct).ConfigureAwait(false);
            if (combinedReport.JobId == 0)
                combinedReport.JobId = zipReport.JobId;

            processedFileOffset += Math.Max(lastZipFiles, zipReport.TotalSourceMediaFiles);
            processedByteOffset += lastZipBytes;

            combinedReport.TotalSourceMediaFiles += zipReport.TotalSourceMediaFiles;
            combinedReport.ImportedCount += zipReport.ImportedCount;
            combinedReport.DuplicatePendingCount += zipReport.DuplicatePendingCount;
            combinedReport.DeferredMetadataStoredCount += zipReport.DeferredMetadataStoredCount;
            combinedReport.DeferredMetadataMatchedCount += zipReport.DeferredMetadataMatchedCount;
            combinedReport.AmbiguousMetadataCount += zipReport.AmbiguousMetadataCount;
            combinedReport.MalformedMetadataCount += zipReport.MalformedMetadataCount;
            combinedReport.SkippedUnsupportedCount += zipReport.SkippedUnsupportedCount;
            combinedReport.FailedCount += zipReport.FailedCount;
            combinedReport.Warnings.AddRange(zipReport.Warnings);
            combinedReport.Errors.AddRange(zipReport.Errors);
        }

        // 3. Nhập trực tiếp các tệp nén RAR (RAR4/RAR5) theo luồng tuần tự (không giải nén toàn bộ ra ổ cứng)
        if (validation.ValidRarFiles.Count > 0)
        {
            int fileOffset = processedFileOffset;
            long byteOffset = processedByteOffset;
            int importedOffset = combinedReport.ImportedCount;
            int duplicateOffset = combinedReport.DuplicatePendingCount;
            IProgress<ImportProgressInfo>? combinedRarProgress = progress is null
                ? null
                : new Progress<ImportProgressInfo>(p =>
                {
                    long totalB = Math.Max(overallTotalBytes, byteOffset + p.TotalBytes);
                    progress.Report(new ImportProgressInfo(
                        fileOffset + p.Processed,
                        fileOffset + p.Total,
                        p.CurrentItemName,
                        byteOffset + p.ProcessedBytes,
                        totalB,
                        importedOffset + p.ImportedCount,
                        duplicateOffset + p.DuplicateCount));
                });

            var rarReport = await ImportRarArchivesAsync(validation.ValidRarFiles, combinedRarProgress, waitIfPausedAsync, targetContext, ct).ConfigureAwait(false);
            if (combinedReport.JobId == 0)
                combinedReport.JobId = rarReport.JobId;

            combinedReport.TotalSourceMediaFiles += rarReport.TotalSourceMediaFiles;
            combinedReport.ImportedCount += rarReport.ImportedCount;
            combinedReport.DuplicatePendingCount += rarReport.DuplicatePendingCount;
            combinedReport.FailedCount += rarReport.FailedCount;
            combinedReport.Warnings.AddRange(rarReport.Warnings);
            combinedReport.Errors.AddRange(rarReport.Errors);
        }

        return combinedReport;
    }

    private void ValidateSingleCandidateFile(string fullPath, HashSet<string> seenFiles, DroppedValidationResult result)
    {
        if (!seenFiles.Add(fullPath))
            return;

        if (IsInsideProtectedVaultArea(fullPath))
        {
            result.RejectedReasons.Add($"Bỏ qua (nằm trong thư mục kho): '{Path.GetFileName(fullPath)}'");
            return;
        }

        string fileName = Path.GetFileName(fullPath);
        string ext = Path.GetExtension(fullPath);

        // Bỏ qua các file đang tải dở của trình duyệt
        if (ext.Equals(".crdownload", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".part", StringComparison.OrdinalIgnoreCase) ||
            ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
        {
            result.RejectedReasons.Add($"Bỏ qua tệp tạm đang tải dở: '{fileName}'");
            return;
        }

        FileInfo fi;
        try
        {
            fi = new FileInfo(fullPath);
            if (!fi.Exists)
                return;
        }
        catch (Exception ex)
        {
            result.RejectedReasons.Add($"Không thể truy cập '{fileName}': {ex.Message}");
            return;
        }

        if (fi.Length <= 0)
        {
            result.RejectedReasons.Add($"Tệp rỗng (0 byte): '{fileName}'");
            return;
        }

        if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
        {
            // Kiểm tra cấu trúc ZIP hợp lệ & tính dung lượng media bên trong
            try
            {
                using var archive = ZipFile.OpenRead(fullPath);
                long mediaBytesInZip = 0;
                int mediaOrJsonCount = 0;
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                        continue;

                    if (MediaFormats.IsSupportedMedia(entry.Name))
                    {
                        mediaBytesInZip += entry.Length;
                        mediaOrJsonCount++;
                    }
                    else if (TakeoutMetadataParser.IsTakeoutJsonEntry(entry.FullName))
                    {
                        mediaOrJsonCount++;
                    }
                }

                if (mediaOrJsonCount == 0)
                {
                    result.RejectedReasons.Add($"Gói ZIP không chứa ảnh/video hoặc metadata hợp lệ: '{fileName}'");
                    return;
                }

                result.ValidZipFiles.Add(fullPath);
                result.EstimatedTotalBytes += mediaBytesInZip;
            }
            catch
            {
                result.RejectedReasons.Add($"Tệp ZIP bị hỏng hoặc chưa tải xong: '{fileName}'");
            }
            return;
        }

        if (ext.Equals(".rar", StringComparison.OrdinalIgnoreCase))
        {
            // Kiểm tra cấu trúc RAR4/RAR5 hợp lệ (magic header + mật khẩu + media bên trong)
            try
            {
                if (!ArchiveFactory.IsArchive(fullPath, out ArchiveType? archiveType) || archiveType != ArchiveType.Rar)
                {
                    result.RejectedReasons.Add($"Tệp .rar không đúng định dạng hoặc bị hỏng: '{fileName}'");
                    return;
                }

                using var archive = ArchiveFactory.OpenArchive(fullPath);
                long mediaBytesInRar = 0;
                int mediaCount = 0;

                foreach (var entry in archive.Entries)
                {
                    if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key))
                        continue;

                    if (entry.IsEncrypted)
                    {
                        result.RejectedReasons.Add($"Tệp RAR có đặt mật khẩu (chưa hỗ trợ giải nén tự động): '{fileName}'");
                        return;
                    }

                    string entryName = Path.GetFileName(entry.Key);
                    if (MediaFormats.IsSupportedMedia(entryName))
                    {
                        mediaBytesInRar += Math.Max(0, entry.Size);
                        mediaCount++;
                    }
                }

                if (mediaCount == 0)
                {
                    result.RejectedReasons.Add($"Gói RAR không chứa ảnh/video hợp lệ: '{fileName}'");
                    return;
                }

                result.ValidRarFiles.Add(fullPath);
                result.EstimatedTotalBytes += mediaBytesInRar;
            }
            catch (CryptographicException)
            {
                result.RejectedReasons.Add($"Tệp RAR có đặt mật khẩu (chưa hỗ trợ giải nén tự động): '{fileName}'");
            }
            catch
            {
                result.RejectedReasons.Add($"Tệp RAR bị hỏng, thiếu mảnh (multi-part) hoặc chưa tải xong: '{fileName}'");
            }
            return;
        }

        if (!MediaFormats.IsSupportedMedia(fullPath))
        {
            result.RejectedReasons.Add($"Định dạng không hỗ trợ ({(string.IsNullOrEmpty(ext) ? "không đuôi" : ext)}): '{fileName}'");
            return;
        }

        result.ValidMediaFiles.Add(fullPath);
        result.EstimatedTotalBytes += fi.Length;
    }

    private bool IsInsideProtectedVaultArea(string fullPath)
    {
        string normalized = Path.GetFullPath(fullPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string vaultRoot = _paths.VaultRoot;
        string vaultPrefix = vaultRoot + Path.DirectorySeparatorChar;

        if (!string.Equals(normalized, vaultRoot, StringComparison.OrdinalIgnoreCase) &&
            !normalized.StartsWith(vaultPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Ngoại lệ duy nhất: cho phép kéo thả từ takeout_inbox/ bên trong kho
        string inboxPrefix = _paths.TakeoutInboxDirectory + Path.DirectorySeparatorChar;
        if (string.Equals(normalized, _paths.TakeoutInboxDirectory, StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(inboxPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return true;
    }

    public async Task<ImportReport> ImportFolderAsync(
        string sourceFolderPath,
        IProgress<ImportProgressInfo>? progress = null,
        CancellationToken ct = default)
    {
        if (!Directory.Exists(sourceFolderPath))
            throw new DirectoryNotFoundException($"Không tìm thấy thư mục nguồn: {sourceFolderPath}");

        var files = Directory.EnumerateFiles(sourceFolderPath, "*.*", SearchOption.AllDirectories)
            .Where(MediaFormats.IsSupportedMedia)
            .ToList();

        long totalBytes = files.Sum(f => new FileInfo(f).Length);
        var (okSpace, freeBytes, reqBytes) = CheckAvailableDiskSpace(totalBytes);
        if (!okSpace)
        {
            throw new IOException(
                $"Không đủ dung lượng trống trên ổ đĩa kho. Cần tối thiểu {FormatGb(reqBytes)} (đã gồm dự phòng), hiện còn {FormatGb(freeBytes)}.");
        }

        var report = new ImportReport { TotalSourceMediaFiles = files.Count };
        long jobId = _repo.CreateImportJob("folder", sourceFolderPath, files.Count);
        report.JobId = jobId;

        int processed = 0;
        try
        {
            foreach (string file in files)
            {
                ct.ThrowIfCancellationRequested();
                processed++;
                string origName = Path.GetFileName(file);
                progress?.Report(new ImportProgressInfo(processed, files.Count, origName));

                var fi = new FileInfo(file);
                await using var stream = new FileStream(
                    file, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128,
                    FileOptions.SequentialScan | FileOptions.Asynchronous);

                await ProcessSingleStreamAsync(
                    jobId: jobId,
                    sourceStream: stream,
                    sourceIdentifier: file,
                    originalFileName: origName,
                    sourceModifiedUtc: fi.LastWriteTimeUtc,
                    isFromTakeout: false,
                    takeoutAlbumName: null,
                    matchedTakeoutJson: null,
                    report: report,
                    ct: ct).ConfigureAwait(false);
            }

            _repo.UpdateImportJob(jobId, report.FailedCount == 0 ? "completed" : "completed", report);
            return report;
        }
        catch (OperationCanceledException)
        {
            try { _repo.UpdateImportJob(jobId, "paused", report); } catch { }
            throw;
        }
        catch
        {
            try { _repo.UpdateImportJob(jobId, "failed", report); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Nhập trực tiếp (streaming) từ 1 hoặc nhiều gói ZIP Google Takeout mà không giải nén toàn bộ ra đĩa.
    /// Hỗ trợ ghép metadata JSON cả trong cùng ZIP lẫn xuyên nhiều ZIP đến sau (Deferred Matching).
    /// </summary>
    public async Task<ImportReport> ImportTakeoutZipsAsync(
        IReadOnlyList<string> zipFilePaths,
        IProgress<ImportProgressInfo>? progress = null,
        Func<CancellationToken, Task>? waitIfPausedAsync = null,
        ImportTargetContext? targetContext = null,
        CancellationToken ct = default)
    {
        if (zipFilePaths.Count == 0)
            throw new ArgumentException("Danh sách file ZIP rỗng.", nameof(zipFilePaths));

        foreach (string z in zipFilePaths)
        {
            if (!File.Exists(z))
                throw new FileNotFoundException($"Không tìm thấy gói ZIP: {z}", z);
        }

        // Ước lượng tổng dung lượng chưa nén của các entry media trước khi nhập
        long estimatedMediaBytes = 0;
        int totalMediaEntries = 0;
        int malformedJsonCount = 0;
        int skippedUnsupportedCount = 0;
        var malformedJsonWarnings = new List<string>();
        var skippedUnsupportedWarnings = new List<string>();
        var inBatchJsonByKey = new Dictionary<string, List<ParsedTakeoutJson>>(StringComparer.OrdinalIgnoreCase);
        var inBatchJsonByDirAndKey = new Dictionary<string, List<ParsedTakeoutJson>>(StringComparer.OrdinalIgnoreCase);
        var inBatchMediaCountByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        static string BuildDirAndKey(string dir, string key) => $"{dir}\u001f{key}";
        static bool IsKnownTakeoutSystemEntry(string fileName) =>
            fileName.Equals("metadata.json", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("archive_browser.html", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("print-subscriptions.json", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("shared_album_comments.json", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("user-generated-memory-titles.json", StringComparison.OrdinalIgnoreCase);

        // Pass 1: Đọc trước toàn bộ mục lục & JSON siêu nhẹ từ tất cả các file ZIP được truyền vào
        foreach (string zipPath in zipFilePaths)
        {
            ct.ThrowIfCancellationRequested();
            using var archive = ZipFile.OpenRead(zipPath);
            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name))
                    continue;

                if (TakeoutMetadataParser.IsTakeoutJsonEntry(entry.FullName))
                {
                    using var sr = new StreamReader(entry.Open());
                    string rawJson = await sr.ReadToEndAsync(ct).ConfigureAwait(false);
                    var parsed = TakeoutMetadataParser.Parse(rawJson, entry.FullName);
                    if (parsed is not null)
                    {
                        if (!inBatchJsonByKey.TryGetValue(parsed.MatchKey, out var list))
                        {
                            list = new List<ParsedTakeoutJson>();
                            inBatchJsonByKey[parsed.MatchKey] = list;
                        }
                        list.Add(parsed);

                        string dirKey = BuildDirAndKey(parsed.EntryDirectory, parsed.MatchKey);
                        if (!inBatchJsonByDirAndKey.TryGetValue(dirKey, out var dirList))
                        {
                            dirList = new List<ParsedTakeoutJson>();
                            inBatchJsonByDirAndKey[dirKey] = dirList;
                        }
                        dirList.Add(parsed);
                    }
                    else
                    {
                        malformedJsonCount++;
                        malformedJsonWarnings.Add($"Sidecar JSON lỗi cú pháp hoặc không đọc được: '{entry.FullName}' (đã chặn tự xóa ZIP).");
                    }
                }
                else if (MediaFormats.IsSupportedMedia(entry.Name) || IsCandidateExtensionlessMedia(entry))
                {
                    totalMediaEntries++;
                    estimatedMediaBytes += entry.Length;
                    string mk = TakeoutMetadataParser.ComputeMatchKey(entry.Name);
                    inBatchMediaCountByKey[mk] = inBatchMediaCountByKey.TryGetValue(mk, out int existingCnt) ? existingCnt + 1 : 1;
                }
                else if (!IsKnownTakeoutSystemEntry(entry.Name))
                {
                    skippedUnsupportedCount++;
                    skippedUnsupportedWarnings.Add($"Bỏ qua tệp định dạng không hỗ trợ trong ZIP: '{entry.FullName}' (đã chặn tự xóa ZIP).");
                }
            }
        }

        var (okSpace, freeBytes, reqBytes) = CheckAvailableDiskSpace(estimatedMediaBytes);
        if (!okSpace)
        {
            throw new IOException(
                $"Không đủ dung lượng trống cho gói Takeout. Cần tối thiểu {FormatGb(reqBytes)}, hiện còn {FormatGb(freeBytes)}.");
        }

        var report = new ImportReport
        {
            TotalSourceMediaFiles = totalMediaEntries,
            MalformedMetadataCount = malformedJsonCount,
            SkippedUnsupportedCount = skippedUnsupportedCount
        };
        report.Warnings.AddRange(malformedJsonWarnings);
        report.Warnings.AddRange(skippedUnsupportedWarnings);
        long jobId = _repo.CreateImportJob("takeout_zip", string.Join(";", zipFilePaths), totalMediaEntries);
        report.JobId = jobId;

        var usedInBatchJsons = new HashSet<ParsedTakeoutJson>();
        var conflictedMatchKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inBatchSourceDirs = new Dictionary<long, string>();
        int processed = 0;
        long processedZipBytes = 0;

        try
        {
            // Pass 2: Streaming từng tệp media ra kho Năm/Quý
            foreach (string zipPath in zipFilePaths)
            {
                string zipName = Path.GetFileName(zipPath);
                using var archive = ZipFile.OpenRead(zipPath);

                const long InMemoryImageThresholdBytes = 32L * 1024 * 1024; // Ảnh <= 32 MB xử lý 100% trên RAM (~300-512 MB tổng)
                int workerCount = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);
                var pipelineChannel = Channel.CreateBounded<PreparedTakeoutEntry>(new BoundedChannelOptions(10)
                {
                    SingleWriter = true,
                    SingleReader = false,
                    FullMode = BoundedChannelFullMode.Wait
                });
                using var commitLock = new SemaphoreSlim(1, 1);

                var workerTasks = Enumerable.Range(0, workerCount).Select(_ => Task.Run(async () =>
                {
                    await foreach (var prep in pipelineChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                    {
                        await ProcessPreparedTakeoutEntryAsync(
                            jobId,
                            prep,
                            report,
                            targetContext,
                            inBatchSourceDirs,
                            commitLock,
                            () =>
                            {
                                int doneCount = Interlocked.Increment(ref processed);
                                long doneBytes = Interlocked.Add(ref processedZipBytes, prep.EntryLength);
                                progress?.Report(new ImportProgressInfo(
                                    doneCount,
                                    totalMediaEntries,
                                    $"{zipName} :: {prep.OriginalFileName}",
                                    doneBytes,
                                    estimatedMediaBytes,
                                    report.ImportedCount,
                                    report.DuplicatePendingCount));
                            },
                            ct).ConfigureAwait(false);
                    }
                }, ct)).ToArray();

                try
                {
                    foreach (var entry in archive.Entries)
                    {
                        if (waitIfPausedAsync is not null)
                            await waitIfPausedAsync(ct).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        if (string.IsNullOrEmpty(entry.Name) || (!MediaFormats.IsSupportedMedia(entry.Name) && !IsCandidateExtensionlessMedia(entry)))
                            continue;

                        string matchKey = TakeoutMetadataParser.ComputeMatchKey(entry.Name);
                        string entryDir = TakeoutMetadataParser.NormalizeArchiveDirectory(entry.FullName);
                        string dirAndKey = BuildDirAndKey(entryDir, matchKey);
                        string? albumName = TakeoutMetadataParser.ExtractAlbumName(entry.FullName);
                        ParsedTakeoutJson? matchedJson = null;
                        long? matchedPendingMetadataId = null;

                        // 1a. Ưu tiên khớp chính xác theo (thư mục nguồn + tên chuẩn hóa) trong cùng lô ZIP
                        if (inBatchJsonByDirAndKey.TryGetValue(dirAndKey, out var dirCandidates))
                        {
                            if (dirCandidates.Count == 1)
                            {
                                matchedJson = dirCandidates[0];
                                usedInBatchJsons.Add(matchedJson);
                                albumName ??= matchedJson.AlbumName;
                            }
                            else if (dirCandidates.Count > 1)
                            {
                                if (AreTakeoutMetadataConsistent(dirCandidates))
                                {
                                    matchedJson = dirCandidates.FirstOrDefault(c => !string.IsNullOrEmpty(c.AlbumName)) ?? dirCandidates[0];
                                    foreach (var c in dirCandidates) usedInBatchJsons.Add(c);
                                    albumName ??= dirCandidates.Select(c => c.AlbumName).FirstOrDefault(a => !string.IsNullOrEmpty(a));
                                }
                                else
                                {
                                    conflictedMatchKeys.Add(matchKey);
                                    await commitLock.WaitAsync(ct).ConfigureAwait(false);
                                    try
                                    {
                                        report.AmbiguousMetadataCount++;
                                        report.Warnings.Add($"Mơ hồ metadata JSON trong cùng thư mục cho '{entry.FullName}': có {dirCandidates.Count} JSON khác nội dung/thời điểm chụp; bỏ qua tự ghép.");
                                    }
                                    finally { commitLock.Release(); }
                                }
                            }
                        }
                        // 1b. Chỉ fallback sang ghép xuyên thư mục khi tên tệp là DUY NHẤT trong cả lô media
                        else if (inBatchJsonByKey.TryGetValue(matchKey, out var candidates))
                        {
                            int mediaWithSameKey = inBatchMediaCountByKey.TryGetValue(matchKey, out int cnt) ? cnt : 1;
                            if (mediaWithSameKey == 1)
                            {
                                if (candidates.Count == 1)
                                {
                                    matchedJson = candidates[0];
                                    usedInBatchJsons.Add(matchedJson);
                                    albumName ??= matchedJson.AlbumName;
                                }
                                else if (candidates.Count > 1)
                                {
                                    if (AreTakeoutMetadataConsistent(candidates))
                                    {
                                        matchedJson = candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c.AlbumName)) ?? candidates[0];
                                        foreach (var c in candidates) usedInBatchJsons.Add(c);
                                        albumName ??= candidates.Select(c => c.AlbumName).FirstOrDefault(a => !string.IsNullOrEmpty(a));
                                    }
                                    else
                                    {
                                        conflictedMatchKeys.Add(matchKey);
                                        await commitLock.WaitAsync(ct).ConfigureAwait(false);
                                        try
                                        {
                                            report.AmbiguousMetadataCount++;
                                            report.Warnings.Add($"Mơ hồ metadata JSON cho '{entry.FullName}': có {candidates.Count} JSON khác nội dung/thời điểm chụp; bỏ qua tự ghép.");
                                        }
                                        finally { commitLock.Release(); }
                                    }
                                }
                            }
                            else
                            {
                                await commitLock.WaitAsync(ct).ConfigureAwait(false);
                                try
                                {
                                    report.AmbiguousMetadataCount++;
                                    report.Warnings.Add($"Không tự ghép JSON khác thư mục cho '{entry.FullName}' vì có {mediaWithSameKey} ảnh trùng tên '{entry.Name}' trong lô.");
                                }
                                finally { commitLock.Release(); }
                            }
                        }

                        // 2. Nếu chưa thấy trong lô này, kiểm tra bảng pending_takeout_metadata từ các ZIP trước
                        if (matchedJson is null && targetContext?.MarkAsLocked != true)
                        {
                            var pendingList = _repo.FindPendingTakeoutMetadataByKey(matchKey);
                            if (pendingList.Count == 1)
                            {
                                var pm = pendingList[0];
                                matchedJson = new ParsedTakeoutJson
                                {
                                    Title = pm.OriginalTitle,
                                    MatchKey = pm.MatchKey,
                                    RawJson = pm.RawJson,
                                    PhotoTakenTimeUtc = pm.PhotoTakenTimeUtc,
                                    Latitude = pm.Latitude,
                                    Longitude = pm.Longitude,
                                    Description = pm.Description,
                                    IsFavorite = pm.IsFavorite,
                                    IsArchived = pm.IsArchived,
                                    IsTrashed = pm.IsTrashed,
                                    AlbumName = pm.AlbumName
                                };
                                albumName ??= pm.AlbumName;
                                matchedPendingMetadataId = pm.Id;
                            }
                            else if (pendingList.Count > 1)
                            {
                                await commitLock.WaitAsync(ct).ConfigureAwait(false);
                                try
                                {
                                    report.AmbiguousMetadataCount++;
                                    report.Warnings.Add($"Mơ hồ metadata chờ cho '{entry.FullName}': có {pendingList.Count} bản ghi chờ.");
                                }
                                finally { commitLock.Release(); }
                            }
                        }

                        // Producer: ảnh <= 32 MB đọc thẳng vào RAM (tránh tạo/đọc ngược .part trên HDD cơ); video/RAW/>32 MB stream qua .part!
                        string ext = Path.GetExtension(entry.Name).ToLowerInvariant();
                        MediaKind? detectedKind = MediaFormats.DetectKind(entry.Name);
                        bool useMemoryFastPath = detectedKind == MediaKind.Image
                            && !MediaFormats.IsRawImage(ext)
                            && entry.Length > 0
                            && entry.Length <= InMemoryImageThresholdBytes;

                        string sourceIdentifier = $"{zipName}!/{entry.FullName}";
                        string? tempPartFull = null;
                        byte[]? inMemoryBytes = null;
                        string sha256;
                        long bytesWritten;
                        long importItemId;

                        if (useMemoryFastPath)
                        {
                            importItemId = _repo.CreateImportItem(jobId, sourceIdentifier, ImportItemState.Copying);
                            try
                            {
                                await using var entryStream = entry.Open();
                                (inMemoryBytes, sha256) = await Sha256Hasher.ReadAndHashToMemoryAsync(entryStream, (int)entry.Length, ct).ConfigureAwait(false);
                                bytesWritten = inMemoryBytes.Length;
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex)
                            {
                                await commitLock.WaitAsync(ct).ConfigureAwait(false);
                                try
                                {
                                    _repo.UpdateImportItemState(importItemId, ImportItemState.Failed, errorMessage: ex.Message);
                                    report.FailedCount++;
                                    report.Errors.Add($"{sourceIdentifier}: {ex.Message}");
                                    int doneCount = Interlocked.Increment(ref processed);
                                    long doneBytes = Interlocked.Add(ref processedZipBytes, entry.Length);
                                    progress?.Report(new ImportProgressInfo(
                                        doneCount, totalMediaEntries, $"{zipName} :: {entry.Name}",
                                        doneBytes, estimatedMediaBytes, report.ImportedCount, report.DuplicatePendingCount));
                                }
                                finally { commitLock.Release(); }
                                continue;
                            }
                        }
                        else
                        {
                            string tempPartRel = $"staging/temp/{Guid.NewGuid():N}{ext}.part";
                            tempPartFull = _paths.ToFullPath(tempPartRel);
                            importItemId = _repo.CreateImportItem(jobId, sourceIdentifier, ImportItemState.Copying, tempPartRel);

                            try
                            {
                                await using var entryStream = entry.Open();
                                (sha256, bytesWritten) = await Sha256Hasher.CopyAndHashAsync(entryStream, tempPartFull, ct).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                TryDeleteFile(tempPartFull);
                                throw;
                            }
                            catch (Exception ex)
                            {
                                TryDeleteFile(tempPartFull);
                                await commitLock.WaitAsync(ct).ConfigureAwait(false);
                                try
                                {
                                    _repo.UpdateImportItemState(importItemId, ImportItemState.Failed, errorMessage: ex.Message);
                                    report.FailedCount++;
                                    report.Errors.Add($"{sourceIdentifier}: {ex.Message}");
                                    int doneCount = Interlocked.Increment(ref processed);
                                    long doneBytes = Interlocked.Add(ref processedZipBytes, entry.Length);
                                    progress?.Report(new ImportProgressInfo(
                                        doneCount, totalMediaEntries, $"{zipName} :: {entry.Name}",
                                        doneBytes, estimatedMediaBytes, report.ImportedCount, report.DuplicatePendingCount));
                                }
                                finally { commitLock.Release(); }
                                continue;
                            }
                        }

                        await pipelineChannel.Writer.WriteAsync(new PreparedTakeoutEntry(
                            ImportItemId: importItemId,
                            TempPartFull: tempPartFull,
                            InMemoryBytes: inMemoryBytes,
                            Sha256: sha256,
                            BytesWritten: bytesWritten,
                            EntryLength: entry.Length,
                            SourceIdentifier: sourceIdentifier,
                            OriginalFileName: entry.Name,
                            SourceModifiedUtc: entry.LastWriteTime.UtcDateTime,
                            TakeoutAlbumName: albumName,
                            MatchedTakeoutJson: matchedJson,
                            MatchedPendingMetadataId: matchedPendingMetadataId,
                            SourceDirectory: entryDir), ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    pipelineChannel.Writer.TryComplete();
                }

                await Task.WhenAll(workerTasks).ConfigureAwait(false);
            }

            // Pass 3: Xử lý các JSON còn lại chưa khớp trong lô ZIP này -> Ghép trễ với ảnh từ các ZIP trước, hoặc lưu vào bảng chờ cho ZIP sau!
            // Tuyệt đối bỏ qua các matchKey đã bị đánh dấu xung đột/mơ hồ ở Pass 2 (DATA-006) hoặc có >=2 JSON xung đột trong Pass 3 (TB-03)!
            foreach (var kv in inBatchJsonByKey)
            {
                if (conflictedMatchKeys.Contains(kv.Key))
                    continue;

                var unusedForKey = kv.Value.Where(j => !usedInBatchJsons.Contains(j)).ToList();
                if (unusedForKey.Count == 0)
                    continue;

                if (unusedForKey.Count > 1 && !AreTakeoutMetadataConsistent(unusedForKey))
                {
                    report.AmbiguousMetadataCount++;
                    report.Warnings.Add($"Mơ hồ metadata trễ cho '{kv.Key}': có {unusedForKey.Count} JSON khác nội dung/thời điểm chụp; không tự ghép.");
                    continue;
                }

                var toProcess = unusedForKey.Count > 1
                    ? new List<ParsedTakeoutJson> { unusedForKey.FirstOrDefault(c => !string.IsNullOrEmpty(c.AlbumName)) ?? unusedForKey[0] }
                    : unusedForKey;

                foreach (var jsonMeta in toProcess)
                {
                    var waitingMedia = _repo.FindWaitingTakeoutMediaByKey(jsonMeta.MatchKey, isLocked: targetContext?.MarkAsLocked == true);
                    if (waitingMedia.Count == 1)
                    {
                        ApplyDeferredTakeoutMetadataToExistingMedia(waitingMedia[0], jsonMeta);
                        report.DeferredMetadataMatchedCount++;
                    }
                    else if (waitingMedia.Count > 1)
                    {
                        report.AmbiguousMetadataCount++;
                        report.Warnings.Add($"JSON '{jsonMeta.Title}' khớp {waitingMedia.Count} ảnh đang chờ; không tự ghép để tránh sai lệch.");
                    }
                    else if (targetContext?.MarkAsLocked != true)
                    {
                        _repo.InsertPendingTakeoutMetadata(new PendingTakeoutMetadata
                        {
                            MatchKey = jsonMeta.MatchKey,
                            OriginalTitle = jsonMeta.Title,
                            AlbumName = jsonMeta.AlbumName,
                            RawJson = jsonMeta.RawJson,
                            PhotoTakenTimeUtc = jsonMeta.PhotoTakenTimeUtc,
                            Latitude = jsonMeta.Latitude,
                            Longitude = jsonMeta.Longitude,
                            Description = jsonMeta.Description,
                            IsFavorite = jsonMeta.IsFavorite,
                            IsArchived = jsonMeta.IsArchived,
                            IsTrashed = jsonMeta.IsTrashed
                        });
                        report.DeferredMetadataStoredCount++;
                    }
                }
            }

            _repo.UpdateImportJob(jobId, "completed", report);
            return report;
        }
        catch (OperationCanceledException)
        {
            try { _repo.UpdateImportJob(jobId, "paused", report); } catch { }
            throw;
        }
        catch
        {
            try { _repo.UpdateImportJob(jobId, "failed", report); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Nhập trực tiếp ảnh/video từ 1 hoặc nhiều tệp nén .rar (RAR4/RAR5) theo kiểu streaming tuần tự
    /// bằng SharpCompress — không cần cài WinRAR, không giải nén toàn bộ ra ổ cứng.
    /// </summary>
    public async Task<ImportReport> ImportRarArchivesAsync(
        IReadOnlyList<string> rarPaths,
        IProgress<ImportProgressInfo>? progress = null,
        Func<CancellationToken, Task>? waitIfPausedAsync = null,
        ImportTargetContext? targetContext = null,
        CancellationToken ct = default)
    {
        var report = new ImportReport();
        long estimatedMediaBytes = 0;
        int totalMediaEntries = 0;

        foreach (string rarPath in rarPaths)
        {
            ct.ThrowIfCancellationRequested();
            using var archive = ArchiveFactory.OpenArchive(rarPath);
            foreach (var entry in archive.Entries)
            {
                if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key))
                    continue;

                string entryName = Path.GetFileName(entry.Key);
                if (MediaFormats.IsSupportedMedia(entryName))
                {
                    totalMediaEntries++;
                    estimatedMediaBytes += Math.Max(0, entry.Size);
                }
            }
        }

        var (okSpace, freeBytes, reqBytes) = CheckAvailableDiskSpace(estimatedMediaBytes);
        if (!okSpace)
        {
            throw new IOException(
                $"Không đủ dung lượng trống cho gói RAR. Cần tối thiểu {FormatGb(reqBytes)}, hiện còn {FormatGb(freeBytes)}.");
        }

        long jobId = _repo.CreateImportJob("rar_archive", string.Join(";", rarPaths), totalMediaEntries);
        report.JobId = jobId;
        report.TotalSourceMediaFiles = totalMediaEntries;

        int processed = 0;
        long processedBytes = 0;

        try
        {
            foreach (string rarPath in rarPaths)
            {
                string rarName = Path.GetFileName(rarPath);
                await using var fs = new FileStream(
                    rarPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128,
                    FileOptions.SequentialScan | FileOptions.Asynchronous);

                using var reader = ReaderFactory.OpenReader(fs);
                while (reader.MoveToNextEntry())
                {
                    if (waitIfPausedAsync is not null)
                        await waitIfPausedAsync(ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();

                    var entry = reader.Entry;
                    if (entry.IsDirectory || string.IsNullOrWhiteSpace(entry.Key))
                        continue;

                    string entryName = Path.GetFileName(entry.Key);
                    if (!MediaFormats.IsSupportedMedia(entryName))
                        continue;

                    processed++;
                    progress?.Report(new ImportProgressInfo(
                        processed,
                        totalMediaEntries,
                        $"{rarName} :: {entryName}",
                        processedBytes,
                        estimatedMediaBytes,
                        report.ImportedCount,
                        report.DuplicatePendingCount));

                    using var entryStream = reader.OpenEntryStream();
                    await ProcessSingleStreamAsync(
                        jobId: jobId,
                        sourceStream: entryStream,
                        sourceIdentifier: $"{rarName}!/{entry.Key}",
                        originalFileName: entryName,
                        sourceModifiedUtc: entry.LastModifiedTime?.ToUniversalTime(),
                        isFromTakeout: false,
                        takeoutAlbumName: null,
                        matchedTakeoutJson: null,
                        report: report,
                        targetContext: targetContext,
                        ct: ct).ConfigureAwait(false);

                    processedBytes += Math.Max(0, entry.Size);
                    progress?.Report(new ImportProgressInfo(
                        processed,
                        totalMediaEntries,
                        $"{rarName} :: {entryName}",
                        processedBytes,
                        estimatedMediaBytes,
                        report.ImportedCount,
                        report.DuplicatePendingCount));
                }
            }

            _repo.UpdateImportJob(jobId, "completed", report);
            return report;
        }
        catch (OperationCanceledException)
        {
            try { _repo.UpdateImportJob(jobId, "paused", report); } catch { }
            throw;
        }
        catch
        {
            try { _repo.UpdateImportJob(jobId, "failed", report); } catch { }
            throw;
        }
    }

    private sealed record PreparedTakeoutEntry(
        long ImportItemId,
        string? TempPartFull,
        byte[]? InMemoryBytes,
        string Sha256,
        long BytesWritten,
        long EntryLength,
        string SourceIdentifier,
        string OriginalFileName,
        DateTime? SourceModifiedUtc,
        string? TakeoutAlbumName,
        ParsedTakeoutJson? MatchedTakeoutJson,
        long? MatchedPendingMetadataId,
        string SourceDirectory);

    /// <summary>
    /// Worker song song cho pipeline Takeout ZIP:
    /// - Chạy song song toàn bộ bước nặng CPU/IO phụ (Inspect/ffprobe, Thumbnail WebP, dHash, PartialHash) trên nhiều nhân CPU.
    /// - Chỉ khóa ngắn (&lt;2 ms) khi kiểm tra trùng, ghép Live Photo và commit SQLite để bảo đảm 100% xác định &amp; an toàn.
    /// </summary>
    private async Task ProcessPreparedTakeoutEntryAsync(
        long jobId,
        PreparedTakeoutEntry prep,
        ImportReport report,
        ImportTargetContext? targetContext,
        Dictionary<long, string> inBatchSourceDirs,
        SemaphoreSlim commitLock,
        Action onEntryCompleted,
        CancellationToken ct)
    {
        string ext = Path.GetExtension(prep.OriginalFileName).ToLowerInvariant();
        string? tempPartFull = prep.TempPartFull;
        byte[]? inMemoryBytes = prep.InMemoryBytes;
        string sha256 = prep.Sha256;
        long bytesWritten = prep.BytesWritten;
        bool targetIsLocked = targetContext?.MarkAsLocked == true;

        MediaKind? kind = MediaFormats.DetectKind(prep.OriginalFileName);
        if (kind is null)
        {
            // Hỗ trợ tệp không có đuôi trong Google Takeout (vd: MVIMG_20251015_122233 chứa luồng MP4) bằng magic bytes
            var sniffed = tempPartFull is not null ? MediaInspector.DetectMediaFromFileHeader(tempPartFull) : null;
            if (!sniffed.HasValue)
            {
                if (tempPartFull is not null) TryDeleteFile(tempPartFull);
                await commitLock.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    _repo.UpdateImportItemState(prep.ImportItemId, ImportItemState.Failed, errorMessage: $"Bỏ qua tệp không rõ định dạng: '{prep.OriginalFileName}'.");
                    report.SkippedUnsupportedCount++;
                    report.Warnings.Add($"Bỏ qua tệp không đuôi và không phải media hợp lệ: '{prep.SourceIdentifier}'.");
                }
                finally { commitLock.Release(); }
                onEntryCompleted();
                return;
            }

            kind = sniffed.Value.Kind;
            ext = sniffed.Value.Extension;
        }

        string? movedVaultFile = null;
        long? insertedMediaId = null;
        string? stagedAbsorbedVid = null;
        string? absorbedOldVidFull = null;
        string? absorbedNewLiveFull = null;
        MediaItem? pendingAbsorbedThumbCleanup = null;

        try
        {
            // Bước 1: Xác minh tệp không rỗng & kích thước khớp số byte đã ghi
            if (bytesWritten == 0)
                throw new InvalidDataException($"Tệp rỗng 0 byte không hợp lệ: '{prep.OriginalFileName}'.");

            if (inMemoryBytes is null && (tempPartFull is null || !File.Exists(tempPartFull) || new FileInfo(tempPartFull).Length != bytesWritten))
                throw new IOException($"Lỗi kích thước tệp sau khi ghi '{prep.OriginalFileName}'.");

            // Bước 2 (SONG SONG, không khóa): Đọc metadata (EXIF / ffprobe) & kiểm tra tính hợp lệ
            MediaInspectionResult inspection;
            if (inMemoryBytes is not null)
            {
                inspection = _inspector.InspectImageFromMemory(inMemoryBytes, prep.OriginalFileName);
                if (!_inspector.ValidateImageMemoryBuffer(inMemoryBytes, ext, inspection, out string? invalidFormatReason))
                    throw new InvalidDataException(invalidFormatReason ?? $"Tệp media không hợp lệ hoặc không đọc được: '{prep.OriginalFileName}'.");
            }
            else
            {
                inspection = await _inspector.InspectAsync(tempPartFull!, kind.Value, prep.OriginalFileName, ct).ConfigureAwait(false);
                if (!_inspector.ValidateMediaFormatAndReadability(tempPartFull!, kind.Value, ext, inspection, out string? invalidFormatReason))
                    throw new InvalidDataException(invalidFormatReason ?? $"Tệp media không hợp lệ hoặc không đọc được: '{prep.OriginalFileName}'.");
            }

            string livePairKey = ComputeLivePairKey(prep.OriginalFileName);

            // Đọc thử nhanh (WAL không khóa) để tránh tạo thumbnail thừa cho tệp trùng hoặc video Live Photo sắp ghép
            var preCheckExisting = _repo.FindActiveBySha256(sha256, onlyLocked: targetIsLocked);
            bool probablyDuplicate = preCheckExisting is not null;
            bool? preVerifiedExistingValid = null;
            if (preCheckExisting is not null)
            {
                // Xác minh tệp gốc trên đĩa SONG SONG ngoài commitLock để không làm nghẽn toàn bộ worker khi nhập lại gói nhiều trùng!
                preVerifiedExistingValid = await VerifyExistingPhysicalFileAsync(preCheckExisting, sha256, ct).ConfigureAwait(false);
            }
            bool probablyShortLiveVideo = kind.Value == MediaKind.Video
                && IsEligibleAppleLiveVideo(ext, inspection.DurationMs, bytesWritten)
                && _repo.FindPairingCandidateImages(livePairKey, isLocked: targetIsLocked).Count > 0;

            // Bước 3 (SONG SONG, không khóa): Tạo thumbnail WebP + partial_hash + dHash + embedded MP4 SHA-256
            string? thumbRel = null;
            string? partialHash = null;
            string? perceptualHash = null;
            string? precomputedEmbeddedMp4Sha = null;

            if (!probablyDuplicate && !probablyShortLiveVideo)
            {
                if (inMemoryBytes is not null)
                {
                    thumbRel = await _thumbnails.GenerateImageThumbnailFromMemoryAsync(inMemoryBytes, ext, sha256, ct).ConfigureAwait(false);
                    if (inspection.IsLivePhoto)
                        precomputedEmbeddedMp4Sha = MotionPhotoExtractor.ComputeEmbeddedMp4Sha256(inMemoryBytes);
                    perceptualHash = !string.IsNullOrWhiteSpace(thumbRel)
                        ? PerceptualHasher.ComputeDHashHex(_paths.ToFullPath(thumbRel))
                        : null;
                }
                else
                {
                    thumbRel = await _thumbnails.GenerateThumbnailAsync(tempPartFull!, sha256, kind.Value, ct).ConfigureAwait(false);
                    partialHash = bytesWritten >= Sha256Hasher.PartialHashThresholdBytes
                        ? await Sha256Hasher.ComputePartialHashAsync(tempPartFull!, ct).ConfigureAwait(false)
                        : null;
                    perceptualHash = kind.Value != MediaKind.Video
                        ? PerceptualHasher.ComputeDHashHex(!string.IsNullOrWhiteSpace(thumbRel) ? _paths.ToFullPath(thumbRel) : tempPartFull!)
                        : null;
                }
            }

            // Bước 4 (KHÓA NGẮN): Kiểm tra trùng xác định, ghép Live Photo 2 chiều, ghi/đổi tên atomic & commit SQLite
            await commitLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var existing = _repo.FindActiveBySha256(sha256, onlyLocked: targetIsLocked);
                if (existing is not null)
                {
                    bool existingPhysicallyValid = preVerifiedExistingValid.HasValue
                        && preCheckExisting is not null
                        && preCheckExisting.Id == existing.Id
                        && string.Equals(preCheckExisting.RelativePath, existing.RelativePath, StringComparison.Ordinal)
                        ? preVerifiedExistingValid.Value
                        : await VerifyExistingPhysicalFileAsync(existing, sha256, ct).ConfigureAwait(false);
                    if (!existingPhysicallyValid)
                    {
                        string quarantineDir = Path.Combine(_paths.StagingDirectory, "quarantine");
                        Directory.CreateDirectory(quarantineDir);
                        string quarantineFull = EnsureUniquePath(Path.Combine(quarantineDir, $"{sha256[..12]}_{Path.GetFileName(prep.OriginalFileName)}"));
                        if (inMemoryBytes is not null)
                            await File.WriteAllBytesAsync(quarantineFull, inMemoryBytes, ct).ConfigureAwait(false);
                        else
                            File.Move(tempPartFull!, quarantineFull, overwrite: false);
                        string quarantineRel = _paths.ToRelativePosixPath(quarantineFull);

                        string errMsg = $"Tệp gốc trong kho bị thiếu hoặc sai SHA-256 ({existing.RelativePath}). Đã cất bản cứu hộ tại '{quarantineRel}' và chặn xóa nguồn để phục hồi.";
                        _repo.UpdateImportItemState(prep.ImportItemId, ImportItemState.Failed, tempPartRelativePath: quarantineRel, sha256: sha256, errorMessage: errMsg);
                        report.FailedCount++;
                        report.Errors.Add(errMsg);
                        return;
                    }

                    DateTime? dupDateTaken = prep.MatchedTakeoutJson?.PhotoTakenTimeUtc ?? inspection.DateTakenUtc;
                    if (tempPartFull is not null) TryDeleteFile(tempPartFull);

                    _repo.CommitDuplicateCandidateTransaction(
                        prep.ImportItemId,
                        new DuplicateCandidate
                        {
                            ExistingMediaId = existing.Id,
                            IncomingOriginalName = prep.OriginalFileName,
                            IncomingSourceDisplay = prep.SourceIdentifier,
                            IncomingSha256 = sha256,
                            IncomingFileSize = bytesWritten,
                            IncomingWidth = inspection.Width,
                            IncomingHeight = inspection.Height,
                            IncomingDateTakenUtc = dupDateTaken,
                            StagingRelativePath = null,
                            IncomingAlbumName = prep.TakeoutAlbumName ?? prep.MatchedTakeoutJson?.AlbumName ?? targetContext?.TargetAlbumName,
                            IncomingRawTakeoutJson = prep.MatchedTakeoutJson?.RawJson,
                            MatchType = DuplicateMatchType.ExactSha256,
                            SimilarityPercent = 100.0
                        },
                        prep.MatchedPendingMetadataId);

                    if (prep.MatchedPendingMetadataId.HasValue)
                        report.DeferredMetadataMatchedCount++;
                    report.DuplicatePendingCount++;
                    return;
                }

                DateTime importedNowUtc = DateTime.UtcNow;
                DateTime? parsedNameDateUtc = MediaInspector.TryParseDateFromFileName(prep.OriginalFileName);
                DateTime? effectiveDateTaken = prep.MatchedTakeoutJson?.PhotoTakenTimeUtc
                    ?? inspection.DateTakenUtc
                    ?? parsedNameDateUtc
                    ?? importedNowUtc;
                string dateSource = prep.MatchedTakeoutJson?.PhotoTakenTimeUtc is not null
                    ? "takeout_json"
                    : inspection.DateTakenUtc is not null
                        ? inspection.DateTakenSource
                        : parsedNameDateUtc is not null
                            ? "filename"
                            : "imported_at";

                // Ghép cặp Live Photo (Chiều 1: Video ngắn .MOV/.MP4 vào sau Ảnh)
                if (kind.Value == MediaKind.Video && IsEligibleAppleLiveVideo(ext, inspection.DurationMs, bytesWritten))
                {
                    var candidateImages = _repo.FindPairingCandidateImages(livePairKey, isLocked: targetIsLocked);
                    var matchedImg = SelectBestLivePairMatch(candidateImages, effectiveDateTaken, dateSource, prep.SourceDirectory, inBatchSourceDirs);
                    if (matchedImg is not null)
                    {
                        string imgFull = _paths.ToFullPath(matchedImg.RelativePath);

                        // Android Motion Photo (.jpg đã nhúng sẵn MP4): xác minh đúng SHA-256 trước khi bỏ bản .mp4 rời trùng lặp!
                        string? embeddedSha = MotionPhotoExtractor.ComputeEmbeddedMp4Sha256(imgFull);
                        if (!string.IsNullOrEmpty(embeddedSha) &&
                            string.Equals(embeddedSha, sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            if (tempPartFull is not null) TryDeleteFile(tempPartFull);
                            if (matchedImg.MediaType != MediaKind.LivePhoto)
                                _repo.PromoteImageToEmbeddedLivePhoto(matchedImg.Id);
                            _repo.UpdateImportItemState(prep.ImportItemId, ImportItemState.Committed, targetRelativePath: matchedImg.RelativePath, sha256: matchedImg.Sha256);
                            if (prep.MatchedPendingMetadataId.HasValue)
                            {
                                _repo.DeletePendingTakeoutMetadata(prep.MatchedPendingMetadataId.Value);
                                report.DeferredMetadataMatchedCount++;
                            }
                            report.ImportedCount++;
                            return;
                        }

                        string imgDir = Path.GetDirectoryName(imgFull) ?? _paths.MediaDirectory;
                        string imgStem = Path.GetFileNameWithoutExtension(imgFull);
                        string liveTargetFull = EnsureUniquePath(Path.Combine(imgDir, $"{imgStem}_live{ext}"));

                        Directory.CreateDirectory(imgDir);
                        File.Move(tempPartFull!, liveTargetFull, overwrite: false);
                        ApplyReadOnlyProtectionIfEnabled(liveTargetFull);
                        string liveRel = _paths.ToRelativePosixPath(liveTargetFull);

                        _repo.AttachLiveVideoToImage(matchedImg.Id, liveRel, inspection.DurationMs, sha256, bytesWritten);
                        _repo.UpdateImportItemState(prep.ImportItemId, ImportItemState.Committed, targetRelativePath: liveRel, sha256: sha256);
                        if (prep.MatchedPendingMetadataId.HasValue)
                        {
                            _repo.DeletePendingTakeoutMetadata(prep.MatchedPendingMetadataId.Value);
                            report.DeferredMetadataMatchedCount++;
                        }
                        report.ImportedCount++;
                        return;
                    }
                }

                string quarterRelFolder = VaultPaths.GetQuarterRelativeFolder(effectiveDateTaken);
                string targetFileName = BuildVaultFileName(effectiveDateTaken, sha256, ext);
                string targetRelPath = $"{quarterRelFolder}/{targetFileName}";
                string targetFullPath = EnsureUniquePath(_paths.ToFullPath(targetRelPath));
                targetRelPath = _paths.ToRelativePosixPath(targetFullPath);

                string? targetDir = Path.GetDirectoryName(targetFullPath);
                if (!string.IsNullOrEmpty(targetDir))
                    Directory.CreateDirectory(targetDir);

                if (inMemoryBytes is not null)
                {
                    // Ghi thẳng 1 lần duy nhất từ RAM xuống đích cuối (không tạo .part trung gian, không đọc ngược HDD!)
                    string atomicTmp = targetFullPath + ".lv_tmp";
                    try
                    {
                        await File.WriteAllBytesAsync(atomicTmp, inMemoryBytes, ct).ConfigureAwait(false);
                        File.Move(atomicTmp, targetFullPath, overwrite: false);
                    }
                    catch
                    {
                        TryDeleteFile(atomicTmp);
                        throw;
                    }
                }
                else
                {
                    File.Move(tempPartFull!, targetFullPath, overwrite: false);
                }

                movedVaultFile = targetFullPath;
                ApplyReadOnlyProtectionIfEnabled(targetFullPath);
                _repo.UpdateImportItemState(prep.ImportItemId, ImportItemState.MovedToVault, targetRelativePath: targetRelPath, sha256: sha256);

                // Ghép cặp Live Photo (Chiều 2: Ảnh vào sau Video ngắn .MOV/.MP4)
                string? pairedLiveVideoRel = null;
                long? pairedLiveDurationMs = inspection.DurationMs;
                MediaItem? absorbedShortVideo = null;

                if (kind.Value == MediaKind.Image)
                {
                    var candidateVideos = _repo.FindPairingCandidateShortVideos(livePairKey, isLocked: targetIsLocked);
                    var matchedVideo = SelectBestLivePairMatch(
                        candidateVideos.Where(v => IsEligibleAppleLiveVideo(v.Extension, v.DurationMs, v.FileSize)).ToList(),
                        effectiveDateTaken,
                        dateSource,
                        prep.SourceDirectory,
                        inBatchSourceDirs);

                    if (matchedVideo is not null)
                    {
                        string oldVidFull = _paths.ToFullPath(matchedVideo.RelativePath);
                        string? embeddedSha = precomputedEmbeddedMp4Sha ?? MotionPhotoExtractor.ComputeEmbeddedMp4Sha256(targetFullPath);
                        if (!string.IsNullOrEmpty(embeddedSha) &&
                            string.Equals(embeddedSha, matchedVideo.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            // LV-008: Dời tạm bản .mp4 rời sang staging/purging trước commit DB; chỉ xóa thật sau khi commit xong!
                            if (File.Exists(oldVidFull))
                            {
                                string purgingDir = Path.Combine(_paths.StagingDirectory, "purging");
                                Directory.CreateDirectory(purgingDir);
                                string staged = Path.Combine(purgingDir, $"abs_{matchedVideo.Id}_{Guid.NewGuid():N}{matchedVideo.Extension}");
                                SafeMoveMediaFile(oldVidFull, staged);
                                stagedAbsorbedVid = staged;
                                absorbedOldVidFull = oldVidFull;
                            }
                            pendingAbsorbedThumbCleanup = matchedVideo;
                            _repo.RetargetImportItemPaths(matchedVideo.RelativePath, targetRelPath);
                            pairedLiveDurationMs = matchedVideo.DurationMs;
                            absorbedShortVideo = matchedVideo;
                        }
                        else if (File.Exists(oldVidFull))
                        {
                            string newLiveDir = Path.GetDirectoryName(targetFullPath) ?? _paths.MediaDirectory;
                            string newLiveStem = Path.GetFileNameWithoutExtension(targetFullPath);
                            string newLiveFull = EnsureUniquePath(Path.Combine(newLiveDir, $"{newLiveStem}_live{matchedVideo.Extension}"));
                            SafeMoveMediaFile(oldVidFull, newLiveFull);
                            absorbedOldVidFull = oldVidFull;
                            absorbedNewLiveFull = newLiveFull;
                            pendingAbsorbedThumbCleanup = matchedVideo;
                            pairedLiveVideoRel = _paths.ToRelativePosixPath(newLiveFull);
                            _repo.RetargetImportItemPaths(matchedVideo.RelativePath, pairedLiveVideoRel);
                            pairedLiveDurationMs = matchedVideo.DurationMs;
                            absorbedShortVideo = matchedVideo;
                        }
                    }
                }

                // Nếu trước đó bỏ qua thumbnail (ví dụ video ngắn không khớp cặp lúc commit) -> tạo bù ngay
                if (thumbRel is null)
                {
                    thumbRel = await _thumbnails.GenerateThumbnailAsync(targetFullPath, sha256, kind.Value, ct).ConfigureAwait(false);
                    if (partialHash is null && bytesWritten >= Sha256Hasher.PartialHashThresholdBytes)
                        partialHash = await Sha256Hasher.ComputePartialHashAsync(targetFullPath, ct).ConfigureAwait(false);
                    if (perceptualHash is null && kind.Value != MediaKind.Video)
                        perceptualHash = PerceptualHasher.ComputeDHashHex(!string.IsNullOrWhiteSpace(thumbRel) ? _paths.ToFullPath(thumbRel) : targetFullPath);
                }

                var effectiveKind = (kind.Value == MediaKind.Image && (inspection.IsLivePhoto || pairedLiveVideoRel is not null))
                    ? MediaKind.LivePhoto
                    : kind.Value;

                double? finalLat = prep.MatchedTakeoutJson?.Latitude ?? inspection.Latitude;
                double? finalLon = prep.MatchedTakeoutJson?.Longitude ?? inspection.Longitude;
                GeoLookupResult? geoPlace = (finalLat.HasValue && finalLon.HasValue)
                    ? _geocoder?.Lookup(finalLat.Value, finalLon.Value)
                    : null;

                var mediaItem = new MediaItem
                {
                    Sha256 = sha256,
                    PartialHash = partialHash,
                    PerceptualHash = perceptualHash,
                    RelativePath = targetRelPath,
                    LiveVideoRelativePath = pairedLiveVideoRel,
                    LiveVideoSha256 = pairedLiveVideoRel is not null ? absorbedShortVideo?.Sha256 : null,
                    LiveVideoFileSize = pairedLiveVideoRel is not null ? absorbedShortVideo?.FileSize : null,
                    LivePairKey = livePairKey,
                    ThumbnailRelativePath = thumbRel,
                    OriginalFileName = prep.OriginalFileName,
                    MediaType = effectiveKind,
                    Extension = ext,
                    FileSize = bytesWritten,
                    Width = inspection.Width,
                    Height = inspection.Height,
                    DurationMs = pairedLiveDurationMs,
                    Orientation = inspection.Orientation,
                    DateTakenUtc = effectiveDateTaken,
                    DateTakenSource = dateSource,
                    ImportedAtUtc = importedNowUtc,
                    SourceModifiedAtUtc = prep.SourceModifiedUtc,
                    CameraMake = inspection.CameraMake,
                    CameraModel = inspection.CameraModel,
                    Latitude = finalLat,
                    Longitude = finalLon,
                    PlaceCity = geoPlace?.PlaceName,
                    PlaceCountry = geoPlace?.CountryName,
                    Description = prep.MatchedTakeoutJson?.Description,
                    RawTakeoutJson = prep.MatchedTakeoutJson?.RawJson,
                    TakeoutMatchKey = TakeoutMetadataParser.ComputeMatchKey(prep.OriginalFileName),
                    WaitingTakeoutMetadata = prep.MatchedTakeoutJson is null,
                    IsFavorite = (prep.MatchedTakeoutJson?.IsFavorite ?? false) || (targetContext?.MarkAsFavorite == true),
                    IsArchived = prep.MatchedTakeoutJson?.IsArchived ?? false,
                    IsLocked = targetIsLocked,
                    TrashedAtUtc = (prep.MatchedTakeoutJson?.IsTrashed ?? false) ? DateTime.UtcNow : null
                };

                string? finalAlbum = prep.TakeoutAlbumName ?? prep.MatchedTakeoutJson?.AlbumName;
                long mediaId = _repo.CommitImportedMediaTransaction(
                    importItemId: prep.ImportItemId,
                    item: mediaItem,
                    targetRelativePath: targetRelPath,
                    absorbedShortVideoId: absorbedShortVideo?.Id,
                    explicitAlbumId: targetContext?.TargetAlbumId,
                    takeoutAlbumName: finalAlbum,
                    targetIsLocked: targetIsLocked,
                    matchedPendingMetadataId: prep.MatchedPendingMetadataId);
                insertedMediaId = mediaId;

                inBatchSourceDirs[mediaId] = prep.SourceDirectory;
                if (prep.MatchedPendingMetadataId.HasValue)
                    report.DeferredMetadataMatchedCount++;
                insertedMediaId = null;
                movedVaultFile = null;
                if (!string.IsNullOrEmpty(stagedAbsorbedVid))
                {
                    SafeDeleteMediaFile(stagedAbsorbedVid);
                    stagedAbsorbedVid = null;
                }
                absorbedOldVidFull = null;
                absorbedNewLiveFull = null;
                if (pendingAbsorbedThumbCleanup is not null)
                {
                    SafeDeleteOrphanThumbnail(pendingAbsorbedThumbCleanup.ThumbnailRelativePath, pendingAbsorbedThumbCleanup.Id);
                    pendingAbsorbedThumbCleanup = null;
                }
                report.ImportedCount++;
            }
            finally
            {
                commitLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            RollbackAbsorbedLiveVideo(stagedAbsorbedVid, absorbedNewLiveFull, absorbedOldVidFull);
            if (!string.IsNullOrEmpty(movedVaultFile) && File.Exists(movedVaultFile))
                SafeDeleteMediaFile(movedVaultFile);
            if (tempPartFull is not null) TryDeleteFile(tempPartFull);
            throw;
        }
        catch (Exception ex)
        {
            await commitLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (insertedMediaId.HasValue)
                {
                    try { _repo.DeleteMediaRecordPermanently(insertedMediaId.Value); } catch { }
                }
                RollbackAbsorbedLiveVideo(stagedAbsorbedVid, absorbedNewLiveFull, absorbedOldVidFull);
                if (!string.IsNullOrEmpty(movedVaultFile) && File.Exists(movedVaultFile))
                {
                    try
                    {
                        var attrs = File.GetAttributes(movedVaultFile);
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                            File.SetAttributes(movedVaultFile, attrs & ~FileAttributes.ReadOnly);
                        File.Delete(movedVaultFile);
                    }
                    catch { }
                }
                if (tempPartFull is not null) TryDeleteFile(tempPartFull);
                try { _repo.UpdateImportItemState(prep.ImportItemId, ImportItemState.Failed, errorMessage: ex.Message); } catch { }
                report.FailedCount++;
                report.Errors.Add($"{prep.SourceIdentifier}: {ex.Message}");
            }
            finally
            {
                commitLock.Release();
            }
        }
        finally
        {
            onEntryCompleted();
        }
    }

    private async Task ProcessSingleStreamAsync(
        long jobId,
        Stream sourceStream,
        string sourceIdentifier,
        string originalFileName,
        DateTime? sourceModifiedUtc,
        bool isFromTakeout,
        string? takeoutAlbumName,
        ParsedTakeoutJson? matchedTakeoutJson,
        ImportReport report,
        CancellationToken ct,
        ImportTargetContext? targetContext = null,
        string? sourceDirectory = null,
        Dictionary<long, string>? inBatchSourceDirs = null)
    {
        MediaKind? kind = MediaFormats.DetectKind(originalFileName);
        if (kind is null)
            return;

        long importItemId = _repo.CreateImportItem(jobId, sourceIdentifier);
        string ext = Path.GetExtension(originalFileName).ToLowerInvariant();
        string tempPartRel = $"staging/temp/{Guid.NewGuid():N}{ext}.part";
        string tempPartFull = _paths.ToFullPath(tempPartRel);
        string? movedVaultFile = null;
        long? insertedMediaId = null;
        string? stagedAbsorbedVid = null;
        string? absorbedOldVidFull = null;
        string? absorbedNewLiveFull = null;
        MediaItem? pendingAbsorbedThumbCleanup = null;

        try
        {
            // Bước 1: COPYING -> ghi ra .part trong staging/temp và tính SHA-256 trong 1 lượt đọc
            _repo.UpdateImportItemState(importItemId, ImportItemState.Copying, tempPartRelativePath: tempPartRel);
            var (sha256, bytesWritten) = await Sha256Hasher.CopyAndHashAsync(sourceStream, tempPartFull, ct).ConfigureAwait(false);

            // TB-02: Từ chối tệp 0 byte (rỗng/hỏng) thay vì nhập thành công rồi cho xóa ZIP!
            if (bytesWritten == 0)
            {
                throw new InvalidDataException($"Tệp rỗng 0 byte không hợp lệ: '{originalFileName}'.");
            }

            // Bước 2: VERIFIED -> xác minh kích thước tệp vật lý khớp chính xác số byte đã ghi & băm SHA-256 trong lượt 1
            // (tránh đọc lại toàn bộ hàng chục GB từ HDD USB gây giảm một nửa tốc độ nhập)
            if (!File.Exists(tempPartFull) || new FileInfo(tempPartFull).Length != bytesWritten)
            {
                throw new IOException($"Lỗi kích thước tệp sau khi ghi '{originalFileName}'.");
            }
            _repo.UpdateImportItemState(importItemId, ImportItemState.Verified, sha256: sha256);

            // Bước 3: Kiểm tra trùng tuyệt đối SHA-256 trong cùng phạm vi (Locked <-> Locked, Công khai <-> Công khai) để tránh rò rỉ Locked Folder ra ngoài
            bool targetIsLocked = targetContext?.MarkAsLocked == true;
            var existing = _repo.FindActiveBySha256(sha256, onlyLocked: targetIsLocked);
            if (existing is not null)
            {
                bool existingPhysicallyValid = await VerifyExistingPhysicalFileAsync(existing, sha256, ct).ConfigureAwait(false);

                if (!existingPhysicallyValid)
                {
                    // Tuyệt đối KHÔNG xóa staging và KHÔNG cho tự xóa ZIP nguồn khi bản vật lý trong kho bị thiếu/hỏng!
                    // Chuyển sang staging/quarantine/ để StartupRecoveryService không tự dọn mất khi mở lại app (DATA-005).
                    string quarantineDir = Path.Combine(_paths.StagingDirectory, "quarantine");
                    Directory.CreateDirectory(quarantineDir);
                    string quarantineFull = EnsureUniquePath(Path.Combine(quarantineDir, $"{sha256[..12]}_{Path.GetFileName(originalFileName)}"));
                    File.Move(tempPartFull, quarantineFull, overwrite: false);
                    string quarantineRel = _paths.ToRelativePosixPath(quarantineFull);

                    string errMsg = $"Tệp gốc trong kho bị thiếu hoặc sai SHA-256 ({existing.RelativePath}). Đã cất bản cứu hộ tại '{quarantineRel}' và chặn xóa nguồn để phục hồi.";
                    _repo.UpdateImportItemState(importItemId, ImportItemState.Failed, tempPartRelativePath: quarantineRel, sha256: sha256, errorMessage: errMsg);
                    report.FailedCount++;
                    report.Errors.Add(errMsg);
                    return;
                }

                // Nếu cùng là ảnh lặp giữa thư mục Năm & Album của Takeout và người dùng yêu cầu KHÔNG tự bỏ qua mọi ảnh trùng:
                // -> Đưa vào danh sách Duplicate Pending (KHÔNG tự ghi đè/xóa/bỏ qua).
                // Với trùng tuyệt đối 100% SHA-256 đã xác minh bản vật lý còn nguyên vẹn, không cần giữ bản copy thừa trong staging.
                var inspectionDup = await _inspector.InspectAsync(tempPartFull, kind.Value, originalFileName, ct).ConfigureAwait(false);
                DateTime? dupDateTaken = matchedTakeoutJson?.PhotoTakenTimeUtc ?? inspectionDup.DateTakenUtc;

                TryDeleteFile(tempPartFull);

                _repo.InsertDuplicateCandidate(new DuplicateCandidate
                {
                    ExistingMediaId = existing.Id,
                    IncomingOriginalName = originalFileName,
                    IncomingSourceDisplay = sourceIdentifier,
                    IncomingSha256 = sha256,
                    IncomingFileSize = bytesWritten,
                    IncomingWidth = inspectionDup.Width,
                    IncomingHeight = inspectionDup.Height,
                    IncomingDateTakenUtc = dupDateTaken,
                    StagingRelativePath = null, // Trùng 100% bit -> tham chiếu ảnh gốc để tiết kiệm ổ HDD 1 TB
                    IncomingAlbumName = takeoutAlbumName ?? matchedTakeoutJson?.AlbumName ?? targetContext?.TargetAlbumName,
                    IncomingRawTakeoutJson = matchedTakeoutJson?.RawJson,
                    MatchType = DuplicateMatchType.ExactSha256,
                    SimilarityPercent = 100.0
                });

                _repo.UpdateImportItemState(importItemId, ImportItemState.DuplicatePending, sha256: sha256);
                report.DuplicatePendingCount++;
                return;
            }

            // Bước 4: Đọc metadata & xác định ngày chụp chuẩn + thư mục Năm/Quý
            var inspection = await _inspector.InspectAsync(tempPartFull, kind.Value, originalFileName, ct).ConfigureAwait(false);

            // IO-03: Chặn tệp giả đuôi, 15-byte rác, ảnh cắt cụt hoặc video không đọc được bằng ffprobe (vẫn cho qua RAW hợp lệ!)
            if (!_inspector.ValidateMediaFormatAndReadability(tempPartFull, kind.Value, ext, inspection, out string? invalidFormatReason))
            {
                throw new InvalidDataException(invalidFormatReason ?? $"Tệp media không hợp lệ hoặc không đọc được: '{originalFileName}'.");
            }

            string livePairKey = ComputeLivePairKey(originalFileName);

            DateTime importedNowUtc = DateTime.UtcNow;
            DateTime? parsedNameDateUtc = MediaInspector.TryParseDateFromFileName(originalFileName);
            DateTime? effectiveDateTaken = matchedTakeoutJson?.PhotoTakenTimeUtc
                ?? inspection.DateTakenUtc
                ?? parsedNameDateUtc
                ?? importedNowUtc;
            string dateSource = matchedTakeoutJson?.PhotoTakenTimeUtc is not null
                ? "takeout_json"
                : inspection.DateTakenUtc is not null
                    ? inspection.DateTakenSource
                    : parsedNameDateUtc is not null
                        ? "filename"
                        : "imported_at";

            // Bước 4b: Ghép cặp Apple Live Photo (Chiều 1: Video ngắn .MOV/.MP4 vào sau Ảnh HEIC/JPG)
            if (kind.Value == MediaKind.Video && IsEligibleAppleLiveVideo(ext, inspection.DurationMs, bytesWritten))
            {
                var candidateImages = _repo.FindPairingCandidateImages(livePairKey, isLocked: targetIsLocked);
                var matchedImg = SelectBestLivePairMatch(candidateImages, effectiveDateTaken, dateSource, sourceDirectory, inBatchSourceDirs);
                if (matchedImg is not null)
                {
                    string imgFull = _paths.ToFullPath(matchedImg.RelativePath);

                    string? embeddedSha = MotionPhotoExtractor.ComputeEmbeddedMp4Sha256(imgFull);
                    if (!string.IsNullOrEmpty(embeddedSha) &&
                        string.Equals(embeddedSha, sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDeleteFile(tempPartFull);
                        if (matchedImg.MediaType != MediaKind.LivePhoto)
                            _repo.PromoteImageToEmbeddedLivePhoto(matchedImg.Id);
                        _repo.UpdateImportItemState(importItemId, ImportItemState.Committed, targetRelativePath: matchedImg.RelativePath, sha256: matchedImg.Sha256);
                        report.ImportedCount++;
                        return;
                    }

                    string imgDir = Path.GetDirectoryName(imgFull) ?? _paths.MediaDirectory;
                    string imgStem = Path.GetFileNameWithoutExtension(imgFull);
                    string liveTargetFull = EnsureUniquePath(Path.Combine(imgDir, $"{imgStem}_live{ext}"));

                    Directory.CreateDirectory(imgDir);
                    File.Move(tempPartFull, liveTargetFull, overwrite: false);
                    ApplyReadOnlyProtectionIfEnabled(liveTargetFull);
                    string liveRel = _paths.ToRelativePosixPath(liveTargetFull);

                    _repo.AttachLiveVideoToImage(matchedImg.Id, liveRel, inspection.DurationMs, sha256, bytesWritten);
                    _repo.UpdateImportItemState(importItemId, ImportItemState.Committed, targetRelativePath: liveRel, sha256: sha256);
                    report.ImportedCount++;
                    return;
                }
            }

            string quarterRelFolder = VaultPaths.GetQuarterRelativeFolder(effectiveDateTaken);
            string targetFileName = BuildVaultFileName(effectiveDateTaken, sha256, ext);
            string targetRelPath = $"{quarterRelFolder}/{targetFileName}";
            string targetFullPath = EnsureUniquePath(_paths.ToFullPath(targetRelPath));
            targetRelPath = _paths.ToRelativePosixPath(targetFullPath);

            // Bước 5: MOVED_TO_VAULT -> đổi tên atomic sang media/YYYY/Q#/
            string? targetDir = Path.GetDirectoryName(targetFullPath);
            if (!string.IsNullOrEmpty(targetDir))
                Directory.CreateDirectory(targetDir);

            File.Move(tempPartFull, targetFullPath, overwrite: false);
            movedVaultFile = targetFullPath;
            ApplyReadOnlyProtectionIfEnabled(targetFullPath);
            _repo.UpdateImportItemState(importItemId, ImportItemState.MovedToVault, targetRelativePath: targetRelPath, sha256: sha256);

            // Bước 5b: Ghép cặp Apple Live Photo (Chiều 2: Ảnh HEIC/JPG vào sau Video ngắn .MOV/.MP4)
            string? pairedLiveVideoRel = null;
            long? pairedLiveDurationMs = inspection.DurationMs;
            MediaItem? absorbedShortVideo = null;

            if (kind.Value == MediaKind.Image)
            {
                var candidateVideos = _repo.FindPairingCandidateShortVideos(livePairKey, isLocked: targetIsLocked);
                var matchedVideo = SelectBestLivePairMatch(
                    candidateVideos.Where(v => IsEligibleAppleLiveVideo(v.Extension, v.DurationMs, v.FileSize)).ToList(),
                    effectiveDateTaken,
                    dateSource,
                    sourceDirectory,
                    inBatchSourceDirs);

                if (matchedVideo is not null)
                {
                    string oldVidFull = _paths.ToFullPath(matchedVideo.RelativePath);
                    string? embeddedSha = MotionPhotoExtractor.ComputeEmbeddedMp4Sha256(targetFullPath);
                    if (!string.IsNullOrEmpty(embeddedSha) &&
                        string.Equals(embeddedSha, matchedVideo.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        if (File.Exists(oldVidFull))
                        {
                            string purgingDir = Path.Combine(_paths.StagingDirectory, "purging");
                            Directory.CreateDirectory(purgingDir);
                            string staged = Path.Combine(purgingDir, $"abs_{matchedVideo.Id}_{Guid.NewGuid():N}{matchedVideo.Extension}");
                            SafeMoveMediaFile(oldVidFull, staged);
                            stagedAbsorbedVid = staged;
                            absorbedOldVidFull = oldVidFull;
                        }
                        pendingAbsorbedThumbCleanup = matchedVideo;
                        _repo.RetargetImportItemPaths(matchedVideo.RelativePath, targetRelPath);
                        pairedLiveDurationMs = matchedVideo.DurationMs;
                        absorbedShortVideo = matchedVideo;
                    }
                    else if (File.Exists(oldVidFull))
                    {
                        string newLiveDir = Path.GetDirectoryName(targetFullPath) ?? _paths.MediaDirectory;
                        string newLiveStem = Path.GetFileNameWithoutExtension(targetFullPath);
                        string newLiveFull = EnsureUniquePath(Path.Combine(newLiveDir, $"{newLiveStem}_live{matchedVideo.Extension}"));
                        SafeMoveMediaFile(oldVidFull, newLiveFull);
                        absorbedOldVidFull = oldVidFull;
                        absorbedNewLiveFull = newLiveFull;
                        pendingAbsorbedThumbCleanup = matchedVideo;
                        pairedLiveVideoRel = _paths.ToRelativePosixPath(newLiveFull);
                        _repo.RetargetImportItemPaths(matchedVideo.RelativePath, pairedLiveVideoRel);
                        pairedLiveDurationMs = matchedVideo.DurationMs;
                        absorbedShortVideo = matchedVideo;
                    }
                }
            }

            // Bước 6: Tạo thumbnail WebP sharded 2 cấp + tính dHash (ảnh) / partial_hash (tệp lớn >= 16 MB)
            string? thumbRel = await _thumbnails.GenerateThumbnailAsync(targetFullPath, sha256, kind.Value, ct).ConfigureAwait(false);
            string? partialHash = bytesWritten >= Sha256Hasher.PartialHashThresholdBytes
                ? await Sha256Hasher.ComputePartialHashAsync(targetFullPath, ct).ConfigureAwait(false)
                : null;
            string? perceptualHash = kind.Value != MediaKind.Video
                ? PerceptualHasher.ComputeDHashHex(!string.IsNullOrWhiteSpace(thumbRel) ? _paths.ToFullPath(thumbRel) : targetFullPath)
                : null;

            // Bước 7: COMMITTED -> ghi bản ghi chính thức vào media_items
            var effectiveKind = (kind.Value == MediaKind.Image && (inspection.IsLivePhoto || pairedLiveVideoRel is not null))
                ? MediaKind.LivePhoto
                : kind.Value;

            double? finalLat = matchedTakeoutJson?.Latitude ?? inspection.Latitude;
            double? finalLon = matchedTakeoutJson?.Longitude ?? inspection.Longitude;
            GeoLookupResult? geoPlace = (finalLat.HasValue && finalLon.HasValue)
                ? _geocoder?.Lookup(finalLat.Value, finalLon.Value)
                : null;

            var mediaItem = new MediaItem
            {
                Sha256 = sha256,
                PartialHash = partialHash,
                PerceptualHash = perceptualHash,
                RelativePath = targetRelPath,
                LiveVideoRelativePath = pairedLiveVideoRel,
                LiveVideoSha256 = absorbedShortVideo?.Sha256,
                LiveVideoFileSize = absorbedShortVideo?.FileSize,
                LivePairKey = livePairKey,
                ThumbnailRelativePath = thumbRel,
                OriginalFileName = originalFileName,
                MediaType = effectiveKind,
                Extension = ext,
                FileSize = bytesWritten,
                Width = inspection.Width,
                Height = inspection.Height,
                DurationMs = pairedLiveDurationMs,
                Orientation = inspection.Orientation,
                DateTakenUtc = effectiveDateTaken,
                DateTakenSource = dateSource,
                ImportedAtUtc = importedNowUtc,
                SourceModifiedAtUtc = sourceModifiedUtc,
                CameraMake = inspection.CameraMake,
                CameraModel = inspection.CameraModel,
                Latitude = finalLat,
                Longitude = finalLon,
                PlaceCity = geoPlace?.PlaceName,
                PlaceCountry = geoPlace?.CountryName,
                Description = matchedTakeoutJson?.Description,
                RawTakeoutJson = matchedTakeoutJson?.RawJson,
                TakeoutMatchKey = isFromTakeout ? TakeoutMetadataParser.ComputeMatchKey(originalFileName) : null,
                WaitingTakeoutMetadata = isFromTakeout && matchedTakeoutJson is null,
                IsFavorite = (matchedTakeoutJson?.IsFavorite ?? false) || (targetContext?.MarkAsFavorite == true),
                IsArchived = matchedTakeoutJson?.IsArchived ?? false,
                IsLocked = targetContext?.MarkAsLocked == true,
                TrashedAtUtc = (matchedTakeoutJson?.IsTrashed ?? false) ? DateTime.UtcNow : null
            };

            long mediaId = _repo.InsertMedia(mediaItem);
            insertedMediaId = mediaId;

            // Nếu vừa hấp thụ 1 bản ghi video ngắn rời thành companion video của Live Photo -> gỡ bản ghi video rời trên Timeline
            if (absorbedShortVideo is not null)
            {
                _repo.DeleteMediaRecordPermanently(absorbedShortVideo.Id);
            }

            // Gắn album từ ngữ cảnh đang mở (Album thường hoặc Album Locked) — vẫn phân loại Năm/Quý bình thường
            if (targetContext?.TargetAlbumId is long explicitAlbumId)
            {
                _repo.AddMediaToAlbum(explicitAlbumId, mediaId);
            }

            // Gắn album nếu đến từ thư mục Album của Google Takeout
            string? finalAlbum = takeoutAlbumName ?? matchedTakeoutJson?.AlbumName;
            if (!string.IsNullOrWhiteSpace(finalAlbum) && !(targetContext?.MarkAsLocked == true))
            {
                long albumId = _repo.GetOrCreateAlbum(finalAlbum);
                _repo.AddMediaToAlbum(albumId, mediaId);
            }

            _repo.UpdateImportItemState(importItemId, ImportItemState.Committed, targetRelativePath: targetRelPath, sha256: sha256);
            if (inBatchSourceDirs is not null && sourceDirectory is not null)
                inBatchSourceDirs[mediaId] = sourceDirectory;
            insertedMediaId = null;
            movedVaultFile = null;
            if (!string.IsNullOrEmpty(stagedAbsorbedVid))
            {
                SafeDeleteMediaFile(stagedAbsorbedVid);
                stagedAbsorbedVid = null;
            }
            absorbedOldVidFull = null;
            absorbedNewLiveFull = null;
            if (pendingAbsorbedThumbCleanup is not null)
            {
                SafeDeleteOrphanThumbnail(pendingAbsorbedThumbCleanup.ThumbnailRelativePath, pendingAbsorbedThumbCleanup.Id);
                pendingAbsorbedThumbCleanup = null;
            }
            report.ImportedCount++;
        }
        catch (Exception ex)
        {
            // TB-05 & LV-008: Rollback bản ghi DB, video hấp thụ & tệp vừa chuyển vào kho nếu lỗi!
            if (insertedMediaId.HasValue)
            {
                try { _repo.DeleteMediaRecordPermanently(insertedMediaId.Value); } catch { }
            }
            RollbackAbsorbedLiveVideo(stagedAbsorbedVid, absorbedNewLiveFull, absorbedOldVidFull);
            if (!string.IsNullOrEmpty(movedVaultFile) && File.Exists(movedVaultFile))
            {
                try
                {
                    var attrs = File.GetAttributes(movedVaultFile);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(movedVaultFile, attrs & ~FileAttributes.ReadOnly);
                    File.Delete(movedVaultFile);
                }
                catch { }
            }
            TryDeleteFile(tempPartFull);
            _repo.UpdateImportItemState(importItemId, ImportItemState.Failed, errorMessage: ex.Message);
            report.FailedCount++;
            report.Errors.Add($"{sourceIdentifier}: {ex.Message}");
        }
    }

    /// <summary>
    /// Di chuyển an toàn tức thì trên cùng phân vùng (Existing Drive Scanner — opt-in):
    /// - Tính SHA-256 trực tiếp trên tệp nguồn (không tạo bản sao nặng nề)
    /// - Nếu phát hiện trùng SHA-256: TUYỆT ĐỐI KHÔNG di chuyển hay xóa tệp nguồn, chỉ ghi nhận DuplicatePending
    /// - Ghi nhật ký di chuyển logs/drive_move_journal.jsonl + đánh dấu SameVolumeMoveMarker trong import_items trước khi Move
    /// - Nếu ghi DB lỗi sau khi Move: tự hoàn tác (rollback) tệp về đúng đường dẫn nguồn ban đầu
    /// </summary>
    private async Task ProcessSameVolumeMoveAsync(
        long jobId,
        string sourceFullPath,
        string originalFileName,
        DateTime? sourceModifiedUtc,
        long fileSizeBytes,
        ImportReport report,
        CancellationToken ct,
        ImportTargetContext? targetContext = null,
        string? sourceDirectory = null,
        Dictionary<long, string>? inBatchSourceDirs = null)
    {
        MediaKind? kind = MediaFormats.DetectKind(originalFileName);
        if (kind is null)
            return;

        long importItemId = _repo.CreateImportItem(jobId, sourceFullPath);
        string ext = Path.GetExtension(originalFileName).ToLowerInvariant();
        string? movedTargetFullPath = null;
        long? insertedMediaId = null;
        string? stagedAbsorbedVid = null;
        string? absorbedOldVidFull = null;
        string? absorbedNewLiveFull = null;
        MediaItem? pendingAbsorbedThumbCleanup = null;

        try
        {
            // Bước 1: Tính SHA-256 trực tiếp từ tệp nguồn (không sửa/xóa nguồn)
            string sha256 = await Sha256Hasher.ComputeFileHashAsync(sourceFullPath, ct).ConfigureAwait(false);
            _repo.UpdateImportItemState(importItemId, ImportItemState.Verified, tempPartRelativePath: SameVolumeMoveMarker, sha256: sha256);

            // Bước 2: Kiểm tra trùng tuyệt đối SHA-256 -> xác minh bản vật lý trong kho trước khi coi là duplicate (DATA-008)!
            bool targetIsLocked = targetContext?.MarkAsLocked == true;
            var existing = _repo.FindActiveBySha256(sha256, onlyLocked: targetIsLocked);
            if (existing is not null)
            {
                bool existingPhysicallyValid = await VerifyExistingPhysicalFileAsync(existing, sha256, ct).ConfigureAwait(false);
                if (!existingPhysicallyValid)
                {
                    string errMsg = $"Tệp gốc trong kho bị thiếu hoặc sai SHA-256 ({existing.RelativePath}). Giữ nguyên tệp nguồn '{sourceFullPath}' và không đánh dấu trùng.";
                    _repo.UpdateImportItemState(importItemId, ImportItemState.Failed, tempPartRelativePath: SameVolumeMoveMarker, sha256: sha256, errorMessage: errMsg);
                    report.FailedCount++;
                    report.Errors.Add(errMsg);
                    return;
                }

                var inspectionDup = await _inspector.InspectAsync(sourceFullPath, kind.Value, originalFileName, ct).ConfigureAwait(false);

                _repo.InsertDuplicateCandidate(new DuplicateCandidate
                {
                    ExistingMediaId = existing.Id,
                    IncomingOriginalName = originalFileName,
                    IncomingSourceDisplay = sourceFullPath,
                    IncomingSha256 = sha256,
                    IncomingFileSize = fileSizeBytes,
                    IncomingWidth = inspectionDup.Width,
                    IncomingHeight = inspectionDup.Height,
                    IncomingDateTakenUtc = inspectionDup.DateTakenUtc,
                    StagingRelativePath = null,
                    IncomingAlbumName = targetContext?.TargetAlbumName,
                    MatchType = DuplicateMatchType.ExactSha256,
                    SimilarityPercent = 100.0
                });

                _repo.UpdateImportItemState(importItemId, ImportItemState.DuplicatePending, tempPartRelativePath: SameVolumeMoveMarker, sha256: sha256);
                report.DuplicatePendingCount++;
                return;
            }

            // Bước 3: Đọc metadata & xác định thư mục đích Năm/Quý
            var inspection = await _inspector.InspectAsync(sourceFullPath, kind.Value, originalFileName, ct).ConfigureAwait(false);

            // IO-03: Chặn di chuyển tệp giả đuôi hoặc không đọc được vào kho (giữ nguyên tệp nguồn!)
            if (!_inspector.ValidateMediaFormatAndReadability(sourceFullPath, kind.Value, ext, inspection, out string? invalidFormatReason))
            {
                throw new InvalidDataException(invalidFormatReason ?? $"Tệp media không hợp lệ hoặc không đọc được: '{originalFileName}'.");
            }

            string livePairKey = ComputeLivePairKey(originalFileName);
            DateTime importedNowUtc = DateTime.UtcNow;
            DateTime? effectiveDateTaken = inspection.DateTakenUtc ?? importedNowUtc;
            string dateSource = inspection.DateTakenUtc is not null ? inspection.DateTakenSource : "imported_at";

            // Bước 3b: Ghép cặp Apple Live Photo (Chiều 1: video ngắn vào sau ảnh)
            if (kind.Value == MediaKind.Video && IsEligibleAppleLiveVideo(ext, inspection.DurationMs, fileSizeBytes))
            {
                var candidateImages = _repo.FindPairingCandidateImages(livePairKey, isLocked: targetIsLocked);
                var matchedImg = SelectBestLivePairMatch(candidateImages, effectiveDateTaken);
                if (matchedImg is not null)
                {
                    string imgFull = _paths.ToFullPath(matchedImg.RelativePath);
                    string imgDir = Path.GetDirectoryName(imgFull) ?? _paths.MediaDirectory;
                    string imgStem = Path.GetFileNameWithoutExtension(imgFull);
                    string liveTargetFull = EnsureUniquePath(Path.Combine(imgDir, $"{imgStem}_live{ext}"));
                    string liveRel = _paths.ToRelativePosixPath(liveTargetFull);

                    Directory.CreateDirectory(imgDir);
                    AppendMoveJournalEntry(sourceFullPath, liveRel, sha256, fileSizeBytes);
                    SafeMoveMediaFile(sourceFullPath, liveTargetFull);
                    movedTargetFullPath = liveTargetFull;

                    _repo.UpdateImportItemState(importItemId, ImportItemState.MovedToVault,
                        tempPartRelativePath: SameVolumeMoveMarker, targetRelativePath: liveRel, sha256: sha256);
                    _repo.AttachLiveVideoToImage(matchedImg.Id, liveRel, inspection.DurationMs, sha256, fileSizeBytes);
                    _repo.UpdateImportItemState(importItemId, ImportItemState.Committed,
                        tempPartRelativePath: SameVolumeMoveMarker, targetRelativePath: liveRel, sha256: sha256);
                    movedTargetFullPath = null;
                    report.ImportedCount++;
                    return;
                }
            }

            string quarterRelFolder = VaultPaths.GetQuarterRelativeFolder(effectiveDateTaken);
            string targetFileName = BuildVaultFileName(effectiveDateTaken, sha256, ext);
            string targetRelPath = $"{quarterRelFolder}/{targetFileName}";
            string targetFullPath = EnsureUniquePath(_paths.ToFullPath(targetRelPath));
            targetRelPath = _paths.ToRelativePosixPath(targetFullPath);

            string? targetDir = Path.GetDirectoryName(targetFullPath);
            if (!string.IsNullOrEmpty(targetDir))
                Directory.CreateDirectory(targetDir);

            // Bước 4: Ghi nhật ký di chuyển + Move atomic trên cùng phân vùng
            AppendMoveJournalEntry(sourceFullPath, targetRelPath, sha256, fileSizeBytes);
            SafeMoveMediaFile(sourceFullPath, targetFullPath);
            movedTargetFullPath = targetFullPath;

            _repo.UpdateImportItemState(importItemId, ImportItemState.MovedToVault,
                tempPartRelativePath: SameVolumeMoveMarker, targetRelativePath: targetRelPath, sha256: sha256);

            // Bước 4b: Ghép cặp Apple Live Photo (Chiều 2: ảnh vào sau video ngắn)
            string? pairedLiveVideoRel = null;
            long? pairedLiveDurationMs = inspection.DurationMs;
            MediaItem? absorbedShortVideo = null;

            if (kind.Value == MediaKind.Image)
            {
                var candidateVideos = _repo.FindPairingCandidateShortVideos(livePairKey, isLocked: targetIsLocked);
                var matchedVideo = SelectBestLivePairMatch(
                    candidateVideos.Where(v => IsEligibleAppleLiveVideo(v.Extension, v.DurationMs, v.FileSize)).ToList(),
                    effectiveDateTaken,
                    dateSource,
                    sourceDirectory,
                    inBatchSourceDirs);

                if (matchedVideo is not null)
                {
                    string oldVidFull = _paths.ToFullPath(matchedVideo.RelativePath);
                    string? embeddedSha = MotionPhotoExtractor.ComputeEmbeddedMp4Sha256(targetFullPath);
                    if (!string.IsNullOrEmpty(embeddedSha) &&
                        string.Equals(embeddedSha, matchedVideo.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        if (File.Exists(oldVidFull))
                        {
                            string purgingDir = Path.Combine(_paths.StagingDirectory, "purging");
                            Directory.CreateDirectory(purgingDir);
                            string staged = Path.Combine(purgingDir, $"abs_{matchedVideo.Id}_{Guid.NewGuid():N}{matchedVideo.Extension}");
                            SafeMoveMediaFile(oldVidFull, staged);
                            stagedAbsorbedVid = staged;
                            absorbedOldVidFull = oldVidFull;
                        }
                        pendingAbsorbedThumbCleanup = matchedVideo;
                        _repo.RetargetImportItemPaths(matchedVideo.RelativePath, targetRelPath);
                        pairedLiveDurationMs = matchedVideo.DurationMs;
                        absorbedShortVideo = matchedVideo;
                    }
                    else if (File.Exists(oldVidFull))
                    {
                        string newLiveDir = Path.GetDirectoryName(targetFullPath) ?? _paths.MediaDirectory;
                        string newLiveStem = Path.GetFileNameWithoutExtension(targetFullPath);
                        string newLiveFull = EnsureUniquePath(Path.Combine(newLiveDir, $"{newLiveStem}_live{matchedVideo.Extension}"));
                        SafeMoveMediaFile(oldVidFull, newLiveFull);
                        absorbedOldVidFull = oldVidFull;
                        absorbedNewLiveFull = newLiveFull;
                        pendingAbsorbedThumbCleanup = matchedVideo;
                        pairedLiveVideoRel = _paths.ToRelativePosixPath(newLiveFull);
                        _repo.RetargetImportItemPaths(matchedVideo.RelativePath, pairedLiveVideoRel);
                        pairedLiveDurationMs = matchedVideo.DurationMs;
                        absorbedShortVideo = matchedVideo;
                    }
                }
            }

            // Bước 5: Tạo thumbnail + dHash / partial_hash & Commit DB
            string? thumbRel = await _thumbnails.GenerateThumbnailAsync(targetFullPath, sha256, kind.Value, ct).ConfigureAwait(false);
            string? partialHash = fileSizeBytes >= Sha256Hasher.PartialHashThresholdBytes
                ? await Sha256Hasher.ComputePartialHashAsync(targetFullPath, ct).ConfigureAwait(false)
                : null;
            string? perceptualHash = kind.Value != MediaKind.Video
                ? PerceptualHasher.ComputeDHashHex(!string.IsNullOrWhiteSpace(thumbRel) ? _paths.ToFullPath(thumbRel) : targetFullPath)
                : null;

            var effectiveKind = (kind.Value == MediaKind.Image && (inspection.IsLivePhoto || pairedLiveVideoRel is not null))
                ? MediaKind.LivePhoto
                : kind.Value;

            GeoLookupResult? geoPlace = (inspection.Latitude.HasValue && inspection.Longitude.HasValue)
                ? _geocoder?.Lookup(inspection.Latitude.Value, inspection.Longitude.Value)
                : null;

            var mediaItem = new MediaItem
            {
                Sha256 = sha256,
                PartialHash = partialHash,
                PerceptualHash = perceptualHash,
                RelativePath = targetRelPath,
                LiveVideoRelativePath = pairedLiveVideoRel,
                LiveVideoSha256 = absorbedShortVideo?.Sha256,
                LiveVideoFileSize = absorbedShortVideo?.FileSize,
                LivePairKey = livePairKey,
                ThumbnailRelativePath = thumbRel,
                OriginalFileName = originalFileName,
                MediaType = effectiveKind,
                Extension = ext,
                FileSize = fileSizeBytes,
                Width = inspection.Width,
                Height = inspection.Height,
                DurationMs = pairedLiveDurationMs,
                Orientation = inspection.Orientation,
                DateTakenUtc = effectiveDateTaken,
                DateTakenSource = dateSource,
                ImportedAtUtc = importedNowUtc,
                SourceModifiedAtUtc = sourceModifiedUtc,
                CameraMake = inspection.CameraMake,
                CameraModel = inspection.CameraModel,
                Latitude = inspection.Latitude,
                Longitude = inspection.Longitude,
                PlaceCity = geoPlace?.PlaceName,
                PlaceCountry = geoPlace?.CountryName,
                IsFavorite = targetContext?.MarkAsFavorite == true,
                IsLocked = targetContext?.MarkAsLocked == true
            };

            long mediaId = _repo.InsertMedia(mediaItem);
            insertedMediaId = mediaId;

            if (absorbedShortVideo is not null)
                _repo.DeleteMediaRecordPermanently(absorbedShortVideo.Id);

            if (targetContext?.TargetAlbumId is long explicitAlbumId)
                _repo.AddMediaToAlbum(explicitAlbumId, mediaId);

            _repo.UpdateImportItemState(importItemId, ImportItemState.Committed,
                tempPartRelativePath: SameVolumeMoveMarker, targetRelativePath: targetRelPath, sha256: sha256);
            insertedMediaId = null;
            movedTargetFullPath = null;
            if (!string.IsNullOrEmpty(stagedAbsorbedVid))
            {
                SafeDeleteMediaFile(stagedAbsorbedVid);
                stagedAbsorbedVid = null;
            }
            absorbedOldVidFull = null;
            absorbedNewLiveFull = null;
            if (pendingAbsorbedThumbCleanup is not null)
            {
                SafeDeleteOrphanThumbnail(pendingAbsorbedThumbCleanup.ThumbnailRelativePath, pendingAbsorbedThumbCleanup.Id);
                pendingAbsorbedThumbCleanup = null;
            }
            report.ImportedCount++;
        }
        catch (Exception ex)
        {
            // TB-05 & LV-008: Rollback bản ghi DB & video hấp thụ nếu lỗi sau InsertMedia!
            if (insertedMediaId.HasValue)
            {
                try { _repo.DeleteMediaRecordPermanently(insertedMediaId.Value); } catch { }
            }
            RollbackAbsorbedLiveVideo(stagedAbsorbedVid, absorbedNewLiveFull, absorbedOldVidFull);

            // Nếu đã di chuyển tệp vào kho nhưng chưa commit DB -> lập tức trả tệp về đúng vị trí nguồn ban đầu!
            if (!string.IsNullOrEmpty(movedTargetFullPath) && File.Exists(movedTargetFullPath) && !File.Exists(sourceFullPath))
            {
                try
                {
                    var attrs = File.GetAttributes(movedTargetFullPath);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(movedTargetFullPath, attrs & ~FileAttributes.ReadOnly);
                    File.Move(movedTargetFullPath, sourceFullPath, overwrite: false);
                }
                catch { }
            }

            _repo.UpdateImportItemState(importItemId, ImportItemState.Failed,
                tempPartRelativePath: SameVolumeMoveMarker, errorMessage: ex.Message);
            report.FailedCount++;
            report.Errors.Add($"{sourceFullPath}: {ex.Message}");
        }
    }

    private async Task<bool> TryFastDetectLargeDuplicateAsync(
        long jobId,
        string sourceFullPath,
        string originalFileName,
        long fileSizeBytes,
        ImportReport report,
        ImportTargetContext? targetContext,
        CancellationToken ct)
    {
        MediaKind? kind = MediaFormats.DetectKind(originalFileName);
        if (kind is null)
            return false;

        bool targetIsLocked = targetContext?.MarkAsLocked == true;
        var sameSizeItems = _repo.FindActiveByFileSize(fileSizeBytes, onlyLocked: targetIsLocked);
        if (sameSizeItems.Count == 0)
            return false;

        string? incomingPartial = await Sha256Hasher.ComputePartialHashAsync(sourceFullPath, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(incomingPartial))
            return false;

        bool partialMatched = false;
        foreach (var candidate in sameSizeItems)
        {
            string? existingPartial = candidate.PartialHash;
            if (string.IsNullOrWhiteSpace(existingPartial))
            {
                string existingFull = _paths.ToFullPath(candidate.RelativePath);
                if (File.Exists(existingFull))
                {
                    existingPartial = await Sha256Hasher.ComputePartialHashAsync(existingFull, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(existingPartial))
                        _repo.UpdateMediaPartialHash(candidate.Id, existingPartial);
                }
            }

            if (string.Equals(existingPartial, incomingPartial, StringComparison.OrdinalIgnoreCase))
            {
                partialMatched = true;
                break;
            }
        }

        if (!partialMatched)
            return false;

        // Tầng 2: xác minh lại bằng SHA-256 toàn phần trực tiếp trên nguồn (vẫn KHÔNG copy hàng GB ra staging/temp!)
        string fullSha = await Sha256Hasher.ComputeFileHashAsync(sourceFullPath, ct).ConfigureAwait(false);
        var existing = _repo.FindActiveBySha256(fullSha, onlyLocked: targetIsLocked);
        if (existing is null)
            return false;

        long importItemId = _repo.CreateImportItem(jobId, sourceFullPath);
        bool existingPhysicallyValid = await VerifyExistingPhysicalFileAsync(existing, fullSha, ct).ConfigureAwait(false);
        if (!existingPhysicallyValid)
        {
            string errMsg = $"Tệp gốc trong kho bị thiếu hoặc sai SHA-256 ({existing.RelativePath}). Giữ nguyên tệp nguồn '{sourceFullPath}' và không đánh dấu trùng.";
            _repo.UpdateImportItemState(importItemId, ImportItemState.Failed, sha256: fullSha, errorMessage: errMsg);
            report.FailedCount++;
            report.Errors.Add(errMsg);
            return true;
        }

        var inspectionDup = await _inspector.InspectAsync(sourceFullPath, kind.Value, originalFileName, ct).ConfigureAwait(false);

        _repo.InsertDuplicateCandidate(new DuplicateCandidate
        {
            ExistingMediaId = existing.Id,
            IncomingOriginalName = originalFileName,
            IncomingSourceDisplay = sourceFullPath,
            IncomingSha256 = fullSha,
            IncomingFileSize = fileSizeBytes,
            IncomingWidth = inspectionDup.Width,
            IncomingHeight = inspectionDup.Height,
            IncomingDateTakenUtc = inspectionDup.DateTakenUtc,
            StagingRelativePath = null,
            IncomingAlbumName = targetContext?.TargetAlbumName,
            MatchType = DuplicateMatchType.ExactSha256,
            SimilarityPercent = 100.0
        });

        _repo.UpdateImportItemState(importItemId, ImportItemState.DuplicatePending, sha256: fullSha);
        report.DuplicatePendingCount++;
        return true;
    }

    private static bool AreTakeoutMetadataConsistent(IReadOnlyList<ParsedTakeoutJson> list)
    {
        if (list.Count <= 1)
            return true;

        var first = list[0];
        for (int i = 1; i < list.Count; i++)
        {
            var cur = list[i];
            if (cur.PhotoTakenTimeUtc != first.PhotoTakenTimeUtc)
                return false;
            if (!string.Equals(cur.Description?.Trim() ?? string.Empty, first.Description?.Trim() ?? string.Empty, StringComparison.Ordinal))
                return false;
            if (cur.IsFavorite != first.IsFavorite || cur.IsArchived != first.IsArchived || cur.IsTrashed != first.IsTrashed)
                return false;
        }
        return true;
    }

    private async Task<bool> VerifyExistingPhysicalFileAsync(MediaItem existing, string expectedSha256, CancellationToken ct)
    {
        string relToCheck = string.Equals(existing.LiveVideoSha256, expectedSha256, StringComparison.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(existing.LiveVideoRelativePath)
            ? existing.LiveVideoRelativePath
            : existing.RelativePath;

        string existingFull = _paths.ToFullPath(relToCheck);
        if (!File.Exists(existingFull))
            return false;

        try
        {
            string actualHash = await Sha256Hasher.ComputeFileHashAsync(existingFull, ct).ConfigureAwait(false);
            return string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void AppendMoveJournalEntry(string sourceFullPath, string targetRelativePath, string sha256, long fileSizeBytes)
    {
        try
        {
            Directory.CreateDirectory(_paths.LogsDirectory);
            string journalPath = Path.Combine(_paths.LogsDirectory, "drive_move_journal.jsonl");
            string line = JsonSerializer.Serialize(new
            {
                utc = DateTime.UtcNow.ToString("O"),
                source = sourceFullPath,
                target = targetRelativePath,
                sha256,
                bytes = fileSizeBytes
            });

            lock (_moveJournalLock)
            {
                File.AppendAllText(journalPath, line + Environment.NewLine);
            }
        }
        catch
        {
            // Không làm gián đoạn quá trình nhập nếu file log phụ tạm khóa
        }
    }

    private void ApplyDeferredTakeoutMetadataToExistingMedia(MediaItem media, ParsedTakeoutJson jsonMeta)
    {
        if (jsonMeta.PhotoTakenTimeUtc.HasValue)
        {
            media.DateTakenUtc = jsonMeta.PhotoTakenTimeUtc;
            media.DateTakenSource = "takeout_json";

            // Nếu ngày chụp chuẩn từ JSON thuộc Năm/Quý khác thư mục hiện tại -> dời tệp về đúng Năm/Quý
            string desiredQuarterFolder = VaultPaths.GetQuarterRelativeFolder(media.DateTakenUtc);
            string currentFolder = Path.GetDirectoryName(media.RelativePath)?.Replace('\\', '/') ?? string.Empty;

            if (!string.Equals(desiredQuarterFolder, currentFolder, StringComparison.OrdinalIgnoreCase))
            {
                string currentFull = _paths.ToFullPath(media.RelativePath);
                if (File.Exists(currentFull))
                {
                    string newFileName = BuildVaultFileName(media.DateTakenUtc, media.Sha256, media.Extension);
                    string desiredFull = EnsureUniquePath(_paths.ToFullPath($"{desiredQuarterFolder}/{newFileName}"));
                    string? desiredDir = Path.GetDirectoryName(desiredFull);
                    if (!string.IsNullOrEmpty(desiredDir))
                        Directory.CreateDirectory(desiredDir);

                    SafeMoveMediaFile(currentFull, desiredFull);
                    media.RelativePath = _paths.ToRelativePosixPath(desiredFull);

                    // Nếu là Apple Live Photo có companion video -> dời companion video đi cùng ảnh sang Năm/Quý mới
                    if (!string.IsNullOrWhiteSpace(media.LiveVideoRelativePath))
                    {
                        string oldLiveFull = _paths.ToFullPath(media.LiveVideoRelativePath);
                        if (File.Exists(oldLiveFull))
                        {
                            string liveExt = Path.GetExtension(oldLiveFull);
                            string newLiveFull = EnsureUniquePath(Path.Combine(desiredDir!, $"{Path.GetFileNameWithoutExtension(desiredFull)}_live{liveExt}"));
                            SafeMoveMediaFile(oldLiveFull, newLiveFull);
                            media.LiveVideoRelativePath = _paths.ToRelativePosixPath(newLiveFull);
                        }
                    }
                }
            }
        }

        media.Latitude ??= jsonMeta.Latitude;
        media.Longitude ??= jsonMeta.Longitude;
        media.Description ??= jsonMeta.Description;
        media.RawTakeoutJson = jsonMeta.RawJson;
        media.WaitingTakeoutMetadata = false;
        media.IsFavorite = media.IsFavorite || jsonMeta.IsFavorite;
        media.IsArchived = media.IsArchived || jsonMeta.IsArchived;
        if (jsonMeta.IsTrashed && media.TrashedAtUtc is null)
            media.TrashedAtUtc = DateTime.UtcNow;

        _repo.UpdateMediaAfterDeferredTakeout(media);

        if (!media.IsLocked && !string.IsNullOrWhiteSpace(jsonMeta.AlbumName))
        {
            long albumId = _repo.GetOrCreateAlbum(jsonMeta.AlbumName);
            _repo.AddMediaToAlbum(albumId, media.Id);
        }
    }

    public static string ComputeLivePairKey(string fileName)
    {
        string stem = Path.GetFileNameWithoutExtension(Path.GetFileName(fileName)).Trim();
        if (stem.EndsWith("-edited", StringComparison.OrdinalIgnoreCase))
            stem = stem[..^"-edited".Length];
        if (stem.EndsWith(".MP", StringComparison.OrdinalIgnoreCase))
            stem = stem[..^".MP".Length];
        return stem.ToLowerInvariant();
    }

    private static bool IsEligibleAppleLiveVideo(string ext, long? durationMs, long fileSizeBytes)
    {
        if (!ext.Equals(".mov", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Apple Live Photo thường dài 1.5 - 3.5 giây (tối đa an toàn 6.5 giây)
        if (durationMs.HasValue)
            return durationMs.Value > 0 && durationMs.Value <= 6500;

        // Nếu không đo được duration (chưa có ffprobe): chỉ nhận .mov nhỏ gọn < 25 MB
        return ext.Equals(".mov", StringComparison.OrdinalIgnoreCase) && fileSizeBytes < 25L * 1024 * 1024;
    }

    private static MediaItem? SelectBestLivePairMatch(
        List<MediaItem> candidates,
        DateTime? incomingDateTakenUtc,
        string? incomingDateSource = null,
        string? incomingSourceDir = null,
        Dictionary<long, string>? inBatchSourceDirs = null)
    {
        if (candidates.Count == 0)
            return null;

        bool incomingHasRealTimestamp = incomingDateTakenUtc.HasValue
            && !string.Equals(incomingDateSource, "imported_at", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(incomingDateSource, "unknown", StringComparison.OrdinalIgnoreCase);

        foreach (var c in candidates)
        {
            // IO-05: Nếu cả hai mục cùng nằm trong 1 gói ZIP/lô nhập nhưng khác thư mục nguồn (ví dụ 1/a.jpg và 2/a.mov)
            // -> TUYỆT ĐỐI KHÔNG tự ghép thành Live Photo trừ khi cả hai có timestamp metadata thực khớp ±10 giây!
            bool candidateSameBatchDiffDir = false;
            if (inBatchSourceDirs is not null
                && incomingSourceDir is not null
                && inBatchSourceDirs.TryGetValue(c.Id, out string? candDir)
                && !string.Equals(candDir, incomingSourceDir, StringComparison.OrdinalIgnoreCase))
            {
                candidateSameBatchDiffDir = true;
            }

            bool candHasRealTimestamp = c.DateTakenUtc.HasValue
                && !string.Equals(c.DateTakenSource, "imported_at", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(c.DateTakenSource, "unknown", StringComparison.OrdinalIgnoreCase);

            if (candidateSameBatchDiffDir)
            {
                if (incomingHasRealTimestamp && candHasRealTimestamp
                    && Math.Abs((c.DateTakenUtc!.Value - incomingDateTakenUtc!.Value).TotalSeconds) <= 10.0)
                {
                    return c;
                }
                continue;
            }

            if (incomingDateTakenUtc.HasValue)
            {
                if (!c.DateTakenUtc.HasValue)
                    return c;
                if (Math.Abs((c.DateTakenUtc.Value - incomingDateTakenUtc.Value).TotalMinutes) <= 5.0)
                    return c;
            }
            else if (candidates.Count == 1)
            {
                return c;
            }
        }

        return null;
    }

    internal void ApplyReadOnlyProtectionIfEnabled(string fullPath)
    {
        if (!_config.ProtectOriginalMediaReadOnly)
            return;
        try
        {
            var attrs = File.GetAttributes(fullPath);
            File.SetAttributes(fullPath, attrs | FileAttributes.ReadOnly);
        }
        catch { }
    }

    private void SafeMoveMediaFile(string sourceFullPath, string destFullPath)
    {
        try
        {
            var attrs = File.GetAttributes(sourceFullPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(sourceFullPath, attrs & ~FileAttributes.ReadOnly);
        }
        catch { }

        File.Move(sourceFullPath, destFullPath, overwrite: false);
        ApplyReadOnlyProtectionIfEnabled(destFullPath);
    }

    private static bool IsCandidateExtensionlessMedia(ZipArchiveEntry entry)
    {
        if (string.IsNullOrEmpty(entry.Name) || entry.Length < 512)
            return false;
        if (!string.IsNullOrEmpty(Path.GetExtension(entry.Name)))
            return false;
        return !entry.Name.StartsWith(".", StringComparison.Ordinal);
    }

    private void SafeDeleteOrphanThumbnail(string? thumbRelPath, long absorbedMediaId)
    {
        if (string.IsNullOrWhiteSpace(thumbRelPath))
            return;
        try
        {
            if (!_repo.IsThumbnailReferencedByOtherMedia(thumbRelPath, absorbedMediaId))
            {
                string thumbFull = _paths.ToFullPath(thumbRelPath);
                if (File.Exists(thumbFull))
                    File.Delete(thumbFull);
            }
        }
        catch { }
    }

    private static void SafeDeleteMediaFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return;
            var attrs = File.GetAttributes(filePath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(filePath, attrs & ~FileAttributes.ReadOnly);
            File.Delete(filePath);
        }
        catch { }
    }

    public static string BuildVaultFileName(DateTime? dateTakenUtc, string sha256, string extension)
    {
        string prefix = dateTakenUtc.HasValue
            ? dateTakenUtc.Value.ToString("yyyyMMdd_HHmmss")
            : "unknown";
        string shortHash = sha256.Length >= 10 ? sha256[..10] : sha256;
        return $"{prefix}_{shortHash}{extension}";
    }

    private static string EnsureUniquePath(string fullPath)
    {
        if (!File.Exists(fullPath))
            return fullPath;

        string dir = Path.GetDirectoryName(fullPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(fullPath);
        string ext = Path.GetExtension(fullPath);

        int counter = 1;
        string candidate;
        do
        {
            candidate = Path.Combine(dir, $"{stem}_{counter}{ext}");
            counter++;
        } while (File.Exists(candidate));

        return candidate;
    }

    private static void TryDeleteFile(string path)
    {
        if (File.Exists(path))
        {
            try { File.Delete(path); } catch { }
        }
    }

    private void RollbackAbsorbedLiveVideo(string? stagedAbsorbedVid, string? absorbedNewLiveFull, string? absorbedOldVidFull)
    {
        if (string.IsNullOrEmpty(absorbedOldVidFull) || File.Exists(absorbedOldVidFull))
            return;
        if (!string.IsNullOrEmpty(stagedAbsorbedVid) && File.Exists(stagedAbsorbedVid))
        {
            try
            {
                SafeMoveMediaFile(stagedAbsorbedVid, absorbedOldVidFull);
                ApplyReadOnlyProtectionIfEnabled(absorbedOldVidFull);
            }
            catch { }
        }
        else if (!string.IsNullOrEmpty(absorbedNewLiveFull) && File.Exists(absorbedNewLiveFull))
        {
            try
            {
                SafeMoveMediaFile(absorbedNewLiveFull, absorbedOldVidFull);
                ApplyReadOnlyProtectionIfEnabled(absorbedOldVidFull);
            }
            catch { }
        }
    }

    private static string FormatGb(long bytes) => $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
}
