using LocalVault.Core.Configuration;
using LocalVault.Core.Data;
using LocalVault.Core.Media;
using LocalVault.Core.Models;

namespace LocalVault.Core.Import;

public sealed record SimilarScanProgress(int Processed, int Total, int FoundPairs, string Phase);

public sealed record SimilarScanResult(int BackfilledHashes, int NewPairsFound, int TotalImagesChecked);

/// <summary>
/// Xử lý quyết định của người dùng đối với ảnh trùng lặp (đơn lẻ & hàng loạt)
/// và quét tìm ảnh tương tự (Near-Duplicate) bằng Perceptual Hash (dHash 64-bit).
/// Không bao giờ tự động xóa hay ghi đè khi chưa có xác nhận.
/// </summary>
public sealed class DuplicateManagerService
{
    public const string VaultMediaSourcePrefix = "vault_media:";

    private readonly VaultPaths _paths;
    private readonly VaultRepository _repo;
    private readonly ThumbnailService _thumbnails;
    private readonly VaultConfig? _config;

    public DuplicateManagerService(
        VaultPaths paths,
        VaultRepository repo,
        ThumbnailService thumbnails,
        VaultConfig? config = null)
    {
        _paths = paths;
        _repo = repo;
        _thumbnails = thumbnails;
        _config = config;
    }

