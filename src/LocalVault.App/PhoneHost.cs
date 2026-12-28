using LocalVault.Core;
using LocalVault.Core.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace LocalVault.App;

internal sealed partial class PhoneHost : IDisposable
{
    const int Port = 48672;
    readonly VaultSession vault;
    readonly CancellationTokenSource stop = new();
    readonly SemaphoreSlim gate = new(1);
    readonly SemaphoreSlim startGate = new(1, 1);
    readonly Dictionary<string, Source> transfers = new();
    readonly Dictionary<string, long> lanWrites = new();
    readonly ConcurrentDictionary<string, Live> usbRuns = new();
    ImmutableHashSet<string> attachedUsb = ImmutableHashSet<string>.Empty;
    public ImmutableHashSet<string> AttachedUsb => Volatile.Read(ref attachedUsb);
    readonly ConcurrentDictionary<string,CancellationTokenSource> usbCopies = new();
    readonly ConcurrentDictionary<string,string> wifiChoices = new();
    internal bool PreferUsb(string id) => AttachedUsb.Contains(id) && !wifiChoices.ContainsKey(id);

    void SelectTransport(string id, string? requested, string? session)
    {
        if (session != null && requested == session && AttachedUsb.Contains(id))
        {
            wifiChoices[id] = session;
            pending.TryRemove(id,out _);
            UsbStatus.TryRemove(id,out _);
            if (usbCopies.TryGetValue(id,out var cancel))
                try { cancel.Cancel(); } catch (ObjectDisposedException) { }
            CancelUsbDownload(id);
        }
        else if (wifiChoices.TryRemove(id,out _)) { RequestUsb(id); RequestUsbDownload(id); }
    }

    public void DetectUsb(HashSet<string> attached)
    {
        foreach (var id in AttachedUsb.Except(attached)) { wifiChoices.TryRemove(id,out _); UsbStatus.TryRemove(id,out _); CancelUsbDownload(id); }
        Volatile.Write(ref attachedUsb,attached.ToImmutableHashSet());
        foreach (var (id,cancel) in usbCopies)
            if (!attached.Contains(id)) try { cancel.Cancel(); } catch (ObjectDisposedException) { }
        if (attached.Count == 0 && Error != null &&
            (Error.StartsWith("USB ·", StringComparison.Ordinal) || Error.StartsWith("Không gửi được tiến độ USB", StringComparison.Ordinal)))
            Error = null;
    }

    public Live Current(string id) => usbRuns.TryGetValue(id, out var live)
        ? live with { Seen = DateTime.UtcNow } : Activity.GetValueOrDefault(id);

    public async Task<CancellationToken> BeginUsbRun(string id)
    {
        while (true)
        {
            await gate.WaitAsync(stop.Token);
            try
            {
                if (!PreferUsb(id) || !Store.IsUsbBound(id)) throw new UnauthorizedAccessException();
                // Let the current LAN file finish. /begin already rejects new writers for this profile.
                if (!transfers.ContainsKey(id) || Environment.TickCount64 - lanWrites.GetValueOrDefault(id) >= 30000)
                {
                    if (!usbRuns.TryAdd(id, new(DateTime.UtcNow,"Đang đối chiếu")))
                        throw new IOException("USB đang sao lưu.");
                    transfers.Remove(id);
                    var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    usbCopies[id] = cancel;
                    return cancel.Token;
                }
            }
            finally { gate.Release(); }
            await Task.Delay(500,stop.Token);
        }
    }

    public void UsbProgress(string id, Transfer progress) =>
        usbRuns[id] = new(DateTime.UtcNow, "Đang sao lưu qua USB", progress);

