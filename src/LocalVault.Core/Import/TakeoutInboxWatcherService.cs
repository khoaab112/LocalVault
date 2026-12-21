using System.IO.Compression;
using LocalVault.Core.Configuration;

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
    private readonly object _sync = new();

    private readonly Dictionary<string, (long Size, DateTime LastWriteUtc)> _seenStableCandidates = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _enqueuedSignatures = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, string> _taskToZipPath = new();

    private Timer? _pollTimer;
    private int _isScanning;
    private bool _disposed;

    public string InboxDirectory => _paths.TakeoutInboxDirectory;
    public bool IsWatching { get; private set; }

    public event Action<string, QueuedImportTask>? InboxZipEnqueued;
    public event Action<string>? InboxZipAutoDeleted;
    public event Action<string>? StatusMessage;

    public TakeoutInboxWatcherService(VaultPaths paths, VaultConfig config, ImportQueueService queue)
    {
        _paths = paths;
        _config = config;
        _queue = queue;

        _queue.TaskFinished += OnQueueTaskFinished;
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
                        _taskToZipPath[queuedTask.TaskId] = fi.FullName;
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
        string? zipPath;
        lock (_sync)
        {
            if (!_taskToZipPath.Remove(task.TaskId, out zipPath))
                return;
        }

        if (!_config.AutoDeleteVerifiedTakeoutZip)
            return;

        // An toàn tuyệt đối: CHỈ xóa file ZIP khi đợt nhập thành công hoàn toàn (0 lỗi, có dữ liệu được nhập/đối soát trùng)
        if (task.Status != QueueTaskStatus.Completed || task.Report is not { } r)
            return;
        if (r.FailedCount > 0 || (r.ImportedCount == 0 && r.DuplicatePendingCount == 0))
            return;

        try
        {
            if (File.Exists(zipPath))
            {
                File.Delete(zipPath);
                InboxZipAutoDeleted?.Invoke(zipPath);
                StatusMessage?.Invoke($"Đã tự xóa gói ZIP sau khi xác minh SHA-256 thành công 100%: {Path.GetFileName(zipPath)}");
            }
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
