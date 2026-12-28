using System.IO;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows.Threading;
using LocalVault.Core.Sync;
using LocalVault.Wpd;

namespace LocalVault.App;

internal sealed partial class PhoneHost
{
    // Shell COM objects must stay in one STA across awaits, away from the WPF window.
    readonly Lazy<Dispatcher> usbDispatcher = new(() =>
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            ready.SetResult(Dispatcher.CurrentDispatcher);
            Dispatcher.Run();
        }) { IsBackground = true, Name = "LocalVault USB" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task.GetAwaiter().GetResult();
    });
    readonly ConcurrentDictionary<string,(int Revision,long Started)> pauseRequests=new();
    readonly ConcurrentDictionary<string,int> unchangedAt=new();

    public bool ConfirmingPause(Phone p)
    {
        if (!p.Paused || !pauseRequests.TryGetValue(p.Id,out var request)) return false;
        return Environment.TickCount64-request.Started<15000 &&
            (AttachedUsb.Contains(p.Id) || Activity.TryGetValue(p.Id,out var live) &&
                DateTime.UtcNow-live.Seen<TimeSpan.FromSeconds(12));
    }

    void ConfirmPause(string id,int revision)
    {
        if(pauseRequests.TryGetValue(id,out var request) && revision>=request.Revision)
            pauseRequests.TryRemove(new KeyValuePair<string,(int,long)>(id,request));
    }

    public BackupState BackupMode(Phone p,bool busy)
    {
        var state=p.State(busy);
        return state==BackupState.Complete && unchangedAt.GetValueOrDefault(p.Id)==p.Revision
            ? BackupState.Unchanged : state;
    }

    readonly ConcurrentDictionary<string,byte> running = new();
    readonly ConcurrentDictionary<string,long> starting = new();
    readonly ConcurrentDictionary<string,long> resumingLan = new();
    readonly ConcurrentDictionary<string,bool> pending = new();
    public readonly ConcurrentDictionary<string,string> UsbStatus = new();
    public bool UsbRunning(string id) => running.ContainsKey(id) || starting.ContainsKey(id);
    public bool ResumingLan(string id) => resumingLan.TryGetValue(id, out var t) && Environment.TickCount64 - t < 4500;
    public bool HasUsbWork => !running.IsEmpty || !starting.IsEmpty;

    void ShutdownUsb()
    {
        foreach (var cancel in usbCopies.Values)
            try { cancel.Cancel(); } catch (ObjectDisposedException) { }

        if (!usbDispatcher.IsValueCreated) return;
        var dispatcher = usbDispatcher.Value;
        var done = new ManualResetEventSlim(false);
        try
        {
            dispatcher.BeginInvoke(async () =>
            {
                try
                {
                    long deadline = Environment.TickCount64 + 5000;
                    while ((checkingControl || HasUsbWork || probing != 0) && Environment.TickCount64 < deadline)
                        await Task.Delay(50);
                    foreach (var port in Ports.Keys) Drop(port);
                    progressKey?.Dispose();
                    progressKey = null;
                }
                finally
                {
                    try { dispatcher.InvokeShutdown(); } catch { }
                    done.Set();
                }
            });
            done.Wait(TimeSpan.FromSeconds(6));
        }
        catch { }
        finally
        {
            done.Dispose();
        }
    }

    ECDsa? progressKey;

    ECDsa ProgressKey()
    {
        if (progressKey != null) return progressKey;
        var path = Path.Combine(vault.Paths.DataDirectory, "usb-progress.key");
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        if (File.Exists(path))
        {
            try
            {
                key.ImportPkcs8PrivateKey(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser), out _);
            }
            catch (CryptographicException ex)
            {
                key.Dispose();
                throw new CryptographicException(
                    "Khóa phiên USB (usb-progress.key) được bảo vệ bởi tài khoản Windows trên máy tính khác. Đã giữ nguyên khóa cũ để không mất liên kết trên máy chính.",
                    ex);
            }
        }
        else
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(ProtectedData.Protect(key.ExportPkcs8PrivateKey(),null,DataProtectionScope.CurrentUser));
        }
        return progressKey = key;
    }

    // Optional, create-only status snapshots. Never write media, names, paths or LAN secrets.
    bool PublishProgress(PortableShellDemo.Candidate candidate, UsbLinkDescriptor descriptor,
        string state, Transfer progress)
    {
        if (!descriptor.ProgressMailbox || stop.IsCancellationRequested) return false;
        try
        {
            const string prefix = "lv-progress-";
            var entries = PortableShellDemo.ListChildren(candidate.ContainerFolder);
            if (entries.Count >= 256 || entries.Count(e => e.Name.StartsWith(prefix)) >= 24)
            {
                Error="USB · Hãy mở LocalVault Sync để nhận cấu hình.";
                return false;
            }
            var key = ProgressKey();
            var name = prefix + Guid.NewGuid().ToString("N") + ".json";
            var phone = Store.FindDevice(descriptor.DeviceKey);
            if (phone == null || !Authorized(phone.Id,candidate.Locator) || !Store.MatchesUsbBinding(phone.Id,candidate.Locator,descriptor)) return false;
            var selected = phone.Albums.Where(a => a.Selected).Select(a => a.Id).ToHashSet();
            var flags = new byte[(descriptor.Catalog.Length+7)/8];
            for (int i=0;i<descriptor.Catalog.Length;i++)
                if (selected.Contains(descriptor.Catalog[i].Id)) flags[i/8] |= (byte)(1 << (i%8));
            var unmatched = phone.Albums.Where(a=>a.Status=="Cần đối chiếu lại").Select(a=>a.Id).ToHashSet();
            var counts = Store.Remaining(phone);
            var pendingCounts = descriptor.Catalog.Select(a => counts.TryGetValue(a.Id,out var n)
                ? n.Estimated ? ~n.Count : n.Count : ~a.Count).ToArray();
            var payload = JsonSerializer.SerializeToUtf8Bytes(new {
                pendingCounts, backupState=BackupMode(phone,state=="running").ToString(),
                mismatches=descriptor.Catalog.Select((a,i)=>(a.Id,i)).Where(x=>unmatched.Contains(x.Id)).Select(x=>x.i).ToArray(),
                descriptor.CatalogId, phone.Revision, phone.Paused, flags,
                ack=Store.GetUsbControlSequence(phone.Id,descriptor.Installation),
                album=usbAlbum.GetValueOrDefault(phone.Id,-1),
                name, session=descriptor.Session, installation = descriptor.Installation, state,
                time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), progress
            }, JsonSerializerOptions.Web);
            var envelope = JsonSerializer.SerializeToUtf8Bytes(new {
                payload, publicKey = key.ExportSubjectPublicKeyInfo(),
                signature = key.SignData(payload,HashAlgorithmName.SHA256,DSASignatureFormat.Rfc3279DerSequence)
            });
            var dir = Directory.CreateDirectory(Path.Combine(vault.Paths.StagingDirectory,"usb-status"));
            foreach (var old in dir.EnumerateFiles("lv-progress-*.json"))
                if (Guid.TryParseExact(Path.GetFileNameWithoutExtension(old.Name)[prefix.Length..],"N",out _) &&
                    old.LastWriteTimeUtc < DateTime.UtcNow.AddMinutes(-5)) old.Delete();
            var path = Path.Combine(dir.FullName,name);
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(envelope);
            PortableShellDemo.SendFile(candidate.ContainerFolder,path);
            if (Error != null && (Error.StartsWith("USB ·", StringComparison.Ordinal) ||
                Error.StartsWith("Không gửi được tiến độ USB", StringComparison.Ordinal)))
                Error = null;
            return true;
        }
        catch (Exception ex) { Error = $"Không gửi được tiến độ USB (0x{ex.HResult:X8})."; return false; }
    }

    readonly Dictionary<string,int> usbAlbum = new();
    readonly Dictionary<string,(string? Catalog,int Revision,long Ack,long Sent)> published = new();
    bool checkingControl;

    int configQueued;
    public async Task CheckUsbConfig()
    {
        if (stop.IsCancellationRequested || AttachedUsb.Count == 0 || HasUsbWork ||
            Interlocked.Exchange(ref configQueued,1) != 0) return;
        try { await usbDispatcher.Value.InvokeAsync(CheckConfigOnUsbThread, DispatcherPriority.Background).Task.Unwrap(); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { Volatile.Write(ref configQueued,0); }
    }

    async Task CheckConfigOnUsbThread()
    {
        if (checkingControl || stop.IsCancellationRequested || AttachedUsb.Count == 0 || running.Count > 0) return;
        checkingControl = true;
        try
        {
            using var shell = new PortableShellDemo(Path.Combine(vault.Paths.StagingDirectory,"usb-config"));
            var candidates = shell.FindDescriptors(stop.Token, verifyTimestamp: raw => UsbLinkDescriptor.Verify(raw).PublishedAt);
            try
            {
                foreach (var candidate in candidates)
                {
                    var id = Store.ConnectedUsbProfile(candidate.Locator);
                    if (id == null || !AttachedUsb.Contains(id)) continue;
                    var data = await shell.ReadBytesAsync(candidate.DescriptorItem,
                        PortableShellDemo.GetSize(candidate.DescriptorItem), stop.Token);
                    if (running.Count > 0 || stop.IsCancellationRequested) return;
                    var d = OpenCatalog(id,candidate.Locator,data);
                    if (!d.ProgressMailbox || d.CatalogId == null || !Store.MatchesUsbBinding(id,candidate.Locator,d)) continue;
                    bool resume = false;
                    await gate.WaitAsync(stop.Token);
                    try
                    {
                        var phone = Store.Get(id);
                        var ack = Store.GetUsbControlSequence(id,d.Installation);
                        var digest = Convert.ToHexStringLower(SHA256.HashData(ProgressKey().ExportSubjectPublicKeyInfo()));
                        if (d.TargetPc != null && d.TargetPc != digest) continue;
                        if (d.ControlSequence > ack && d.TargetPc == digest && d.CanApply(phone.Revision,ack))
                        {
                            phone = Store.ApplyUsbControl(id,d);
                            ack = d.ControlSequence;
                            resume = !phone.Paused && phone.Albums.Any(a => a.Selected);
                            Store.Log(id,"USB · Đã nhận cấu hình từ điện thoại");
                        }
                        if (published.GetValueOrDefault(id).Catalog != d.CatalogId)
                            phone = Store.UpdateUsbCatalog(id,d);
                        var last = published.GetValueOrDefault(id);
                        if (last.Catalog == d.CatalogId && last.Revision == phone.Revision && last.Ack == ack &&
                            Environment.TickCount64-last.Sent < 30000 && !resume) continue;
                    }
                    finally { gate.Release(); }
                    if (PublishProgress(candidate,d,"config",new Transfer(0,0,0,0,0)))
                        published[id]=(d.CatalogId,Store.Get(id).Revision,Store.GetUsbControlSequence(id,d.Installation),Environment.TickCount64);
                    if (resume) RequestUsb(id);
                }
            }
            finally { foreach (var item in candidates) PortableShellDemo.ReleaseCandidate(item); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine($"USB config 0x{ex.HResult:X8}"); }
        finally { checkingControl=false; }
    }

    public void TogglePause(Phone p)
    {
        if (p.Revoked || ConfirmingPause(p)) return;
        var next = Store.Save(p with { Paused = !p.Paused });
        Store.Log(p.Id,next.Paused ? "Đã tạm dừng" : "Đã tiếp tục");
        if (!next.Paused)
        {
            pauseRequests.TryRemove(p.Id,out _);
            unchangedAt.TryRemove(p.Id,out _);
            if (PreferUsb(p.Id)) RequestUsb(p.Id);
            else if (Activity.TryGetValue(p.Id, out var live) && DateTime.UtcNow - live.Seen < TimeSpan.FromSeconds(12))
                resumingLan[p.Id] = Environment.TickCount64;
        }
        else
        {
            resumingLan.TryRemove(p.Id,out _);
            starting.TryRemove(p.Id,out _);
            pauseRequests[p.Id]=(next.Revision,Environment.TickCount64);
            pending.TryRemove(p.Id,out _);
            UsbStatus.TryRemove(p.Id,out _);
            if(usbCopies.TryGetValue(p.Id,out var cancel))
                try { cancel.Cancel(); } catch(ObjectDisposedException) { }
            _=CheckUsbConfig();
        }
    }

    public void ReimportDeleted(string id)
    {
        var next=Store.AllowReimport(id);
        UsbStatus.TryRemove(id,out _);
        Store.Log(id,"Đã yêu cầu sao lưu lại tệp đã xóa vĩnh viễn trong các thư mục đã chọn");
        if(!next.Paused)RequestUsb(id,verify:true);
    }

    public void RequestUsb(string id, bool verify = false)
    {
        if (!PreferUsb(id) || stop.IsCancellationRequested) return;
        var phone = Store.Get(id);
        if (!phone.Paused && !phone.Revoked && phone.Albums.Any(a => a.Selected))
        {
            starting[id] = Environment.TickCount64;
            UsbStatus.TryAdd(id, "USB · Đang bắt đầu sao lưu…");
        }
        usbDispatcher.Value.BeginInvoke(DispatcherPriority.Normal, () => StartUsbRequest(id, verify));
    }

    async void StartUsbRequest(string id, bool verify)
    {
        if (!PreferUsb(id) || stop.IsCancellationRequested)
        {
            starting.TryRemove(id, out _);
            UsbStatus.TryRemove(id, out _);
            return;
        }
        UsbStatus[id] = "USB · Đang chuẩn bị sao lưu…";
        if (!running.TryAdd(id,0))
        {
            starting.TryRemove(id, out _);
            pending[id] = verify || pending.GetValueOrDefault(id);
            return;
        }
        starting.TryRemove(id, out _);
        try
        {
            while (checkingControl) await Task.Delay(25,stop.Token);
            do
            {
                var phone = Store.Get(id);
                if (!PreferUsb(id) || phone.Paused || phone.Revoked || !phone.Albums.Any(a => a.Selected))
                { UsbStatus.TryRemove(id,out _); return; }
                UsbStatus[id] = "USB · Đang đối chiếu thư mục…";
                await BackupAlbums(id,verify);
            } while (!stop.IsCancellationRequested && pending.TryRemove(id,out verify));
        }
        catch (Exception ex) when (!stop.IsCancellationRequested)
        {
            if(Store.Get(id).Paused || !PreferUsb(id))return;
            UsbStatus[id] = "USB · " + ex.Message;
            try { Store.Log(id,"USB · Không thể tiếp tục sao lưu",true); } catch (Exception logError) { System.Diagnostics.Debug.WriteLine(logError.GetType().Name); }
        }
        catch (Exception) when (stop.IsCancellationRequested) { }
        finally { starting.TryRemove(id,out _); running.TryRemove(id,out _); pending.TryRemove(id,out _); if (!PreferUsb(id)) UsbStatus.TryRemove(id,out _); }
    }

    async Task BackupAlbums(string id, bool verify)
    {
        using var shell = new PortableShellDemo(Path.Combine(vault.Paths.StagingDirectory,"mtp"));
        var candidates = shell.FindDescriptors(stop.Token);
        object? activeFolder = null;
        object[] activeItems = [];
        try
        {
            var candidate = candidates.SingleOrDefault(c => Store.ConnectedUsbProfile(c.Locator) == id)
                ?? throw new IOException("Mở khóa điện thoại và chọn Truyền tệp.");
            var size = PortableShellDemo.GetSize(candidate.DescriptorItem);
            var bytes = await shell.ReadBytesAsync(candidate.DescriptorItem,size,stop.Token);
            var descriptor = OpenCatalog(id,candidate.Locator,bytes);
            var profile = Store.Get(id);
            if (profile.Paused || profile.Revoked) return;
            var selected = profile.Albums.Where(a => a.Selected).ToArray();
            if (selected.Length == 0) return;
            long lastControl = Environment.TickCount64;
            async Task CheckEdits()
            {
                if (!descriptor.ProgressMailbox || Environment.TickCount64-lastControl < 2000) return;
                lastControl = Environment.TickCount64;
                var marker = PortableShellDemo.FindDescriptorFile(candidate.ContainerFolder, stop.Token, raw => UsbLinkDescriptor.Verify(raw).PublishedAt);
                if (marker == null) return;
                var raw = await shell.ReadBytesAsync(marker,PortableShellDemo.GetSize(marker),stop.Token);
                var incoming = OpenCatalog(id,candidate.Locator,raw);
                if (!Store.MatchesUsbBinding(id,candidate.Locator,incoming)) throw new UnauthorizedAccessException();
                if (!incoming.ProgressMailbox) { descriptor = incoming; return; }
                var digest = Convert.ToHexStringLower(SHA256.HashData(ProgressKey().ExportSubjectPublicKeyInfo()));
                if (incoming.TargetPc != null && incoming.TargetPc != digest) throw new UnauthorizedAccessException();
                descriptor = incoming;
                if (incoming.ControlSequence <= Store.GetUsbControlSequence(id,incoming.Installation) ||
                    incoming.TargetPc != digest) return;
                await gate.WaitAsync(stop.Token);
                try
                {
                    if (!incoming.CanApply(Store.Get(id).Revision, Store.GetUsbControlSequence(id,incoming.Installation))) return;
                    var next = Store.ApplyUsbControl(id,incoming);
                    if (!next.Paused && next.Albums.Any(a => a.Selected)) pending[id]=false;
                    if (next.Paused) UsbStatus.TryRemove(id,out _);
                }
                finally { gate.Release(); }
            }
            var paths = selected.Select(a => descriptor.GetAlbumPath(a.Id)).ToArray();
            int totalFiles = (int)Math.Min(int.MaxValue, selected.Sum(a => (long)a.Count));
            long totalBytes = selected.Sum(a => a.Bytes);
            bool CanRead(string albumId)
            {
                var current = Store.Get(id);
                return PreferUsb(id) && Authorized(id,candidate.Locator) && !current.Paused && !current.Revoked && !pending.ContainsKey(id) &&
                    current.Albums.Any(a => a.Id == albumId && a.Selected);
            }
            int done = 0, skipped = 0, mismatches = 0;
            bool stopped = false;
            var results = new Dictionary<string,string>();
            var cable = await BeginUsbRun(profile.Id);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            long copied = 0;
            int unchanged = 0;
            long lastSnapshot = -10000;
            long lastProgress = -1000;
            void Report(string state, bool forceUi = false)
            {
                if (state == "running" && !forceUi && watch.ElapsedMilliseconds - lastProgress < 350) return;
                lastProgress = watch.ElapsedMilliseconds;
                var progress = new Transfer(done + skipped + unchanged,totalFiles,copied,totalBytes,
                    copied / Math.Max(0.001,watch.Elapsed.TotalSeconds));
                UsbProgress(id,progress);
                if (state == "running" && lastProgress-lastSnapshot < 3000) return;
                lastSnapshot = lastProgress;
                PublishProgress(candidate,descriptor,state,progress);
            }
            try
            {
                UsbStatus[id] = "USB · Đang đối chiếu";
                for (int i = 0; i < selected.Length; i++)
                {
                    cable.ThrowIfCancellationRequested();
                    var album = selected[i];
                    usbAlbum[id] = Array.FindIndex(descriptor.Catalog,a => a.Id == album.Id);
                    Report("running");
                    if (!CanRead(album.Id)) { stopped = true; return; }
                    UsbStatus[id] = $"USB · Đang đối chiếu {album.Name} ({i+1}/{paths.Length})";
                    activeFolder = PortableShellDemo.ResolvePath(candidate.DeviceFolder, paths[i])
                        ?? throw new IOException("Không mở được thư mục qua USB.");
                    var files = new List<PortableShellDemo.ShellEntry>();
                    int seen = 0;
                    foreach (var item in PortableShellDemo.EnumerateEntries(activeFolder))
                    {
                        if (seen % 32 == 0) Report("running");
                        if (seen % 32 == 0 && !CanRead(album.Id)) { stopped = true; return; }
                        if (!item.IsFolder && LocalVault.Core.Media.MediaFormats.IsSupportedMedia(item.Name))
                            files.Add(item);
                        if (++seen % 32 == 0)
                        {
                            UsbStatus[id] = $"USB · Đang đọc {album.Name} · {seen:N0} mục";
                            await Dispatcher.Yield(DispatcherPriority.Background);
                        }
                    }
                    totalFiles = (int)Math.Clamp((long)totalFiles + files.Count - album.Count,0,int.MaxValue);
                    bool covered=seen<30000 && UsbInventory.Covers(album,descriptor.Inventory?.GetValueOrDefault(album.Id),
                        files.Select(f=>(f.Name,f.Size)).ToArray());
                    if(!covered)mismatches++;
                    activeItems = files.Select(f => f.ShellItem).ToArray();
                    if (files.Count == 0 && album.Count > 0) throw new IOException("USB không đọc được tệp trong album.");
                    var sources = files.Select(f => new Source("usb:"+f.Name, album.Id, f.Name, f.Size, f.Modified)).ToArray();
                    var states = new List<string>();
                    foreach (var batch in sources.Chunk(500))
                    {
                        states.AddRange(Store.Compare(profile, batch, verify));
                        await Dispatcher.Yield(DispatcherPriority.Background);
                    }
                    for (int n = 0; n < files.Count; n++)
                    {
                        cable.ThrowIfCancellationRequested();
                        if (n%4==0) await CheckEdits();
                        if (pending.ContainsKey(id) || (n%16==0 && !CanRead(album.Id))) { stopped=true;return; }
                        Report("running");
                        var file = files[n];
                        if (states[n] == "saved") { unchanged++; continue; }
                        if (states[n] == "deleted") { skipped++; continue; }
                        if (states[n] != "hash") throw new IOException("Thiếu thông tin tệp USB.");
                        if (done + skipped + unchanged > 0) Report("running", forceUi: true);
                        UsbStatus[id] = $"USB · {album.Name} · Tệp {n+1:N0}/{files.Count:N0}";
                        await Dispatcher.Yield(DispatcherPriority.Background);
                        if (!CanRead(album.Id)) { stopped = true; return; }
                        var local = await shell.CopyToLocalAsync(file.ShellItem, Path.GetExtension(file.Name), file.Size, cable);
                        try
                        {
                            var source = sources[n];
                            if (source.Modified != PortableShellDemo.ModifiedSeconds(file.ShellItem) ||
                                source.Size != PortableShellDemo.GetSize(file.ShellItem))
                                throw new IOException("Tệp USB đã thay đổi. Hãy quét lại.");
                            copied += file.Size;
                            if (source.Modified == 0)
                                source = source with { Modified = new DateTimeOffset(File.GetLastWriteTimeUtc(local)).ToUnixTimeSeconds() };
                            if (!CanRead(album.Id))
                            { stopped = true; return; }
                            await using var stream = File.OpenRead(local);
                            var result = await ImportUsb(profile.Id, source, stream);
                            if (result.AlreadyStored) unchanged++;
                            else if (result.State == "saved") done++;
                            else if (result.State == "deleted") skipped++;
                            else throw new IOException("Chưa xác minh được tệp.");

                        }
                        finally { File.Delete(local); }
                    }
                    results[album.Id] = covered
                        ? "Đã sao lưu toàn bộ" : "Cần đối chiếu lại";
                    PortableShellDemo.ReleaseAlbum(activeFolder, activeItems);
                    activeFolder = null;
                    activeItems = [];
                }
                await CheckEdits();
                var final = Store.Get(id);
                cable.ThrowIfCancellationRequested();
                if (final.Paused || final.Revoked || final.Revision != profile.Revision)
                { stopped=true; return; }
                final=Store.AlbumResults(final,profile.Revision,results);
                if(done==0 && mismatches==0 && skipped==0) unchangedAt[id]=final.Revision;
                else unchangedAt.TryRemove(id,out _);
                UsbStatus[id]=mismatches>0 ? $"USB · {mismatches} thư mục cần đối chiếu lại" :
                    skipped>0 ? $"USB · {done:N0} đã lưu · {skipped:N0} bỏ qua" :
                    done==0 ? "USB · Không có sự thay đổi" : $"USB · Đã sao lưu hoàn thành · {done:N0} tệp";
            }
            catch (OperationCanceledException) when (cable.IsCancellationRequested)
            {
                stopped = true;
                UsbStatus.TryRemove(id,out _);
            }
            catch
            {
                stopped = true;
                throw;
            }
            finally
            {
                try
                {
                    if (!stop.IsCancellationRequested && (!cable.IsCancellationRequested || Authorized(id, candidate.Locator)))
                        Report(stopped ? (Store.Get(id).Paused ? "paused" : "stopped") :
                            mismatches == 0 ? "complete" : "check");
                }
                finally
                {
                    usbAlbum.Remove(id);
                    EndUsbRun(profile.Id);
                }
                bool interrupted = stopped;
                if (stopped && !cable.IsCancellationRequested) UsbStatus.TryRemove(id,out _);
                if (interrupted || done + skipped + unchanged > 0)
                    Store.Log(profile.Id, $"USB · {(interrupted ? "Đã dừng" : "Đã xác minh")} · {done:N0} tệp · Không đổi {unchanged:N0} · Bỏ qua {skipped:N0}");
            }
        }
        finally
        {
            if (activeFolder != null) PortableShellDemo.ReleaseAlbum(activeFolder,activeItems);
            foreach (var c in candidates) PortableShellDemo.ReleaseCandidate(c);
        }
    }
}
