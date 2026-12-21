using System.Diagnostics;
using System.Text.Json;
using LocalVault.Core.Configuration;
using LocalVault.Core.Data;
using LocalVault.Core.Media;

namespace LocalVault.Core.Import;

public sealed record IntegrityCheckProgress(
    int Processed,
    int Total,
    int IssueCount,
    string CurrentFileName);

public sealed record IntegrityIssue(
    long MediaId,
    string OriginalFileName,
    string RelativePath,
    string Kind,
    string Detail);

public sealed class IntegrityCheckReport
{
    public int TotalChecked { get; set; }
    public int HealthyCount { get; set; }
    public bool DeepSha256Verified { get; set; }
    public bool WasCancelled { get; set; }
    public TimeSpan Duration { get; set; }
    public string? LogFilePath { get; set; }
    public List<IntegrityIssue> Issues { get; } = new();
    public int MissingCount => Issues.Count(i => i.Kind is "missing" or "live_video_missing");
    public int CorruptedCount => Issues.Count(i => i.Kind is "sha256_mismatch" or "size_mismatch" or "live_video_sha256_mismatch" or "live_video_size_mismatch");
    public bool IsHealthy => Issues.Count == 0 && !WasCancelled;
}

/// <summary>
/// Kiểm tra toàn vẹn dữ liệu dài hạn (Integrity / Bit-rot Check):
/// - Chế độ nhanh: kiểm tra sự tồn tại & dung lượng thực tế của toàn bộ tệp trong media/
/// - Chế độ sâu: tính lại SHA-256 tuần tự từng tệp (1 luồng nhẹ nhàng bảo vệ HDD) để phát hiện sớm hỏng sector / bit-rot
/// - Lưu báo cáo chi tiết vào logs/integrity_check_*.json
/// </summary>
public sealed class VaultIntegrityService
{
    private readonly VaultPaths _paths;
    private readonly VaultRepository _repo;

    public VaultIntegrityService(VaultPaths paths, VaultRepository repo)
    {
        _paths = paths;
        _repo = repo;
    }

