using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using LocalVault.Core.Sync;
using Microsoft.AspNetCore.Http;

namespace LocalVault.App;

internal sealed partial class PhoneHost
{
    public record DeviceCapabilities(bool SupportsDownload, bool ReceiveAllowed, long? FreeBytes, DateTime UpdatedUtc);
    public record DownloadProgressReport(string JobId, int Done, int Count, long Received, long Total, double Speed, string? CurrentName);
    public readonly record struct DownloadLive(DateTime Seen, DownloadProgressReport Report);
    public record PreflightResult(HashSet<string> ExistingHashes, long? FreeBytes, bool ReceiveAllowed);
    public record OnlineDownloadDevice(Phone Phone, DeviceCapabilities Capabilities, bool UsbConnected, bool WifiConnected);

    sealed class PendingPreflight
    {
        public required string Id { get; init; }
        public required string DeviceId { get; init; }
        public required List<DownloadCandidate> Candidates { get; init; }
        public TaskCompletionSource<PreflightResult> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public ConcurrentDictionary<string, DeviceCapabilities> Capabilities { get; } = new();
    public ConcurrentDictionary<string, DownloadLive> DownloadActivity { get; } = new();
    readonly ConcurrentDictionary<string, PendingPreflight> pendingPreflights = new();
    readonly ConcurrentDictionary<string, CancellationTokenSource> downloadCancels = new();

