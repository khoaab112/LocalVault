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

    public TrashCleanupService(VaultPaths paths, VaultRepository repo)
    {
        _paths = paths;
        _repo = repo;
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
            var item = items[i];
            progress?.Report(new TrashCleanupProgress(i + 1, items.Count, item.OriginalFileName));

            string mediaFull = _paths.ToFullPath(item.RelativePath);
            if (File.Exists(mediaFull))
            {
                await Task.Run(() => DeletePossiblyReadOnlyFile(mediaFull), ct).ConfigureAwait(false);
            }

            if (!string.IsNullOrWhiteSpace(item.LiveVideoRelativePath))
            {
                string liveFull = _paths.ToFullPath(item.LiveVideoRelativePath);
                if (File.Exists(liveFull))
                {
                    await Task.Run(() => DeletePossiblyReadOnlyFile(liveFull), ct).ConfigureAwait(false);
                }
            }

            _repo.DeleteMediaRecordPermanently(item.Id);
            deleted++;
        }

        return deleted;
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
