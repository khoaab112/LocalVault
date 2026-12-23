using System.Collections.Concurrent;
using System.Text.Json;
using LocalVault.Core.Data;
using LocalVault.Core.Models;

namespace LocalVault.Core.Import;

public enum QueueTaskStatus
{
    Queued = 0,
    Validating = 1,
    Running = 2,
    Paused = 3,
    Completed = 4,
    CompletedWithWarnings = 5,
    Failed = 6,
    Cancelled = 7
}

public sealed record ImportTargetContext(
    long? TargetAlbumId = null,
    string? TargetAlbumName = null,
    bool MarkAsLocked = false,
    bool MarkAsFavorite = false,
    bool MoveSourceOnSameVolume = false);

public sealed class PersistedQueueItem
{
    public string Title { get; set; } = string.Empty;
    public List<string> SourcePaths { get; set; } = new();
    public ImportTargetContext? TargetContext { get; set; }
}

public sealed class QueuedImportTask
{
    public Guid TaskId { get; } = Guid.NewGuid();
    public string Title { get; init; } = string.Empty;
    public string BaseTitle { get; init; } = string.Empty;
    public IReadOnlyList<string> SourcePaths { get; init; } = Array.Empty<string>();
    public ImportTargetContext? TargetContext { get; init; }
    public QueueTaskStatus Status { get; internal set; } = QueueTaskStatus.Queued;
    public int ProcessedFiles { get; internal set; }
    public int TotalFiles { get; internal set; }
    public int ImportedFiles { get; internal set; }
    public int DuplicateFiles { get; internal set; }
    public long ProcessedBytes { get; internal set; }
    public long TotalBytes { get; internal set; }
    public double BytesPerSecond { get; internal set; }
    public TimeSpan? EstimatedRemaining { get; internal set; }
    public string CurrentFileName { get; internal set; } = string.Empty;
    public ImportReport? Report { get; internal set; }
    public string? ErrorMessage { get; internal set; }
    public DateTime EnqueuedAtUtc { get; } = DateTime.UtcNow;
    public DateTime? StartedAtUtc { get; internal set; }
    public DateTime? CompletedAtUtc { get; internal set; }
    internal double AccumulatedPausedSeconds { get; set; }
    internal DateTime? PauseStartedAtUtc { get; set; }
    internal string SignatureKey { get; init; } = string.Empty;
    internal CancellationTokenSource Cts { get; } = new();

    public double ProgressPercent
    {
        get
        {
            if (Status is QueueTaskStatus.Completed or QueueTaskStatus.CompletedWithWarnings)
                return 100.0;
            if (TotalBytes > 0)
                return Math.Clamp((double)ProcessedBytes / TotalBytes * 100.0, 0.0, 100.0);
            if (TotalFiles > 0)
                return Math.Clamp((double)ProcessedFiles / TotalFiles * 100.0, 0.0, 100.0);
            return 0.0;
        }
    }
}

public sealed class ImportQueueSnapshot
{
    public IReadOnlyList<QueuedImportTask> Tasks { get; init; } = Array.Empty<QueuedImportTask>();
    public QueuedImportTask? ActiveTask { get; init; }
    public int PendingCount { get; init; }
    public bool IsPaused { get; init; }
    public bool IsBusy => ActiveTask is not null || PendingCount > 0;
}

