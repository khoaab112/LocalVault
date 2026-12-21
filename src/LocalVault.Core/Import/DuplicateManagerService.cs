using LocalVault.Core.Configuration;
using LocalVault.Core.Data;
using LocalVault.Core.Media;
using LocalVault.Core.Models;

namespace LocalVault.Core.Import;

/// <summary>
/// Xử lý quyết định của người dùng đối với ảnh trùng lặp.
/// Không bao giờ tự động xóa hay ghi đè khi chưa có xác nhận.
/// </summary>
public sealed class DuplicateManagerService
{
    private readonly VaultPaths _paths;
    private readonly VaultRepository _repo;
    private readonly ThumbnailService _thumbnails;

    public DuplicateManagerService(VaultPaths paths, VaultRepository repo, ThumbnailService thumbnails)
    {
        _paths = paths;
        _repo = repo;
        _thumbnails = thumbnails;
    }

    public async Task ResolveAsync(
        DuplicateCandidate candidate,
        DuplicateDecisionAction action,
        string? note = null,
        CancellationToken ct = default)
    {
        var existing = candidate.ExistingMedia ?? _repo.GetMediaById(candidate.ExistingMediaId)
            ?? throw new InvalidOperationException($"Không tìm thấy bản ghi ảnh gốc #{candidate.ExistingMediaId}.");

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
                await CreateKeptCopyAsync(candidate, existing, ct).ConfigureAwait(false);
                DeleteStagingIfAny(candidate.StagingRelativePath);
                _repo.MarkDuplicateResolved(candidate.Id, action, note ?? "Giữ cả hai bản");
                break;

            case DuplicateDecisionAction.ReplaceExisting:
                await CreateKeptCopyAsync(candidate, existing, ct).ConfigureAwait(false);
                // Đưa bản cũ vào Trash (an toàn, vẫn khôi phục được trong 30 ngày!)
                _repo.MoveToTrash(existing.Id);
                DeleteStagingIfAny(candidate.StagingRelativePath);
                _repo.MarkDuplicateResolved(candidate.Id, action, note ?? "Thay thế bản cũ (đã chuyển bản cũ vào Trash)");
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }
    }

    private async Task CreateKeptCopyAsync(DuplicateCandidate candidate, MediaItem existing, CancellationToken ct)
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

        string? thumbRel = await _thumbnails.GenerateThumbnailAsync(targetFull, candidate.IncomingSha256, existing.MediaType, ct)
            .ConfigureAwait(false);

        var copyItem = new MediaItem
        {
            Sha256 = candidate.IncomingSha256,
            RelativePath = targetRel,
            ThumbnailRelativePath = thumbRel ?? existing.ThumbnailRelativePath,
            OriginalFileName = candidate.IncomingOriginalName,
            MediaType = existing.MediaType,
            Extension = ext.ToLowerInvariant(),
            FileSize = candidate.IncomingFileSize,
            Width = candidate.IncomingWidth > 0 ? candidate.IncomingWidth : existing.Width,
            Height = candidate.IncomingHeight > 0 ? candidate.IncomingHeight : existing.Height,
            DurationMs = existing.DurationMs,
            Orientation = existing.Orientation,
            DateTakenUtc = dateTaken,
            DateTakenSource = candidate.IncomingDateTakenUtc.HasValue ? "duplicate_incoming" : existing.DateTakenSource,
            ImportedAtUtc = DateTime.UtcNow,
            RawTakeoutJson = candidate.IncomingRawTakeoutJson ?? existing.RawTakeoutJson
        };

        long newId = _repo.InsertMedia(copyItem);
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