    public OnlineDownloadDevice[] OnlineDownloadDevices()
    {
        var now = DateTime.UtcNow;
        var seen = new HashSet<string>();
        var list = new List<OnlineDownloadDevice>();

        foreach (var (id, cap) in Capabilities)
        {
            if (!cap.SupportsDownload) continue;
            if (!Activity.TryGetValue(id, out var live) || now - live.Seen >= TimeSpan.FromSeconds(12)) continue;
            var phone = Store.FindById(id);
            if (phone == null || phone.Revoked || !Store.HasLanToken(id)) continue;
            bool usb = AttachedUsb.Contains(id) && Store.IsUsbBound(id);
            seen.Add(id);
            list.Add(new OnlineDownloadDevice(phone, cap, UsbConnected: usb, WifiConnected: true));
        }

        foreach (var id in AttachedUsb)
        {
            if (seen.Contains(id) || !Store.IsUsbBound(id)) continue;
            var phone = Store.FindById(id);
            if (phone == null || phone.Revoked) continue;
            var cap = Capabilities.GetValueOrDefault(id) ?? new DeviceCapabilities(true, true, null, now);
            list.Add(new OnlineDownloadDevice(phone, cap, UsbConnected: true, WifiConnected: false));
        }

        return list.OrderBy(d => d.Phone.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public bool HasOnlineDownloadDevice()
    {
        var now = DateTime.UtcNow;
        foreach (var (id, cap) in Capabilities)
        {
            if (!cap.SupportsDownload) continue;
            if (!Activity.TryGetValue(id, out var live) || now - live.Seen >= TimeSpan.FromSeconds(12)) continue;
            var phone = Store.FindById(id);
            if (phone != null && !phone.Revoked && Store.HasLanToken(id)) return true;
        }
        foreach (var id in AttachedUsb)
        {
            if (!Store.IsUsbBound(id)) continue;
            var phone = Store.FindById(id);
            if (phone != null && !phone.Revoked) return true;
        }
        return false;
    }

    public async Task<PreflightResult> RequestPreflightAsync(
        string deviceId,
        List<DownloadCandidate> candidates,
        CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        var req = new PendingPreflight { Id = id, DeviceId = deviceId, Candidates = candidates };
        if (pendingPreflights.TryRemove(deviceId, out var prev))
            prev.Completion.TrySetCanceled();
        pendingPreflights[deviceId] = req;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token, stop.Token);
        using var reg = linked.Token.Register(() =>
        {
            if (pendingPreflights.TryGetValue(deviceId, out var cur) && cur.Id == id)
                pendingPreflights.TryRemove(deviceId, out _);
            if (timeout.IsCancellationRequested)
                req.Completion.TrySetException(new TimeoutException("Hết thời gian đối chiếu với điện thoại. Kiểm tra kết nối Wi-Fi và thử lại."));
            else
                req.Completion.TrySetCanceled(linked.Token);
        });
        return await req.Completion.Task;
    }

    public void CancelDownloadStream(string jobId)
    {
        if (downloadCancels.TryRemove(jobId, out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
    }

    void DisconnectDownloads(string deviceId)
    {
        Capabilities.TryRemove(deviceId, out _);
        DownloadActivity.TryRemove(deviceId, out _);
        CancelUsbDownload(deviceId);
        if (pendingPreflights.TryRemove(deviceId, out var pre))
            pre.Completion.TrySetException(new IOException("Thiết bị đã ngắt kết nối."));
        foreach (var job in Store.ListDownloadJobs(includeDismissed: true).Where(j => j.DeviceId == deviceId))
            CancelDownloadStream(job.Id);
    }

    void UpdateDeviceCapabilities(string deviceId, bool supportsDownload, bool receiveAllowed, long? freeBytes, DownloadProgressReport? progress)
    {
        if (supportsDownload || Capabilities.ContainsKey(deviceId))
            Capabilities[deviceId] = new DeviceCapabilities(supportsDownload, receiveAllowed, freeBytes, DateTime.UtcNow);
        if (progress != null)
            DownloadActivity[deviceId] = new DownloadLive(DateTime.UtcNow, progress);
        else if (DownloadActivity.TryGetValue(deviceId, out var cur) && DateTime.UtcNow - cur.Seen > TimeSpan.FromSeconds(8))
            DownloadActivity.TryRemove(deviceId, out _);
    }

    string? PendingPreflightId(string deviceId) =>
        pendingPreflights.TryGetValue(deviceId, out var req) ? req.Id : null;

    object? BuildDownloadConfigSummary(string deviceId)
    {
        var job = Store.GetActiveDownloadJobForDevice(deviceId);
        if (job == null) return null;
        return new
        {
            id = job.Id,
            status = job.Status,
            source = job.Source,
            totalItems = job.TotalItems,
            totalBytes = job.TotalBytes,
            completedItems = job.CompletedItems,
            skippedItems = job.SkippedItems,
            failedItems = job.FailedItems,
            pendingItems = job.PendingItems,
            completedBytes = job.CompletedBytes,
            lastError = job.LastError,
            forceRedownload = job.ForceRedownload
        };
    }

    record PreflightPollRequest(string PreflightId);
    record PreflightResultRequest(string PreflightId, string[]? ExistingHashes, long? FreeBytes, bool ReceiveAllowed);
    record DownloadFileRequest(string JobId, int Seq);
    record DownloadAckRequest(
        string JobId,
        int Seq,
        string State,
        string? AndroidUri,
        string? AndroidMediaId,
        string? RelativePath,
        string? FileName,
        long Size,
        long Modified,
        string? Error);
    record DownloadControlRequest(string JobId, string Action);

    object HandleDownloadJsonEndpoint(Phone p, string path, JsonDocument body)
    {
        switch (path)
        {
            case "/download/preflight/poll":
            {
                var q = body.Deserialize<PreflightPollRequest>(JsonSerializerOptions.Web)!;
                if (!pendingPreflights.TryGetValue(p.Id, out var req) || req.Id != q.PreflightId)
                    return new { active = false };
                return new
                {
                    active = true,
                    preflightId = req.Id,
                    items = req.Candidates.Select(c => new { sha256 = c.Sha256, size = c.FileSize }).ToArray()
                };
            }
            case "/download/preflight/result":
            {
                var q = body.Deserialize<PreflightResultRequest>(JsonSerializerOptions.Web)!;
                UpdateDeviceCapabilities(p.Id, true, q.ReceiveAllowed, q.FreeBytes, null);
                if (pendingPreflights.TryGetValue(p.Id, out var req) && req.Id == q.PreflightId)
                {
                    pendingPreflights.TryRemove(p.Id, out _);
                    var set = new HashSet<string>(q.ExistingHashes ?? [], StringComparer.OrdinalIgnoreCase);
                    req.Completion.TrySetResult(new PreflightResult(set, q.FreeBytes, q.ReceiveAllowed));
                }
                return new { ok = true };
            }
            case "/download/job":
            {
                var job = Store.GetActiveDownloadJobForDevice(p.Id);
                if (job == null) return new { hasJob = false };
                var items = job.Status is "queued" or "running"
                    ? Store.GetDownloadJobItems(job.Id, "pending", 50)
                    : [];
                return new
                {
                    hasJob = true,
                    job = new
                    {
                        id = job.Id,
                        status = job.Status,
                        source = job.Source,
                        totalItems = job.TotalItems,
                        totalBytes = job.TotalBytes,
                        completedItems = job.CompletedItems,
                        skippedItems = job.SkippedItems,
                        failedItems = job.FailedItems,
                        pendingItems = job.PendingItems,
                        completedBytes = job.CompletedBytes,
                        lastError = job.LastError,
                        forceRedownload = job.ForceRedownload
                    },
                    items = items.Select(i => new
                    {
                        seq = i.Seq,
                        mediaId = i.MediaId,
                        sha256 = i.Sha256,
                        name = i.Name,
                        size = i.Size,
                        mediaType = (int)i.MediaType,
                        dateTakenMs = i.DateTakenMs,
                        isCompanion = i.CompanionOfMediaId.HasValue
                    }).ToArray()
                };
            }
            case "/download/ack":
            {
                var q = body.Deserialize<DownloadAckRequest>(JsonSerializerOptions.Web)!;
                var updated = Store.RecordDownloadAck(
                    p, q.JobId, q.Seq, q.State, q.AndroidUri, q.AndroidMediaId,
                    q.RelativePath, q.FileName, q.Size, q.Modified, q.Error);
                if (updated.Status is "completed" or "completed_with_errors" or "cancelled" or "revoked")
                    DownloadActivity.TryRemove(p.Id, out _);
                return new
                {
                    ok = true,
                    status = updated.Status,
                    completedItems = updated.CompletedItems,
                    skippedItems = updated.SkippedItems,
                    failedItems = updated.FailedItems,
                    pendingItems = updated.PendingItems
                };
            }
            case "/download/control":
            {
                var q = body.Deserialize<DownloadControlRequest>(JsonSerializerOptions.Web)!;
                DownloadJobSummary? updated = q.Action switch
                {
                    "pause" => Store.PauseDownloadJob(q.JobId, p.Id),
                    "resume" => Store.ResumeDownloadJob(q.JobId, p.Id),
                    "cancel" => Store.CancelDownloadJob(q.JobId, p.Id),
                    "retry" => Store.RetryFailedDownloadItems(q.JobId, p.Id),
                    _ => throw new InvalidDataException("Hành động không hợp lệ.")
                };
                if (q.Action is "pause" or "cancel")
                {
                    CancelDownloadStream(q.JobId);
                    DownloadActivity.TryRemove(p.Id, out _);
                }
                return new { ok = updated != null, status = updated?.Status ?? "none" };
            }
            default:
                throw new InvalidDataException();
        }
    }

    async Task StreamDownloadFileAsync(HttpContext context, Phone p, JsonDocument body, CancellationToken ct)
    {
        var q = body.Deserialize<DownloadFileRequest>(JsonSerializerOptions.Web)
            ?? throw new InvalidDataException();
        AuthorizedDownload authorized;
        CancellationToken jobToken;
        await gate.WaitAsync(ct);
        try
        {
            authorized = Store.AuthorizeDownloadFile(p, q.JobId, q.Seq);
            var jobCts = downloadCancels.GetOrAdd(q.JobId, _ => new CancellationTokenSource());
            if (jobCts.IsCancellationRequested)
            {
                downloadCancels.TryRemove(q.JobId, out _);
                jobCts = downloadCancels.GetOrAdd(q.JobId, _ => new CancellationTokenSource());
            }
            jobToken = jobCts.Token;
        }
        finally
        {
            gate.Release();
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, jobToken);
        context.Response.StatusCode = 200;
        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength = authorized.Item.Size;
        context.Response.Headers["X-Sha256"] = authorized.Item.Sha256;
        context.Response.Headers["X-File-Name"] = Uri.EscapeDataString(authorized.Item.Name);

        await using var fs = new FileStream(
            authorized.FullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            256 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[256 * 1024];
        long remaining = authorized.Item.Size;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = await fs.ReadAsync(buffer.AsMemory(0, toRead), linked.Token);
            if (read == 0) break;
            await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), linked.Token);
            remaining -= read;
            Activity[p.Id] = Activity.TryGetValue(p.Id, out var prior)
                ? prior with { Seen = DateTime.UtcNow }
                : new(DateTime.UtcNow, "Đang gửi tệp");
        }
        await context.Response.Body.FlushAsync(linked.Token);
    }
}
