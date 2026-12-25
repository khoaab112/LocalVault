using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Threading;
using LocalVault.Core.Sync;
using LocalVault.Wpd;

namespace LocalVault.App;

internal sealed partial class PhoneHost
{
    readonly ConcurrentDictionary<string, byte> usbDownloadRunning = new();
    readonly ConcurrentDictionary<string, CancellationTokenSource> usbDownloadCancels = new();
    readonly ConcurrentDictionary<string, HashSet<string>> usbSentItems = new();
    public bool UsbDownloadRunning(string id) => usbDownloadRunning.ContainsKey(id);

    public void CancelUsbDownload(string deviceId)
    {
        if (usbDownloadCancels.TryRemove(deviceId, out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
        usbSentItems.TryRemove(deviceId, out _);
    }

    public void RequestUsbDownload(string deviceId)
    {
        if (stop.IsCancellationRequested || !PreferUsb(deviceId) || !Store.IsUsbBound(deviceId)) return;
        var job = Store.GetActiveDownloadJobForDevice(deviceId);
        if (job == null || job.Status is not ("queued" or "running")) return;
        if (!usbDownloadRunning.TryAdd(deviceId, 1)) return;

        usbDispatcher.Value.BeginInvoke(DispatcherPriority.Normal, () => RunUsbDownloadLoop(deviceId));
    }

    public void CheckUsbDownloads()
    {
        if (stop.IsCancellationRequested || AttachedUsb.IsEmpty) return;
        foreach (var deviceId in AttachedUsb)
        {
            if (!PreferUsb(deviceId) || !Store.IsUsbBound(deviceId)) continue;
            var job = Store.GetActiveDownloadJobForDevice(deviceId);
            if (job != null && job.Status is "queued" or "running")
                RequestUsbDownload(deviceId);
        }
    }

    async void RunUsbDownloadLoop(string deviceId)
    {
        var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        usbDownloadCancels[deviceId] = cancel;
        var ct = cancel.Token;
        var sentSet = usbSentItems.GetOrAdd(deviceId, _ => new HashSet<string>());

        try
        {
            using var shell = new PortableShellDemo(Path.Combine(vault.Paths.StagingDirectory, "usb-download"));
            var stagingDir = Directory.CreateDirectory(Path.Combine(vault.Paths.StagingDirectory, "usb-dl-manifests"));

            while (!ct.IsCancellationRequested && PreferUsb(deviceId) && Store.IsUsbBound(deviceId))
            {
                var job = Store.GetActiveDownloadJobForDevice(deviceId);
                if (job == null || job.Status is not ("queued" or "running")) break;

                // Wait briefly if USB backup is currently using the MTP channel
                if (running.ContainsKey(deviceId))
                {
                    await Task.Delay(500, ct);
                    continue;
                }

                var candidates = shell.FindDescriptors(ct, verifyTimestamp: raw => UsbLinkDescriptor.Verify(raw).PublishedAt);
                try
                {
                    PortableShellDemo.Candidate? matched = null;
                    UsbLinkDescriptor? descriptor = null;
                    foreach (var c in candidates)
                    {
                        var boundId = Store.ConnectedUsbProfile(c.Locator);
                        if (boundId != deviceId) continue;
                        var data = await shell.ReadBytesAsync(c.DescriptorItem, PortableShellDemo.GetSize(c.DescriptorItem), ct);
                        var d = OpenCatalog(deviceId, c.Locator, data);
                        if (d.ProgressMailbox && Store.MatchesUsbBinding(deviceId, c.Locator, d))
                        {
                            matched = c;
                            descriptor = d;
                            break;
                        }
                    }

                    if (matched == null || descriptor == null)
                    {
                        await Task.Delay(1200, ct);
                        continue;
                    }

                    // 1. Read any USB ACKs written by Android in Download/LocalVault/
                    await ProcessUsbDownloadAcksAsync(shell, matched, deviceId, sentSet, ct);

                    // Reload job after processing ACKs
                    job = Store.GetActiveDownloadJobForDevice(deviceId);
                    if (job == null || job.Status is not ("queued" or "running")) break;

                    // 2. Check how many lv-dl-*.bin files are still waiting on phone to avoid flooding staging
                    var children = PortableShellDemo.ListChildren(matched.ContainerFolder);
                    int inFlightOnPhone = children.Count(e => e.Name.StartsWith("lv-dl-", StringComparison.Ordinal) && e.Name.EndsWith(".bin", StringComparison.Ordinal));
                    if (inFlightOnPhone >= 2)
                    {
                        await Task.Delay(700, ct);
                        continue;
                    }

                    // 3. Pick next pending item not yet sent over USB
                    var pendingItems = Store.GetDownloadJobItems(job.Id, "pending", 20);
                    var next = pendingItems.FirstOrDefault(i => !sentSet.Contains($"{i.JobId}:{i.Seq}"));
                    if (next == null)
                    {
                        // All pending items have been pushed; wait for Android ACKs
                        await Task.Delay(700, ct);
                        continue;
                    }

                    // 4. Authorize & validate item on PC before sending
                    AuthorizedDownload authorized;
                    Phone phone;
                    await gate.WaitAsync(ct);
                    try
                    {
                        phone = Store.Get(deviceId);
                        authorized = Store.AuthorizeDownloadFile(phone, job.Id, next.Seq);
                    }
                    finally
                    {
                        gate.Release();
                    }

                    string binName = $"lv-dl-{job.Id}-{next.Seq}.bin";
                    string manifestName = $"lv-dl-{job.Id}-{next.Seq}.json";

                    var startedTick = Environment.TickCount64;
                    DownloadActivity[deviceId] = new DownloadLive(
                        DateTime.UtcNow,
                        new DownloadProgressReport(
                            job.Id,
                            job.CompletedItems + job.SkippedItems,
                            job.TotalItems,
                            job.CompletedBytes,
                            job.TotalBytes,
                            0,
                            $"USB · {next.Name}"));

                    // Send binary payload directly from vault file (zero extra PC disk copy!)
                    PortableShellDemo.SendDownloadFile(matched.ContainerFolder, authorized.FullPath, binName);

                    long elapsedMs = Math.Max(1, Environment.TickCount64 - startedTick);
                    double speed = next.Size * 1000d / elapsedMs;

                    // Sign and send manifest AFTER binary file finishes transferring (atomic handoff!)
                    var key = ProgressKey();
                    var payload = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        jobId = job.Id,
                        seq = next.Seq,
                        sha256 = next.Sha256,
                        name = next.Name,
                        size = next.Size,
                        mediaType = (int)next.MediaType,
                        dateTakenMs = next.DateTakenMs,
                        forceRedownload = job.ForceRedownload,
                        totalItems = job.TotalItems,
                        totalBytes = job.TotalBytes,
                        completedItems = job.CompletedItems + job.SkippedItems,
                        completedBytes = job.CompletedBytes,
                        binName,
                        manifestName,
                        session = descriptor.Session,
                        installation = descriptor.Installation
                    }, JsonSerializerOptions.Web);

                    var envelope = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        payload,
                        publicKey = key.ExportSubjectPublicKeyInfo(),
                        signature = key.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)
                    });

                    var localManifest = Path.Combine(stagingDir.FullName, manifestName);
                    try
                    {
                        File.WriteAllBytes(localManifest, envelope);
                        PortableShellDemo.SendDownloadFile(matched.ContainerFolder, localManifest, manifestName);
                    }
                    finally
                    {
                        try { File.Delete(localManifest); } catch { }
                    }

                    sentSet.Add($"{job.Id}:{next.Seq}");
                    DownloadActivity[deviceId] = new DownloadLive(
                        DateTime.UtcNow,
                        new DownloadProgressReport(
                            job.Id,
                            job.CompletedItems + job.SkippedItems,
                            job.TotalItems,
                            Math.Min(job.TotalBytes, job.CompletedBytes + next.Size),
                            job.TotalBytes,
                            speed,
                            $"USB · {next.Name}"));
                }
                finally
                {
                    foreach (var c in candidates) PortableShellDemo.ReleaseCandidate(c);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"USB download error: {ex.Message}");
        }
        finally
        {
            usbDownloadRunning.TryRemove(deviceId, out _);
            if (usbDownloadCancels.TryRemove(deviceId, out var c)) c.Dispose();
        }
    }

    async Task ProcessUsbDownloadAcksAsync(
        PortableShellDemo shell,
        PortableShellDemo.Candidate matched,
        string deviceId,
        HashSet<string> sentSet,
        CancellationToken ct)
    {
        var entries = PortableShellDemo.EnumerateEntries(matched.ContainerFolder);
        try
        {
            foreach (var entry in entries)
            {
                if (entry.IsFolder) continue;
                if (!entry.Name.StartsWith("lv-dl-ack-", StringComparison.Ordinal) ||
                    !entry.Name.EndsWith(".json", StringComparison.Ordinal)) continue;
                try
                {
                    long sz = PortableShellDemo.GetSize(entry.ShellItem);
                    if (sz is <= 0 or > 65536) continue;
                    var bytes = await shell.ReadUsbAckBytesAsync(entry.ShellItem, sz, ct);
                    using var doc = JsonDocument.Parse(bytes);
                    var ack = doc.Deserialize<DownloadAckRequest>(JsonSerializerOptions.Web);
                    if (ack == null || string.IsNullOrEmpty(ack.JobId)) continue;

                    await gate.WaitAsync(ct);
                    try
                    {
                        var phone = Store.Get(deviceId);
                        var updated = Store.RecordDownloadAck(
                            phone, ack.JobId, ack.Seq, ack.State,
                            ack.AndroidUri, ack.AndroidMediaId, ack.RelativePath,
                            ack.FileName, ack.Size, ack.Modified, ack.Error);
                        sentSet.Remove($"{ack.JobId}:{ack.Seq}");
                        if (updated.Status is "completed" or "completed_with_errors" or "cancelled" or "revoked")
                            DownloadActivity.TryRemove(deviceId, out _);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }
                catch { /* ignore partial/stale ack */ }
            }
        }
        finally
        {
            foreach (var e in entries)
                if (e.ShellItem != null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(e.ShellItem);
        }
    }
}