    public void EndUsbRun(string id)
    {
        usbRuns.TryRemove(id, out _);
        if (usbCopies.TryRemove(id, out var cancel)) cancel.Dispose();
    }
    readonly Dictionary<string,(int Version,int Revision,Dictionary<string,PhoneStore.FolderRemaining> Counts)> totals=new();
    readonly HashSet<string> newInventory = new();
    readonly ConcurrentDictionary<string, CancellationTokenSource> sessions = new();
    readonly object pairing = new();
    string? nonce;
    DateTime expiry;
    WebApplication? app;
    X509Certificate2? cert;
    byte[]? identity;
    long lastIdentityCheckTick;
    Task? workers;
    public PhoneStore Store { get; }
    public record Transfer(int Done, int Count, long Sent, long Total, double Speed);
    public readonly record struct Live(DateTime Seen, string Status, Transfer? Progress = null, bool Error = false);
    public ConcurrentDictionary<string, Live> Activity { get; } = new();
    public Func<PhoneIdentity, Task<string?>>? Approve;
    public volatile string PreviewSession = "";
    readonly ConcurrentDictionary<(string Device, string Album), System.Windows.Media.Imaging.BitmapSource> previews = new();
    public int PreviewVersion;
    public System.Windows.Media.Imaging.BitmapSource? Preview(string device, string album) =>
        previews.GetValueOrDefault((device,album));
    public void SetUsbPreview(string session, string id, string album, System.Windows.Media.Imaging.BitmapSource image)
    {
        if (session == PreviewSession && session.Length > 0 && previews.TryAdd((id,album),image))
            Interlocked.Increment(ref PreviewVersion);
    }

    public void ClearPreviews()
    {
        PreviewSession = "";
        previews.Clear();
    }
    record PreviewBatch(string Session, Dictionary<string,byte[]> Images);
    void ReceivePreviews(Phone p, PreviewBatch batch)
    {
        if (PreviewSession.Length == 0 || PreviewSession != batch.Session) return;
        if (batch.Images.Count > 16) throw new InvalidDataException();
        foreach (var (id, bytes) in batch.Images)
        {
            if (bytes.Length is < 4 or > 65536 || !p.Albums.Any(a => a.Id == id)) continue;
            using var stream = new MemoryStream(bytes);
            var decoder = new System.Windows.Media.Imaging.JpegBitmapDecoder(stream,
                System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation, System.Windows.Media.Imaging.BitmapCacheOption.None);
            var frame = decoder.Frames[0];
            if (frame.PixelWidth != 160 || frame.PixelHeight != 160) continue;
            var copy = new System.Windows.Media.Imaging.WriteableBitmap(frame);
            copy.Freeze();
            if (PreviewSession != batch.Session) break;
            previews[(p.Id,id)] = copy;
        }
        Interlocked.Increment(ref PreviewVersion);
    }
    public string? Error;
    string Pin => cert!.GetCertHashString(HashAlgorithmName.SHA256);

    public PhoneHost(VaultSession session)
    {
        vault = session;
        Store = new(session);
        workers = Task.Run(Thumbnails);
    }

    X509Certificate2 Certificate()
    {
        var path = Path.Combine(vault.Paths.DataDirectory, "phone.key");
        if (File.Exists(path))
        {
            try
            {
                var bytes = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
                return X509CertificateLoader.LoadPkcs12(bytes, null, X509KeyStorageFlags.DefaultKeySet);
            }
            catch (CryptographicException ex)
            {
                // Bảo vệ dữ liệu thật trên ổ di động: KHÔNG tự động xóa phone.key hay gọi Store.InvalidateLanTokens()
                // khi mở kho trên máy tính / tài khoản Windows khác, tránh làm mất ghép nối Wi-Fi trên máy PC gốc.
                Error = "Chứng chỉ Wi-Fi (phone.key) được tạo trên máy tính/tài khoản Windows khác. Đã tạm tắt đồng bộ Wi-Fi để giữ nguyên ghép nối trên máy gốc.";
                throw new CryptographicException(Error, ex);
            }
        }
        Store.InvalidateLanTokens();
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=LocalVault", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var result = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        File.WriteAllBytes(path, ProtectedData.Protect(result.Export(X509ContentType.Pfx), null, DataProtectionScope.CurrentUser));
        return X509CertificateLoader.LoadPkcs12(result.Export(X509ContentType.Pfx), null);
    }