    public static bool TryParseVaultMediaSourceId(string? sourceDisplay, out long mediaId)
    {
        mediaId = 0;
        if (string.IsNullOrWhiteSpace(sourceDisplay) ||
            !sourceDisplay.StartsWith(VaultMediaSourcePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string rest = sourceDisplay[VaultMediaSourcePrefix.Length..];
        int sepIdx = rest.IndexOf('|');
        string idPart = sepIdx >= 0 ? rest[..sepIdx] : rest;
        return long.TryParse(idPart, out mediaId);
    }

    public static string BuildVaultMediaSourceTag(long mediaId) => $"{VaultMediaSourcePrefix}{mediaId}";

    public async Task ResolveAsync(
        DuplicateCandidate candidate,
        DuplicateDecisionAction action,
        string? note = null,
        CancellationToken ct = default)
    {
        // TB-06: Kiểm tra trạng thái pending thực tế trong DB -> chống xử lý lặp sinh bản thứ hai!
        if (!string.Equals(_repo.GetDuplicateCandidateStatus(candidate.Id), "pending", StringComparison.OrdinalIgnoreCase))
            return;

        var existing = candidate.ExistingMedia ?? _repo.GetMediaById(candidate.ExistingMediaId)
            ?? throw new InvalidOperationException($"Không tìm thấy bản ghi ảnh gốc #{candidate.ExistingMediaId}.");

        // Trường hợp cặp ảnh tương tự đều đang nằm sẵn trong kho (phát hiện qua Quét ảnh tương tự)
        if (TryParseVaultMediaSourceId(candidate.IncomingSourceDisplay, out long secondMediaId))
        {
            var secondMedia = _repo.GetMediaById(secondMediaId);
            switch (action)
            {
                case DuplicateDecisionAction.KeepExisting:
                    if (secondMedia is not null && !secondMedia.TrashedAtUtc.HasValue)
                        _repo.MoveToTrash(secondMedia.Id);
                    _repo.MarkDuplicateResolved(candidate.Id, action, note ?? "Giữ bản 1 (đã chuyển bản 2 vào Thùng rác)");
                    break;

                case DuplicateDecisionAction.KeepBoth:
                    _repo.MarkDuplicateResolved(candidate.Id, action, note ?? "Giữ cả hai ảnh tương tự");
                    break;

                case DuplicateDecisionAction.ReplaceExisting:
                    if (!existing.TrashedAtUtc.HasValue)
                        _repo.MoveToTrash(existing.Id);
                    _repo.MarkDuplicateResolved(candidate.Id, action, note ?? "Giữ bản 2 (đã chuyển bản 1 vào Thùng rác)");
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(action));
            }
            return;
        }

        switch (action)
        {
            case DuplicateDecisionAction.KeepExisting:
                // Nếu bản trùng đến từ 1 Album ảo mới trong Takeout, vẫn giữ nguyên tệp cũ và gắn thêm vào Album ảo đó
                if (!string.IsNullOrWhiteSpace(candidate.IncomingAlbumName))
                {
                    long albumId = _repo.GetOrCreateAlbum(candidate.IncomingAlbumName);
                    _repo.AddMediaToAlbum(albumId, existing.Id);
                }
                DeleteStagingIfAny(candidate.StagingRelativePath);
                _repo.MarkDuplicateResolved(candidate.Id, action, note ?? "Giữ bản hiện có");
                break;

            case DuplicateDecisionAction.KeepBoth:
                await CreateKeptCopyAsync(candidate, existing, carryOverUserMetadata: false, ct).ConfigureAwait(false);
                DeleteStagingIfAny(candidate.StagingRelativePath);
                _repo.MarkDuplicateResolved(candidate.Id, action, note ?? "Giữ cả hai bản");
                break;

            case DuplicateDecisionAction.ReplaceExisting:
                await CreateKeptCopyAsync(candidate, existing, carryOverUserMetadata: true, ct).ConfigureAwait(false);
                // Đưa bản cũ vào Trash (an toàn, vẫn khôi phục được!)
                _repo.MoveToTrash(existing.Id);
                DeleteStagingIfAny(candidate.StagingRelativePath);
                _repo.MarkDuplicateResolved(candidate.Id, action, note ?? "Thay thế bản cũ (đã chuyển bản cũ vào Trash)");
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }
    }

    public async Task<int> ResolveBulkAsync(
        IReadOnlyList<DuplicateCandidate> candidates,
        DuplicateDecisionAction action,
        string? note = null,
        IProgress<(int Done, int Total)>? progress = null,
        CancellationToken ct = default)
    {
        int resolved = 0;
        int total = candidates.Count;

        for (int i = 0; i < total; i++)
        {
            ct.ThrowIfCancellationRequested();
            await ResolveAsync(candidates[i], action, note, ct).ConfigureAwait(false);
            resolved++;
            if (progress is not null && (resolved == total || resolved % 10 == 0))
                progress.Report((resolved, total));
        }

        return resolved;
    }

    /// <summary>
    /// Quét toàn bộ ảnh hiện có trong thư viện để tính bù Perceptual Hash (từ thumbnail WebP nhẹ cho HDD)
    /// và phát hiện các cặp ảnh tương tự nhau (như ảnh chụp liên tiếp, ảnh nén lại hoặc thay đổi độ phân giải).
    /// </summary>
    public Task<SimilarScanResult> ScanLibraryForSimilarPhotosAsync(
        int maxHammingDistance = PerceptualHasher.DefaultMaxHammingDistance,
        IProgress<SimilarScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            var images = _repo.GetActiveImagesForPerceptualScan(onlyLocked: false);
            int total = images.Count;
            int backfilled = 0;

            var hashed = new List<(MediaItem Item, ulong Hash)>(total);
            var hashUpdatesBatch = new List<(long MediaId, string PerceptualHash)>(64);

            // Bước 1: Tính bù dHash từ thumbnail WebP có sẵn (đọc tuần tự, gom lô ghi DB rất nhẹ cho HDD)
            for (int i = 0; i < total; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = images[i];
                string? hex = item.PerceptualHash;

                if (!PerceptualHasher.TryParseHex(hex, out ulong hashVal))
                {
                    string? pathToHash = !string.IsNullOrWhiteSpace(item.ThumbnailRelativePath)
                        ? _paths.ToFullPath(item.ThumbnailRelativePath)
                        : _paths.ToFullPath(item.RelativePath);

                    if (!File.Exists(pathToHash))
                        pathToHash = _paths.ToFullPath(item.RelativePath);

                    hex = PerceptualHasher.ComputeDHashHex(pathToHash);
                    if (!string.IsNullOrWhiteSpace(hex) && PerceptualHasher.TryParseHex(hex, out hashVal))
                    {
                        item.PerceptualHash = hex;
                        hashUpdatesBatch.Add((item.Id, hex));
                        backfilled++;
                        if (hashUpdatesBatch.Count >= 64)
                        {
                            _repo.UpdateMediaPerceptualHashesBatch(hashUpdatesBatch);
                            hashUpdatesBatch.Clear();
                        }
                    }
                    else
                    {
                        continue;
                    }
                }

                hashed.Add((item, hashVal));

                if (progress is not null && (i % 15 == 0 || i == total - 1))
                {
                    progress.Report(new SimilarScanProgress(i + 1, total, 0, "Đang tạo chữ ký hình ảnh (dHash)..."));
                }
            }

            if (hashUpdatesBatch.Count > 0)
            {
                _repo.UpdateMediaPerceptualHashesBatch(hashUpdatesBatch);
                hashUpdatesBatch.Clear();
            }

            // Bước 2: Đối chiếu ảnh tương tự không mất sót (100% exact):
            // - Khi maxHammingDistance <= 7 (mặc định = 6): dùng Multi-Index Hashing chia 64-bit dHash thành 8 block 8-bit.
            //   Theo nguyên lý Dirichlet (Pigeonhole), nếu tổng khoảng cách Hamming <= 7 trên 8 block thì BẮT BUỘC có ít nhất
            //   1 block khớp nhau 100% (khoảng cách = 0)! Giảm từ O(N^2) ~1.25 tỷ phép so sánh (50k ảnh) xuống gần tuyến tính!
            // - Nạp trước toàn bộ cặp đã từng ghi nhận vào HashSet trong RAM (0 truy vấn SQLite trong vòng lặp!)
            var existingPairs = _repo.GetExistingSimilarPairSet();
            var pendingInserts = new List<DuplicateCandidate>(64);
            int newPairs = 0;
            int n = hashed.Count;

            void TryRecordPair(MediaItem itemA, ulong hashA, MediaItem itemB, ulong hashB)
            {
                if (string.Equals(itemA.Sha256, itemB.Sha256, StringComparison.OrdinalIgnoreCase))
                    return;

                int dist = PerceptualHasher.ComputeHammingDistance(hashA, hashB);
                if (dist > maxHammingDistance)
                    return;

                long minId = Math.Min(itemA.Id, itemB.Id);
                long maxId = Math.Max(itemA.Id, itemB.Id);
                if (!existingPairs.Add((minId, maxId)))
                    return;

                long pixelsA = (long)itemA.Width * itemA.Height;
                long pixelsB = (long)itemB.Width * itemB.Height;
                bool keepAFirst = pixelsA > pixelsB || (pixelsA == pixelsB && itemA.FileSize >= itemB.FileSize);

                MediaItem primary = keepAFirst ? itemA : itemB;
                MediaItem secondary = keepAFirst ? itemB : itemA;

                double simPct = PerceptualHasher.ComputeSimilarityPercent(dist);
                pendingInserts.Add(new DuplicateCandidate
                {
                    ExistingMediaId = primary.Id,
                    IncomingOriginalName = secondary.OriginalFileName,
                    IncomingSourceDisplay = BuildVaultMediaSourceTag(secondary.Id),
                    IncomingSha256 = secondary.Sha256,
                    IncomingFileSize = secondary.FileSize,
                    IncomingWidth = secondary.Width,
                    IncomingHeight = secondary.Height,
                    IncomingDateTakenUtc = secondary.DateTakenUtc,
                    StagingRelativePath = secondary.RelativePath,
                    MatchType = DuplicateMatchType.SimilarPerceptual,
                    SimilarityPercent = simPct
                });
                newPairs++;

                if (pendingInserts.Count >= 64)
                {
                    _repo.InsertDuplicateCandidatesBatch(pendingInserts);
                    pendingInserts.Clear();
                }
            }

            if (maxHammingDistance <= 7 && n >= 64)
            {
                var buckets = new List<int>[8][];
                for (int b = 0; b < 8; b++)
                {
                    buckets[b] = new List<int>[256];
                }

                var seenStamp = new int[n];
                int currentStamp = 0;

                for (int i = 0; i < n; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (itemA, hashA) = hashed[i];
                    currentStamp++;

                    for (int b = 0; b < 8; b++)
                    {
                        int byteKey = (int)((hashA >> (b * 8)) & 0xFFUL);
                        var list = buckets[b][byteKey];
                        if (list is not null)
                        {
                            for (int k = 0; k < list.Count; k++)
                            {
                                int j = list[k];
                                if (seenStamp[j] == currentStamp)
                                    continue;
                                seenStamp[j] = currentStamp;

                                var (itemB, hashB) = hashed[j];
                                TryRecordPair(itemB, hashB, itemA, hashA);
                            }
                        }
                    }

                    for (int b = 0; b < 8; b++)
                    {
                        int byteKey = (int)((hashA >> (b * 8)) & 0xFFUL);
                        (buckets[b][byteKey] ??= new List<int>()).Add(i);
                    }

                    if (progress is not null && (i % 50 == 0 || i == n - 1))
                    {
                        progress.Report(new SimilarScanProgress(i + 1, n, newPairs, "Đang so sánh ảnh tương tự..."));
                    }
                }
            }
            else
            {
                for (int i = 0; i < n; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var (itemA, hashA) = hashed[i];

                    for (int j = i + 1; j < n; j++)
                    {
                        var (itemB, hashB) = hashed[j];
                        TryRecordPair(itemA, hashA, itemB, hashB);
                    }

                    if (progress is not null && (i % 50 == 0 || i == n - 1))
                    {
                        progress.Report(new SimilarScanProgress(i + 1, n, newPairs, "Đang so sánh ảnh tương tự..."));
                    }
                }
            }

            if (pendingInserts.Count > 0)
            {
                _repo.InsertDuplicateCandidatesBatch(pendingInserts);
                pendingInserts.Clear();
            }

            return new SimilarScanResult(backfilled, newPairs, total);
        }, ct);
    }

    private async Task CreateKeptCopyAsync(
        DuplicateCandidate candidate,
        MediaItem existing,
        bool carryOverUserMetadata,
        CancellationToken ct)
    {
        // LV-014: Nếu bản trùng 100% khớp qua live_video_sha256 của Apple Live Photo thì copy từ tệp video đi kèm
        // thay vì copy byte ảnh HEIC/JPG sang tệp .mov!
        bool matchedCompanionVideo = string.IsNullOrWhiteSpace(candidate.StagingRelativePath)
            && !string.IsNullOrWhiteSpace(existing.LiveVideoRelativePath)
            && !string.IsNullOrWhiteSpace(existing.LiveVideoSha256)
            && string.Equals(candidate.IncomingSha256, existing.LiveVideoSha256, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(candidate.IncomingSha256, existing.Sha256, StringComparison.OrdinalIgnoreCase);

        string sourceFull = !string.IsNullOrWhiteSpace(candidate.StagingRelativePath)
            ? _paths.ToFullPath(candidate.StagingRelativePath)
            : (matchedCompanionVideo
                ? _paths.ToFullPath(existing.LiveVideoRelativePath!)
                : _paths.ToFullPath(existing.RelativePath));

        if (!File.Exists(sourceFull))
            throw new FileNotFoundException($"Không tìm thấy tệp nguồn để giữ lại: {sourceFull}");

        DateTime? dateTaken = candidate.IncomingDateTakenUtc ?? existing.DateTakenUtc;
        string quarterFolder = VaultPaths.GetQuarterRelativeFolder(dateTaken);
        string ext = Path.GetExtension(candidate.IncomingOriginalName);
        if (string.IsNullOrWhiteSpace(ext))
            ext = matchedCompanionVideo ? Path.GetExtension(sourceFull) : existing.Extension;

        string baseName = VaultImportService.BuildVaultFileName(dateTaken, candidate.IncomingSha256, ext.ToLowerInvariant());
        string targetFull = EnsureUniqueCopyPath(_paths.ToFullPath($"{quarterFolder}/{baseName}"));
        string? targetDir = Path.GetDirectoryName(targetFull);
        if (!string.IsNullOrEmpty(targetDir))
            Directory.CreateDirectory(targetDir);

        File.Copy(sourceFull, targetFull, overwrite: false);
        ClearReadOnlySafe(targetFull);
        string targetRel = _paths.ToRelativePosixPath(targetFull);

        string? copiedLiveFull = null;
        string? copiedLiveRel = null;
        string? copiedLiveSha = null;
        long? copiedLiveSize = null;
        long? insertedNewId = null;

        try
        {
            // DATA-009: Nếu bản cũ là Apple Live Photo có video đi kèm (và không phải đang giữ riêng tệp video đi kèm),
            // sao chép riêng companion .mov cho bản mới để khi bản cũ vào Trash vẫn giữ trọn Live Photo!
            if (!matchedCompanionVideo && !string.IsNullOrWhiteSpace(existing.LiveVideoRelativePath))
            {
                string oldLiveFull = _paths.ToFullPath(existing.LiveVideoRelativePath);
                if (File.Exists(oldLiveFull))
                {
                    string liveExt = Path.GetExtension(oldLiveFull);
                    if (string.IsNullOrWhiteSpace(liveExt))
                        liveExt = ".mov";
                    string newLiveStem = Path.GetFileNameWithoutExtension(targetFull);
                    string newLiveFull = EnsureUniqueCopyPath(Path.Combine(targetDir ?? _paths.MediaDirectory, $"{newLiveStem}_live{liveExt}"));
                    File.Copy(oldLiveFull, newLiveFull, overwrite: false);
                    ClearReadOnlySafe(newLiveFull);
                    copiedLiveFull = newLiveFull;
                    copiedLiveRel = _paths.ToRelativePosixPath(newLiveFull);
                    copiedLiveSha = existing.LiveVideoSha256;
                    copiedLiveSize = existing.LiveVideoFileSize ?? new FileInfo(newLiveFull).Length;
                }
            }

            var targetMediaKind = matchedCompanionVideo
                ? MediaKind.Video
                : ((existing.MediaType == MediaKind.LivePhoto && copiedLiveRel is null) ? MediaKind.Image : existing.MediaType);

            string? thumbRel = await _thumbnails.GenerateThumbnailAsync(targetFull, candidate.IncomingSha256, targetMediaKind, ct)
                .ConfigureAwait(false);
            string? pHash = targetMediaKind != MediaKind.Video && !string.IsNullOrWhiteSpace(thumbRel)
                ? PerceptualHasher.ComputeDHashHex(_paths.ToFullPath(thumbRel))
                : null;

            var copyItem = new MediaItem
            {
                Sha256 = candidate.IncomingSha256,
                PerceptualHash = pHash,
                RelativePath = targetRel,
                LiveVideoRelativePath = copiedLiveRel,
                LiveVideoSha256 = copiedLiveSha,
                LiveVideoFileSize = copiedLiveSize,
                ThumbnailRelativePath = thumbRel ?? (matchedCompanionVideo ? null : existing.ThumbnailRelativePath),
                OriginalFileName = candidate.IncomingOriginalName,
                MediaType = targetMediaKind,
                Extension = ext.ToLowerInvariant(),
                FileSize = candidate.IncomingFileSize,
                Width = candidate.IncomingWidth > 0 ? candidate.IncomingWidth : existing.Width,
                Height = candidate.IncomingHeight > 0 ? candidate.IncomingHeight : existing.Height,
                DurationMs = existing.DurationMs,
                Orientation = existing.Orientation,
                DateTakenUtc = dateTaken,
                DateTakenSource = candidate.IncomingDateTakenUtc.HasValue ? "duplicate_incoming" : existing.DateTakenSource,
                ImportedAtUtc = DateTime.UtcNow,
                Description = carryOverUserMetadata ? existing.Description : null,
                IsFavorite = carryOverUserMetadata && existing.IsFavorite,
                IsArchived = carryOverUserMetadata && existing.IsArchived,
                IsLocked = existing.IsLocked,
                RawTakeoutJson = candidate.IncomingRawTakeoutJson ?? existing.RawTakeoutJson
            };

            long newId = _repo.InsertMedia(copyItem);
            insertedNewId = newId;
            if (carryOverUserMetadata)
            {
                // TB-06: Khi Thay thế bản cũ -> kế thừa toàn bộ liên kết Album của ảnh cũ sang bản mới
                foreach (long existingAlbumId in _repo.GetAlbumIdsForMedia(existing.Id))
                    _repo.AddMediaToAlbum(existingAlbumId, newId);
            }
            if (!string.IsNullOrWhiteSpace(candidate.IncomingAlbumName))
            {
                long albumId = _repo.GetOrCreateAlbum(candidate.IncomingAlbumName);
                _repo.AddMediaToAlbum(albumId, newId);
            }

            ApplyReadOnlyIfEnabled(targetFull);
            if (copiedLiveFull is not null)
                ApplyReadOnlyIfEnabled(copiedLiveFull);
        }
        catch
        {
            if (insertedNewId.HasValue)
            {
                try { _repo.DeleteMediaRecordPermanently(insertedNewId.Value); } catch { }
            }
            TryDeleteFileSafe(targetFull);
            if (copiedLiveFull is not null)
                TryDeleteFileSafe(copiedLiveFull);
            throw;
        }
    }

    private void ApplyReadOnlyIfEnabled(string fullPath)
    {
        if (_config?.ProtectOriginalMediaReadOnly != true)
            return;
        try
        {
            var attrs = File.GetAttributes(fullPath);
            if ((attrs & FileAttributes.ReadOnly) == 0)
                File.SetAttributes(fullPath, attrs | FileAttributes.ReadOnly);
        }
        catch { }
    }

    private static void ClearReadOnlySafe(string fullPath)
    {
        try
        {
            var attrs = File.GetAttributes(fullPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(fullPath, attrs & ~FileAttributes.ReadOnly);
        }
        catch { }
    }

    private static void TryDeleteFileSafe(string fullPath)
    {
        try
        {
            if (File.Exists(fullPath))
            {
                ClearReadOnlySafe(fullPath);
                File.Delete(fullPath);
            }
        }
        catch { }
    }

    private void DeleteStagingIfAny(string? stagingRel)
    {
        if (string.IsNullOrWhiteSpace(stagingRel))
            return;

        // Chỉ được xóa tệp nằm trong staging/duplicates/, tuyệt đối không xóa tệp trong media/!
        if (!stagingRel.StartsWith("staging/", StringComparison.OrdinalIgnoreCase))
            return;

        string full = _paths.ToFullPath(stagingRel);
        TryDeleteFileSafe(full);
    }

    private static string EnsureUniqueCopyPath(string fullPath)
    {
        string dir = Path.GetDirectoryName(fullPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(fullPath);
        string ext = Path.GetExtension(fullPath);

        int idx = 1;
        string candidate = fullPath;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(dir, $"{stem}_copy{idx}{ext}");
            idx++;
        }
        return candidate;
    }
}
