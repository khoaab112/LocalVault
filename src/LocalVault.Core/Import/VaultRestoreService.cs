using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using LocalVault.Core.Configuration;
using LocalVault.Core.Data;
using LocalVault.Core.Models;
using Microsoft.Data.Sqlite;

namespace LocalVault.Core.Import;

public enum RestoreConflictPolicy
{
    /// <summary>An toàn nhất: giữ nguyên metadata và trạng thái đang có trong kho hiện tại.</summary>
    KeepExisting = 0,
    /// <summary>Ưu tiên metadata từ bản sao lưu mới hơn (không tự mở khóa ảnh Locked hay hồi sinh ảnh Thùng rác).</summary>
    PreferNewerBackup = 1
}

public enum BackupZipValidationKind
{
    Valid = 0,
    FileNotFound = 1,
    UnreadableZip = 2,
    MissingDatabase = 3,
    LooksLikeTakeout = 4,
    UnsafeEntryPath = 5,
    NewerSchemaUnsupported = 6
}

public sealed class BackupZipInspection
{
    public required string ZipPath { get; init; }
    public bool IsFolder { get; init; }
    public string FileName => IsFolder
        ? Path.GetFileName(ZipPath.TrimEnd('\\', '/')) is { Length: > 0 } n ? n : ZipPath
        : Path.GetFileName(ZipPath);
    public long ZipFileBytes { get; init; }
    public BackupZipValidationKind ValidationKind { get; init; }
    public bool IsValid => ValidationKind == BackupZipValidationKind.Valid;
    public string? ErrorMessage { get; init; }

    public BackupManifest? Manifest { get; init; }
    public DateTime EffectiveCreatedAtUtc { get; init; }
    public int SchemaVersion { get; init; }
    public int MediaCountInZip { get; init; }
    public bool AlreadyRestoredBefore { get; init; }
    public string? PreviouslyRestoredDisplay { get; init; }
}

public sealed class VaultRestorePlan
{
    public List<BackupZipInspection> ZipInspections { get; init; } = new();
    public List<BackupZipInspection> ValidZipsOldestFirst =>
        ZipInspections.Where(z => z.IsValid)
            .OrderBy(z => z.EffectiveCreatedAtUtc)
            .ThenBy(z => z.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();

    public bool CanRestore => ValidZipsOldestFirst.Count > 0 && HasEnoughSpace;
    public bool IsEmptyTargetVault { get; init; }

    public int NewPhotoCount { get; init; }
    public int NewVideoCount { get; init; }
    public int NewLivePhotoCount { get; init; }
    public int TotalNewMediaCount => NewPhotoCount + NewVideoCount + NewLivePhotoCount;
    public long BytesToExtract { get; init; }

    public int HealableFileCount { get; init; }
    public int AlreadyPresentCount { get; init; }
    public int ExistingInTrashCount { get; init; }
    public int ExistingLockedCount { get; init; }
    public int MetadataConflictCount { get; init; }
    public int LockedAlbumConflictCount { get; init; }
    public int AlreadyRestoredZipCount { get; init; }
    public int MissingMediaInZipCount { get; init; }

    public long DestinationFreeBytes { get; init; }
    public bool HasEnoughSpace { get; init; }
}

public sealed record VaultRestoreProgress(
    int ProcessedItems,
    int TotalItems,
    long ProcessedBytes,
    long TotalBytes,
    string CurrentLabel,
    string StageText)
{
    public double Percent => TotalItems > 0
        ? Math.Clamp((double)ProcessedItems / TotalItems * 100.0, 0.0, 100.0)
        : 0.0;
}

public sealed class VaultRestoreResult
{
    public int ZipsProcessed { get; set; }
    public int NewPhotosAdded { get; set; }
    public int NewVideosAdded { get; set; }
    public int NewLivePhotosAdded { get; set; }
    public int TotalNewAdded => NewPhotosAdded + NewVideosAdded + NewLivePhotosAdded;

    public int FilesHealed { get; set; }
    public int SkippedAlreadyPresent { get; set; }
    public int MetadataUpdated { get; set; }
    public int AlbumsMerged { get; set; }
    public int LockedAlbumConflicts { get; set; }
    public int PeopleLinked { get; set; }
    public int MissingInZip { get; set; }
    public int HashMismatchSkipped { get; set; }
    public long BytesExtracted { get; set; }
    public string? PreRestoreDbBackupPath { get; set; }
    public bool WasCancelled { get; set; }
    public TimeSpan Duration { get; set; }
}

/// <summary>
/// Khôi phục &amp; gộp thông minh từ 1 hoặc nhiều tệp sao lưu .zip LocalVault.
/// - Ánh xạ lại toàn bộ theo sha256 (không phụ thuộc ID cũ giữa các tệp ZIP).
/// - Tự động bỏ qua dữ liệu trùng khi nạp lại 1 ZIP nhiều lần hoặc 2 ZIP chồng chéo khoảng thời gian.
/// - Tự động chữa lành (heal) tệp vật lý bị mất hoặc hỏng mã băm trong kho nếu ZIP có bản tốt.
/// - Chặn gộp chéo album cùng tên nhưng khác trạng thái Locked.
/// - Tự động sao lưu nhanh data/vault.db.pre_restore.bak trước khi thay đổi DB.
/// </summary>
public sealed class VaultRestoreService
{
    private readonly VaultPaths _paths;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly VaultRepository _repo;
    private readonly VaultConfig? _config;

    private string RestoreHistoryPath => Path.Combine(_paths.DataDirectory, "restore_history.txt");

    public VaultRestoreService(
        VaultPaths paths,
        SqliteConnectionFactory connectionFactory,
        VaultRepository repo,
        VaultConfig? config = null)
    {
        _paths = paths;
        _connectionFactory = connectionFactory;
        _repo = repo;
        _config = config;
    }

    public Task<VaultRestorePlan> InspectZipFilesAsync(
        IReadOnlyList<string> zipPaths,
        CancellationToken ct = default) =>
        Task.Run(() => InspectZipFilesCore(zipPaths, ct), ct);

