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
        var legacyItems = _repo.GetItemsMissingLivePairKey();
        if (legacyItems.Count == 0)
            return 0;

        int upgradedCount = 0;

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

        // Pass 2: Ghép cặp Apple Live Photo (ảnh thường + video ngắn .mov/.mp4 cùng live_pair_key)
        var shortVideos = legacyItems
            .Where(v => v.MediaType == MediaKind.Video &&
                        v.TrashedAtUtc is null &&
                        (v.Extension.Equals(".mov", StringComparison.OrdinalIgnoreCase) ||
                         v.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase)) &&
                        ((v.DurationMs.HasValue && v.DurationMs.Value > 0 && v.DurationMs.Value <= 6500) ||
                         (!v.DurationMs.HasValue && v.Extension.Equals(".mov", StringComparison.OrdinalIgnoreCase) && v.FileSize < 25L * 1024 * 1024)))
            .ToList();

        foreach (var vid in shortVideos)
        {
            if (string.IsNullOrWhiteSpace(vid.LivePairKey))
                continue;

            var candidateImages = _repo.FindPairingCandidateImages(vid.LivePairKey);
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

            try
            {
                string imgDir = Path.GetDirectoryName(imgFull) ?? _paths.MediaDirectory;
                string imgStem = Path.GetFileNameWithoutExtension(imgFull);
                string targetLiveFull = EnsureUnique(Path.Combine(imgDir, $"{imgStem}_live{vid.Extension}"));

                File.Move(vidFull, targetLiveFull, overwrite: false);
                string liveRel = _paths.ToRelativePosixPath(targetLiveFull);

                _repo.AttachLiveVideoToImage(matchedImg.Id, liveRel, vid.DurationMs);
                _repo.DeleteMediaRecordPermanently(vid.Id);
                upgradedCount++;
            }
            catch
            {
                // Bỏ qua nếu tệp đang bận, không ảnh hưởng khởi động app
            }
        }

        return upgradedCount;
    }

    private static bool IsMotionPhotoFile(string fullPath, string originalFileName)
    {
        if (originalFileName.StartsWith("MVIMG_", StringComparison.OrdinalIgnoreCase) ||
            originalFileName.Contains(".MP.", StringComparison.OrdinalIgnoreCase) ||
            originalFileName.Contains("_LIVE", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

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
