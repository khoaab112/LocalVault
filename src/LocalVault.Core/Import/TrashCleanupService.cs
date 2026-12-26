using LocalVault.Core.Configuration;
using LocalVault.Core.Data;
using LocalVault.Core.Models;

namespace LocalVault.Core.Import;

public sealed record TrashCleanupProgress(int Processed, int Total, string CurrentFileName);

/// <summary>
/// Xóa vĩnh viễn tệp trong Thùng rác CHỈ KHI có xác nhận trực tiếp từ người dùng.
/// Tự gỡ cờ Read-Only trước khi xóa tệp vật lý đã được người dùng xác nhận.
/// </summary>
public sealed class TrashCleanupService
{
    private readonly VaultPaths _paths;
    private readonly VaultRepository _repo;
    private readonly VaultConfig? _config;

    public TrashCleanupService(VaultPaths paths, VaultRepository repo, VaultConfig? config = null)
    {
        _paths = paths;
        _repo = repo;
        _config = config;
    }

    public int CountExpiredItems(int retentionDays) =>
        _repo.GetExpiredTrashItems(retentionDays).Count;

    public Task<int> PurgeExpiredTrashAsync(
        int retentionDays,
        IProgress<TrashCleanupProgress>? progress = null,
        CancellationToken ct = default)
    {
        var expired = _repo.GetExpiredTrashItems(retentionDays);
        return PurgeItemsPermanentlyAsync(expired, progress, ct);
    }

    public async Task<int> PurgeItemsPermanentlyAsync(
        IReadOnlyList<MediaItem> items,
        IProgress<TrashCleanupProgress>? progress = null,
        CancellationToken ct = default)
    {
        int deleted = 0;

        for (int i = 0; i < items.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var snapshotItem = items[i];
            progress?.Report(new TrashCleanupProgress(i + 1, items.Count, snapshotItem.OriginalFileName));

            // DATA-004: Đọc lại trạng thái thực tế trong DB ngay trước khi xóa — tuyệt đối KHÔNG xóa mục vừa được Khôi phục!
            var fresh = _repo.GetMediaById(snapshotItem.Id);
            if (fresh is null || !fresh.TrashedAtUtc.HasValue)
                continue;

            string mediaFull = _paths.ToFullPath(fresh.RelativePath);
            string? liveFull = !string.IsNullOrWhiteSpace(fresh.LiveVideoRelativePath)
                ? _paths.ToFullPath(fresh.LiveVideoRelativePath)
                : null;

            // TB-04: Xóa nguyên tử cả cặp (ảnh + video Live Photo) + bản ghi DB bằng cách dời sang staging/purging trước.
            // Nếu tệp thứ 2 đang bị khóa HOẶC xóa DB lỗi/rút ổ giữa chừng, tự động hoàn trả cả cặp tệp về vị trí cũ!
            string purgingDir = Path.Combine(_paths.StagingDirectory, "purging");
            Directory.CreateDirectory(purgingDir);
            string? stagedPrimary = null;
            string? stagedLive = null;
            string? thumbRel = fresh.ThumbnailRelativePath;

            try
            {
                if (File.Exists(mediaFull))
                {
                    stagedPrimary = Path.Combine(purgingDir, $"{fresh.Id}_primary_{Guid.NewGuid():N}{Path.GetExtension(mediaFull)}");
                    await Task.Run(() => MoveOutPossiblyReadOnlyFile(mediaFull, stagedPrimary), ct).ConfigureAwait(false);
                }

                if (!string.IsNullOrWhiteSpace(liveFull) && File.Exists(liveFull))
                {
                    stagedLive = Path.Combine(purgingDir, $"{fresh.Id}_live_{Guid.NewGuid():N}{Path.GetExtension(liveFull)}");
                    await Task.Run(() => MoveOutPossiblyReadOnlyFile(liveFull, stagedLive), ct).ConfigureAwait(false);
                }

                if (!_repo.DeleteMediaRecordPermanently(fresh.Id, requireTrashed: true))
                {
                    // LV-003: Item was restored from Trash concurrently — roll back staged files and skip.
                    if (!string.IsNullOrEmpty(stagedLive) && File.Exists(stagedLive) && !string.IsNullOrWhiteSpace(liveFull) && !File.Exists(liveFull))
                    {
                        try { File.Move(stagedLive, liveFull, overwrite: false); RestoreReadOnlyIfConfigured(liveFull); } catch { }
                    }
                    if (!string.IsNullOrEmpty(stagedPrimary) && File.Exists(stagedPrimary) && !File.Exists(mediaFull))
                    {
                        try { File.Move(stagedPrimary, mediaFull, overwrite: false); RestoreReadOnlyIfConfigured(mediaFull); } catch { }
                    }
                    continue;
                }
            }
            catch
            {
                // Rollback các tệp đã dời nếu bước dời tệp thứ 2 hoặc bước xóa bản ghi SQLite gặp lỗi!
                if (!string.IsNullOrEmpty(stagedLive) && File.Exists(stagedLive) && !string.IsNullOrWhiteSpace(liveFull) && !File.Exists(liveFull))
                {
                    try
                    {
                        File.Move(stagedLive, liveFull, overwrite: false);
                        RestoreReadOnlyIfConfigured(liveFull);
                    }
                    catch { }
                }
                if (!string.IsNullOrEmpty(stagedPrimary) && File.Exists(stagedPrimary) && !File.Exists(mediaFull))
                {
                    try
                    {
                        File.Move(stagedPrimary, mediaFull, overwrite: false);
                        RestoreReadOnlyIfConfigured(mediaFull);
                    }
                    catch { }
                }
                throw;
            }

            // Đã commit xóa DB xong -> dọn vật lý các tệp đã dời sang staging/purging
            if (!string.IsNullOrEmpty(stagedPrimary) && File.Exists(stagedPrimary))
            {
                try { await Task.Run(() => DeletePossiblyReadOnlyFile(stagedPrimary), ct).ConfigureAwait(false); } catch { }
            }
            if (!string.IsNullOrEmpty(stagedLive) && File.Exists(stagedLive))
            {
                try { await Task.Run(() => DeletePossiblyReadOnlyFile(stagedLive), ct).ConfigureAwait(false); } catch { }
            }

            // PRIV-002: Dọn thumbnail WebP mồ côi khi không còn bản ghi media nào khác tham chiếu
            if (!string.IsNullOrWhiteSpace(thumbRel) && _repo.CountMediaUsingThumbnail(thumbRel) == 0)
            {
                string thumbFull = _paths.ToFullPath(thumbRel);
                if (File.Exists(thumbFull))
                {
                    try { await Task.Run(() => DeletePossiblyReadOnlyFile(thumbFull), ct).ConfigureAwait(false); } catch { }
                }
            }

            deleted++;
        }

        return deleted;
    }

    private static void MoveOutPossiblyReadOnlyFile(string sourcePath, string destPath)
    {
        try
        {
            var attrs = File.GetAttributes(sourcePath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(sourcePath, attrs & ~FileAttributes.ReadOnly);
        }
        catch { }

        File.Move(sourcePath, destPath, overwrite: false);
    }

    private void RestoreReadOnlyIfConfigured(string fullPath)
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

    private static void DeletePossiblyReadOnlyFile(string fullPath)
    {
        try
        {
            var attrs = File.GetAttributes(fullPath);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(fullPath, attrs & ~FileAttributes.ReadOnly);
        }
        catch { }

        File.Delete(fullPath);
    }
}