    private VaultRestorePlan InspectZipFilesCore(IReadOnlyList<string> zipPaths, CancellationToken ct)
    {
        var distinctPaths = zipPaths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var history = LoadRestoreHistory();
        var liveSnapshot = LoadLiveVaultSnapshot();
        bool isEmptyVault = liveSnapshot.ExistingBySha.Count == 0;

        string tempRoot = Path.Combine(_paths.StagingTempDirectory, $"restore_inspect_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var inspections = new List<BackupZipInspection>();
        var validDbEntries = new List<(BackupZipInspection Inspection, string TempDbPath, HashSet<string> ZipEntrySet, Dictionary<string, long> ZipEntryLengths)>();

        try
        {
            foreach (string zipPath in distinctPaths)
            {
                ct.ThrowIfCancellationRequested();
                var res = InspectSingleZip(zipPath, tempRoot, history, out string? tempDb, out var entrySet, out var entryLengths);
                inspections.Add(res);
                if (res.IsValid && tempDb is not null)
                    validDbEntries.Add((res, tempDb, entrySet, entryLengths));
            }

            // Sắp xếp cũ -> mới để đánh giá chồng chéo nhất quán
            validDbEntries = validDbEntries
                .OrderBy(x => x.Inspection.EffectiveCreatedAtUtc)
                .ThenBy(x => x.Inspection.FileName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            int newPhotos = 0, newVideos = 0, newLives = 0;
            long bytesToExtract = 0;
            int healable = 0, alreadyPresent = 0, inTrash = 0, inLocked = 0;
            int metaConflicts = 0, lockedAlbumConflicts = 0, missingInZip = 0;

            var plannedNewBySha = new Dictionary<string, BackupMediaRow>(StringComparer.OrdinalIgnoreCase);
            var countedExistingSha = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var countedHealedSha = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var countedConflictSha = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var countedLockedAlbumNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (_, tempDbPath, zipEntrySet, zipEntryLengths) in validDbEntries)
            {
                ct.ThrowIfCancellationRequested();
                using var conn = OpenReadOnlyConnection(tempDbPath);

                // Kiểm tra album xung đột phạm vi Locked
                foreach (var alb in ReadBackupAlbums(conn))
                {
                    if (liveSnapshot.AlbumsByName.TryGetValue(alb.Name, out var liveAlb) && liveAlb.IsLocked != alb.IsLocked)
                        countedLockedAlbumNames.Add(alb.Name);
                }

                // Kiểm tra từng mục media
                foreach (var row in ReadBackupMediaRows(conn))
                {
                    ct.ThrowIfCancellationRequested();
                    string shaKey = row.Sha256;
                    if (string.IsNullOrWhiteSpace(shaKey))
                        continue;

                    if (liveSnapshot.ExistingBySha.TryGetValue(shaKey, out var liveRow))
                    {
                        if (countedExistingSha.Add(shaKey))
                        {
                            alreadyPresent++;
                            if (!string.IsNullOrEmpty(liveRow.TrashedAtUtc))
                                inTrash++;
                            if (liveRow.IsLocked)
                                inLocked++;
                        }

                        // Kiểm tra thiếu/sai kích thước tệp vật lý -> có thể tự chữa lành từ ZIP
                        bool needsPrimaryHeal = IsLocalFileMissingOrWrongSize(liveRow.RelativePath, liveRow.FileSize)
                                                && zipEntrySet.Contains(NormalizeZipKey(row.RelativePath));
                        bool needsLiveHeal = !string.IsNullOrWhiteSpace(liveRow.LiveVideoRelativePath)
                                             && !string.IsNullOrWhiteSpace(row.LiveVideoRelativePath)
                                             && IsLocalFileMissingOrWrongSize(liveRow.LiveVideoRelativePath, liveRow.LiveVideoFileSize ?? row.LiveVideoFileSize ?? 0)
                                             && zipEntrySet.Contains(NormalizeZipKey(row.LiveVideoRelativePath));

                        if ((needsPrimaryHeal || needsLiveHeal) && countedHealedSha.Add(shaKey))
                        {
                            healable++;
                            if (needsPrimaryHeal && zipEntryLengths.TryGetValue(NormalizeZipKey(row.RelativePath), out long pLen))
                                bytesToExtract += pLen;
                            if (needsLiveHeal && !string.IsNullOrWhiteSpace(row.LiveVideoRelativePath)
                                && zipEntryLengths.TryGetValue(NormalizeZipKey(row.LiveVideoRelativePath), out long lLen))
                                bytesToExtract += lLen;
                        }

                        if (HasMeaningfulMetadataDifference(liveRow, row) && countedConflictSha.Add(shaKey))
                            metaConflicts++;

                        continue;
                    }

                    // Mục chưa có trong kho hiện tại
                    if (plannedNewBySha.TryGetValue(shaKey, out var earlierNew))
                    {
                        if (HasMeaningfulMetadataDifference(earlierNew, row))
                            countedConflictSha.Add(shaKey);
                        plannedNewBySha[shaKey] = row;
                        continue;
                    }

                    string primaryKey = NormalizeZipKey(row.RelativePath);
                    if (!zipEntrySet.Contains(primaryKey))
                    {
                        missingInZip++;
                        continue;
                    }

                    plannedNewBySha[shaKey] = row;
                    switch ((MediaKind)row.MediaType)
                    {
                        case MediaKind.Video: newVideos++; break;
                        case MediaKind.LivePhoto: newLives++; break;
                        default: newPhotos++; break;
                    }

                    if (zipEntryLengths.TryGetValue(primaryKey, out long primaryLen))
                        bytesToExtract += primaryLen;
                    if (!string.IsNullOrWhiteSpace(row.LiveVideoRelativePath)
                        && zipEntryLengths.TryGetValue(NormalizeZipKey(row.LiveVideoRelativePath), out long liveLen))
                        bytesToExtract += liveLen;
                    if (!string.IsNullOrWhiteSpace(row.ThumbnailRelativePath)
                        && zipEntryLengths.TryGetValue(NormalizeZipKey(row.ThumbnailRelativePath), out long thumbLen))
                        bytesToExtract += thumbLen;
                }
            }

            lockedAlbumConflicts = countedLockedAlbumNames.Count;

            long freeBytes = GetVaultFreeBytes();
            const long headroom = 64L * 1024 * 1024;
            bool hasSpace = freeBytes >= bytesToExtract + Math.Min(headroom, Math.Max(bytesToExtract / 10, 16L * 1024 * 1024));

            return new VaultRestorePlan
            {
                ZipInspections = inspections,
                IsEmptyTargetVault = isEmptyVault,
                NewPhotoCount = newPhotos,
                NewVideoCount = newVideos,
                NewLivePhotoCount = newLives,
                BytesToExtract = bytesToExtract,
                HealableFileCount = healable,
                AlreadyPresentCount = alreadyPresent,
                ExistingInTrashCount = inTrash,
                ExistingLockedCount = inLocked,
                MetadataConflictCount = countedConflictSha.Count,
                LockedAlbumConflictCount = lockedAlbumConflicts,
                AlreadyRestoredZipCount = inspections.Count(i => i.IsValid && i.AlreadyRestoredBefore),
                MissingMediaInZipCount = missingInZip,
                DestinationFreeBytes = freeBytes,
                HasEnoughSpace = hasSpace
            };
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    public Task<VaultRestoreResult> ExecuteRestoreAsync(
        VaultRestorePlan plan,
        RestoreConflictPolicy policy,
        bool verifyExistingHashes = true,
        IProgress<VaultRestoreProgress>? progress = null,
        CancellationToken ct = default) =>
        Task.Run(() => ExecuteRestoreCore(plan, policy, verifyExistingHashes, progress, ct), ct);

    private VaultRestoreResult ExecuteRestoreCore(
        VaultRestorePlan plan,
        RestoreConflictPolicy policy,
        bool verifyExistingHashes,
        IProgress<VaultRestoreProgress>? progress,
        CancellationToken ct)
    {
        if (plan.ValidZipsOldestFirst.Count == 0)
            throw new InvalidOperationException("Không có tệp sao lưu .zip hợp lệ nào để khôi phục.");

        long freeBytes = GetVaultFreeBytes();
        if (freeBytes < plan.BytesToExtract)
        {
            throw new IOException(
                $"Ổ đĩa kho không đủ dung lượng trống. Cần tối thiểu {VaultBackupService.FormatSize(plan.BytesToExtract)}, hiện còn {VaultBackupService.FormatSize(freeBytes)}.");
        }

        var sw = Stopwatch.StartNew();
        var result = new VaultRestoreResult();
        string tempRoot = Path.Combine(_paths.StagingTempDirectory, $"restore_exec_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            // Bước 0 (LV-016): Sao lưu DB hiện tại với timestamp duy nhất trong backups/ để không bao giờ bị ghi đè khi chạy lại Restore
            progress?.Report(new VaultRestoreProgress(0, 1, 0, 1, "data/vault.db", "Đang tạo bản dự phòng cơ sở dữ liệu hiện tại..."));
            Directory.CreateDirectory(_paths.BackupsDirectory);
            string preRestorePath = Path.Combine(
                _paths.BackupsDirectory,
                $"pre_restore_{DateTime.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}.db");
            string preRestoreTmp = preRestorePath + ".tmp";
            TryDeleteFile(preRestoreTmp);
            _repo.BackupDatabaseTo(preRestoreTmp);
            File.Move(preRestoreTmp, preRestorePath, overwrite: false);
            result.PreRestoreDbBackupPath = preRestorePath;

            var validZips = plan.ValidZipsOldestFirst;
            int totalWork = Math.Max(1, validZips.Sum(z => z.MediaCountInZip));
            int processedWork = 0;
            long totalBytes = Math.Max(1, plan.BytesToExtract);
            long processedBytes = 0;

            var liveSnapshot = LoadLiveVaultSnapshot();
            var usedRelPaths = LoadAllUsedRelativePaths();

            foreach (var zipInfo in validZips)
            {
                ct.ThrowIfCancellationRequested();
                string zipTempDir = Path.Combine(tempRoot, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(zipTempDir);

                using var sourceContainer = BackupSourceContainer.Open(zipInfo.ZipPath, out bool hasUnsafe);
                if (hasUnsafe)
                    throw new InvalidDataException($"Nguồn sao lưu '{zipInfo.FileName}' chứa đường dẫn không an toàn.");

                var entryMap = sourceContainer.EntryMap;
                if (!entryMap.TryGetValue("data/vault.db", out var dbEntry))
                    continue;

                string tempDbPath = Path.Combine(zipTempDir, "backup.db");
                ExtractEntryToFile(dbEntry, tempDbPath);
                EnsureTempDbMigrated(tempDbPath);

                using var backupConn = OpenReadOnlyConnection(tempDbPath);

                var backupAlbums = ReadBackupAlbums(backupConn);
                var backupAlbumMedia = ReadBackupAlbumMediaMap(backupConn);
                var backupPeople = ReadBackupNamedPeople(backupConn);
                var backupFacesByMedia = ReadBackupFacesByMedia(backupConn);
                var backupSemanticByMedia = ReadBackupSemanticEmbeddings(backupConn);
                var backupRows = ReadBackupMediaRows(backupConn);

                // Chuẩn bị map album (oldAlbumId -> newAlbumId), chặn xung đột Locked, và map named people dưới khóa ghi BEGIN IMMEDIATE
                var albumIdMap = new Dictionary<long, long>();
                var albumLockedMap = new Dictionary<long, bool>();
                var blockedAlbumIds = new HashSet<long>();
                var lockedConflictNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var personIdMap = new Dictionary<long, long>();

                _connectionFactory.ExecuteWriteTransaction((liveConn, tx) =>
                {
                    foreach (var alb in backupAlbums)
                    {
                        albumLockedMap[alb.Id] = alb.IsLocked;
                        if (liveSnapshot.AlbumsByName.TryGetValue(alb.Name, out var existingAlb))
                        {
                            if (existingAlb.IsLocked != alb.IsLocked)
                            {
                                blockedAlbumIds.Add(alb.Id);
                                if (lockedConflictNames.Add(alb.Name))
                                    result.LockedAlbumConflicts++;
                                continue;
                            }
                            albumIdMap[alb.Id] = existingAlb.Id;
                        }
                        else
                        {
                            long newAlbId = InsertAlbum(liveConn, tx, alb.Name, alb.CreatedAtUtc, alb.IsLocked);
                            liveSnapshot.AlbumsByName[alb.Name] = new LiveAlbumRow(newAlbId, alb.Name, alb.IsLocked);
                            albumIdMap[alb.Id] = newAlbId;
                            result.AlbumsMerged++;
                        }
                    }

                    // Map named people (chỉ gộp nhóm đã đặt tên & không bị ẩn để không trộn nhầm người)
                    foreach (var p in backupPeople)
                    {
                        if (liveSnapshot.NamedPeopleByName.TryGetValue(p.Name, out long existingPid))
                        {
                            personIdMap[p.Id] = existingPid;
                        }
                        else
                        {
                            long newPid = InsertPerson(liveConn, tx, p.Name, p.CreatedAtUtc);
                            liveSnapshot.NamedPeopleByName[p.Name] = newPid;
                            personIdMap[p.Id] = newPid;
                        }
                    }
                });

                foreach (var row in backupRows)
                {
                    ct.ThrowIfCancellationRequested();
                    string shaKey = row.Sha256;
                    if (string.IsNullOrWhiteSpace(shaKey))
                    {
                        processedWork++;
                        continue;
                    }

                    if (liveSnapshot.ExistingBySha.TryGetValue(shaKey, out var liveRow))
                    {
                        // Đã có trong kho -> kiểm tra chữa lành tệp vật lý ngoài khóa DB
                        bool healedAny = false;
                        if (TryHealFileFromZip(entryMap, row.RelativePath, liveRow.RelativePath, liveRow.Sha256, liveRow.FileSize, verifyExistingHashes, out long healedPrimaryBytes, ct))
                        {
                            healedAny = true;
                            processedBytes += healedPrimaryBytes;
                            result.BytesExtracted += healedPrimaryBytes;
                            ApplyReadOnlyIfEnabled(_paths.ToFullPath(liveRow.RelativePath));
                        }

                        if (!string.IsNullOrWhiteSpace(liveRow.LiveVideoRelativePath)
                            && !string.IsNullOrWhiteSpace(row.LiveVideoRelativePath)
                            && TryHealFileFromZip(
                                entryMap,
                                row.LiveVideoRelativePath,
                                liveRow.LiveVideoRelativePath,
                                liveRow.LiveVideoSha256 ?? row.LiveVideoSha256,
                                liveRow.LiveVideoFileSize ?? row.LiveVideoFileSize ?? 0,
                                verifyExistingHashes,
                                out long healedLiveBytes,
                                ct))
                        {
                            healedAny = true;
                            processedBytes += healedLiveBytes;
                            result.BytesExtracted += healedLiveBytes;
                            ApplyReadOnlyIfEnabled(_paths.ToFullPath(liveRow.LiveVideoRelativePath));
                        }

                        if (!string.IsNullOrWhiteSpace(liveRow.ThumbnailRelativePath)
                            && !string.IsNullOrWhiteSpace(row.ThumbnailRelativePath))
                        {
                            string thumbTarget = _paths.ToFullPath(liveRow.ThumbnailRelativePath);
                            if (!File.Exists(thumbTarget) && entryMap.TryGetValue(NormalizeZipKey(row.ThumbnailRelativePath), out var tEntry))
                            {
                                ExtractEntryAtomic(tEntry, thumbTarget);
                            }
                        }

                        if (healedAny)
                            result.FilesHealed++;
                        else
                            result.SkippedAlreadyPresent++;

                        bool shouldUpdateMeta = policy == RestoreConflictPolicy.PreferNewerBackup && HasMeaningfulMetadataDifference(liveRow, row);
                        List<long>? mappedExistingAlbums = null;
                        if (backupAlbumMedia.TryGetValue(row.Id, out var oldAlbIds))
                        {
                            foreach (long oldAlbId in oldAlbIds)
                            {
                                // LV-004: Tuyệt đối không gắn ảnh Locked Folder vào Album công khai (hoặc ngược lại)
                                if (!blockedAlbumIds.Contains(oldAlbId)
                                    && albumIdMap.TryGetValue(oldAlbId, out long targetAlbId)
                                    && (!albumLockedMap.TryGetValue(oldAlbId, out bool albIsLocked) || albIsLocked == liveRow.IsLocked))
                                {
                                    mappedExistingAlbums ??= new List<long>();
                                    mappedExistingAlbums.Add(targetAlbId);
                                }
                            }
                        }

                        if (shouldUpdateMeta || mappedExistingAlbums is { Count: > 0 })
                        {
                            _connectionFactory.ExecuteWriteTransaction((liveConn, tx) =>
                            {
                                if (shouldUpdateMeta)
                                {
                                    UpdateExistingMediaMetadata(liveConn, tx, liveRow, row);
                                }
                                if (mappedExistingAlbums is not null)
                                {
                                    foreach (long targetAlbId in mappedExistingAlbums)
                                        InsertAlbumMediaIgnore(liveConn, tx, targetAlbId, liveRow.Id);
                                }
                            });
                            if (shouldUpdateMeta)
                                result.MetadataUpdated++;
                        }

                        processedWork++;
                        if (processedWork % 10 == 0 || processedWork == totalWork)
                        {
                            progress?.Report(new VaultRestoreProgress(
                                processedWork, totalWork, Math.Min(processedBytes, totalBytes), totalBytes,
                                row.OriginalFileName, $"Đang đối chiếu & gộp từ {zipInfo.FileName}..."));
                        }
                        continue;
                    }

                    // Mục MỚI -> rút tệp ra đĩa & xác minh SHA-256 trước (không giữ khóa DB khi giải nén I/O),
                    // sau đó commit nguyên tử vào DB; nếu commit DB lỗi thì dọn sạch tệp mới để không bao giờ để lại tệp mồ côi.
                    if (!entryMap.TryGetValue(NormalizeZipKey(row.RelativePath), out var primaryEntry))
                    {
                        result.MissingInZip++;
                        processedWork++;
                        continue;
                    }

                    string targetPrimaryRel = AllocateSafeRelativePath(row.RelativePath, row.Sha256, usedRelPaths);
                    string targetPrimaryFull = _paths.ToFullPath(targetPrimaryRel);
                    string tmpPrimary = targetPrimaryFull + ".lv_rst_tmp";
                    EnsureParentDirectory(targetPrimaryFull);

                    long extractedPrimaryBytes;
                    try
                    {
                        extractedPrimaryBytes = ExtractAndHashEntry(primaryEntry, tmpPrimary, out string actualSha, ct);
                        if (!string.Equals(actualSha, row.Sha256, StringComparison.OrdinalIgnoreCase))
                        {
                            TryDeleteFile(tmpPrimary);
                            result.HashMismatchSkipped++;
                            processedWork++;
                            continue;
                        }
                        // LV-004: Tuyệt đối không overwrite tệp có sẵn (chống ghi đè tệp vừa nhập song song)
                        MoveExtractedNoOverwrite(tmpPrimary, ref targetPrimaryRel, ref targetPrimaryFull, row.Sha256, usedRelPaths);
                    }
                    catch
                    {
                        TryDeleteFile(tmpPrimary);
                        throw;
                    }

                    string? targetLiveRel = null;
                    string? targetLiveFull = null;
                    string? actualLiveSha = row.LiveVideoSha256;
                    long? actualLiveSize = row.LiveVideoFileSize;
                    long extractedLiveBytes = 0;

                    try
                    {
                        if (!string.IsNullOrWhiteSpace(row.LiveVideoRelativePath)
                            && entryMap.TryGetValue(NormalizeZipKey(row.LiveVideoRelativePath), out var liveEntry))
                        {
                            var reservedPaths = new HashSet<string>(usedRelPaths, StringComparer.OrdinalIgnoreCase) { targetPrimaryRel };
                            targetLiveRel = AllocateSafeRelativePath(row.LiveVideoRelativePath, row.LiveVideoSha256 ?? row.Sha256, reservedPaths);
                            targetLiveFull = _paths.ToFullPath(targetLiveRel);
                            string tmpLive = targetLiveFull + ".lv_rst_tmp";
                            EnsureParentDirectory(targetLiveFull);
                            try
                            {
                                long liveBytes = ExtractAndHashEntry(liveEntry, tmpLive, out string lSha, ct);
                                if (!string.IsNullOrWhiteSpace(row.LiveVideoSha256)
                                    && !string.Equals(lSha, row.LiveVideoSha256, StringComparison.OrdinalIgnoreCase))
                                {
                                    TryDeleteFile(tmpLive);
                                    targetLiveRel = null;
                                    targetLiveFull = null;
                                }
                                else
                                {
                                    MoveExtractedNoOverwrite(tmpLive, ref targetLiveRel, ref targetLiveFull, row.LiveVideoSha256 ?? row.Sha256, reservedPaths);
                                    actualLiveSha = lSha;
                                    actualLiveSize = liveBytes;
                                    extractedLiveBytes = liveBytes;
                                }
                            }
                            catch
                            {
                                TryDeleteFile(tmpLive);
                                throw;
                            }
                        }

                        // Rút thumbnail (nếu có)
                        string? targetThumbRel = null;
                        long extractedThumbBytes = 0;
                        if (!string.IsNullOrWhiteSpace(row.ThumbnailRelativePath)
                            && entryMap.TryGetValue(NormalizeZipKey(row.ThumbnailRelativePath), out var thumbEntry))
                        {
                            targetThumbRel = row.ThumbnailRelativePath;
                            string targetThumbFull = _paths.ToFullPath(targetThumbRel);
                            if (!File.Exists(targetThumbFull))
                            {
                                extractedThumbBytes = ExtractEntryAtomic(thumbEntry, targetThumbFull);
                            }
                        }

                        // Rút trước avatar của các khuôn mặt đã đặt tên (ngoài khóa DB)
                        var resolvedFaces = new List<(long TargetPersonId, BackupFaceRow Face, string? AvatarRel)>();
                        if (backupFacesByMedia.TryGetValue(row.Id, out var faces))
                        {
                            foreach (var face in faces)
                            {
                                if (!face.PersonId.HasValue || !personIdMap.TryGetValue(face.PersonId.Value, out long targetPersonId))
                                    continue;

                                string? avatarRel = face.AvatarRelativePath;
                                if (!string.IsNullOrWhiteSpace(avatarRel)
                                    && entryMap.TryGetValue(NormalizeZipKey(avatarRel), out var avEntry))
                                {
                                    string avFull = _paths.ToFullPath(avatarRel);
                                    if (!File.Exists(avFull))
                                        ExtractEntryAtomic(avEntry, avFull);
                                }
                                resolvedFaces.Add((targetPersonId, face, avatarRel));
                            }
                        }

                        // Chèn nguyên tử vào DB qua ExecuteWriteTransaction (BEGIN IMMEDIATE + _writeLock + WriteVersion++)
                        long newMediaId = _connectionFactory.ExecuteWriteTransaction((liveConn, tx) =>
                        {
                            long mid = InsertMediaItem(liveConn, tx, row, targetPrimaryRel, targetThumbRel, targetLiveRel, actualLiveSha, actualLiveSize);

                            if (!string.IsNullOrWhiteSpace(row.OcrText))
                                InsertOcrFts(liveConn, tx, mid, row.OcrText, row.OcrTextNormalized ?? string.Empty);

                            if (backupSemanticByMedia.TryGetValue(row.Id, out var sem))
                                InsertSemanticEmbedding(liveConn, tx, mid, sem);

                            if (backupAlbumMedia.TryGetValue(row.Id, out var newOldAlbIds))
                            {
                                foreach (long oldAlbId in newOldAlbIds)
                                {
                                    if (!blockedAlbumIds.Contains(oldAlbId)
                                        && albumIdMap.TryGetValue(oldAlbId, out long targetAlbId)
                                        && (!albumLockedMap.TryGetValue(oldAlbId, out bool albIsLocked) || albIsLocked == row.IsLocked))
                                        InsertAlbumMediaIgnore(liveConn, tx, targetAlbId, mid);
                                }
                            }

                            foreach (var (targetPersonId, face, avatarRel) in resolvedFaces)
                            {
                                InsertFaceRow(liveConn, tx, mid, targetPersonId, face, avatarRel);
                            }

                            return mid;
                        });

                        ApplyReadOnlyIfEnabled(targetPrimaryFull);
                        if (targetLiveFull is not null)
                            ApplyReadOnlyIfEnabled(targetLiveFull);

                        long addedBytes = extractedPrimaryBytes + extractedLiveBytes + extractedThumbBytes;
                        processedBytes += addedBytes;
                        result.BytesExtracted += addedBytes;
                        result.PeopleLinked += resolvedFaces.Count;

                        usedRelPaths.Add(targetPrimaryRel);
                        if (targetLiveRel is not null)
                            usedRelPaths.Add(targetLiveRel);

                        liveSnapshot.ExistingBySha[shaKey] = new LiveMediaRow(
                            newMediaId, row.Sha256, targetPrimaryRel, targetThumbRel, row.FileSize,
                            targetLiveRel, actualLiveSha, actualLiveSize,
                            row.DateTakenUtc, row.DateTakenSource, row.Latitude, row.Longitude,
                            row.PlaceCountry, row.PlaceCity, row.Description,
                            row.IsFavorite, row.IsArchived, row.IsLocked, row.TrashedAtUtc,
                            row.OcrText, row.OcrTextNormalized);

                        switch ((MediaKind)row.MediaType)
                        {
                            case MediaKind.Video: result.NewVideosAdded++; break;
                            case MediaKind.LivePhoto: result.NewLivePhotosAdded++; break;
                            default: result.NewPhotosAdded++; break;
                        }
                    }
                    catch
                    {
                        TryDeleteFile(targetPrimaryFull);
                        if (targetLiveFull is not null)
                            TryDeleteFile(targetLiveFull);
                        throw;
                    }

                    processedWork++;
                    progress?.Report(new VaultRestoreProgress(
                        processedWork, totalWork, Math.Min(processedBytes, totalBytes), totalBytes,
                        row.OriginalFileName, $"Đang khôi phục từ {zipInfo.FileName}..."));
                }

                // Nếu kho ban đầu rỗng và bản backup là FullVault -> copy inbox history nếu có
                if (plan.IsEmptyTargetVault && entryMap.TryGetValue("data/inbox_processed_zips.txt", out var inboxEntry))
                {
                    string inboxTarget = Path.Combine(_paths.DataDirectory, "inbox_processed_zips.txt");
                    if (!File.Exists(inboxTarget))
                        ExtractEntryAtomic(inboxEntry, inboxTarget);
                }

                result.ZipsProcessed++;
                if (zipInfo.Manifest?.BackupId is { Length: > 0 } bId)
                    AppendRestoreHistory(bId, zipInfo.FileName);
            }

            progress?.Report(new VaultRestoreProgress(
                totalWork, totalWork, totalBytes, totalBytes,
                "Hoàn tất", "Khôi phục thành công!"));
        }
        catch (OperationCanceledException)
        {
            result.WasCancelled = true;
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
            sw.Stop();
            result.Duration = sw.Elapsed;
        }

        return result;
    }

    private BackupZipInspection InspectSingleZip(
        string zipPath,
        string tempRoot,
        Dictionary<string, string> history,
        out string? tempDbPath,
        out HashSet<string> entrySet,
        out Dictionary<string, long> entryLengths)
    {
        tempDbPath = null;
        entrySet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        entryLengths = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        bool isFolder = Directory.Exists(zipPath);
        if (!isFolder && !File.Exists(zipPath))
        {
            return new BackupZipInspection
            {
                ZipPath = zipPath,
                ValidationKind = BackupZipValidationKind.FileNotFound,
                ErrorMessage = "Không tìm thấy tệp hoặc thư mục sao lưu."
            };
        }

        long zipBytes = isFolder ? 0 : GetFileLengthSafe(zipPath, 0);
        DateTime fallbackUtc = isFolder ? Directory.GetLastWriteTimeUtc(zipPath) : File.GetLastWriteTimeUtc(zipPath);

        BackupSourceContainer container;
        bool hasUnsafe;
        try
        {
            container = BackupSourceContainer.Open(zipPath, out hasUnsafe);
        }
        catch (Exception ex)
        {
            return new BackupZipInspection
            {
                ZipPath = zipPath,
                IsFolder = isFolder,
                ZipFileBytes = zipBytes,
                ValidationKind = BackupZipValidationKind.UnreadableZip,
                ErrorMessage = isFolder
                    ? $"Không đọc được thư mục sao lưu: {ex.Message}"
                    : $"Tệp .zip bị hỏng hoặc không đọc được: {ex.Message}"
            };
        }

        using (container)
        {
            if (hasUnsafe)
            {
                return new BackupZipInspection
                {
                    ZipPath = zipPath,
                    IsFolder = isFolder,
                    ZipFileBytes = zipBytes,
                    ValidationKind = BackupZipValidationKind.UnsafeEntryPath,
                    ErrorMessage = "Nguồn sao lưu chứa đường dẫn không an toàn."
                };
            }

            var entryMap = container.EntryMap;
            foreach (var kv in entryMap)
            {
                entrySet.Add(kv.Key);
                entryLengths[kv.Key] = kv.Value.Length;
                if (isFolder)
                    zipBytes += kv.Value.Length;
            }

            if (!entryMap.TryGetValue("data/vault.db", out var dbEntry))
            {
                bool looksLikeTakeout = entryMap.Keys.Any(k =>
                    k.StartsWith("Takeout/", StringComparison.OrdinalIgnoreCase)
                    || k.EndsWith(".supplemental-metadata.json", StringComparison.OrdinalIgnoreCase));

                return new BackupZipInspection
                {
                    ZipPath = zipPath,
                    IsFolder = isFolder,
                    ZipFileBytes = zipBytes,
                    ValidationKind = looksLikeTakeout ? BackupZipValidationKind.LooksLikeTakeout : BackupZipValidationKind.MissingDatabase,
                    ErrorMessage = looksLikeTakeout
                        ? "Đây là tệp Google Takeout, không phải bản sao lưu LocalVault. Hãy dùng nút 'Import Google Takeout (.zip)'."
                        : (isFolder
                            ? "Không tìm thấy data/vault.db bên trong thư mục sao lưu này."
                            : "Không tìm thấy data/vault.db bên trong tệp .zip này.")
                };
            }

            BackupManifest? manifest = null;
            if (entryMap.TryGetValue("data/backup_manifest.json", out var mEntry))
            {
                try
                {
                    using var ms = mEntry.Open();
                    manifest = JsonSerializer.Deserialize<BackupManifest>(ms, BackupManifest.JsonOptions);
                }
                catch { }
            }

            tempDbPath = Path.Combine(tempRoot, $"{Guid.NewGuid():N}.db");
            ExtractEntryToFile(dbEntry, tempDbPath);

            int schemaVer;
            try
            {
                schemaVer = ReadSchemaVersion(tempDbPath);
            }
            catch (Exception ex)
            {
                TryDeleteFile(tempDbPath);
                tempDbPath = null;
                return new BackupZipInspection
                {
                    ZipPath = zipPath,
                    IsFolder = isFolder,
                    ZipFileBytes = zipBytes,
                    ValidationKind = BackupZipValidationKind.MissingDatabase,
                    ErrorMessage = $"Không đọc được cơ sở dữ liệu trong bản sao lưu: {ex.Message}"
                };
            }

            if (schemaVer > SchemaMigrator.LatestSchemaVersion)
            {
                TryDeleteFile(tempDbPath);
                tempDbPath = null;
                return new BackupZipInspection
                {
                    ZipPath = zipPath,
                    IsFolder = isFolder,
                    ZipFileBytes = zipBytes,
                    Manifest = manifest,
                    SchemaVersion = schemaVer,
                    ValidationKind = BackupZipValidationKind.NewerSchemaUnsupported,
                    ErrorMessage = $"Bản sao lưu được tạo bởi phiên bản mới hơn (schema v{schemaVer} > v{SchemaMigrator.LatestSchemaVersion}). Hãy cập nhật LocalVault trước khi khôi phục."
                };
            }

            if (schemaVer < SchemaMigrator.LatestSchemaVersion)
                EnsureTempDbMigrated(tempDbPath);

            int mediaCount = 0;
            using (var conn = OpenReadOnlyConnection(tempDbPath))
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM media_items;";
                mediaCount = Convert.ToInt32(cmd.ExecuteScalar());
            }

            string? prevRestored = null;
            bool alreadyRestored = false;
            if (manifest is not null && !string.IsNullOrWhiteSpace(manifest.BackupId)
                && history.TryGetValue(manifest.BackupId, out prevRestored))
            {
                alreadyRestored = true;
            }

            return new BackupZipInspection
            {
                ZipPath = zipPath,
                IsFolder = isFolder,
                ZipFileBytes = zipBytes,
                ValidationKind = BackupZipValidationKind.Valid,
                Manifest = manifest,
                EffectiveCreatedAtUtc = manifest?.CreatedAtUtc ?? fallbackUtc,
                SchemaVersion = schemaVer,
                MediaCountInZip = mediaCount,
                AlreadyRestoredBefore = alreadyRestored,
                PreviouslyRestoredDisplay = prevRestored
            };
        }
    }

    private bool TryHealFileFromZip(
        Dictionary<string, BackupSourceEntry> entryMap,
        string sourceZipRelPath,
        string targetVaultRelPath,
        string? expectedSha256,
        long expectedSize,
        bool verifyExistingHash,
        out long bytesHealed,
        CancellationToken ct)
    {
        bytesHealed = 0;
        if (!entryMap.TryGetValue(NormalizeZipKey(sourceZipRelPath), out var entry))
            return false;

        string targetFull = _paths.ToFullPath(targetVaultRelPath);
        bool needsHeal = false;

        if (!File.Exists(targetFull))
        {
            needsHeal = true;
        }
        else if (expectedSize > 0 && GetFileLengthSafe(targetFull, -1) != expectedSize)
        {
            needsHeal = true;
        }
        else if (verifyExistingHash && !string.IsNullOrWhiteSpace(expectedSha256))
        {
            string existingSha = ComputeFileSha256(targetFull);
            if (!string.Equals(existingSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
                needsHeal = true;
        }

        if (!needsHeal)
            return false;

        string tmpPath = targetFull + ".lv_heal_tmp";
        EnsureParentDirectory(targetFull);
        try
        {
            long written = ExtractEntryToFile(entry, tmpPath, ct);
            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                string incomingSha = ComputeFileSha256(tmpPath);
                if (!string.Equals(incomingSha, expectedSha256, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(tmpPath);
                    return false;
                }
            }
            ClearReadOnlySafe(targetFull);
            File.Move(tmpPath, targetFull, overwrite: true);
            bytesHealed = written;
            return true;
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
    }

    private bool IsLocalFileMissingOrWrongSize(string relPath, long expectedSize)
    {
        string full = _paths.ToFullPath(relPath);
        if (!File.Exists(full))
            return true;
        return expectedSize > 0 && GetFileLengthSafe(full, -1) != expectedSize;
    }

    private static bool HasMeaningfulMetadataDifference(LiveMediaRow live, BackupMediaRow incoming) =>
        !string.Equals(live.Description ?? "", incoming.Description ?? "", StringComparison.Ordinal)
        || live.IsFavorite != incoming.IsFavorite
        || live.IsArchived != incoming.IsArchived
        || !string.Equals(live.DateTakenUtc ?? "", incoming.DateTakenUtc ?? "", StringComparison.Ordinal)
        || live.Latitude != incoming.Latitude
        || live.Longitude != incoming.Longitude
        || !string.Equals(live.OcrText ?? "", incoming.OcrText ?? "", StringComparison.Ordinal);

    private static bool HasMeaningfulMetadataDifference(BackupMediaRow a, BackupMediaRow b) =>
        !string.Equals(a.Description ?? "", b.Description ?? "", StringComparison.Ordinal)
        || a.IsFavorite != b.IsFavorite
        || a.IsArchived != b.IsArchived
        || !string.Equals(a.DateTakenUtc ?? "", b.DateTakenUtc ?? "", StringComparison.Ordinal)
        || a.Latitude != b.Latitude
        || a.Longitude != b.Longitude
        || !string.Equals(a.OcrText ?? "", b.OcrText ?? "", StringComparison.Ordinal);

    private void MoveExtractedNoOverwrite(
        string tmpFile,
        ref string targetRel,
        ref string targetFull,
        string sha256,
        HashSet<string> usedRelPaths)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            try
            {
                File.Move(tmpFile, targetFull, overwrite: false);
                return;
            }
            catch (IOException) when (File.Exists(targetFull))
            {
                usedRelPaths.Add(targetRel);
                targetRel = AllocateSafeRelativePath(targetRel, sha256, usedRelPaths);
                targetFull = _paths.ToFullPath(targetRel);
                EnsureParentDirectory(targetFull);
            }
        }
        throw new IOException($"Không thể cấp phát đường dẫn không trùng cho '{targetRel}'.");
    }

    private string AllocateSafeRelativePath(string preferredRelPath, string sha256, HashSet<string> usedRelPaths)
    {
        string norm = NormalizeZipKey(preferredRelPath);
        // LV-004: Khóa cứng prefix media/ để backup.db độc hại không thể ghi vào app/ hoặc data/
        if (!norm.StartsWith("media/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Đường dẫn media không hợp lệ trong bản sao lưu: '{preferredRelPath}'.");
        if (!usedRelPaths.Contains(norm) && !File.Exists(_paths.ToFullPath(norm)))
            return norm;

        int slash = norm.LastIndexOf('/');
        string dir = slash >= 0 ? norm[..(slash + 1)] : string.Empty;
        string file = slash >= 0 ? norm[(slash + 1)..] : norm;
        string name = Path.GetFileNameWithoutExtension(file);
        string ext = Path.GetExtension(file);
        string tag = sha256.Length >= 8 ? sha256[..8] : Guid.NewGuid().ToString("N")[..8];

        string candidate = $"{dir}{name}_{tag}{ext}";
        int n = 1;
        while (usedRelPaths.Contains(candidate) || File.Exists(_paths.ToFullPath(candidate)))
        {
            candidate = $"{dir}{name}_{tag}_{n}{ext}";
            n++;
        }
        return candidate;
    }

    private sealed class BackupSourceEntry
    {
        private readonly ZipArchiveEntry? _zipEntry;
        private readonly string? _filePath;
        public long Length { get; }

        public BackupSourceEntry(ZipArchiveEntry zipEntry)
        {
            _zipEntry = zipEntry;
            Length = zipEntry.Length;
        }

        public BackupSourceEntry(string filePath, long length)
        {
            _filePath = filePath;
            Length = length;
        }

        public Stream Open() => _zipEntry is not null
            ? _zipEntry.Open()
            : new FileStream(_filePath!, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, FileOptions.SequentialScan);
    }

    private sealed class BackupSourceContainer : IDisposable
    {
        private readonly ZipArchive? _archive;
        public Dictionary<string, BackupSourceEntry> EntryMap { get; }

        private BackupSourceContainer(ZipArchive? archive, Dictionary<string, BackupSourceEntry> map)
        {
            _archive = archive;
            EntryMap = map;
        }

        public static BackupSourceContainer Open(string path, out bool hasUnsafePath)
        {
            if (Directory.Exists(path))
            {
                hasUnsafePath = false;
                var map = new Dictionary<string, BackupSourceEntry>(StringComparer.OrdinalIgnoreCase);
                string rootFull = Path.GetFullPath(path);
                foreach (string sub in new[] { "data", "media", "thumbnails", "staging" })
                {
                    string subDir = Path.Combine(rootFull, sub);
                    if (!Directory.Exists(subDir)) continue;
                    foreach (string file in Directory.EnumerateFiles(subDir, "*", SearchOption.AllDirectories))
                    {
                        string rel = Path.GetRelativePath(rootFull, file).Replace('\\', '/');
                        long len = GetFileLengthSafe(file, 0);
                        map[rel] = new BackupSourceEntry(file, len);
                    }
                }
                return new BackupSourceContainer(null, map);
            }

            var archive = ZipFile.OpenRead(path);
            var zipMap = BuildSafeEntryMap(archive, out hasUnsafePath);
            return new BackupSourceContainer(archive, zipMap);
        }

        public void Dispose() => _archive?.Dispose();
    }

    private static Dictionary<string, BackupSourceEntry> BuildSafeEntryMap(ZipArchive archive, out bool hasUnsafePath)
    {
        hasUnsafePath = false;
        var map = new Dictionary<string, BackupSourceEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name))
                continue; // directory entry

            string raw = entry.FullName.Replace('\\', '/');
            if (raw.Contains('\0') || raw.StartsWith('/') || raw.Contains(':'))
            {
                hasUnsafePath = true;
                return map;
            }

            string[] parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Any(p => p == ".." || p == "."))
            {
                hasUnsafePath = true;
                return map;
            }

            string key = string.Join('/', parts);
            map[key] = new BackupSourceEntry(entry);
        }
        return map;
    }

    private static string NormalizeZipKey(string relPath) =>
        relPath.Replace('\\', '/').TrimStart('/');

    private static SqliteConnection OpenReadOnlyConnection(string dbPath)
    {
        var b = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };
        var conn = new SqliteConnection(b.ToString());
        conn.Open();
        return conn;
    }