    private void VerifyVaultIdentityOnDisk()
    {
        long now = Environment.TickCount64;
        if (now - Volatile.Read(ref lastIdentityCheckTick) < 2000)
            return;

        if (!File.Exists(vault.Paths.DatabasePath) ||
            !File.ReadAllBytes(Path.Combine(vault.Paths.DataDirectory, "phone.key")).AsSpan().SequenceEqual(identity))
            throw new IOException("Ổ lưu trữ không khả dụng hoặc đã đổi kho");

        Volatile.Write(ref lastIdentityCheckTick, now);
    }

    public async Task Start()
    {
        if (app != null) return;
        await startGate.WaitAsync(stop.Token).ConfigureAwait(false);
        try
        {
            if (app != null) return;
            await Task.Run(async () =>
            {
                cert = Certificate();
                identity = File.ReadAllBytes(Path.Combine(vault.Paths.DataDirectory, "phone.key"));
                var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(k =>
                {
                    k.Limits.MaxRequestBodySize = 8388608;
                    k.Limits.MaxConcurrentConnections = 24;
                    // v2.6: Tránh ngắt keep-alive mỗi ~2 phút khi điện thoại đang băm video lớn hoặc HDD cơ ghi chậm
                    k.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(10);
                    k.Limits.MinRequestBodyDataRate = null;
                    k.Limits.MinResponseDataRate = null;
                    k.Listen(IPAddress.Any, Port, l => l.UseHttps(cert));
                });
                var server = builder.Build();
                server.Run(Handle);
                try { await server.StartAsync(stop.Token).ConfigureAwait(false); }
                catch { await server.DisposeAsync().ConfigureAwait(false); throw; }
                app = server;
                workers = Task.WhenAll(Task.Run(Discover), workers ?? Task.Run(Thumbnails));
            }, stop.Token).ConfigureAwait(false);
        }
        finally
        {
            startGate.Release();
        }
    }

    public string Invite()
    {
        lock (pairing)
        {
            nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            expiry = DateTime.UtcNow.AddMinutes(3);
            var ips = Dns.GetHostAddresses(Dns.GetHostName()).Where(Local).Select(a => a.ToString());
            return JsonSerializer.Serialize(new { pin = Pin, code = nonce, ips });
        }
    }
    public void CancelInvite() { lock (pairing) nonce = null; }
    public void Disconnect(string id)
    {
        foreach (var k in previews.Keys.Where(k => k.Device == id)) previews.TryRemove(k, out _);
        if (sessions.TryRemove(id, out var s)) s.Cancel();
        Activity.TryRemove(id, out _);
        NotifyBrowsePermissionChanged(id);
        DisconnectDownloads(id);
    }

    public async Task<Plan> ImportUsb(string id, Source source, Stream stream)
    {
        await gate.WaitAsync(stop.Token);
        try
        {
            if (!PreferUsb(id) || !Store.IsUsbBound(id)) throw new UnauthorizedAccessException();
            if (!usbRuns.ContainsKey(id)) throw new InvalidOperationException();
            return await Store.ImportUsbStream(Store.Get(id), source, stream, usbCopies[id].Token);
        }
        finally { gate.Release(); }
    }

    static bool Local(IPAddress? ip) => ip?.GetAddressBytes() is [10, _, _, _] or [192, 168, _, _] or [172, >= 16 and <= 31, _, _] or [169, 254, _, _] or [127, _, _, _];

