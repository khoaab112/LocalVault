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

    public DuplicateManagerService(VaultPaths paths, VaultRepository repo, ThumbnailService thumbnails)
    {
        _paths = paths;
        _repo = repo;
        _thumbnails = thumbnails;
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

            // Bước 1: Tính bù dHash từ thumbnail WebP có sẵn (đọc tuần tự, rất nhẹ cho HDD)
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
                        _repo.UpdateMediaPerceptualHash(item.Id, hex);
                        backfilled++;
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

            // Bước 2: Đối chiếu từng cặp bằng khoảng cách Hamming 64-bit trong RAM (cực nhanh)
            int newPairs = 0;
            int n = hashed.Count;

            for (int i = 0; i < n; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (itemA, hashA) = hashed[i];

                for (int j = i + 1; j < n; j++)
                {
                    var (itemB, hashB) = hashed[j];

                    // Bỏ qua cặp có cùng SHA-256 (đã thuộc diện trùng tuyệt đối)
                    if (string.Equals(itemA.Sha256, itemB.Sha256, StringComparison.OrdinalIgnoreCase))
                        continue;

                    int dist = PerceptualHasher.ComputeHammingDistance(hashA, hashB);
                    if (dist > maxHammingDistance)
                        continue;

                    // Chọn bản chất lượng tốt hơn (độ phân giải lớn hơn hoặc dung lượng lớn hơn) làm bản 1 (Existing)
                    long pixelsA = (long)itemA.Width * itemA.Height;
                    long pixelsB = (long)itemB.Width * itemB.Height;
                    bool keepAFirst = pixelsA > pixelsB || (pixelsA == pixelsB && itemA.FileSize >= itemB.FileSize);

                    MediaItem primary = keepAFirst ? itemA : itemB;
                    MediaItem secondary = keepAFirst ? itemB : itemA;

                    if (_repo.HasExistingSimilarPairRecord(primary.Id, secondary.Id))
                        continue;

                    double simPct = PerceptualHasher.ComputeSimilarityPercent(dist);
                    _repo.InsertDuplicateCandidate(new DuplicateCandidate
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
                }

                if (progress is not null && (i % 50 == 0 || i == n - 1))
                {
                    progress.Report(new SimilarScanProgress(i + 1, n, newPairs, "Đang so sánh ảnh tương tự..."));
                }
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
        string sourceFull = !string.IsNullOrWhiteSpace(candidate.StagingRelativePath)
            ? _paths.ToFullPath(candidate.StagingRelativePath)
            : _paths.ToFullPath(existing.RelativePath);

        if (!File.Exists(sourceFull))
            throw new FileNotFoundException($"Không tìm thấy tệp nguồn để giữ lại: {sourceFull}");

        DateTime? dateTaken = candidate.IncomingDateTakenUtc ?? existing.DateTakenUtc;
        string quarterFolder = VaultPaths.GetQuarterRelativeFolder(dateTaken);
        string ext = Path.GetExtension(candidate.IncomingOriginalName);
        if (string.IsNullOrWhiteSpace(ext))
            ext = existing.Extension;

        string baseName = VaultImportService.BuildVaultFileName(dateTaken, candidate.IncomingSha256, ext.ToLowerInvariant());
        string targetFull = EnsureUniqueCopyPath(_paths.ToFullPath($"{quarterFolder}/{baseName}"));
        string? targetDir = Path.GetDirectoryName(targetFull);
        if (!string.IsNullOrEmpty(targetDir))
            Directory.CreateDirectory(targetDir);

        File.Copy(sourceFull, targetFull, overwrite: false);
        string targetRel = _paths.ToRelativePosixPath(targetFull);

        // DATA-009: Nếu bản cũ là Apple Live Photo có video đi kèm, sao chép riêng companion .mov cho bản mới
        // để khi bản cũ vào Trash hoặc bị xóa vĩnh viễn thì bản mới vẫn giữ trọn vẹn Live Photo!
        string? copiedLiveRel = null;
        string? copiedLiveSha = null;
        long? copiedLiveSize = null;
        if (!string.IsNullOrWhiteSpace(existing.LiveVideoRelativePath))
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
                copiedLiveRel = _paths.ToRelativePosixPath(newLiveFull);
                copiedLiveSha = existing.LiveVideoSha256;
                copiedLiveSize = existing.LiveVideoFileSize ?? new FileInfo(newLiveFull).Length;
            }
        }

        string? thumbRel = await _thumbnails.GenerateThumbnailAsync(targetFull, candidate.IncomingSha256, existing.MediaType, ct)
            .ConfigureAwait(false);
        string? pHash = existing.MediaType != MediaKind.Video && !string.IsNullOrWhiteSpace(thumbRel)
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
            ThumbnailRelativePath = thumbRel ?? existing.ThumbnailRelativePath,
            OriginalFileName = candidate.IncomingOriginalName,
            MediaType = (existing.MediaType == MediaKind.LivePhoto && copiedLiveRel is null) ? MediaKind.Image : existing.MediaType,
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
    }

    private void DeleteStagingIfAny(string? stagingRel)
    {
        if (string.IsNullOrWhiteSpace(stagingRel))
            return;

        // Chỉ được xóa tệp nằm trong staging/duplicates/, tuyệt đối không xóa tệp trong media/!
        if (!stagingRel.StartsWith("staging/", StringComparison.OrdinalIgnoreCase))
            return;

        string full = _paths.ToFullPath(stagingRel);
        if (File.Exists(full))
        {
            try { File.Delete(full); } catch { }
        }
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