    private static int ReadSchemaVersion(string dbPath)
    {
        using var conn = OpenReadOnlyConnection(dbPath);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_migrations;";
        object? res = cmd.ExecuteScalar();
        return res is null || res == DBNull.Value ? 0 : Convert.ToInt32(res);
    }

    private static void EnsureTempDbMigrated(string tempDbPath)
    {
        var factory = new SqliteConnectionFactory(tempDbPath);
        SchemaMigrator.EnsureSchema(factory);
        SqliteConnectionFactory.ClearAllPools();
    }

    private LiveVaultSnapshot LoadLiveVaultSnapshot()
    {
        var existingBySha = new Dictionary<string, LiveMediaRow>(StringComparer.OrdinalIgnoreCase);
        var albumsByName = new Dictionary<string, LiveAlbumRow>(StringComparer.OrdinalIgnoreCase);
        var peopleByName = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        using var conn = _connectionFactory.OpenConnection();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id, sha256, relative_path, thumbnail_relative_path, file_size,
                       live_video_relative_path, live_video_sha256, live_video_file_size,
                       date_taken_utc, date_taken_source, latitude, longitude,
                       place_country, place_city, description,
                       is_favorite, is_archived, is_locked, trashed_at_utc,
                       ocr_text, ocr_text_normalized
                FROM media_items;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string sha = r.GetString(1);
                if (!existingBySha.ContainsKey(sha))
                {
                    existingBySha[sha] = new LiveMediaRow(
                        Id: r.GetInt64(0),
                        Sha256: sha,
                        RelativePath: r.GetString(2),
                        ThumbnailRelativePath: r.IsDBNull(3) ? null : r.GetString(3),
                        FileSize: r.GetInt64(4),
                        LiveVideoRelativePath: r.IsDBNull(5) ? null : r.GetString(5),
                        LiveVideoSha256: r.IsDBNull(6) ? null : r.GetString(6),
                        LiveVideoFileSize: r.IsDBNull(7) ? null : r.GetInt64(7),
                        DateTakenUtc: r.IsDBNull(8) ? null : r.GetString(8),
                        DateTakenSource: r.IsDBNull(9) ? "unknown" : r.GetString(9),
                        Latitude: r.IsDBNull(10) ? null : r.GetDouble(10),
                        Longitude: r.IsDBNull(11) ? null : r.GetDouble(11),
                        PlaceCountry: r.IsDBNull(12) ? null : r.GetString(12),
                        PlaceCity: r.IsDBNull(13) ? null : r.GetString(13),
                        Description: r.IsDBNull(14) ? null : r.GetString(14),
                        IsFavorite: r.GetInt32(15) != 0,
                        IsArchived: r.GetInt32(16) != 0,
                        IsLocked: r.GetInt32(17) != 0,
                        TrashedAtUtc: r.IsDBNull(18) ? null : r.GetString(18),
                        OcrText: r.IsDBNull(19) ? null : r.GetString(19),
                        OcrTextNormalized: r.IsDBNull(20) ? null : r.GetString(20));
                }
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, name, is_locked FROM albums;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string name = r.GetString(1);
                albumsByName[name] = new LiveAlbumRow(r.GetInt64(0), name, r.GetInt32(2) != 0);
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id, name FROM people WHERE name IS NOT NULL AND TRIM(name) <> '' AND is_hidden = 0;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string name = r.GetString(1).Trim();
                if (!peopleByName.ContainsKey(name))
                    peopleByName[name] = r.GetInt64(0);
            }
        }

