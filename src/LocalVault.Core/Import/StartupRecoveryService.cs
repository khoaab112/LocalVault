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
            if (!string.IsNullOrWhiteSpace(item.TempPartRelativePath))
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
                else
                {
                    // File đã move vào media/ nhưng DB chưa kịp insert media_items -> dọn file mồ côi để lần resume nhập sạch lại
                    string orphanFull = _paths.ToFullPath(item.TargetRelativePath);
                    if (File.Exists(orphanFull))
                    {
                        try
                        {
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
                    errorMessage: "Phiên nhập bị gián đoạn đột ngột; đã dọn tệp tạm .part.");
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

        return report;
    }
}