/// <summary>
/// Hàng đợi nhập dữ liệu v2 tối ưu cho kho 500–700 GB trên ổ HDD cơ 1 TB:
/// - 1 background worker tuần tự duy nhất (ThreadPriority.BelowNormal) bảo vệ đầu từ HDD & chống lag máy
/// - Theo dõi dung lượng (GB/MB), tốc độ thực tế (MB/s), phần trăm chính xác & thời gian còn lại (ETA)
/// - Chống xếp trùng đợt đang chạy/chờ; hỗ trợ Thử lại (Retry) đợt lỗi/hủy
/// - Lưu bền vững hàng đợi xuống data/queue_state.json để khôi phục nếu mất điện/tắt ngang
/// - Sửa triệt để lỗi Pause + Cancel không bao giờ gây busy-spin CPU
/// </summary>
public sealed class ImportQueueService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly VaultImportService _importService;
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly string? _queueStatePath;

    private readonly object _sync = new();
    private readonly List<QueuedImportTask> _allTasks = new();
    private readonly List<PersistedQueueItem> _recoveredTasks = new();
    private readonly ConcurrentQueue<QueuedImportTask> _pendingQueue = new();
    private readonly SemaphoreSlim _queueSignal = new(0);
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _workerTask;

    private volatile bool _isPaused;
    private TaskCompletionSource<bool> _pauseTcs = CreateCompletedTcs();
    private QueuedImportTask? _activeTask;
    private long _lastProgressBroadcastTicks;
    private bool _disposed;

    public event Action<ImportQueueSnapshot>? QueueUpdated;
    public event Action<QueuedImportTask>? TaskFinished;
    /// <summary>Báo ngay khi có thêm ảnh/video mới được chốt vào kho hoặc phát hiện trùng lặp (task, addedImported, addedDuplicates).</summary>
    public event Action<QueuedImportTask, int, int>? TaskProgressDelta;

    public bool IsPaused => _isPaused;

    public IReadOnlyList<PersistedQueueItem> RecoveredTasks
    {
        get
        {
            lock (_sync)
                return _recoveredTasks.ToList();
        }
    }

    public ImportQueueService(
        VaultImportService importService,
        SqliteConnectionFactory connectionFactory,
        string? queueStatePath = null)
    {
        _importService = importService;
        _connectionFactory = connectionFactory;
        _queueStatePath = queueStatePath;

        LoadRecoveredQueueState();

        _workerTask = Task.Factory.StartNew(
            WorkerLoopAsync,
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default).Unwrap();
    }

    public QueuedImportTask EnqueuePaths(
        IReadOnlyList<string> paths,
        string? customTitle = null,
        ImportTargetContext? targetContext = null)
    {
        TryEnqueuePaths(paths, out var task, customTitle, targetContext);
        return task;
    }

    /// <summary>
    /// Thêm đợt mới vào hàng đợi. Trả về false nếu đợt giống hệt (cùng đường dẫn & ngữ cảnh đích) đang chạy hoặc đang chờ.
    /// </summary>
    public bool TryEnqueuePaths(
        IReadOnlyList<string> paths,
        out QueuedImportTask resultTask,
        string? customTitle = null,
        ImportTargetContext? targetContext = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        var cleaned = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        string signature = ComputeSignature(cleaned, targetContext);
        string baseTitle = !string.IsNullOrWhiteSpace(customTitle)
            ? customTitle
            : BuildDefaultTitle(cleaned);

        string title = targetContext switch
        {
            { MarkAsLocked: true } => $"[Locked] {baseTitle}",
            { MarkAsFavorite: true } => $"[Yêu thích] {baseTitle}",
            { TargetAlbumName: not null and not "" } => $"[Album: {targetContext.TargetAlbumName}] {baseTitle}",
            { MoveSourceOnSameVolume: true } => $"[Di chuyển] {baseTitle}",
            _ => baseTitle
        };

        lock (_sync)
        {
            var existingActive = _allTasks.FirstOrDefault(t =>
                string.Equals(t.SignatureKey, signature, StringComparison.OrdinalIgnoreCase) &&
                t.Status is QueueTaskStatus.Queued or QueueTaskStatus.Validating or QueueTaskStatus.Running or QueueTaskStatus.Paused);

            if (existingActive is not null)
            {
                resultTask = existingActive;
                return false;
            }

            var task = new QueuedImportTask
            {
                Title = title,
                BaseTitle = baseTitle,
                SourcePaths = cleaned,
                TargetContext = targetContext,
                SignatureKey = signature,
                Status = QueueTaskStatus.Queued
            };

            _allTasks.Insert(0, task);
            if (_allTasks.Count > 50)
            {
                var removable = _allTasks.LastOrDefault(t =>
                    t.Status is QueueTaskStatus.Completed or QueueTaskStatus.CompletedWithWarnings or QueueTaskStatus.Failed or QueueTaskStatus.Cancelled);
                if (removable is not null)
                    _allTasks.Remove(removable);
            }

            _pendingQueue.Enqueue(task);
            PersistUnfinishedQueueLocked();
            resultTask = task;
        }

        _queueSignal.Release();
        BroadcastSnapshot(force: true);
        return true;
    }

    public QueuedImportTask? RetryTask(Guid taskId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        IReadOnlyList<string> paths;
        string baseTitle;
        ImportTargetContext? ctx;

        lock (_sync)
        {
            var old = _allTasks.FirstOrDefault(t => t.TaskId == taskId);
            if (old is null || old.Status is not (QueueTaskStatus.Failed or QueueTaskStatus.Cancelled))
                return null;

            paths = old.SourcePaths;
            baseTitle = string.IsNullOrWhiteSpace(old.BaseTitle) ? old.Title : old.BaseTitle;
            ctx = old.TargetContext;
        }

        return EnqueuePaths(paths, baseTitle, ctx);
    }

    public int ResumeRecoveredTasks()
    {
        List<PersistedQueueItem> toEnqueue;
        lock (_sync)
        {
            toEnqueue = _recoveredTasks.ToList();
            _recoveredTasks.Clear();
        }

        int count = 0;
        foreach (var item in toEnqueue)
        {
            if (item.SourcePaths.Count == 0) continue;
            EnqueuePaths(item.SourcePaths, item.Title, item.TargetContext);
            count++;
        }

        if (count == 0)
        {
            lock (_sync)
                PersistUnfinishedQueueLocked();
        }

        return count;
    }

    public void DismissRecoveredTasks()
    {
        lock (_sync)
        {
            _recoveredTasks.Clear();
            PersistUnfinishedQueueLocked();
        }
    }

    public void Pause()
    {
        lock (_sync)
        {
            if (_isPaused) return;
            _isPaused = true;
            _pauseTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_activeTask is not null)
            {
                _activeTask.PauseStartedAtUtc ??= DateTime.UtcNow;
                if (_activeTask.Status == QueueTaskStatus.Running)
                    _activeTask.Status = QueueTaskStatus.Paused;
            }
        }
        BroadcastSnapshot(force: true);
    }

    public void Resume()
    {
        lock (_sync)
        {
            if (!_isPaused) return;
            _isPaused = false;
            if (_activeTask is not null)
            {
                if (_activeTask.PauseStartedAtUtc.HasValue)
                {
                    _activeTask.AccumulatedPausedSeconds += Math.Max(0, (DateTime.UtcNow - _activeTask.PauseStartedAtUtc.Value).TotalSeconds);
                    _activeTask.PauseStartedAtUtc = null;
                }
                if (_activeTask.Status == QueueTaskStatus.Paused)
                    _activeTask.Status = QueueTaskStatus.Running;
            }
            _pauseTcs.TrySetResult(true);
        }
        BroadcastSnapshot(force: true);
    }

    public void CancelTask(Guid taskId)
    {
        lock (_sync)
        {
            var target = _allTasks.FirstOrDefault(t => t.TaskId == taskId);
            if (target is null) return;

            if (target.Status == QueueTaskStatus.Queued)
            {
                target.Status = QueueTaskStatus.Cancelled;
                target.CompletedAtUtc = DateTime.UtcNow;
                target.ErrorMessage = "Đã hủy bởi người dùng.";
                target.Cts.Cancel();
            }
            else if (target.Status is QueueTaskStatus.Running or QueueTaskStatus.Paused or QueueTaskStatus.Validating)
            {
                // KHÔNG gọi _pauseTcs.TrySetResult(true) vì WaitIfPausedAsync.WaitAsync(ct) tự thoát khi ct bị hủy!
                // Giữ nguyên trạng thái _isPaused cho các tác vụ kế tiếp để tránh vòng lặp busy-spin 100% CPU.
                target.Cts.Cancel();
            }

            PersistUnfinishedQueueLocked();
        }

        BroadcastSnapshot(force: true);
    }

    public void ClearFinishedHistory()
    {
        lock (_sync)
        {
            _allTasks.RemoveAll(t =>
                t.Status is QueueTaskStatus.Completed or QueueTaskStatus.CompletedWithWarnings or QueueTaskStatus.Failed or QueueTaskStatus.Cancelled);
        }
        BroadcastSnapshot(force: true);
    }

    public ImportQueueSnapshot GetSnapshot()
    {
        lock (_sync)
        {
            int pending = _allTasks.Count(t => t.Status == QueueTaskStatus.Queued);
            return new ImportQueueSnapshot
            {
                Tasks = _allTasks.ToList(),
                ActiveTask = _activeTask,
                PendingCount = pending,
                IsPaused = _isPaused
            };
        }
    }

    private async Task WaitIfPausedAsync(CancellationToken ct)
    {
        while (_isPaused)
        {
            ct.ThrowIfCancellationRequested();
            Task waitTask;
            lock (_sync)
            {
                if (!_isPaused)
                    break;
                waitTask = _pauseTcs.Task;
            }
            await waitTask.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task WorkerLoopAsync()
    {
        try { Thread.CurrentThread.Priority = ThreadPriority.BelowNormal; } catch { }

        while (!_shutdownCts.IsCancellationRequested)
        {
            try
            {
                await _queueSignal.WaitAsync(_shutdownCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!_pendingQueue.TryDequeue(out var task))
                continue;

            if (task.Status == QueueTaskStatus.Cancelled || task.Cts.IsCancellationRequested)
                continue;

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, task.Cts.Token);
            var ct = linkedCts.Token;

            try
            {
                await WaitIfPausedAsync(ct).ConfigureAwait(false);

                lock (_sync)
                {
                    _activeTask = task;
                    task.StartedAtUtc = DateTime.UtcNow;
                    task.Status = QueueTaskStatus.Validating;
                    task.CurrentFileName = "Đang kiểm tra tệp và dung lượng...";
                    PersistUnfinishedQueueLocked();
                }
                BroadcastSnapshot(force: true);

                var speedWindow = new Queue<(long TickMs, long Bytes)>();
                long? transferStartedTickMs = null;

                var progress = new Progress<ImportProgressInfo>(p =>
                {
                    int deltaImported = 0;
                    int deltaDuplicates = 0;
                    lock (_sync)
                    {
                        task.ProcessedFiles = p.Processed;
                        task.TotalFiles = p.Total;
                        task.ProcessedBytes = p.ProcessedBytes;
                        if (p.TotalBytes > 0)
                            task.TotalBytes = p.TotalBytes;
                        task.CurrentFileName = p.CurrentItemName;

                        if (p.ImportedCount > task.ImportedFiles)
                        {
                            deltaImported = p.ImportedCount - task.ImportedFiles;
                            task.ImportedFiles = p.ImportedCount;
                        }
                        if (p.DuplicateCount > task.DuplicateFiles)
                        {
                            deltaDuplicates = p.DuplicateCount - task.DuplicateFiles;
                            task.DuplicateFiles = p.DuplicateCount;
                        }

                        if (task.ProcessedBytes > 0)
                        {
                            long nowMs = Environment.TickCount64;
                            transferStartedTickMs ??= nowMs;
                            speedWindow.Enqueue((nowMs, task.ProcessedBytes));
                            while (speedWindow.Count > 2 && nowMs - speedWindow.Peek().TickMs > 5000)
                                speedWindow.Dequeue();

                            double speed = 0;
                            if (speedWindow.Count >= 2)
                            {
                                var oldest = speedWindow.Peek();
                                double winSec = (nowMs - oldest.TickMs) / 1000.0;
                                long winBytes = task.ProcessedBytes - oldest.Bytes;
                                if (winSec >= 0.35 && winBytes > 0)
                                    speed = winBytes / winSec;
                            }

                            if (speed <= 0 && task.StartedAtUtc.HasValue)
                            {
                                double elapsed = (DateTime.UtcNow - task.StartedAtUtc.Value).TotalSeconds - task.AccumulatedPausedSeconds;
                                if (elapsed > 0.25)
                                    speed = task.ProcessedBytes / elapsed;
                            }

                            if (speed > 0)
                            {
                                task.BytesPerSecond = speed;
                                long remaining = Math.Max(0, task.TotalBytes - task.ProcessedBytes);
                                task.EstimatedRemaining = speed > 1024 ? TimeSpan.FromSeconds(remaining / speed) : null;
                            }
                        }

                        if (task.Status == QueueTaskStatus.Validating)
                            task.Status = _isPaused ? QueueTaskStatus.Paused : QueueTaskStatus.Running;
                    }

                    if (deltaImported > 0 || deltaDuplicates > 0)
                        TaskProgressDelta?.Invoke(task, deltaImported, deltaDuplicates);

                    BroadcastSnapshot(force: false);
                });

                lock (_sync)
                {
                    task.Status = _isPaused ? QueueTaskStatus.Paused : QueueTaskStatus.Running;
                }
                BroadcastSnapshot(force: true);

                var report = await _importService.ImportDroppedPathsAsync(
                    task.SourcePaths,
                    progress: progress,
                    waitIfPausedAsync: WaitIfPausedAsync,
                    targetContext: task.TargetContext,
                    ct: ct).ConfigureAwait(false);

                int finalDeltaImported = 0;
                int finalDeltaDuplicates = 0;
                lock (_sync)
                {
                    task.Report = report;
                    if (report.ImportedCount > task.ImportedFiles)
                    {
                        finalDeltaImported = report.ImportedCount - task.ImportedFiles;
                        task.ImportedFiles = report.ImportedCount;
                    }
                    if (report.DuplicatePendingCount > task.DuplicateFiles)
                    {
                        finalDeltaDuplicates = report.DuplicatePendingCount - task.DuplicateFiles;
                        task.DuplicateFiles = report.DuplicatePendingCount;
                    }
                    task.CompletedAtUtc = DateTime.UtcNow;
                    task.CurrentFileName = string.Empty;
                    task.EstimatedRemaining = TimeSpan.Zero;
                    if (task.TotalBytes > 0)
                        task.ProcessedBytes = task.TotalBytes;
                    task.Status = report.FailedCount > 0
                        || report.RejectedInvalidCount > 0
                        || report.AmbiguousMetadataCount > 0
                        || report.MalformedMetadataCount > 0
                        || report.SkippedUnsupportedCount > 0
                        ? QueueTaskStatus.CompletedWithWarnings
                        : QueueTaskStatus.Completed;
                }

                if (finalDeltaImported > 0 || finalDeltaDuplicates > 0)
                    TaskProgressDelta?.Invoke(task, finalDeltaImported, finalDeltaDuplicates);
            }
            catch (OperationCanceledException)
            {
                // Nếu là shutdown app đột ngột, giữ nguyên bản ghi trên đĩa để lần mở sau hỏi tiếp tục!
                if (!_shutdownCts.IsCancellationRequested)
                {
                    lock (_sync)
                    {
                        task.Status = QueueTaskStatus.Cancelled;
                        task.CompletedAtUtc = DateTime.UtcNow;
                        task.ErrorMessage = "Đã hủy bởi người dùng.";
                    }
                }
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    task.Status = QueueTaskStatus.Failed;
                    task.CompletedAtUtc = DateTime.UtcNow;
                    task.ErrorMessage = ex.Message;
                }
            }
            finally
            {
                lock (_sync)
                {
                    _activeTask = null;
                    if (!_shutdownCts.IsCancellationRequested)
                        PersistUnfinishedQueueLocked();
                }

                if (_pendingQueue.IsEmpty)
                {
                    try { _connectionFactory.CheckpointAndFlush(truncate: false); } catch { }
                }

                BroadcastSnapshot(force: true);
                if (!_shutdownCts.IsCancellationRequested)
                    TaskFinished?.Invoke(task);
            }
        }
    }

    private void LoadRecoveredQueueState()
    {
        if (string.IsNullOrWhiteSpace(_queueStatePath) || !File.Exists(_queueStatePath))
            return;

        try
        {
            string json = File.ReadAllText(_queueStatePath);
            var items = JsonSerializer.Deserialize<List<PersistedQueueItem>>(json, JsonOptions);
            if (items is not null && items.Count > 0)
            {
                lock (_sync)
                {
                    _recoveredTasks.Clear();
                    _recoveredTasks.AddRange(items.Where(i => i.SourcePaths.Count > 0));
                }
            }
        }
        catch
        {
            // Bỏ qua file state hỏng
        }
    }

    private void PersistUnfinishedQueueLocked()
    {
        if (string.IsNullOrWhiteSpace(_queueStatePath))
            return;

        try
        {
            var unfinished = new List<PersistedQueueItem>();
            // Đảo ngược để giữ thứ tự FIFO gốc (cũ nhất ở đầu)
            for (int i = _allTasks.Count - 1; i >= 0; i--)
            {
                var t = _allTasks[i];
                if (t.Status is QueueTaskStatus.Queued or QueueTaskStatus.Validating or QueueTaskStatus.Running or QueueTaskStatus.Paused)
                {
                    unfinished.Add(new PersistedQueueItem
                    {
                        Title = string.IsNullOrWhiteSpace(t.BaseTitle) ? t.Title : t.BaseTitle,
                        SourcePaths = t.SourcePaths.ToList(),
                        TargetContext = t.TargetContext
                    });
                }
            }

            // Bảo toàn các mục recovered chưa được xử lý nếu người dùng chưa chọn Resume/Dismiss
            unfinished.AddRange(_recoveredTasks);

            if (unfinished.Count == 0)
            {
                if (File.Exists(_queueStatePath))
                    File.Delete(_queueStatePath);
                return;
            }

            string? dir = Path.GetDirectoryName(_queueStatePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tempPath = _queueStatePath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(unfinished, JsonOptions));
            File.Move(tempPath, _queueStatePath, overwrite: true);
        }
        catch
        {
            // Không để lỗi I/O phụ làm gián đoạn import
        }
    }

    private void BroadcastSnapshot(bool force)
    {
        long now = Environment.TickCount64;
        if (!force && now - Interlocked.Read(ref _lastProgressBroadcastTicks) < 120)
            return;

        Interlocked.Exchange(ref _lastProgressBroadcastTicks, now);
        QueueUpdated?.Invoke(GetSnapshot());
    }

    private static string ComputeSignature(List<string> paths, ImportTargetContext? ctx)
    {
        string joined = string.Join("|", paths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
        string ctxKey = ctx is null
            ? "lib"
            : $"{ctx.MarkAsLocked}:{ctx.MarkAsFavorite}:{ctx.TargetAlbumId}:{ctx.TargetAlbumName}:{ctx.MoveSourceOnSameVolume}";
        return $"{ctxKey}::{joined}";
    }

    private static string BuildDefaultTitle(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return "Đợt nhập rỗng";
        if (paths.Count == 1) return Path.GetFileName(paths[0].TrimEnd('\\', '/')) is { Length: > 0 } name ? name : paths[0];
        string first = Path.GetFileName(paths[0].TrimEnd('\\', '/'));
        return $"{first} (+{paths.Count - 1} mục)";
    }

    private static TaskCompletionSource<bool> CreateCompletedTcs()
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult(true);
        return tcs;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // Lưu lại các đợt đang dở/đang chờ TRƯỚC khi hủy worker để lần mở sau có thể tiếp tục!
        lock (_sync)
        {
            PersistUnfinishedQueueLocked();
        }

        _shutdownCts.Cancel();
        _pauseTcs.TrySetResult(true);
        try { _workerTask.Wait(TimeSpan.FromSeconds(3)); } catch { }
        _shutdownCts.Dispose();
        _queueSignal.Dispose();
    }
}
