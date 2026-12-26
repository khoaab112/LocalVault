using LocalVault.Core.Configuration;
using LocalVault.Core.Data;
using LocalVault.Core.Models;

namespace LocalVault.Core.Import;

/// <summary>
/// Đối soát và khôi phục trạng thái nhất quán giữa SQLite DB và tệp vật lý khi khởi động lại
/// sau sự cố mất điện, tắt đột ngột hoặc rút HDD giữa chừng.
/// </summary>
public sealed class StartupRecoveryService
{
    private readonly VaultPaths _paths;
    private readonly VaultRepository _repo;

    public StartupRecoveryService(VaultPaths paths, VaultRepository repo)
    {
        _paths = paths;
        _repo = repo;
    }

    public RecoveryReport RunReconciliation()
    {
        var report = new RecoveryReport();

        // 1. Đánh dấu các phiên import đang chạy bị ngắt ngang sang trạng thái 'paused'
        report.InterruptedJobsMarked = _repo.MarkRunningJobsAsInterrupted();

        // 2. Xử lý các import_items chưa đạt trạng thái cuối (Committed / DuplicatePending / Failed)
        var unfinished = _repo.GetUnfinishedImportItems();
        foreach (var item in unfinished)
        {
            bool isSameVolumeMove = string.Equals(
                item.TempPartRelativePath,
                VaultImportService.SameVolumeMoveMarker,
                StringComparison.Ordinal);

            if (!isSameVolumeMove && !string.IsNullOrWhiteSpace(item.TempPartRelativePath))
            {
                string partFull = _paths.ToFullPath(item.TempPartRelativePath);
                if (File.Exists(partFull))
                {
                    try
                    {
                        File.Delete(partFull);
                        report.DeletedTempPartFiles++;
                    }
                    catch (Exception ex)
                    {
                        report.Notes.Add($"Không thể xóa tệp tạm '{item.TempPartRelativePath}': {ex.Message}");
                    }
                }
            }

            if (item.State == ImportItemState.MovedToVault && !string.IsNullOrWhiteSpace(item.TargetRelativePath))
            {
                bool inDb = _repo.MediaExistsByRelativePath(item.TargetRelativePath);
                if (inDb)
                {
                    _repo.UpdateImportItemState(item.Id, ImportItemState.Committed);
                    report.RecoveredOrphanedRecords++;
                    report.Notes.Add($"Đã xác nhận hoàn tất bản ghi '{item.TargetRelativePath}'.");
                }
                else if (isSameVolumeMove)
                {
                    // CỰC KỲ QUAN TRỌNG: Phiên Move cùng ổ bị ngắt giữa chừng -> TUYỆT ĐỐI KHÔNG XÓA tệp gốc!
                    // Khôi phục tệp về đúng đường dẫn nguồn ban đầu (nếu chưa có tệp trùng tại đó).
                    string orphanFull = _paths.ToFullPath(item.TargetRelativePath);
                    if (File.Exists(orphanFull) && !string.IsNullOrWhiteSpace(item.SourceIdentifier))
                    {
                        try
                        {
                            var attrs = File.GetAttributes(orphanFull);
                            if ((attrs & FileAttributes.ReadOnly) != 0)
                                File.SetAttributes(orphanFull, attrs & ~FileAttributes.ReadOnly);

                            string? srcDir = Path.GetDirectoryName(item.SourceIdentifier);
                            if (!string.IsNullOrEmpty(srcDir))
                                Directory.CreateDirectory(srcDir);

                            if (!File.Exists(item.SourceIdentifier))
                            {
                                File.Move(orphanFull, item.SourceIdentifier, overwrite: false);
                                report.Notes.Add($"Đã khôi phục an toàn tệp di chuyển dở dang về vị trí gốc '{item.SourceIdentifier}'.");
                            }
                            else
                            {
                                report.Notes.Add($"Giữ nguyên tệp di chuyển dở dang tại '{item.TargetRelativePath}' (đường dẫn gốc đã tồn tại).");
                            }
                        }
                        catch (Exception ex)
                        {
                            report.Notes.Add($"Giữ nguyên tệp di chuyển dở dang tại '{item.TargetRelativePath}': {ex.Message}");
                        }
                    }

                    _repo.UpdateImportItemState(item.Id, ImportItemState.Failed,
                        tempPartRelativePath: VaultImportService.SameVolumeMoveMarker,
                        errorMessage: "Gián đoạn khi di chuyển cùng ổ; đã bảo toàn và khôi phục tệp gốc.");
                    report.RecoveredOrphanedRecords++;
                }
                else
                {
                    // File copy đã move vào media/ nhưng DB chưa kịp insert media_items -> dọn file mồ côi để lần resume nhập sạch lại
                    string orphanFull = _paths.ToFullPath(item.TargetRelativePath);
                    if (File.Exists(orphanFull))
                    {
                        try
                        {
                            var attrs = File.GetAttributes(orphanFull);
                            if ((attrs & FileAttributes.ReadOnly) != 0)
                                File.SetAttributes(orphanFull, attrs & ~FileAttributes.ReadOnly);
                            File.Delete(orphanFull);
                            report.Notes.Add($"Đã dọn tệp mồ côi chưa commit '{item.TargetRelativePath}'.");
                        }
                        catch (Exception ex)
                        {
                            report.Notes.Add($"Không thể dọn tệp mồ côi '{item.TargetRelativePath}': {ex.Message}");
                        }
                    }

                    _repo.UpdateImportItemState(item.Id, ImportItemState.Failed,
                        errorMessage: "Gián đoạn trước khi commit DB; đã dọn tệp mồ côi để có thể nhập lại an toàn.");
                    report.RecoveredOrphanedRecords++;
                }
            }
            else
            {
                _repo.UpdateImportItemState(item.Id, ImportItemState.Failed,
                    errorMessage: isSameVolumeMove
                        ? "Phiên di chuyển bị gián đoạn trước khi chuyển tệp; tệp gốc vẫn an toàn."
                        : "Phiên nhập bị gián đoạn đột ngột; đã dọn tệp tạm .part.");
                report.RecoveredOrphanedRecords++;
            }
        }

        // 3. Quét dọn các tệp .part mồ côi còn sót lại trong staging/temp/
        if (Directory.Exists(_paths.StagingTempDirectory))
        {
            foreach (string file in Directory.EnumerateFiles(_paths.StagingTempDirectory, "*.part", SearchOption.AllDirectories))
            {
                try
                {
                    File.Delete(file);
                    report.DeletedTempPartFiles++;
                }
                catch
                {
                    // Bỏ qua nếu đang bị khóa
                }
            }
        }

        // 4. Đối soát thư mục staging/purging/ (phòng trường hợp mất điện đúng giữa lúc đang dọn Thùng rác)
        string purgingDir = Path.Combine(_paths.StagingDirectory, "purging");
        if (Directory.Exists(purgingDir))
        {
            foreach (string stagedFile in Directory.EnumerateFiles(purgingDir, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    string name = Path.GetFileNameWithoutExtension(stagedFile);
                    string[] parts = name.Split('_');
                    if (parts.Length >= 3 && long.TryParse(parts[0], out long mediaId))
                    {
                        var media = _repo.GetMediaById(mediaId);
                        if (media is not null)
                        {
                            // Bản ghi vẫn còn trong DB -> khôi phục tệp về đúng đường dẫn trong media/
                            string? targetRel = string.Equals(parts[1], "live", StringComparison.OrdinalIgnoreCase)
                                ? media.LiveVideoRelativePath
                                : media.RelativePath;
                            if (!string.IsNullOrWhiteSpace(targetRel))
                            {
                                string targetFull = _paths.ToFullPath(targetRel);
                                string? parent = Path.GetDirectoryName(targetFull);
                                if (!string.IsNullOrEmpty(parent))
                                    Directory.CreateDirectory(parent);
                                if (!File.Exists(targetFull))
                                {
                                    File.Move(stagedFile, targetFull, overwrite: false);
                                    report.RecoveredOrphanedRecords++;
                                    report.Notes.Add($"Đã khôi phục tệp xóa dở dang về '{targetRel}'.");
                                    continue;
                                }
                            }
                        }
                    }

                    var attrs = File.GetAttributes(stagedFile);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(stagedFile, attrs & ~FileAttributes.ReadOnly);
                    File.Delete(stagedFile);
                    report.DeletedTempPartFiles++;
                }
                catch
                {
                    // Bỏ qua nếu đang bị khóa
                }
            }
        }

        return report;
    }
}