        return new LiveVaultSnapshot(existingBySha, albumsByName, peopleByName);
    }

    private HashSet<string> LoadAllUsedRelativePaths()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var conn = _connectionFactory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT relative_path, live_video_relative_path FROM media_items;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            set.Add(NormalizeZipKey(r.GetString(0)));
            if (!r.IsDBNull(1))
                set.Add(NormalizeZipKey(r.GetString(1)));
        }
        return set;
    }

    private static List<BackupAlbumRow> ReadBackupAlbums(SqliteConnection conn)
    {
        var list = new List<BackupAlbumRow>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, created_at_utc, is_locked FROM albums;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new BackupAlbumRow(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt32(3) != 0));
        return list;
    }

    private static Dictionary<long, List<long>> ReadBackupAlbumMediaMap(SqliteConnection conn)
    {
        var map = new Dictionary<long, List<long>>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT media_id, album_id FROM album_media;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            long mid = r.GetInt64(0);
            long aid = r.GetInt64(1);
            if (!map.TryGetValue(mid, out var list))
                map[mid] = list = new List<long>();
            list.Add(aid);
        }
        return map;
    }

    private static List<BackupPersonRow> ReadBackupNamedPeople(SqliteConnection conn)
    {
        var list = new List<BackupPersonRow>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, name, created_at_utc FROM people WHERE name IS NOT NULL AND TRIM(name) <> '' AND is_hidden = 0;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new BackupPersonRow(r.GetInt64(0), r.GetString(1).Trim(), r.GetString(2)));
        return list;
    }

    private static Dictionary<long, List<BackupFaceRow>> ReadBackupFacesByMedia(SqliteConnection conn)
    {
        var map = new Dictionary<long, List<BackupFaceRow>>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT media_id, person_id, bbox_x, bbox_y, bbox_w, bbox_h, confidence, embedding,
                   avatar_relative_path, is_manual_override, created_at_utc
            FROM media_faces
            WHERE person_id IS NOT NULL;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            long mid = r.GetInt64(0);
            var row = new BackupFaceRow(
                PersonId: r.IsDBNull(1) ? null : r.GetInt64(1),
                BboxX: r.GetDouble(2),
                BboxY: r.GetDouble(3),
                BboxW: r.GetDouble(4),
                BboxH: r.GetDouble(5),
                Confidence: r.GetDouble(6),
                Embedding: (byte[])r[7],
                AvatarRelativePath: r.IsDBNull(8) ? null : r.GetString(8),
                IsManualOverride: r.GetInt32(9) != 0,
                CreatedAtUtc: r.GetString(10));
            if (!map.TryGetValue(mid, out var list))
                map[mid] = list = new List<BackupFaceRow>();
            list.Add(row);
        }
        return map;
    }

    private static Dictionary<long, BackupSemanticRow> ReadBackupSemanticEmbeddings(SqliteConnection conn)
    {
        var map = new Dictionary<long, BackupSemanticRow>();
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT media_id, model_id, dim, embedding, indexed_at_utc FROM media_semantic_embeddings;";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                map[r.GetInt64(0)] = new BackupSemanticRow(
                    r.GetString(1), r.GetInt32(2), (byte[])r[3], r.GetString(4));
            }
        }
        catch { }
        return map;
    }

    private static List<BackupMediaRow> ReadBackupMediaRows(SqliteConnection conn)
    {
        var list = new List<BackupMediaRow>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, sha256, partial_hash, perceptual_hash, relative_path, thumbnail_relative_path,
                   original_file_name, media_type, extension, file_size, width, height, duration_ms, orientation,
                   date_taken_utc, date_taken_source, imported_at_utc, source_modified_at_utc,
                   camera_make, camera_model, latitude, longitude, place_country, place_city,
                   description, raw_takeout_json, takeout_match_key, waiting_takeout_metadata,
                   is_favorite, is_archived, trashed_at_utc,
                   live_video_relative_path, live_pair_key, live_video_sha256, live_video_file_size,
                   is_locked, ai_faces_scanned, ai_pets_scanned,
                   ai_doc_scanned, is_document, is_doc_manual_override, ocr_text, ocr_text_normalized, screenshot_dismissed
            FROM media_items;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new BackupMediaRow(
                Id: r.GetInt64(0),
                Sha256: r.GetString(1),
                PartialHash: r.IsDBNull(2) ? null : r.GetString(2),
                PerceptualHash: r.IsDBNull(3) ? null : r.GetString(3),
                RelativePath: r.GetString(4),
                ThumbnailRelativePath: r.IsDBNull(5) ? null : r.GetString(5),
                OriginalFileName: r.GetString(6),
                MediaType: r.GetInt32(7),
                Extension: r.GetString(8),
                FileSize: r.GetInt64(9),
                Width: r.GetInt32(10),
                Height: r.GetInt32(11),
                DurationMs: r.IsDBNull(12) ? null : r.GetInt64(12),
                Orientation: r.GetInt32(13),
                DateTakenUtc: r.IsDBNull(14) ? null : r.GetString(14),
                DateTakenSource: r.IsDBNull(15) ? "unknown" : r.GetString(15),
                ImportedAtUtc: r.GetString(16),
                SourceModifiedAtUtc: r.IsDBNull(17) ? null : r.GetString(17),
                CameraMake: r.IsDBNull(18) ? null : r.GetString(18),
                CameraModel: r.IsDBNull(19) ? null : r.GetString(19),
                Latitude: r.IsDBNull(20) ? null : r.GetDouble(20),
                Longitude: r.IsDBNull(21) ? null : r.GetDouble(21),
                PlaceCountry: r.IsDBNull(22) ? null : r.GetString(22),
                PlaceCity: r.IsDBNull(23) ? null : r.GetString(23),
                Description: r.IsDBNull(24) ? null : r.GetString(24),
                RawTakeoutJson: r.IsDBNull(25) ? null : r.GetString(25),
                TakeoutMatchKey: r.IsDBNull(26) ? null : r.GetString(26),
                WaitingTakeoutMetadata: r.GetInt32(27) != 0,
                IsFavorite: r.GetInt32(28) != 0,
                IsArchived: r.GetInt32(29) != 0,
                TrashedAtUtc: r.IsDBNull(30) ? null : r.GetString(30),
                LiveVideoRelativePath: r.IsDBNull(31) ? null : r.GetString(31),
                LivePairKey: r.IsDBNull(32) ? null : r.GetString(32),
                LiveVideoSha256: r.IsDBNull(33) ? null : r.GetString(33),
                LiveVideoFileSize: r.IsDBNull(34) ? null : r.GetInt64(34),
                IsLocked: r.GetInt32(35) != 0,
                AiFacesScanned: r.GetInt32(36) != 0,
                AiPetsScanned: r.GetInt32(37) != 0,
                AiDocScanned: r.GetInt32(38) != 0,
                IsDocument: r.GetInt32(39) != 0,
                IsDocManualOverride: r.GetInt32(40) != 0,
                OcrText: r.IsDBNull(41) ? null : r.GetString(41),
                OcrTextNormalized: r.IsDBNull(42) ? null : r.GetString(42),
                ScreenshotDismissed: r.GetInt32(43) != 0));
        }
        return list;
    }

    private static long InsertAlbum(SqliteConnection conn, SqliteTransaction tx, string name, string createdAtUtc, bool isLocked)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO albums(name, created_at_utc, is_locked) VALUES ($n, $c, $l); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$c", createdAtUtc);
        cmd.Parameters.AddWithValue("$l", isLocked ? 1 : 0);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static void InsertAlbumMediaIgnore(SqliteConnection conn, SqliteTransaction tx, long albumId, long mediaId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO album_media(album_id, media_id, added_at_utc) VALUES ($a, $m, $t);";
        cmd.Parameters.AddWithValue("$a", albumId);
        cmd.Parameters.AddWithValue("$m", mediaId);
        cmd.Parameters.AddWithValue("$t", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    private static long InsertPerson(SqliteConnection conn, SqliteTransaction tx, string name, string createdAtUtc)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO people(name, is_hidden, created_at_utc) VALUES ($n, 0, $c); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$c", createdAtUtc);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static void InsertFaceRow(SqliteConnection conn, SqliteTransaction tx, long mediaId, long personId, BackupFaceRow f, string? avatarRel)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO media_faces(
                media_id, person_id, bbox_x, bbox_y, bbox_w, bbox_h, confidence, embedding,
                avatar_relative_path, is_manual_override, created_at_utc)
            VALUES ($mid, $pid, $x, $y, $w, $h, $c, $emb, $av, $mo, $t);
            """;
        cmd.Parameters.AddWithValue("$mid", mediaId);
        cmd.Parameters.AddWithValue("$pid", personId);
        cmd.Parameters.AddWithValue("$x", f.BboxX);
        cmd.Parameters.AddWithValue("$y", f.BboxY);
        cmd.Parameters.AddWithValue("$w", f.BboxW);
        cmd.Parameters.AddWithValue("$h", f.BboxH);
        cmd.Parameters.AddWithValue("$c", f.Confidence);
        cmd.Parameters.AddWithValue("$emb", f.Embedding);
        cmd.Parameters.AddWithValue("$av", (object?)avatarRel ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$mo", f.IsManualOverride ? 1 : 0);
        cmd.Parameters.AddWithValue("$t", f.CreatedAtUtc);
        cmd.ExecuteNonQuery();
    }

    private static long InsertMediaItem(
        SqliteConnection conn, SqliteTransaction tx, BackupMediaRow row,
        string relPath, string? thumbRel, string? liveRel, string? liveSha, long? liveSize)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO media_items(
                sha256, partial_hash, perceptual_hash, relative_path, thumbnail_relative_path,
                original_file_name, media_type, extension, file_size, width, height, duration_ms, orientation,
                date_taken_utc, date_taken_source, imported_at_utc, source_modified_at_utc,
                camera_make, camera_model, latitude, longitude, place_country, place_city,
                description, raw_takeout_json, takeout_match_key, waiting_takeout_metadata,
                is_favorite, is_archived, trashed_at_utc,
                live_video_relative_path, live_pair_key, live_video_sha256, live_video_file_size,
                is_locked, ai_faces_scanned, ai_pets_scanned,
                ai_doc_scanned, is_document, is_doc_manual_override, ocr_text, ocr_text_normalized, screenshot_dismissed)
            VALUES (
                $sha, $ph, $per, $rel, $thumb,
                $orig, $type, $ext, $sz, $w, $h, $dur, $ori,
                $dt, $dts, $imp, $smod,
                $make, $model, $lat, $lng, $pc, $pci,
                $desc, $rawj, $tmk, $wtm,
                $fav, $arc, $trash,
                $lrel, $lpk, $lsha, $lsz,
                $lock, $af, $ap,
                $ad, $idoc, $idmo, $ocr, $ocrn, $dismissed);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$sha", row.Sha256);
        cmd.Parameters.AddWithValue("$ph", (object?)row.PartialHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$per", (object?)row.PerceptualHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rel", relPath);
        cmd.Parameters.AddWithValue("$thumb", (object?)thumbRel ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$orig", row.OriginalFileName);
        cmd.Parameters.AddWithValue("$type", row.MediaType);
        cmd.Parameters.AddWithValue("$ext", row.Extension);
        cmd.Parameters.AddWithValue("$sz", row.FileSize);
        cmd.Parameters.AddWithValue("$w", row.Width);
        cmd.Parameters.AddWithValue("$h", row.Height);
        cmd.Parameters.AddWithValue("$dur", (object?)row.DurationMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ori", row.Orientation);
        cmd.Parameters.AddWithValue("$dt", (object?)row.DateTakenUtc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$dts", row.DateTakenSource);
        cmd.Parameters.AddWithValue("$imp", row.ImportedAtUtc);
        cmd.Parameters.AddWithValue("$smod", (object?)row.SourceModifiedAtUtc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$make", (object?)row.CameraMake ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$model", (object?)row.CameraModel ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lat", (object?)row.Latitude ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lng", (object?)row.Longitude ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pc", (object?)row.PlaceCountry ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$pci", (object?)row.PlaceCity ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$desc", (object?)row.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rawj", (object?)row.RawTakeoutJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$tmk", (object?)row.TakeoutMatchKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$wtm", row.WaitingTakeoutMetadata ? 1 : 0);
        cmd.Parameters.AddWithValue("$fav", row.IsFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$arc", row.IsArchived ? 1 : 0);
        cmd.Parameters.AddWithValue("$trash", (object?)row.TrashedAtUtc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lrel", (object?)liveRel ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lpk", (object?)row.LivePairKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lsha", (object?)liveSha ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lsz", (object?)liveSize ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lock", row.IsLocked ? 1 : 0);
        cmd.Parameters.AddWithValue("$af", row.AiFacesScanned ? 1 : 0);
        cmd.Parameters.AddWithValue("$ap", row.AiPetsScanned ? 1 : 0);
        cmd.Parameters.AddWithValue("$ad", row.AiDocScanned ? 1 : 0);
        cmd.Parameters.AddWithValue("$idoc", row.IsDocument ? 1 : 0);
        cmd.Parameters.AddWithValue("$dismissed", row.ScreenshotDismissed ? 1 : 0);
        cmd.Parameters.AddWithValue("$idmo", row.IsDocManualOverride ? 1 : 0);
        cmd.Parameters.AddWithValue("$ocr", (object?)row.OcrText ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ocrn", (object?)row.OcrTextNormalized ?? DBNull.Value);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static void UpdateExistingMediaMetadata(SqliteConnection conn, SqliteTransaction tx, LiveMediaRow live, BackupMediaRow incoming)
    {
        // Tuyệt đối không ghi đè is_locked hoặc trashed_at_utc của mục đang có trong kho!
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE media_items SET
                    description = COALESCE(NULLIF($desc, ''), description),
                    is_favorite = $fav,
                    is_archived = $arc,
                    date_taken_utc = COALESCE($dt, date_taken_utc),
                    date_taken_source = CASE WHEN $dt IS NOT NULL THEN $dts ELSE date_taken_source END,
                    latitude = COALESCE($lat, latitude),
                    longitude = COALESCE($lng, longitude),
                    place_country = COALESCE($pc, place_country),
                    place_city = COALESCE($pci, place_city),
                    screenshot_dismissed = MAX(screenshot_dismissed, $dismissed),
                    ocr_text = COALESCE($ocr, ocr_text),
                    ocr_text_normalized = COALESCE($ocrn, ocr_text_normalized)
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", live.Id);
            cmd.Parameters.AddWithValue("$desc", (object?)incoming.Description ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$fav", incoming.IsFavorite ? 1 : 0);
            cmd.Parameters.AddWithValue("$arc", incoming.IsArchived ? 1 : 0);
            cmd.Parameters.AddWithValue("$dt", (object?)incoming.DateTakenUtc ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$dts", incoming.DateTakenSource);
            cmd.Parameters.AddWithValue("$lat", (object?)incoming.Latitude ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$lng", (object?)incoming.Longitude ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pc", (object?)incoming.PlaceCountry ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$pci", (object?)incoming.PlaceCity ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$dismissed", incoming.ScreenshotDismissed ? 1 : 0);
            cmd.Parameters.AddWithValue("$ocr", (object?)incoming.OcrText ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ocrn", (object?)incoming.OcrTextNormalized ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }

        if (!string.IsNullOrWhiteSpace(incoming.OcrText))
        {
            try
            {
                using var del = conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM media_ocr_fts WHERE media_id = $id;";
                del.Parameters.AddWithValue("$id", live.Id);
                del.ExecuteNonQuery();
                InsertOcrFts(conn, tx, live.Id, incoming.OcrText, incoming.OcrTextNormalized ?? string.Empty);
            }
            catch { }
        }
    }

    private static void InsertOcrFts(SqliteConnection conn, SqliteTransaction tx, long mediaId, string ocr, string ocrNorm)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO media_ocr_fts(media_id, ocr_text, ocr_text_normalized) VALUES ($id, $o, $on);";
            cmd.Parameters.AddWithValue("$id", mediaId);
            cmd.Parameters.AddWithValue("$o", ocr);
            cmd.Parameters.AddWithValue("$on", ocrNorm);
            cmd.ExecuteNonQuery();
        }
        catch { }
    }

    private static void InsertSemanticEmbedding(SqliteConnection conn, SqliteTransaction tx, long mediaId, BackupSemanticRow sem)
    {
        try
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR IGNORE INTO media_semantic_embeddings(media_id, model_id, dim, embedding, indexed_at_utc)
                VALUES ($id, $m, $d, $e, $t);
                """;
            cmd.Parameters.AddWithValue("$id", mediaId);
            cmd.Parameters.AddWithValue("$m", sem.ModelId);
            cmd.Parameters.AddWithValue("$d", sem.Dim);
            cmd.Parameters.AddWithValue("$e", sem.Embedding);
            cmd.Parameters.AddWithValue("$t", sem.IndexedAtUtc);
            cmd.ExecuteNonQuery();
        }
        catch { }
    }

    private Dictionary<string, string> LoadRestoreHistory()
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!File.Exists(RestoreHistoryPath))
                return dict;

            foreach (string line in File.ReadAllLines(RestoreHistoryPath))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                string[] parts = line.Split('\t');
                if (parts.Length >= 3 && DateTime.TryParse(parts[2], null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt))
                    dict[parts[0]] = dt.ToLocalTime().ToString("dd/MM/yyyy HH:mm");
                else if (parts.Length >= 1)
                    dict[parts[0]] = "trước đó";
            }
        }
        catch { }
        return dict;
    }

    private void AppendRestoreHistory(string backupId, string fileName)
    {
        try
        {
            Directory.CreateDirectory(_paths.DataDirectory);
            string line = $"{backupId}\t{fileName}\t{DateTime.UtcNow:O}{Environment.NewLine}";
            File.AppendAllText(RestoreHistoryPath, line);
        }
        catch { }
    }

    private long GetVaultFreeBytes()
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(_paths.VaultRoot));
            if (!string.IsNullOrEmpty(root))
                return new DriveInfo(root).AvailableFreeSpace;
        }
        catch { }
        return long.MaxValue;
    }

    private static long ExtractEntryToFile(BackupSourceEntry entry, string destPath, CancellationToken ct = default)
    {
        EnsureParentDirectory(destPath);
        using var input = entry.Open();
        using var output = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 128);
        byte[] buffer = new byte[1024 * 128];
        long total = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            output.Write(buffer, 0, read);
            total += read;
        }
        return total;
    }

    private static long ExtractEntryAtomic(BackupSourceEntry entry, string destPath)
    {
        string tmp = destPath + ".lv_rst_tmp";
        try
        {
            long bytes = ExtractEntryToFile(entry, tmp);
            ClearReadOnlySafe(destPath);
            File.Move(tmp, destPath, overwrite: true);
            return bytes;
        }
        catch
        {
            TryDeleteFile(tmp);
            throw;
        }
    }

    private static long ExtractAndHashEntry(
        BackupSourceEntry entry,
        string destPath,
        out string sha256Hex,
        CancellationToken ct)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        byte[] buffer = new byte[1024 * 128];
        using (var input = entry.Open())
        using (var output = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 128))
        {
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                sha.AppendData(buffer, 0, read);
                output.Write(buffer, 0, read);
                total += read;
            }
            output.Flush();
        }

        sha256Hex = Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
        return total;
    }

    private static string ComputeFileSha256(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, FileOptions.SequentialScan);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    private static void EnsureParentDirectory(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
    }

    private static long GetFileLengthSafe(string path, long fallback)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.Length : fallback;
        }
        catch { return fallback; }
    }

    private void ApplyReadOnlyIfEnabled(string fullPath)
    {
        if (_config?.ProtectOriginalMediaReadOnly != true)
            return;
        try
        {
            if (!File.Exists(fullPath)) return;
            var attrs = File.GetAttributes(fullPath);
            if ((attrs & FileAttributes.ReadOnly) == 0)
                File.SetAttributes(fullPath, attrs | FileAttributes.ReadOnly);
        }
        catch { }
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

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            foreach (var f in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                ClearReadOnlySafe(f);
            Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    private sealed record LiveVaultSnapshot(
        Dictionary<string, LiveMediaRow> ExistingBySha,
        Dictionary<string, LiveAlbumRow> AlbumsByName,
        Dictionary<string, long> NamedPeopleByName);

    private sealed record LiveMediaRow(
        long Id, string Sha256, string RelativePath, string? ThumbnailRelativePath, long FileSize,
        string? LiveVideoRelativePath, string? LiveVideoSha256, long? LiveVideoFileSize,
        string? DateTakenUtc, string DateTakenSource, double? Latitude, double? Longitude,
        string? PlaceCountry, string? PlaceCity, string? Description,
        bool IsFavorite, bool IsArchived, bool IsLocked, string? TrashedAtUtc,
        string? OcrText, string? OcrTextNormalized);

    private sealed record LiveAlbumRow(long Id, string Name, bool IsLocked);
    private sealed record BackupAlbumRow(long Id, string Name, string CreatedAtUtc, bool IsLocked);
    private sealed record BackupPersonRow(long Id, string Name, string CreatedAtUtc);
    private sealed record BackupSemanticRow(string ModelId, int Dim, byte[] Embedding, string IndexedAtUtc);
    private sealed record BackupFaceRow(
        long? PersonId, double BboxX, double BboxY, double BboxW, double BboxH,
        double Confidence, byte[] Embedding, string? AvatarRelativePath, bool IsManualOverride, string CreatedAtUtc);

    private sealed record BackupMediaRow(
        long Id, string Sha256, string? PartialHash, string? PerceptualHash,
        string RelativePath, string? ThumbnailRelativePath, string OriginalFileName,
        int MediaType, string Extension, long FileSize, int Width, int Height, long? DurationMs, int Orientation,
        string? DateTakenUtc, string DateTakenSource, string ImportedAtUtc, string? SourceModifiedAtUtc,
        string? CameraMake, string? CameraModel, double? Latitude, double? Longitude,
        string? PlaceCountry, string? PlaceCity, string? Description,
        string? RawTakeoutJson, string? TakeoutMatchKey, bool WaitingTakeoutMetadata,
        bool IsFavorite, bool IsArchived, string? TrashedAtUtc,
        string? LiveVideoRelativePath, string? LivePairKey, string? LiveVideoSha256, long? LiveVideoFileSize,
        bool IsLocked, bool AiFacesScanned, bool AiPetsScanned,
        bool AiDocScanned, bool IsDocument, bool IsDocManualOverride,
        string? OcrText, string? OcrTextNormalized, bool ScreenshotDismissed);
}