    async Task Discover()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var udp = new UdpClient(Port);
                var query = Encoding.ASCII.GetBytes("LV2 " + Pin);
                while (true)
                {
                    var msg = await udp.ReceiveAsync(stop.Token);
                    if (Local(msg.RemoteEndPoint.Address) && msg.Buffer.SequenceEqual(query))
                        await udp.SendAsync(query, msg.RemoteEndPoint, stop.Token);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (SocketException ex) { Error = ex.Message; await Task.Delay(3000, stop.Token); }
        }
    }
    async Task Thumbnails()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                if (!vault.ShouldYieldBackgroundAi && await Store.Thumbnail(stop.Token)) continue;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { Error = ex.Message; }
            await Task.Delay(2000, stop.Token);
        }
    }

    record PairRequest(string Code, string Name, string? DeviceKey, string? Model);
    record Config(Album[]? Albums, int Revision, string? Album, bool Selected, bool? Paused, bool Scan, string? Status, bool Error, Dictionary<string, string>? Results, PhoneIdentity? Identity, Dictionary<string,bool>? Selections, Transfer? Progress,int ReceivedRevision=0,string? WifiSession=null, bool SupportsDownload=false, bool ReceiveAllowed=false, long? FreeBytes=null, DownloadProgressReport? DownloadProgress=null);
    record Batch(Source[] Files, bool Verify);
    async Task<IResult> Pair(HttpRequest request)
    {
        var q = await request.ReadFromJsonAsync<PairRequest>();
        var approve = Approve;
        lock (pairing)
        {
            if (q == null || approve == null || nonce == null || q.Code != nonce || DateTime.UtcNow >= expiry ||
                string.IsNullOrWhiteSpace(q.Name) || q.Name.Length > 100 || q.Name.Any(char.IsControl)) return Results.Unauthorized();
            nonce = null;
        }
        var identity = new PhoneIdentity(q.Name, q.DeviceKey, q.Model);
        if (!identity.Valid) return Results.BadRequest();
        string? choice = await approve(identity);
        if (choice == null || DateTime.UtcNow >= expiry || request.HttpContext.RequestAborted.IsCancellationRequested) return Results.Unauthorized();
        if (choice != "") Disconnect(choice);
        await gate.WaitAsync(stop.Token);
        try
        {
            if (choice != "") transfers.Remove(choice);
            return Results.Json(new { token = Store.Pair(q.Name, choice == "" ? null : choice, q.DeviceKey, q.Model), vault = Environment.MachineName });
        }
        finally { gate.Release(); }
    }

    async Task Handle(HttpContext context)
    {
        var req = context.Request;
        if (!Local(context.Connection.RemoteIpAddress) || req.Method != "POST") { context.Response.StatusCode = 403; return; }
        string? id = null;
        try
        {
            VerifyVaultIdentityOnDisk();
            if (req.Path == "/pair") { await (await Pair(req)).ExecuteAsync(context); return; }
            string key = req.Headers.Authorization.ToString();
            if (key.Length != 71 || !key.StartsWith("Bearer ")) throw new UnauthorizedAccessException();
            var p = Store.Authenticate(key[7..]) ?? throw new UnauthorizedAccessException();
            id = p.Id;
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, context.RequestAborted,
                sessions.GetOrAdd(id, _ => new()).Token);
            var ct = cancel.Token;
            bool chunk = req.Path == "/chunk";
            bool singleUpload = req.Path == "/upload";
            bool binary = chunk || singleUpload;
            if (req.ContentLength is not long length || length <= 0 || length > (chunk ? 8388608 : singleUpload ? 4194304 : 2097152))
                throw new InvalidDataException();
            using var rental = binary ? System.Buffers.MemoryPool<byte>.Shared.Rent((int)length) : null;
            var data = rental == null ? Memory<byte>.Empty : rental.Memory[..(int)length];
            if (binary) await req.Body.ReadExactlyAsync(data, ct);
            using var body = binary ? null : await JsonDocument.ParseAsync(req.Body, cancellationToken: ct);
            if (req.Path == "/download/file")
            {
                await StreamDownloadFileAsync(context, p, body!, ct);
                return;
            }
            if (req.Path == "/browse/thumb")
            {
                await StreamBrowseThumbnailAsync(context, p, body!, ct);
                return;
            }
            if (req.Path == "/browse/preview")
            {
                await StreamBrowsePreviewAsync(context, p, body!, ct);
                return;
            }
            if (req.Path == "/browse/stream")
            {
                await StreamBrowseVideoRangeAsync(context, p, body!, ct);
                return;
            }
            // LV-018: Read-only browse JSON queries run concurrently on SQLite WAL without blocking on the global write gate.
            if (req.Path.Value is "/browse/albums" or "/browse/explore" or "/browse/items" or "/browse/timeline")
            {
                Activity[id] = Activity.TryGetValue(id, out var priorBrowse)
                    ? priorBrowse with { Seen = DateTime.UtcNow }
                    : new(DateTime.UtcNow, "Đang duyệt thư viện");
                var browseResponse = HandleBrowseJsonEndpoint(p, req.Path.Value!, body!);
                await context.Response.WriteAsJsonAsync(browseResponse, ct);
                return;
            }
            await gate.WaitAsync(ct);
            object response;
            try
            {
                p = Store.Authenticate(key[7..]) ?? throw new UnauthorizedAccessException();
                Activity[id] = Activity.TryGetValue(id, out var prior) ? prior with { Seen = DateTime.UtcNow } : new(DateTime.UtcNow, "Đã kết nối");
                switch (req.Path.Value)
                {
                    case "/previews":
                        ReceivePreviews(p,body!.Deserialize<PreviewBatch>(JsonSerializerOptions.Web)!);
                        response = new { ok=true };
                        break;
                    case "/config":
                        context.Response.Headers["X-Folder-Batch"] = "1";
                        context.Response.Headers["X-Chunk-Limit"] = "8388608";
                        context.Response.Headers["X-Single-Shot"] = "1";
                        if (PreviewSession.Length > 0) context.Response.Headers["X-Preview-Session"] = PreviewSession;
                        var q = body!.Deserialize<Config>(JsonSerializerOptions.Web)!;
                        UpdateDeviceCapabilities(id, q.SupportsDownload, q.ReceiveAllowed, q.FreeBytes, q.DownloadProgress);
                        var usbSession = Ports.Values.FirstOrDefault(row => row.Id == id && row.Link?.Connected == true)?.Link?.Session;
                        SelectTransport(id,q.WifiSession,usbSession);
                        if (!PreferUsb(id)) ConfirmPause(id,q.ReceivedRevision);
                        if (q.Albums != null) newInventory.Add(id);
                        if (q.Identity != null) p = Store.Identify(p, q.Identity);
                        if (q.Status is { Length: > 0 and < 256 } status)
                        {
                            if (Activity[id].Status != status && (q.Error || !status.Contains('/'))) Store.Log(id, status, q.Error);
                            Activity[id] = new(DateTime.UtcNow, status, q.Progress, q.Error);
                        }
                        var updated = q.Results != null ? Store.AlbumResults(p, q.Revision, q.Results) :
                            Store.Configure(p, q.Albums, q.Revision, q.Album, q.Selected, q.Paused, q.Scan, q.Selections);
                        var version=Store.FolderVersion;
                        if(!totals.TryGetValue(id,out var cached)||cached.Version!=version||cached.Revision!=updated.Revision)
                            totals[id]=cached=(version,updated.Revision,Store.Remaining(updated));
                        bool usbActive = usbRuns.TryGetValue(id, out var usb);
                        if(q.Results!=null && !PreferUsb(id) && q.Revision==p.Revision)
                        {
                            if(q.Status=="Không có sự thay đổi" && !q.Error) unchangedAt[id]=updated.Revision;
                            else unchangedAt.TryRemove(id,out _);
                        }
                        response=new {backupState=BackupMode(updated,false).ToString(),usbActive,usbSession,usbPreferred=PreferUsb(id),usbProgress=usb.Progress,updated.Id,updated.Name,updated.Revision,updated.Paused,updated.Scan,
                            updated.Albums,updated.Revoked,updated.DeviceKey,updated.Model,remaining=cached.Counts,
                            preflightId=PendingPreflightId(id),downloadJob=BuildDownloadConfigSummary(id),
                            browsePermission=BuildBrowseConfigSummary(id),vaultName=Environment.MachineName};

                        break;
                    case "/browse/download":
                        response = HandleBrowseJsonEndpoint(p, req.Path.Value!, body!);
                        break;
                    case "/download/preflight/poll":
                    case "/download/preflight/result":
                    case "/download/job":
                    case "/download/ack":
                    case "/download/control":
                        response = HandleDownloadJsonEndpoint(p, req.Path.Value!, body!);
                        break;
                    case "/compare":
                        var batch = body!.Deserialize<Batch>(JsonSerializerOptions.Web)!;
                        if (batch.Files.Length > 500) throw new InvalidDataException();
                        var states = Store.Compare(p, batch.Files, batch.Verify);
                        if (newInventory.Remove(id)) Store.StartInventory(p);
                        Store.TrackInventory(p,batch.Files,states);
                        if (states.Contains("hash")) Store.Enqueue(p);
                        response = new { states };
                        break;
                    case "/begin":
                        if (PreferUsb(id) || usbRuns.ContainsKey(id)) { context.Response.StatusCode = 409; return; }
                        lanWrites[id] = Environment.TickCount64;
                        var f = body!.Deserialize<Source>(JsonSerializerOptions.Web)!;
                        var plan = await Store.Begin(p, f, ct);
                        if (plan.State == "send") transfers[id] = f;
                        else transfers.Remove(id);
                        response = plan;
                        break;
                    case "/upload":
                        if (PreferUsb(id) || usbRuns.ContainsKey(id)) { context.Response.StatusCode = 409; return; }
                        lanWrites[id] = Environment.TickCount64;
                        string metaB64 = req.Headers["X-Meta"].ToString();
                        if (string.IsNullOrEmpty(metaB64)) throw new InvalidDataException();
                        var metaJson = Encoding.UTF8.GetString(Convert.FromBase64String(metaB64));
                        var uf = JsonSerializer.Deserialize<Source>(metaJson, JsonSerializerOptions.Web) ?? throw new InvalidDataException();
                        response = await Store.UploadSingleShot(p, uf, data, ct);
                        break;
                    case "/chunk":
                        if (!transfers.TryGetValue(id, out var file) || req.Headers["X-Hash"] != file.Hash ||
                            !long.TryParse(req.Headers["X-Offset"], out var offset)) throw new InvalidDataException();
                        lanWrites[id] = Environment.TickCount64;
                        var result = await Store.Append(p, file, offset, data, ct);
                        if (result.State != "send") transfers.Remove(id);
                        response = result;
                        break;
                    default: throw new InvalidDataException();
                }
            }
            finally { gate.Release(); }
            await context.Response.WriteAsJsonAsync(response, ct);
        }
        catch (Exception ex)
        {
            if (!context.Response.HasStarted)
                context.Response.StatusCode = ex is UnauthorizedAccessException ? 401
                    : ex is FileNotFoundException ? 404
                    : ex is InvalidOperationException ? 409
                    : ex is IOException ? 507 : 400;
            if (id != null && ex is not OperationCanceledException)
            {
                try { Store.Log(id, ex.Message, true); } catch { Error = ex.Message; }
            }
        }
    }
    public void Dispose()
    {
        stop.Cancel();
        if (workers != null || app != null)
        {
            try
            {
                Task.Run(async () =>
                {
                    if (app != null)
                    {
                        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1200));
                        try { await app.StopAsync(cts.Token).ConfigureAwait(false); } catch { }
                        try { await app.DisposeAsync().ConfigureAwait(false); } catch { }
                    }
                    try { if (workers != null) await workers.ConfigureAwait(false); } catch (OperationCanceledException) { }
                }).Wait(TimeSpan.FromMilliseconds(1800));
            }
            catch { }
        }
        ShutdownUsb();
        cert?.Dispose();
    }
}