    public async Task<IntegrityCheckReport> RunCheckAsync(
        bool verifySha256,
        IProgress<IntegrityCheckProgress>? progress = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var report = new IntegrityCheckReport { DeepSha256Verified = verifySha256 };

        var allActive = _repo.GetAllActiveMediaForIntegrityCheck();
        int total = allActive.Count;

        for (int i = 0; i < total; i++)
        {
            if (ct.IsCancellationRequested)
            {
                report.WasCancelled = true;
                break;
            }

            var item = allActive[i];
            report.TotalChecked++;

            if (progress is not null && (i % (verifySha256 ? 1 : 15) == 0 || i == total - 1))
            {
                progress.Report(new IntegrityCheckProgress(i + 1, total, report.Issues.Count, item.OriginalFileName));
            }

            string fullPath = _paths.ToFullPath(item.RelativePath);
            if (!File.Exists(fullPath))
            {
                report.Issues.Add(new IntegrityIssue(
                    item.Id,
                    item.OriginalFileName,
                    item.RelativePath,
                    "missing",
                    "Không tìm thấy tệp vật lý trong kho media/."));
                continue;
            }

            bool hasProblem = false;
            try
            {
                var fi = new FileInfo(fullPath);
                if (item.FileSize > 0 && fi.Length != item.FileSize)
                {
                    report.Issues.Add(new IntegrityIssue(
                        item.Id,
                        item.OriginalFileName,
                        item.RelativePath,
                        "size_mismatch",
                        $"Sai kích thước tệp (DB: {item.FileSize:N0} B, Đĩa: {fi.Length:N0} B)."));
                    hasProblem = true;
                }
                else if (verifySha256)
                {
                    string actualSha = await Sha256Hasher.ComputeFileHashAsync(fullPath, ct).ConfigureAwait(false);
                    if (!string.Equals(actualSha, item.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        report.Issues.Add(new IntegrityIssue(
                            item.Id,
                            item.OriginalFileName,
                            item.RelativePath,
                            "sha256_mismatch",
                            $"Không khớp mã băm SHA-256 (nghi ngờ hỏng dữ liệu / bit-rot)."));
                        hasProblem = true;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                report.WasCancelled = true;
                break;
            }
            catch (Exception ex)
            {
                report.Issues.Add(new IntegrityIssue(
                    item.Id,
                    item.OriginalFileName,
                    item.RelativePath,
                    "read_error",
                    $"Không đọc được tệp: {ex.Message}"));
                hasProblem = true;
            }

            if (!string.IsNullOrWhiteSpace(item.LiveVideoRelativePath))
            {
                string liveFull = _paths.ToFullPath(item.LiveVideoRelativePath);
                if (!File.Exists(liveFull))
                {
                    report.Issues.Add(new IntegrityIssue(
                        item.Id,
                        item.OriginalFileName,
                        item.LiveVideoRelativePath,
                        "live_video_missing",
                        "Thiếu tệp video đi kèm của Live Photo."));
                    hasProblem = true;
                }
                else
                {
                    try
                    {
                        var liveFi = new FileInfo(liveFull);
                        if (item.LiveVideoFileSize.HasValue && item.LiveVideoFileSize.Value > 0 && liveFi.Length != item.LiveVideoFileSize.Value)
                        {
                            report.Issues.Add(new IntegrityIssue(
                                item.Id,
                                item.OriginalFileName,
                                item.LiveVideoRelativePath,
                                "live_video_size_mismatch",
                                $"Sai kích thước video Live Photo (DB: {item.LiveVideoFileSize.Value:N0} B, Đĩa: {liveFi.Length:N0} B)."));
                            hasProblem = true;
                        }
                        else if (verifySha256 && !string.IsNullOrWhiteSpace(item.LiveVideoSha256))
                        {
                            string actualLiveSha = await Sha256Hasher.ComputeFileHashAsync(liveFull, ct).ConfigureAwait(false);
                            if (!string.Equals(actualLiveSha, item.LiveVideoSha256, StringComparison.OrdinalIgnoreCase))
                            {
                                report.Issues.Add(new IntegrityIssue(
                                    item.Id,
                                    item.OriginalFileName,
                                    item.LiveVideoRelativePath,
                                    "live_video_sha256_mismatch",
                                    "Video đi kèm của Live Photo không khớp mã băm SHA-256 (nghi ngờ hỏng dữ liệu / bit-rot)."));
                                hasProblem = true;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        report.WasCancelled = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        report.Issues.Add(new IntegrityIssue(
                            item.Id,
                            item.OriginalFileName,
                            item.LiveVideoRelativePath,
                            "live_video_read_error",
                            $"Không đọc được video Live Photo: {ex.Message}"));
                        hasProblem = true;
                    }
                }
            }

            if (!hasProblem)
                report.HealthyCount++;
        }

        sw.Stop();
        report.Duration = sw.Elapsed;

        try
        {
            Directory.CreateDirectory(_paths.LogsDirectory);
            string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");
            string logPath = Path.Combine(_paths.LogsDirectory, $"integrity_check_{stamp}.json");
            string json = JsonSerializer.Serialize(new
            {
                checkedAtUtc = DateTime.UtcNow.ToString("O"),
                deepSha256 = report.DeepSha256Verified,
                wasCancelled = report.WasCancelled,
                durationSeconds = Math.Round(report.Duration.TotalSeconds, 2),
                totalChecked = report.TotalChecked,
                healthyCount = report.HealthyCount,
                issueCount = report.Issues.Count,
                issues = report.Issues
            }, new JsonSerializerOptions { WriteIndented = true });

            await File.WriteAllTextAsync(logPath, json).ConfigureAwait(false);
            report.LogFilePath = logPath;
        }
        catch { }

        return report;
    }
}
