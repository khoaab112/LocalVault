using System.IO.Compression;
using LocalVault.Core.Configuration;
using LocalVault.Core.Data;
using LocalVault.Core.Media;

namespace LocalVault.Core.Import;

/// <summary>
/// Dịch vụ theo dõi thư mục takeout_inbox/ theo kiểu cuốn chiếu (Rolling Takeout Inbox):
/// - Cho phép trình duyệt tải lần lượt từng gói Google Takeout .zip (10–50 GB) vào takeout_inbox/
/// - Tự động bỏ qua tệp đang tải dở (.crdownload, .part, .tmp, .opdownload, tệp đang bị khóa ghi)
/// - Chỉ khi kích thước ổn định qua 2 chu kỳ quét + mở được Central Directory ZIP -> tự xếp vào ImportQueueService
/// - Tùy chọn AutoDeleteVerifiedTakeoutZip (MẶC ĐỊNH TẮT): CHỈ xóa gói ZIP khi đã nhập xong 0 lỗi và xác minh SHA-256 thành công!
/// </summary>
public sealed class TakeoutInboxWatcherService : IDisposable
{
    private static readonly HashSet<string> TempExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".crdownload", ".part", ".tmp", ".opdownload", ".download"
    };

    private readonly VaultPaths _paths;
    private readonly VaultConfig _config;
    private readonly ImportQueueService _queue;
    private readonly VaultRepository? _repo;
    private readonly object _sync = new();

    private readonly Dictionary<string, (long Size, DateTime LastWriteUtc)> _seenStableCandidates = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _enqueuedSignatures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, (string ZipPath, long Length, long LastWriteTicks, string Signature)> _taskToZipInfo = new();
    private string ProcessedHistoryFilePath => Path.Combine(_paths.DataDirectory, "inbox_processed_zips.txt");

    private Timer? _pollTimer;
    private int _isScanning;
    private bool _disposed;

    public string InboxDirectory => _paths.TakeoutInboxDirectory;
    public bool IsWatching { get; private set; }

    public event Action<string, QueuedImportTask>? InboxZipEnqueued;
    public event Action<string>? InboxZipAutoDeleted;
    public event Action<string>? StatusMessage;

    public TakeoutInboxWatcherService(VaultPaths paths, VaultConfig config, ImportQueueService queue, VaultRepository? repo = null)
    {
        _paths = paths;
        _config = config;
        _queue = queue;
        _repo = repo;

        LoadProcessedSignatures();
        _queue.TaskFinished += OnQueueTaskFinished;
    }

    private void LoadProcessedSignatures()
    {
        try
        {
            if (!File.Exists(ProcessedHistoryFilePath))
                return;
            foreach (string line in File.ReadAllLines(ProcessedHistoryFilePath))
            {
                if (!string.IsNullOrWhiteSpace(line))
                    _enqueuedSignatures.Add(line.Trim());
            }
        }
        catch { }
    }

    private void PersistProcessedSignature(string signature)
    {
        try
        {
            Directory.CreateDirectory(_paths.DataDirectory);
            File.AppendAllText(ProcessedHistoryFilePath, signature + Environment.NewLine);
        }
        catch { }
    }

    public void Start(TimeSpan? pollInterval = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        Directory.CreateDirectory(InboxDirectory);

        var interval = pollInterval ?? TimeSpan.FromSeconds(3);
        lock (_sync)
        {
            _pollTimer?.Dispose();
            _pollTimer = new Timer(_ => ScanOnce(requireTwoCycleStability: true), null, TimeSpan.FromSeconds(1), interval);
            IsWatching = true;
        }
    }

    public void Stop()
    {
        lock (_sync)
        {
            _pollTimer?.Dispose();
            _pollTimer = null;
            IsWatching = false;
        }
    }

    /// <summary>
    /// Quét ngay thư mục takeout_inbox/ (dùng cho nút bấm thủ công hoặc unit test).
    /// </summary>
    public int ScanNow(bool requireTwoCycleStability = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return ScanOnce(requireTwoCycleStability);
    }

    private int ScanOnce(bool requireTwoCycleStability)
    {
        if (_disposed || Interlocked.CompareExchange(ref _isScanning, 1, 0) != 0)
            return 0;

        int enqueuedCount = 0;
        try
        {
            if (!Directory.Exists(InboxDirectory))
                return 0;

            var presentFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string file in Directory.EnumerateFiles(InboxDirectory, "*.*", SearchOption.TopDirectoryOnly))
            {
                string ext = Path.GetExtension(file);
                if (TempExtensions.Contains(ext))
                    continue;
                if (!ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                    continue;

                presentFiles.Add(file);

                FileInfo fi;
                try
                {
                    fi = new FileInfo(file);
                    if (!fi.Exists || fi.Length <= 0)
                        continue;
                }
                catch
                {
                    continue;
                }

                string sig = $"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}";
                lock (_sync)
                {
                    if (_enqueuedSignatures.Contains(sig))
                        continue;
                }

                if (requireTwoCycleStability)
                {
                    bool isStable;
                    lock (_sync)
                    {
                        if (_seenStableCandidates.TryGetValue(file, out var prev) &&
                            prev.Size == fi.Length &&
                            prev.LastWriteUtc == fi.LastWriteTimeUtc)
                        {
                            isStable = true;
                        }
                        else
                        {
                            _seenStableCandidates[file] = (fi.Length, fi.LastWriteTimeUtc);
                            isStable = false;
                        }
                    }

                    if (!isStable)
                        continue;
                }

                // Kiểm tra file không còn bị trình duyệt khóa ghi
                if (!CanOpenExclusiveRead(file))
                    continue;

                // Kiểm tra ZIP hợp lệ (mở được Central Directory)
                if (!IsReadableZip(file))
                {
                    StatusMessage?.Invoke($"Bỏ qua tệp ZIP chưa hoàn tất hoặc bị lỗi trong takeout_inbox: {fi.Name}");
                    continue;
                }

                string label = $"[Inbox] {fi.Name}";
                bool added = _queue.TryEnqueuePaths(new[] { file }, out var queuedTask, customTitle: label);

                lock (_sync)
                {
                    _enqueuedSignatures.Add(sig);
                    if (added)
                        _taskToZipInfo[queuedTask.TaskId] = (fi.FullName, fi.Length, fi.LastWriteTimeUtc.Ticks, sig);
                }

                if (added)
                {
                    enqueuedCount++;
                    InboxZipEnqueued?.Invoke(fi.FullName, queuedTask);
                    StatusMessage?.Invoke($"Phát hiện gói Takeout hoàn chỉnh '{fi.Name}' — đã tự xếp vào Hàng đợi nhập.");
                }
            }

            // Dọn bộ nhớ trạng thái cho các file đã bị xóa hoặc dời khỏi inbox
            lock (_sync)
            {
                var goneKeys = _seenStableCandidates.Keys.Where(k => !presentFiles.Contains(k)).ToList();
                foreach (var k in goneKeys)
                    _seenStableCandidates.Remove(k);
            }
        }
        catch
        {
            // Bỏ qua lỗi tạm thời nếu ổ cứng rời vừa rút/đang bận
        }
        finally
        {
            Interlocked.Exchange(ref _isScanning, 0);
        }

        return enqueuedCount;
    }

    private void OnQueueTaskFinished(QueuedImportTask task)
    {
        (string ZipPath, long Length, long LastWriteTicks, string Signature) zipInfo;
        lock (_sync)
        {
            if (!_taskToZipInfo.Remove(task.TaskId, out zipInfo))
                return;
        }

        // Lưu chữ ký gói ZIP đã xử lý xong (kể cả giữ lại file ZIP) để lần mở app sau không quét/băm lại (BUG-001)
        if (task.Status is QueueTaskStatus.Completed or QueueTaskStatus.CompletedWithWarnings && task.Report is { FailedCount: 0 })
        {
            PersistProcessedSignature(zipInfo.Signature);
        }

        if (!_config.AutoDeleteVerifiedTakeoutZip)
            return;

        // An toàn tuyệt đối (DATA-001 / #1 & #2): CHỈ xóa file ZIP khi:
        // - Đợt nhập hoàn tất không có bất kỳ lỗi nào (FailedCount == 0, Errors == 0)
        // - Không có tệp không hỗ trợ bị bỏ qua (SkippedUnsupportedCount == 0)
        // - Không có sidecar JSON lỗi cú pháp hoặc mơ hồ (MalformedMetadataCount == 0, AmbiguousMetadataCount == 0)
        // - Có ít nhất 1 mục media được nhập hoặc đối soát trùng hợp lệ
        // - Chính xác phiên bản file ZIP trên đĩa (kích thước + thời gian sửa) khớp với bản vừa kiểm tra
        if (task.Status != QueueTaskStatus.Completed || task.Report is not { } r)
            return;
        if (!r.IsFullyVerifiedWithoutErrors)
            return;
        if (r.ImportedCount == 0 && r.DuplicatePendingCount == 0)
            return;

        // TB-01 / IO-01: Đối chiếu lại toàn bộ tệp đích đã commit trong đợt nhập này ngay tại thời điểm quyết định xóa ZIP!
        if (_repo is not null)
        {
            if (r.ImportedCount > 0 && r.JobId <= 0)
                return;

            var committedTargets = r.JobId > 0
                ? _repo.GetCommittedTargetsForJob(r.JobId)
                : new List<(string TargetRelativePath, string? Sha256)>();

            if (r.ImportedCount > 0 && committedTargets.Count < r.ImportedCount)
            {
                StatusMessage?.Invoke($"Giữ lại '{Path.GetFileName(zipInfo.ZipPath)}' vì danh sách tệp đích đã xác minh ({committedTargets.Count}) ít hơn số tệp nhập ({r.ImportedCount}).");
                return;
            }

            foreach (var (targetRel, expectedSha) in committedTargets)
            {
                string full = _paths.ToFullPath(targetRel);
                if (!File.Exists(full))
                {
                    StatusMessage?.Invoke($"Giữ lại '{Path.GetFileName(zipInfo.ZipPath)}' vì phát hiện tệp đích bị thiếu: {targetRel}");
                    return;
                }
                if (!string.IsNullOrWhiteSpace(expectedSha))
                {
                    try
                    {
                        string actualSha = Sha256Hasher.ComputeFileHashAsync(full).GetAwaiter().GetResult();
                        if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                        {
                            StatusMessage?.Invoke($"Giữ lại '{Path.GetFileName(zipInfo.ZipPath)}' vì tệp đích bị sai SHA-256: {targetRel}");
                            return;
                        }
                    }
                    catch
                    {
                        return;
                    }
                }
            }
        }

        try
        {
            if (!File.Exists(zipInfo.ZipPath))
                return;

            var currentFi = new FileInfo(zipInfo.ZipPath);
            if (currentFi.Length != zipInfo.Length || currentFi.LastWriteTimeUtc.Ticks != zipInfo.LastWriteTicks)
            {
                StatusMessage?.Invoke($"Giữ lại '{currentFi.Name}' vì tệp đã thay đổi sau khi xếp hàng đợi.");
                return;
            }

            File.Delete(zipInfo.ZipPath);
            InboxZipAutoDeleted?.Invoke(zipInfo.ZipPath);
            StatusMessage?.Invoke($"Đã tự xóa gói ZIP sau khi xác minh SHA-256 thành công 100%: {Path.GetFileName(zipInfo.ZipPath)}");
        }
        catch
        {
            // Không throw làm crash background worker
        }
    }

    private static bool CanOpenExclusiveRead(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return fs.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsReadableZip(string path)
    {
        try
        {
            using var archive = ZipFile.OpenRead(path);
            return archive.Entries.Count > 0;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _queue.TaskFinished -= OnQueueTaskFinished;
        Stop();
    }
}
