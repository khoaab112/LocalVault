using LocalVault.Core.Configuration;
using LocalVault.Core.Data;
using LocalVault.Core.Media;
using LocalVault.Core.Models;

namespace LocalVault.Core.Import;

/// <summary>
/// Tự động rà soát một lần (backfill) cho các bản ghi đã nhập từ phiên bản cũ (live_pair_key IS NULL):
/// - Phát hiện Android/Pixel/Samsung Motion Photo nhúng MP4 (chuyển sang MediaKind.LivePhoto)
/// - Tính live_pair_key và ghép cặp các Apple Live Photo (HEIC/JPG + MOV ngắn <= 6.5s) đã nhập rời trước đó
/// </summary>
public sealed class LivePhotoBackfillService
{
    private readonly VaultPaths _paths;
    private readonly VaultRepository _repo;

    public LivePhotoBackfillService(VaultPaths paths, VaultRepository repo)
    {
        _paths = paths;
        _repo = repo;
    }

    public int RunForUnindexedLegacyItems()
    {
        int upgradedCount = 0;
        var legacyItems = _repo.GetItemsMissingLivePairKey();

        // Pass 1: Gán live_pair_key & phát hiện Motion Photo nhúng cho tất cả ảnh cũ
        foreach (var item in legacyItems)
        {
            string pairKey = VaultImportService.ComputeLivePairKey(item.OriginalFileName);
            _repo.UpdateLivePairKey(item.Id, pairKey);
            item.LivePairKey = pairKey;

            if (item.MediaType == MediaKind.Image && item.TrashedAtUtc is null)
            {
                string fullPath = _paths.ToFullPath(item.RelativePath);
                if (File.Exists(fullPath) && IsMotionPhotoFile(fullPath, item.OriginalFileName))
                {
                    _repo.PromoteImageToEmbeddedLivePhoto(item.Id);
                    item.MediaType = MediaKind.LivePhoto;
                    upgradedCount++;
                }
            }
        }

        // Pass 2: Ghép cặp mọi video ngắn (.mov/.mp4 <= 6.5s) còn đứng lẻ với ảnh/Motion Photo cùng live_pair_key
        var shortVideos = _repo.FindOrphanedShortVideosWithMatchingImage(maxDurationMs: 6500);

        foreach (var vid in shortVideos)
        {
            if (string.IsNullOrWhiteSpace(vid.LivePairKey) || vid.LivePairKey.StartsWith("phone:", StringComparison.Ordinal))
                continue;

            bool validShort = (vid.DurationMs.HasValue && vid.DurationMs.Value > 0 && vid.DurationMs.Value <= 6500)
                || (!vid.DurationMs.HasValue && vid.Extension.Equals(".mov", StringComparison.OrdinalIgnoreCase) && vid.FileSize < 25L * 1024 * 1024);
            if (!validShort)
                continue;

            var candidateImages = _repo.FindPairingCandidateImages(vid.LivePairKey, isLocked: vid.IsLocked);
            MediaItem? matchedImg = null;

            foreach (var img in candidateImages)
            {
                if (!vid.DateTakenUtc.HasValue || !img.DateTakenUtc.HasValue ||
                    Math.Abs((vid.DateTakenUtc.Value - img.DateTakenUtc.Value).TotalMinutes) <= 5.0)
                {
                    matchedImg = img;
                    break;
                }
            }

            if (matchedImg is null)
                continue;

            string vidFull = _paths.ToFullPath(vid.RelativePath);
            string imgFull = _paths.ToFullPath(matchedImg.RelativePath);
            if (!File.Exists(vidFull) || !File.Exists(imgFull))
                continue;

            string? stagedOldVid = null;
            string? movedNewLive = null;
            try
            {
                // LV-008: Dời tạm video cũ sang staging/purging trước khi sửa DB; chỉ xóa thật SAU khi DB commit xong!
                string? embeddedSha = MotionPhotoExtractor.ComputeEmbeddedMp4Sha256(imgFull);
                if (!string.IsNullOrEmpty(embeddedSha) &&
                    string.Equals(embeddedSha, vid.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    string purgingDir = Path.Combine(_paths.StagingDirectory, "purging");
                    Directory.CreateDirectory(purgingDir);
                    stagedOldVid = Path.Combine(purgingDir, $"bf_{vid.Id}_{Guid.NewGuid():N}{vid.Extension}");
                    ClearReadOnlySafe(vidFull);
                    File.Move(vidFull, stagedOldVid, overwrite: false);

                    _repo.RetargetImportItemPaths(vid.RelativePath, matchedImg.RelativePath);
                    if (matchedImg.MediaType != MediaKind.LivePhoto)
                        _repo.PromoteImageToEmbeddedLivePhoto(matchedImg.Id);
                    _repo.DeleteMediaRecordPermanently(vid.Id);

                    // DB đã commit xong -> xóa bản tạm + thumbnail mồ côi
                    try { File.Delete(stagedOldVid); } catch { }
                    stagedOldVid = null;
                    if (!string.IsNullOrWhiteSpace(vid.ThumbnailRelativePath) &&
                        !_repo.IsThumbnailReferencedByOtherMedia(vid.ThumbnailRelativePath, vid.Id))
                    {
                        try
                        {
                            string thumbFull = _paths.ToFullPath(vid.ThumbnailRelativePath);
                            if (File.Exists(thumbFull)) File.Delete(thumbFull);
                        }
                        catch { }
                    }
                    upgradedCount++;
                    continue;
                }

                string imgDir = Path.GetDirectoryName(imgFull) ?? _paths.MediaDirectory;
                string imgStem = Path.GetFileNameWithoutExtension(imgFull);
                string targetLiveFull = EnsureUnique(Path.Combine(imgDir, $"{imgStem}_live{vid.Extension}"));

                ClearReadOnlySafe(vidFull);
                File.Move(vidFull, targetLiveFull, overwrite: false);
                movedNewLive = targetLiveFull;
                string liveRel = _paths.ToRelativePosixPath(targetLiveFull);

                _repo.RetargetImportItemPaths(vid.RelativePath, liveRel);
                _repo.AttachLiveVideoToImage(matchedImg.Id, liveRel, vid.DurationMs, vid.Sha256, vid.FileSize);
                _repo.DeleteMediaRecordPermanently(vid.Id);
                movedNewLive = null;

                if (!string.IsNullOrWhiteSpace(vid.ThumbnailRelativePath) &&
                    !_repo.IsThumbnailReferencedByOtherMedia(vid.ThumbnailRelativePath, vid.Id))
                {
                    try
                    {
                        string thumbFull = _paths.ToFullPath(vid.ThumbnailRelativePath);
                        if (File.Exists(thumbFull)) File.Delete(thumbFull);
                    }
                    catch { }
                }
                upgradedCount++;
            }
            catch
            {
                // LV-008: Rollback video về vị trí cũ nếu cập nhật DB lỗi!
                if (!string.IsNullOrEmpty(stagedOldVid) && File.Exists(stagedOldVid) && !File.Exists(vidFull))
                {
                    try { File.Move(stagedOldVid, vidFull, overwrite: false); } catch { }
                }
                if (!string.IsNullOrEmpty(movedNewLive) && File.Exists(movedNewLive) && !File.Exists(vidFull))
                {
                    try { File.Move(movedNewLive, vidFull, overwrite: false); } catch { }
                }
            }
        }

        return upgradedCount;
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

    private static bool IsMotionPhotoFile(string fullPath, string originalFileName)
    {
        string ext = Path.GetExtension(originalFileName);
        if (!ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) &&
            !ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return MotionPhotoExtractor.FindEmbeddedMp4Offset(fullPath).HasValue;
    }

    private static string EnsureUnique(string fullPath)
    {
        if (!File.Exists(fullPath)) return fullPath;
        string dir = Path.GetDirectoryName(fullPath) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(fullPath);
        string ext = Path.GetExtension(fullPath);
        int i = 1;
        string candidate;
        do
        {
            candidate = Path.Combine(dir, $"{stem}_{i}{ext}");
            i++;
        } while (File.Exists(candidate));
        return candidate;
    }
}
