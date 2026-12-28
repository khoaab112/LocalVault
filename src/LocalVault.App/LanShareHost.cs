using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Web;
using LocalVault.Core;
using LocalVault.Core.Media;
using LocalVault.Core.Models;
using LocalVault.Core.Sync;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace LocalVault.App;

/// <summary>
/// Máy chủ HTTP LAN tạm thời cho tính năng Chia sẻ Album qua trình duyệt (không cần cài app).
/// Chỉ bật khi có ít nhất 1 phiên chia sẻ đang hoạt động và tự tắt khi hết hạn / người dùng dừng.
/// Chỉ chấp nhận kết nối từ dải IP nội bộ (LAN).
/// </summary>
internal sealed class LanShareHost : IDisposable
{
    public const int DefaultPort = 48673;
    private const int MaxPortAttempts = 10;

    private readonly VaultSession _vault;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _thumbRenderGate = new(2, 2);
    private readonly System.Threading.Timer _cleanupTimer;
    private WebApplication? _app;
    private bool _disposed;

    public LanShareService Service { get; }
    public int ActivePort { get; private set; }
    public bool IsRunning => _app != null;

    public LanShareHost(VaultSession vault)
    {
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        Service = new LanShareService(vault);
        _cleanupTimer = new System.Threading.Timer(_ => OnCleanupTick(), null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    public async Task<LanShareSessionInfo> StartAlbumShareAsync(long albumId, TimeSpan duration, bool requirePin = true)
    {
        var session = Service.CreateOrGetShare(albumId, duration, requirePin);
        await EnsureStartedAsync();
        return session;
    }

    public async Task<LanShareSessionInfo> StartCustomShareAsync(string title, IReadOnlyCollection<long> mediaIds, TimeSpan duration, bool requirePin = true)
    {
        var session = Service.CreateCustomShare(title, mediaIds, duration, requirePin);
        await EnsureStartedAsync();
        return session;
    }

    public async Task StopShareAsync(string token)
    {
        Service.Revoke(token);
        if (!Service.HasActiveShares)
            await StopServerIfIdleAsync();
    }

    public async Task StopAllSharesAsync()
    {
        Service.RevokeAll();
        await StopServerIfIdleAsync();
    }

    public string BuildShareUrl(string ip, string token) =>
        $"http://{ip}:{ActivePort}/s/{token}";

    public static string[] GetLanIpv4Addresses()
    {
        var list = new List<(int Priority, string Ip)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
                string desc = (nic.Description + " " + nic.Name).ToLowerInvariant();
                bool isVirtual = desc.Contains("virtual") || desc.Contains("vmware") || desc.Contains("virtualbox")
                    || desc.Contains("hyper-v") || desc.Contains("wsl") || desc.Contains("loopback")
                    || desc.Contains("vethernet") || desc.Contains("tailscale") || desc.Contains("zerotier");

                foreach (var ua in nic.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var bytes = ua.Address.GetAddressBytes();
                    if (!IsPrivateLanIp(ua.Address) || bytes[0] == 127 || bytes[0] == 169) continue;

                    int priority = isVirtual ? 50
                        : nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 10
                        : nic.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 20
                        : 30;
                    list.Add((priority, ua.Address.ToString()));
                }
            }
        }
        catch { }

        if (list.Count == 0)
        {
            foreach (var ip in Dns.GetHostAddresses(Dns.GetHostName()))
            {
                if (ip.AddressFamily == AddressFamily.InterNetwork && IsPrivateLanIp(ip))
                    list.Add((90, ip.ToString()));
            }
        }

        return list
            .OrderBy(x => x.Priority)
            .Select(x => x.Ip)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private async Task EnsureStartedAsync()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(LanShareHost));
        await _lifecycleLock.WaitAsync();
        try
        {
            if (_app != null) return;

            Exception? lastError = null;
            for (int offset = 0; offset < MaxPortAttempts; offset++)
            {
                int port = DefaultPort + offset;
                var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
                {
                    ContentRootPath = AppContext.BaseDirectory
                });
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(k =>
                {
                    k.Limits.MaxRequestBodySize = 64 * 1024;
                    k.Limits.MaxConcurrentConnections = 32;
                    k.Listen(IPAddress.Any, port);
                });

                var server = builder.Build();
                server.Run(HandleRequestAsync);
                try
                {
                    await server.StartAsync();
                    _app = server;
                    ActivePort = port;
                    return;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    await server.DisposeAsync();
                }
            }

            throw new IOException($"Không thể mở cổng chia sẻ LAN ({DefaultPort}–{DefaultPort + MaxPortAttempts - 1}).", lastError);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private void OnCleanupTick()
    {
        if (_disposed) return;
        try
        {
            Service.CleanupExpired();
            if (!Service.HasActiveShares && _app != null)
                _ = StopServerIfIdleAsync();
        }
        catch { }
    }

    private async Task StopServerIfIdleAsync()
    {
        if (_disposed) return;
        await _lifecycleLock.WaitAsync();
        try
        {
            if (_app == null || Service.HasActiveShares) return;
            var server = _app;
            _app = null;
            ActivePort = 0;
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await server.StopAsync(stopCts.Token); } catch { }
            await server.DisposeAsync();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private static bool IsPrivateLanIp(IPAddress? ip)
    {
        if (ip == null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily != AddressFamily.InterNetwork) return false;
        return ip.GetAddressBytes() is [10, _, _, _]
            or [192, 168, _, _]
            or [172, >= 16 and <= 31, _, _]
            or [169, 254, _, _]
            or [127, _, _, _];
    }

    private static string CookieName(string token) =>
        "lv_share_" + (token.Length >= 8 ? token[..8] : token);

    private async Task HandleRequestAsync(HttpContext ctx)
    {
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        ctx.Response.Headers["X-Frame-Options"] = "DENY";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        ctx.Response.Headers["Cache-Control"] = "no-store";

        if (!IsPrivateLanIp(ctx.Connection.RemoteIpAddress))
        {
            ctx.Response.StatusCode = 403;
            return;
        }

        string path = ctx.Request.Path.Value ?? "/";
        if (!path.StartsWith("/s/", StringComparison.Ordinal))
        {
            ctx.Response.StatusCode = 404;
            return;
        }

        string rest = path[3..];
        int slash = rest.IndexOf('/');
        string token = slash < 0 ? rest : rest[..slash];
        string subPath = slash < 0 ? "" : rest[slash..];

        var share = Service.GetActiveShare(token);
        if (share == null)
        {
            ctx.Response.StatusCode = 410;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            await ctx.Response.WriteAsync(RenderExpiredPageHtml());
            return;
        }

        // POST /s/{token}/auth
        if (ctx.Request.Method == "POST" && subPath == "/auth")
        {
            await HandleAuthAsync(ctx, token);
            return;
        }

        if (ctx.Request.Method != "GET" && ctx.Request.Method != "HEAD")
        {
            ctx.Response.StatusCode = 405;
            return;
        }

        // GET /s/{token} (main SPA page)
        if (subPath is "" or "/")
        {
            bool authed = !share.RequirePin || Service.ValidateCookie(token, ctx.Request.Cookies[CookieName(token)]);
            ctx.Response.ContentType = "text/html; charset=utf-8";
            await ctx.Response.WriteAsync(RenderGalleryPageHtml(share, authed));
            return;
        }

        // Everything below requires verified PIN session cookie (unless RequirePin == false)
        if (share.RequirePin && !Service.ValidateCookie(token, ctx.Request.Cookies[CookieName(token)]))
        {
            ctx.Response.StatusCode = 401;
            return;
        }

        if (subPath == "/api/items")
        {
            Service.RecordClientActivity(token, ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown", ctx.Request.Headers.UserAgent.ToString());
            var items = Service.GetAlbumItems(token);
            long totalBytes = items.Sum(i => i.FileSize);
            int totalDurationSec = (int)Math.Max(1, (share.ExpiresAtUtc - share.CreatedAtUtc).TotalSeconds);
            await ctx.Response.WriteAsJsonAsync(new
            {
                albumName = share.AlbumName,
                expiresAtUtc = share.ExpiresAtUtc,
                remainingSeconds = (int)Math.Max(0, share.Remaining.TotalSeconds),
                totalDurationSeconds = totalDurationSec,
                totalBytes,
                items
            }, ctx.RequestAborted);
            return;
        }

        if (subPath.StartsWith("/thumb/", StringComparison.Ordinal) &&
            long.TryParse(subPath[7..], out long thumbMediaId))
        {
            await HandleThumbAsync(ctx, token, thumbMediaId);
            return;
        }

        if (subPath.StartsWith("/file/", StringComparison.Ordinal) &&
            long.TryParse(subPath[6..], out long fileMediaId))
        {
            bool download = ctx.Request.Query["download"] == "1";
            await HandleFileAsync(ctx, token, fileMediaId, download);
            return;
        }

        if (subPath == "/zip")
        {
            HashSet<long>? filterIds = null;
            string idsRaw = ctx.Request.Query["ids"].ToString();
            if (!string.IsNullOrWhiteSpace(idsRaw))
            {
                filterIds = new HashSet<long>();
                foreach (var part in idsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (long.TryParse(part, out long parsedId) && parsedId > 0)
                        filterIds.Add(parsedId);
                }
            }
            await HandleZipDownloadAsync(ctx, token, share.AlbumName, filterIds);
            return;
        }

        ctx.Response.StatusCode = 404;
    }

    private record PinAuthRequest(string? Pin);

    private async Task HandleAuthAsync(HttpContext ctx, string token)
    {
        PinAuthRequest? req;
        try
        {
            req = await JsonSerializer.DeserializeAsync<PinAuthRequest>(
                ctx.Request.Body, JsonSerializerOptions.Web, ctx.RequestAborted);
        }
        catch
        {
            ctx.Response.StatusCode = 400;
            return;
        }

        string remoteIp = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        string userAgent = ctx.Request.Headers.UserAgent.ToString();
        var result = Service.VerifyPin(token, req?.Pin, remoteIp, userAgent);
        if (result.RateLimited)
        {
            ctx.Response.StatusCode = 429;
            await ctx.Response.WriteAsJsonAsync(new
            {
                ok = false,
                rateLimited = true,
                retryAfterSeconds = result.RetryAfterSeconds,
                message = $"Nhập sai quá nhiều lần. Vui lòng thử lại sau {result.RetryAfterSeconds} giây."
            });
            return;
        }

        if (!result.Success || string.IsNullOrEmpty(result.CookieValue))
        {
            ctx.Response.StatusCode = 401;
            await ctx.Response.WriteAsJsonAsync(new
            {
                ok = false,
                remainingAttempts = result.RemainingAttempts,
                message = $"Mã PIN không đúng (còn {result.RemainingAttempts} lần thử)."
            });
            return;
        }

        ctx.Response.Cookies.Append(CookieName(token), result.CookieValue, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Strict,
            Path = $"/s/{token}",
            IsEssential = true
        });
        await ctx.Response.WriteAsJsonAsync(new { ok = true });
    }

    private async Task HandleThumbAsync(HttpContext ctx, string token, long mediaId)
    {
        var auth = Service.AuthorizeMedia(token, mediaId);
        if (auth == null)
        {
            ctx.Response.StatusCode = 404;
            return;
        }

        if (!string.IsNullOrEmpty(auth.ThumbnailFullPath) && File.Exists(auth.ThumbnailFullPath))
        {
            ctx.Response.Headers["Cache-Control"] = "private, max-age=300";
            ctx.Response.ContentType = "image/webp";
            await ctx.Response.SendFileAsync(auth.ThumbnailFullPath, ctx.RequestAborted);
            return;
        }

        // Fallback: serve original image if it's a web-friendly format
        string ext = Path.GetExtension(auth.FullPath).ToLowerInvariant();
        if (auth.Item.MediaType != MediaKind.Video && ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".gif")
        {
            ctx.Response.Headers["Cache-Control"] = "private, max-age=300";
            ctx.Response.ContentType = GetMimeType(ext);
            await ctx.Response.SendFileAsync(auth.FullPath, ctx.RequestAborted);
            return;
        }

        // On-the-fly JPEG thumbnail for HEIC/RAW if thumbnail wasn't generated yet
        await _thumbRenderGate.WaitAsync(ctx.RequestAborted);
        try
        {
            using var img = new ImageMagick.MagickImage(auth.FullPath);
            img.AutoOrient();
            img.Thumbnail(480, 480);
            img.Format = ImageMagick.MagickFormat.Jpeg;
            img.Quality = 82;
            byte[] bytes = img.ToByteArray();
            ctx.Response.Headers["Cache-Control"] = "private, max-age=300";
            ctx.Response.ContentType = "image/jpeg";
            await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
        }
        catch
        {
            ctx.Response.StatusCode = 404;
        }
        finally
        {
            _thumbRenderGate.Release();
        }
    }

    private async Task HandleFileAsync(HttpContext ctx, string token, long mediaId, bool download)
    {
        var auth = Service.AuthorizeMedia(token, mediaId, countDownload: download);
        if (auth == null)
        {
            ctx.Response.StatusCode = 404;
            return;
        }

        string ext = Path.GetExtension(auth.FullPath).ToLowerInvariant();
        string safeName = SanitizeFileName(auth.Item.OriginalFileName, ext);

        if (download)
        {
            string encoded = Uri.EscapeDataString(safeName);
            ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{AsciiFallback(safeName)}\"; filename*=UTF-8''{encoded}";
        }

        var result = Results.File(
            auth.FullPath,
            contentType: GetMimeType(ext),
            enableRangeProcessing: true);
        await result.ExecuteAsync(ctx);
    }

    private async Task HandleZipDownloadAsync(HttpContext ctx, string token, string albumName, HashSet<long>? filterIds = null)
    {
        var allItems = Service.AuthorizeAllMediaForZip(token);
        var items = filterIds is { Count: > 0 }
            ? allItems.Where(x => filterIds.Contains(x.Item.Id)).ToList()
            : allItems;
        if (items.Count == 0)
        {
            ctx.Response.StatusCode = 404;
            return;
        }

        string zipName = SanitizeFileName(albumName, ".zip");
        if (!zipName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            zipName += ".zip";
        string encoded = Uri.EscapeDataString(zipName);

        ctx.Response.ContentType = "application/zip";
        ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{AsciiFallback(zipName)}\"; filename*=UTF-8''{encoded}";

        // Stream directly to response using Store (NoCompression) — ultra fast for photos/videos, minimal RAM
        await using var zip = new ZipArchive(ctx.Response.Body, ZipArchiveMode.Create, leaveOpen: true);
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entryMedia in items)
        {
            ctx.RequestAborted.ThrowIfCancellationRequested();
            string ext = Path.GetExtension(entryMedia.FullPath).ToLowerInvariant();
            string baseName = SanitizeFileName(entryMedia.Item.OriginalFileName, ext);
            string uniqueName = MakeUniqueName(baseName, usedNames);

            var entry = zip.CreateEntry(uniqueName, CompressionLevel.NoCompression);
            await using var entryStream = entry.Open();
            await using var fileStream = new FileStream(
                entryMedia.FullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 128 * 1024,
                useAsync: true);
            await fileStream.CopyToAsync(entryStream, ctx.RequestAborted);
        }
    }

    private static string MakeUniqueName(string name, HashSet<string> used)
    {
        if (used.Add(name)) return name;
        string stem = Path.GetFileNameWithoutExtension(name);
        string ext = Path.GetExtension(name);
        for (int i = 2; i < 10000; i++)
        {
            string candidate = $"{stem} ({i}){ext}";
            if (used.Add(candidate)) return candidate;
        }
        string fallback = $"{stem}_{Guid.NewGuid():N}{ext}";
        used.Add(fallback);
        return fallback;
    }

    private static string SanitizeFileName(string? name, string fallbackExt)
    {
        string raw = Path.GetFileName(name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(raw)) raw = "media" + fallbackExt;
        foreach (char c in Path.GetInvalidFileNameChars())
            raw = raw.Replace(c, '_');
        return raw.Replace("\"", "_");
    }

    private static string AsciiFallback(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(c is >= (char)32 and <= (char)126 && c != '"' && c != '\\' ? c : '_');
        return sb.Length > 0 ? sb.ToString() : "localvault_file";
    }

    private static string GetMimeType(string ext) => ext switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".heic" => "image/heic",
        ".heif" => "image/heif",
        ".avif" => "image/avif",
        ".mp4" or ".m4v" => "video/mp4",
        ".mov" => "video/quicktime",
        ".webm" => "video/webm",
        ".mkv" => "video/x-matroska",
        ".3gp" => "video/3gpp",
        _ => "application/octet-stream"
    };

    private static string RenderExpiredPageHtml() => """
        <!DOCTYPE html>
        <html lang="vi">
        <head>
        <meta charset="utf-8" />
        <meta name="viewport" content="width=device-width,initial-scale=1" />
        <title>Liên kết đã hết hạn — LocalVault</title>
        <style>
        body{margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;background:#0f172a;color:#e2e8f0;font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif;padding:24px}
        .card{max-width:400px;width:100%;background:#1e293b;border:1px solid #334155;border-radius:16px;padding:28px;text-align:center}
        h1{margin:0 0 10px;font-size:20px}
        p{margin:0;color:#94a3b8;line-height:1.5;font-size:14px}
        </style>
        </head>
        <body>
        <div class="card">
          <h1>Liên kết chia sẻ đã hết hạn</h1>
          <p>Phiên chia sẻ album trên LocalVault đã kết thúc hoặc đã bị chủ máy dừng. Hãy yêu cầu tạo mã QR mới trên máy tính.</p>
        </div>
        </body>
        </html>
        """;

    private static string RenderGalleryPageHtml(LanShareSessionInfo share, bool authenticated)
    {
        string safeTitle = HttpUtility.HtmlEncode(share.AlbumName);
        string tokenJson = JsonSerializer.Serialize(share.Token);
        string authedJs = authenticated ? "true" : "false";
        int remainingSec = (int)Math.Max(0, share.Remaining.TotalSeconds);
        int totalDurSec = (int)Math.Max(1, (share.ExpiresAtUtc - share.CreatedAtUtc).TotalSeconds);

        return $$"""
        <!DOCTYPE html>
        <html lang="vi">
        <head>
        <meta charset="utf-8" />
        <meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover" />
        <title>{{safeTitle}} — LocalVault LAN Share</title>
        <style>
        :root{
          --bg:#090e1a;--surface:#0f172a;--card:#131c2e;--border:rgba(148,163,184,.16);
          --text:#f8fafc;--muted:#94a3b8;--emerald:#10b981;--blue:#3b82f6;
        }
        *{box-sizing:border-box}
        body{margin:0;background:radial-gradient(circle at 12% 0%,#131f38 0%,#090e1a 55%);color:var(--text);font-family:-apple-system,BlinkMacSystemFont,"Segoe UI",Roboto,sans-serif;min-height:100vh}
        .pin-wrap{min-height:100vh;display:flex;align-items:center;justify-content:center;padding:20px}
        .pin-card{width:100%;max-width:380px;background:var(--card);border:1px solid var(--border);border-radius:18px;padding:28px 24px;text-align:center;box-shadow:0 24px 60px rgba(0,0,0,.5)}
        .badge{display:inline-flex;align-items:center;gap:6px;background:rgba(16,185,129,.14);border:1px solid rgba(16,185,129,.28);color:#34d399;font-size:12px;font-weight:600;padding:4px 11px;border-radius:999px;margin-bottom:12px}
        .pin-card h1{margin:0 0 6px;font-size:21px;word-break:break-word}
        .pin-card p{margin:0 0 18px;color:var(--muted);font-size:13.5px}
        .pin-input{width:100%;font-size:28px;letter-spacing:10px;text-align:center;padding:12px;border-radius:12px;border:1px solid #334155;background:#090e1a;color:#fff;outline:none;font-variant-numeric:tabular-nums}
        .pin-input:focus{border-color:#3b82f6}
        .btn{display:inline-flex;align-items:center;justify-content:center;gap:8px;border:none;border-radius:11px;padding:10px 16px;font-size:13.5px;font-weight:600;cursor:pointer;text-decoration:none;transition:transform .12s,filter .15s,background .15s;white-space:nowrap}
        .btn:active{transform:scale(.98)}
        .btn:disabled{opacity:.5;cursor:not-allowed}
        .btn-grad{background:linear-gradient(135deg,#10b981 0%,#3b82f6 100%);color:#fff;box-shadow:0 0 22px rgba(16,185,129,.28),0 4px 14px rgba(59,130,246,.28)}
        .btn-grad:hover{filter:brightness(1.08)}
        .btn-outline{background:rgba(30,41,59,.62);color:#e2e8f0;border:1px solid rgba(148,163,184,.24)}
        .btn-outline:hover{background:rgba(51,65,85,.78);border-color:rgba(148,163,184,.4)}
        .btn-outline.active{background:rgba(59,130,246,.2);border-color:rgba(59,130,246,.55);color:#93c5fd}
        .pin-btn{width:100%;margin-top:14px;padding:13px}
        .err{color:#fca5a5;font-size:13px;margin-top:10px;min-height:18px}

        /* Redesigned Topbar matching mockup */
        .topbar{position:sticky;top:0;z-index:25;background:rgba(9,14,26,.92);backdrop-filter:blur(16px);border-bottom:1px solid var(--border);padding:14px 22px;display:flex;align-items:center;justify-content:space-between;gap:16px;flex-wrap:wrap}
        .top-left{display:flex;flex-direction:column;gap:5px;min-width:0}
        .title-row{display:flex;align-items:center;gap:10px;flex-wrap:wrap}
        .title-row h2{margin:0;font-size:20px;font-weight:700;letter-spacing:-.2px;color:#fff}
        .status-pill{display:inline-flex;align-items:center;gap:7px;padding:4px 11px;border-radius:999px;background:rgba(16,185,129,.12);border:1px solid rgba(16,185,129,.26);color:#34d399;font-size:12px;font-weight:600}
        .status-dot{width:7px;height:7px;border-radius:50%;background:#10b981;box-shadow:0 0 8px #10b981}
        .status-pill.transferring .status-dot{animation:pulseDot 1s infinite}
        @keyframes pulseDot{0%,100%{opacity:1;transform:scale(1)}50%{opacity:.4;transform:scale(.85)} }
        .meta-row{display:flex;align-items:center;gap:8px;font-size:13px;color:var(--muted);font-variant-numeric:tabular-nums}
        .cd-ring{width:18px;height:18px;transform:rotate(-90deg);flex-shrink:0}
        .cd-track{fill:none;stroke:rgba(148,163,184,.22);stroke-width:2.6}
        .cd-fill{fill:none;stroke:#10b981;stroke-width:2.6;stroke-linecap:round;transition:stroke-dashoffset .4s linear}

        .top-right{display:flex;align-items:center;gap:10px;flex-wrap:wrap}
        .dl-menu-wrap{position:relative;display:inline-flex}
        .dl-menu{position:absolute;top:calc(100% + 8px);right:0;min-width:250px;background:#0f172a;border:1px solid rgba(148,163,184,.24);border-radius:12px;padding:6px;box-shadow:0 18px 40px rgba(0,0,0,.55);z-index:40;display:none;flex-direction:column;gap:4px}
        .dl-menu.open{display:flex}
        .dl-opt{display:flex;flex-direction:column;align-items:flex-start;gap:2px;width:100%;background:transparent;border:none;border-radius:8px;padding:9px 11px;color:#f1f5f9;cursor:pointer;text-align:left;transition:background .12s}
        .dl-opt:hover{background:rgba(59,130,246,.18)}
        .dl-opt strong{font-size:13px;font-weight:600}
        .dl-opt span{font-size:11.5px;color:#94a3b8}
        .top-divider{width:1px;height:32px;background:rgba(148,163,184,.18);margin:0 4px}
        .speed-widget{display:flex;align-items:center;gap:10px;min-width:128px}
        .speed-icon{width:30px;height:30px;border-radius:50%;background:radial-gradient(circle at 30% 30%,rgba(59,130,246,.28),rgba(16,185,129,.14));border:1px solid rgba(56,189,248,.32);display:flex;align-items:center;justify-content:center;color:#38bdf8;flex-shrink:0}
        .speed-widget.busy .speed-icon{animation:spinSlow 2.4s linear infinite}
        @keyframes spinSlow{from{transform:rotate(0deg)}to{transform:rotate(360deg)} }
        .speed-main{font-size:13.5px;font-weight:700;color:#f1f5f9;font-variant-numeric:tabular-nums;line-height:1.2}
        .speed-sub{font-size:11.5px;color:var(--muted);line-height:1.25;margin-top:1px}
        @media(max-width:640px){.topbar{padding:12px 14px}.top-divider{display:none} }

        /* Photo Grid + Long-Press Selection Mode */
        .grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(130px,1fr));gap:8px;padding:14px}
        @media(min-width:640px){.grid{grid-template-columns:repeat(auto-fill,minmax(185px,1fr));gap:12px;padding:20px} }
        .tile{position:relative;aspect-ratio:1/1;background:#111827;border-radius:12px;overflow:hidden;cursor:pointer;border:2px solid rgba(148,163,184,.1);user-select:none;-webkit-user-select:none;-webkit-touch-callout:none;transition:border-color .15s,transform .15s}
        .tile img{width:100%;height:100%;object-fit:cover;display:block;transition:transform .2s;pointer-events:none}
        .tile:hover img{transform:scale(1.03)}
        .tile.selected{border-color:#10b981;box-shadow:0 0 0 2px rgba(16,185,129,.35)}
        .tile.selected img{transform:scale(.94);border-radius:8px}
        .tile-check{position:absolute;top:8px;left:8px;width:24px;height:24px;border-radius:50%;border:2px solid rgba(255,255,255,.85);background:rgba(15,23,42,.48);display:flex;align-items:center;justify-content:center;color:#fff;font-size:13px;font-weight:700;opacity:0;transition:opacity .15s,background .15s,border-color .15s;z-index:3}
        .tile:hover .tile-check,.grid.selecting .tile-check,.tile.selected .tile-check{opacity:1}
        .tile.selected .tile-check{background:#10b981;border-color:#10b981}
        .vid-badge{position:absolute;right:7px;bottom:7px;background:rgba(0,0,0,.74);color:#fff;font-size:11px;font-weight:600;padding:2px 8px;border-radius:6px}
        .sel-bar{position:sticky;top:68px;z-index:22;margin:10px 14px 0;padding:10px 14px;border-radius:12px;background:rgba(15,23,42,.95);backdrop-filter:blur(14px);border:1px solid rgba(16,185,129,.42);box-shadow:0 12px 32px rgba(0,0,0,.45);display:flex;align-items:center;justify-content:space-between;gap:10px;flex-wrap:wrap}
        .sel-left{display:flex;align-items:center;gap:10px;font-size:13.5px;font-weight:600;color:#f8fafc}
        .sel-actions{display:flex;align-items:center;gap:8px;flex-wrap:wrap}

        /* File Manager Panel (Quản lý tệp) */
        .fm-wrap{max-width:1080px;margin:16px auto;padding:0 16px 32px}
        .fm-bar{display:flex;align-items:center;justify-content:space-between;gap:12px;flex-wrap:wrap;background:var(--card);border:1px solid var(--border);border-radius:12px;padding:10px 14px;margin-bottom:12px}
        .fm-check-all{display:inline-flex;align-items:center;gap:8px;font-size:13px;color:#e2e8f0;cursor:pointer;user-select:none}
        .fm-list{display:flex;flex-direction:column;gap:8px}
        .fm-row{display:flex;align-items:center;gap:12px;background:var(--card);border:1px solid var(--border);border-radius:12px;padding:9px 12px;transition:border-color .15s}
        .fm-row:hover{border-color:rgba(59,130,246,.45)}
        .fm-row input[type=checkbox]{width:17px;height:17px;accent-color:#10b981;cursor:pointer;flex-shrink:0}
        .fm-thumb{width:46px;height:46px;border-radius:8px;object-fit:cover;background:#0f172a;flex-shrink:0;cursor:pointer}
        .fm-info{flex:1;min-width:0;cursor:pointer}
        .fm-name{font-size:13.5px;font-weight:600;color:#f1f5f9;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
        .fm-meta{font-size:12px;color:var(--muted);margin-top:2px}
        .fm-dl{padding:7px 12px;font-size:12.5px}

        /* Lightbox */
        .lightbox{position:fixed;inset:0;z-index:50;background:rgba(0,0,0,.95);display:none;flex-direction:column}
        .lightbox.open{display:flex}
        .lb-top{display:flex;align-items:center;justify-content:space-between;padding:10px 14px;gap:10px;background:rgba(0,0,0,.55)}
        .lb-name{font-size:13.5px;color:#e2e8f0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
        .lb-actions{display:flex;gap:8px;flex-shrink:0}
        .lb-stage{flex:1;display:flex;align-items:center;justify-content:center;position:relative;overflow:hidden;padding:8px;user-select:none;-webkit-user-select:none;touch-action:pan-y;cursor:grab}
        .lb-stage.dragging{cursor:grabbing}
        .lb-stage img,.lb-stage video{max-width:100%;max-height:100%;object-fit:contain;border-radius:6px;user-select:none;-webkit-user-select:none;-webkit-user-drag:none;transition:transform .22s ease,opacity .22s ease}
        .lb-stage.dragging img,.lb-stage.dragging video{transition:none}
        .nav-btn{position:absolute;top:50%;transform:translateY(-50%);background:rgba(15,23,42,.74);color:#fff;border:1px solid rgba(255,255,255,.16);width:42px;height:42px;border-radius:50%;font-size:20px;cursor:pointer;display:flex;align-items:center;justify-content:center}
        .nav-prev{left:12px}.nav-next{right:12px}
        .hidden{display:none!important}
        </style>
        </head>
        <body>
        <div id="pinView" class="pin-wrap">
          <div class="pin-card">
            <div class="badge"><span class="status-dot"></span>LocalVault · Chia sẻ LAN</div>
            <h1>{{safeTitle}}</h1>
            <p>Nhập mã PIN 6 số hiển thị trên máy tính để xem và tải ảnh gốc.</p>
            <input id="pinInput" class="pin-input" type="tel" inputmode="numeric" maxlength="6" autocomplete="one-time-code" placeholder="••••••" />
            <button id="pinSubmit" class="btn btn-grad pin-btn" type="button">Mở album</button>
            <div id="pinErr" class="err"></div>
          </div>
        </div>

        <div id="galleryView" class="hidden">
          <header class="topbar">
            <div class="top-left">
              <div class="title-row">
                <h2 id="albumTitle">{{safeTitle}}</h2>
                <span id="statusPill" class="status-pill"><span class="status-dot"></span><span id="statusText">Active transfer</span></span>
              </div>
              <div class="meta-row">
                <span id="itemCount">Đang tải…</span>
                <span>·</span>
                <span>Còn lại <strong id="countdown" style="color:#cbd5e1;font-weight:600">--:--</strong></span>
                <svg class="cd-ring" viewBox="0 0 24 24" aria-hidden="true">
                  <circle class="cd-track" cx="12" cy="12" r="9.5"></circle>
                  <circle id="cdFill" class="cd-fill" cx="12" cy="12" r="9.5" stroke-dasharray="59.69" stroke-dashoffset="0"></circle>
                </svg>
              </div>
            </div>

            <div class="top-right">
              <div class="dl-menu-wrap">
                <button id="btnZip" class="btn btn-grad" type="button">
                  <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><path d="M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4"/><polyline points="7 10 12 15 17 10"/><line x1="12" y1="15" x2="12" y2="3"/></svg>
                  <span id="btnZipLabel">Tải tất cả</span>
                  <svg width="13" height="13" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round"><polyline points="6 9 12 15 18 9"/></svg>
                </button>
                <div id="dlMenu" class="dl-menu">
                  <button id="optDlZip" class="dl-opt" type="button">
                    <strong>Tải gói .zip (1 tệp)</strong>
                    <span>Đóng gói nhanh không nén, tiện lưu cả album</span>
                  </button>
                  <button id="optDlRaw" class="dl-opt" type="button">
                    <strong>Tải từng tệp gốc (không đóng gói)</strong>
                    <span>Tải trực tiếp từng ảnh/video gốc về máy</span>
                  </button>
                </div>
              </div>
              <button id="btnFileMgr" class="btn btn-outline" type="button">
                <svg width="16" height="16" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M22 19a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h5l2 3h9a2 2 0 0 1 2 2z"/></svg>
                <span>Quản lý tệp</span>
              </button>
              <div class="top-divider"></div>
              <div id="speedWidget" class="speed-widget">
                <div class="speed-icon">
                  <svg width="15" height="15" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 2v4"/><path d="M12 18v4"/><path d="M4.93 4.93l2.83 2.83"/><path d="M16.24 16.24l2.83 2.83"/><path d="M2 12h4"/><path d="M18 12h4"/></svg>
                </div>
                <div>
                  <div id="speedText" class="speed-main">LAN · Sẵn sàng</div>
                  <div id="totalSizeText" class="speed-sub">0 MB tổng cộng</div>
                </div>
              </div>
            </div>
          </header>

          <div id="gridSelBar" class="sel-bar hidden">
            <div class="sel-left">
              <button id="btnGridSelClear" class="btn btn-outline" style="padding:5px 10px" type="button">✕</button>
              <span id="gridSelText">Đã chọn 0 mục</span>
              <button id="btnGridSelAll" class="btn btn-outline" style="padding:5px 10px;font-size:12px" type="button">Chọn tất cả</button>
            </div>
            <div class="sel-actions">
              <button id="btnGridSelRaw" class="btn btn-outline" type="button">Tải lẻ</button>
              <button id="btnGridSelZip" class="btn btn-grad" type="button">Tải .zip</button>
            </div>
          </div>

          <div id="grid" class="grid"></div>

          <div id="fileMgrView" class="fm-wrap hidden">
            <div class="fm-bar">
              <label class="fm-check-all">
                <input id="fmSelectAll" type="checkbox" />
                <span id="fmSelSummary">Chọn tệp để tải riêng</span>
              </label>
              <div style="display:flex;gap:8px;flex-wrap:wrap">
                <button id="btnRawSelected" class="btn btn-outline hidden" type="button">Tải từng tệp đã chọn</button>
                <button id="btnZipSelected" class="btn btn-grad hidden" type="button">Tải các tệp đã chọn (.zip)</button>
              </div>
            </div>
            <div id="fmList" class="fm-list"></div>
          </div>
        </div>

        <div id="lightbox" class="lightbox">
          <div class="lb-top">
            <div id="lbName" class="lb-name"></div>
            <div class="lb-actions">
              <a id="lbDownload" class="btn btn-grad" href="#">Tải gốc</a>
              <button id="lbClose" class="btn btn-outline" type="button">Đóng</button>
            </div>
          </div>
          <div id="lbStage" class="lb-stage">
            <button id="lbPrev" class="nav-btn nav-prev" type="button">‹</button>
            <img id="lbImg" class="hidden" draggable="false" alt="" />
            <video id="lbVid" class="hidden" controls playsinline></video>
            <button id="lbNext" class="nav-btn nav-next" type="button">›</button>
          </div>
        </div>

        <script>
        (function(){
          const token = {{tokenJson}};
          const base = '/s/' + encodeURIComponent(token);
          const CIRC = 2 * Math.PI * 9.5;
          let authed = {{authedJs}};
          let items = [];
          let curIdx = -1;
          let remain = {{remainingSec}};
          let totalDur = {{totalDurSec}};
          let totalBytes = 0;
          let fileMgrOpen = false;
          let selectedIds = new Set();

          const pinView = document.getElementById('pinView');
          const galleryView = document.getElementById('galleryView');
          const pinInput = document.getElementById('pinInput');
          const pinSubmit = document.getElementById('pinSubmit');
          const pinErr = document.getElementById('pinErr');
          const grid = document.getElementById('grid');
          const fileMgrView = document.getElementById('fileMgrView');
          const fmList = document.getElementById('fmList');
          const fmSelectAll = document.getElementById('fmSelectAll');
          const fmSelSummary = document.getElementById('fmSelSummary');
          const btnZipSelected = document.getElementById('btnZipSelected');
          const btnRawSelected = document.getElementById('btnRawSelected');
          const dlMenu = document.getElementById('dlMenu');
          const optDlZip = document.getElementById('optDlZip');
          const optDlRaw = document.getElementById('optDlRaw');
          const gridSelBar = document.getElementById('gridSelBar');
          const gridSelText = document.getElementById('gridSelText');
          const btnGridSelClear = document.getElementById('btnGridSelClear');
          const btnGridSelAll = document.getElementById('btnGridSelAll');
          const btnGridSelRaw = document.getElementById('btnGridSelRaw');
          const btnGridSelZip = document.getElementById('btnGridSelZip');
          const tileMap = new Map();
          const cbMap = new Map();
          const itemCount = document.getElementById('itemCount');
          const countdown = document.getElementById('countdown');
          const cdFill = document.getElementById('cdFill');
          const statusPill = document.getElementById('statusPill');
          const statusText = document.getElementById('statusText');
          const speedWidget = document.getElementById('speedWidget');
          const speedText = document.getElementById('speedText');
          const totalSizeText = document.getElementById('totalSizeText');
          const btnZip = document.getElementById('btnZip');
          const btnZipLabel = document.getElementById('btnZipLabel');
          const btnFileMgr = document.getElementById('btnFileMgr');
          const lb = document.getElementById('lightbox');
          const lbImg = document.getElementById('lbImg');
          const lbVid = document.getElementById('lbVid');
          const lbName = document.getElementById('lbName');
          const lbDownload = document.getElementById('lbDownload');

          function fmtDur(ms){
            if(!ms || ms <= 0) return 'VIDEO';
            const s = Math.floor(ms/1000), m = Math.floor(s/60), r = s%60;
            return m + ':' + String(r).padStart(2,'0');
          }
          function fmtBytes(b){
            if(!b || b <= 0) return '0 B';
            if(b < 1024) return b + ' B';
            if(b < 1048576) return (b/1024).toFixed(1) + ' KB';
            if(b < 1073741824) return (b/1048576).toFixed(b >= 10485760 ? 0 : 1) + ' MB';
            return (b/1073741824).toFixed(2) + ' GB';
          }
          function fmtRemain(s){
            const m = Math.floor(s/60), r = s%60;
            return String(m).padStart(2,'0') + ':' + String(r).padStart(2,'0');
          }
          function updateRing(){
            countdown.textContent = fmtRemain(remain);
            const ratio = totalDur > 0 ? Math.max(0, Math.min(1, remain / totalDur)) : 0;
            cdFill.setAttribute('stroke-dashoffset', String(CIRC * (1 - ratio)));
          }
          setInterval(()=>{
            if(remain > 0) remain--;
            updateRing();
          }, 1000);
          updateRing();

          async function downloadZipWithSpeed(ids){
            const url = ids && ids.length > 0
              ? base + '/zip?ids=' + encodeURIComponent(ids.join(','))
              : base + '/zip';
            btnZip.disabled = true;
            btnZipSelected.disabled = true;
            statusPill.classList.add('transferring');
            statusText.textContent = 'Đang truyền tải…';
            speedWidget.classList.add('busy');
            speedText.textContent = 'Đang kết nối…';
            const prevLabel = btnZipLabel.textContent;
            btnZipLabel.textContent = 'Đang tải (.zip)…';
            try{
              const res = await fetch(url);
              if(!res.ok) throw new Error('HTTP ' + res.status);
              if(!res.body || !res.body.getReader){
                window.location.href = url;
                return;
              }
              const reader = res.body.getReader();
              const chunks = [];
              let received = 0;
              const start = performance.now();
              let lastTick = start;
              while(true){
                const {done, value} = await reader.read();
                if(done) break;
                chunks.push(value);
                received += value.byteLength;
                const now = performance.now();
                if(now - lastTick >= 200){
                  const secs = Math.max(0.05, (now - start) / 1000);
                  const mbps = (received / 1048576) / secs;
                  speedText.textContent = mbps.toFixed(1) + ' MB/s';
                  lastTick = now;
                }
              }
              const totalSec = Math.max(0.05, (performance.now() - start) / 1000);
              speedText.textContent = ((received / 1048576) / totalSec).toFixed(1) + ' MB/s';
              const blob = new Blob(chunks, {type: 'application/zip'});
              const a = document.createElement('a');
              a.href = URL.createObjectURL(blob);
              a.download = (document.getElementById('albumTitle').textContent || 'LocalVault') + '.zip';
              document.body.appendChild(a);
              a.click();
              setTimeout(()=>{ URL.revokeObjectURL(a.href); a.remove(); }, 2000);
            } catch {
              window.location.href = url;
            } finally {
              btnZip.disabled = false;
              btnZipSelected.disabled = false;
              btnZipLabel.textContent = prevLabel;
              statusPill.classList.remove('transferring');
              statusText.textContent = 'Active transfer';
              speedWidget.classList.remove('busy');
            }
          }

          async function downloadFilesIndividually(targetItems){
            if(!targetItems || targetItems.length === 0) return;
            btnZip.disabled = true;
            btnZipSelected.disabled = true;
            btnRawSelected.disabled = true;
            statusPill.classList.add('transferring');
            statusText.textContent = 'Đang tải trực tiếp…';
            speedWidget.classList.add('busy');
            const prevLabel = btnZipLabel.textContent;
            let totalReceived = 0;
            const start = performance.now();
            try{
              for(let i = 0; i < targetItems.length; i++){
                const it = targetItems[i];
                btnZipLabel.textContent = 'Đang tải ' + (i + 1) + '/' + targetItems.length + '…';
                const url = base + '/file/' + it.id + '?download=1';
                try{
                  const res = await fetch(url);
                  if(!res.ok) continue;
                  const blob = await res.blob();
                  totalReceived += blob.size;
                  const secs = Math.max(0.05, (performance.now() - start) / 1000);
                  speedText.textContent = ((totalReceived / 1048576) / secs).toFixed(1) + ' MB/s';
                  const a = document.createElement('a');
                  a.href = URL.createObjectURL(blob);
                  a.download = it.fileName || ('file_' + it.id);
                  document.body.appendChild(a);
                  a.click();
                  setTimeout(()=>{ URL.revokeObjectURL(a.href); a.remove(); }, 2500);
                } catch {
                  const a = document.createElement('a');
                  a.href = url;
                  a.download = it.fileName || ('file_' + it.id);
                  document.body.appendChild(a);
                  a.click();
                  a.remove();
                }
                if(i + 1 < targetItems.length) await new Promise(r => setTimeout(r, 320));
              }
            } finally {
              btnZip.disabled = false;
              btnZipSelected.disabled = false;
              btnRawSelected.disabled = false;
              btnZipLabel.textContent = prevLabel;
              statusPill.classList.remove('transferring');
              statusText.textContent = 'Active transfer';
              speedWidget.classList.remove('busy');
            }
          }

          btnZip.addEventListener('click', e => {
            e.stopPropagation();
            dlMenu.classList.toggle('open');
          });
          document.addEventListener('click', () => dlMenu.classList.remove('open'));
          optDlZip.addEventListener('click', () => { dlMenu.classList.remove('open'); downloadZipWithSpeed(null); });
          optDlRaw.addEventListener('click', () => { dlMenu.classList.remove('open'); downloadFilesIndividually(items); });
          btnZipSelected.addEventListener('click', () => downloadZipWithSpeed(Array.from(selectedIds)));
          btnRawSelected.addEventListener('click', () => downloadFilesIndividually(items.filter(x => selectedIds.has(x.id))));
          btnGridSelZip.addEventListener('click', () => downloadZipWithSpeed(Array.from(selectedIds)));
          btnGridSelRaw.addEventListener('click', () => downloadFilesIndividually(items.filter(x => selectedIds.has(x.id))));
          btnGridSelClear.addEventListener('click', () => { selectedIds.clear(); syncSelectionVisuals(); });
          btnGridSelAll.addEventListener('click', () => {
            if(selectedIds.size === items.length) selectedIds.clear();
            else items.forEach(it => selectedIds.add(it.id));
            syncSelectionVisuals();
          });

          function toggleItemSelection(id){
            if(selectedIds.has(id)) selectedIds.delete(id);
            else selectedIds.add(id);
            syncSelectionVisuals();
          }

          function syncSelectionVisuals(){
            const cnt = selectedIds.size;
            grid.classList.toggle('selecting', cnt > 0);
            gridSelBar.classList.toggle('hidden', cnt === 0 || fileMgrOpen);
            tileMap.forEach((el, id) => {
              const sel = selectedIds.has(id);
              el.classList.toggle('selected', sel);
              const chk = el.querySelector('.tile-check');
              if(chk) chk.textContent = sel ? '✓' : '';
            });
            cbMap.forEach((cb, id) => { cb.checked = selectedIds.has(id); });
            updateSelectionUi();
          }

          btnFileMgr.addEventListener('click', () => {
            fileMgrOpen = !fileMgrOpen;
            btnFileMgr.classList.toggle('active', fileMgrOpen);
            grid.classList.toggle('hidden', fileMgrOpen);
            fileMgrView.classList.toggle('hidden', !fileMgrOpen);
            gridSelBar.classList.toggle('hidden', selectedIds.size === 0 || fileMgrOpen);
          });

          function updateSelectionUi(){
            const cnt = selectedIds.size;
            if(cnt === 0){
              fmSelSummary.textContent = 'Chọn tệp để tải riêng (' + items.length + ' tệp)';
              btnZipSelected.classList.add('hidden');
              btnRawSelected.classList.add('hidden');
            } else {
              let selBytes = 0;
              items.forEach(it => { if(selectedIds.has(it.id)) selBytes += (it.fileSize || 0); });
              const bytesStr = fmtBytes(selBytes);
              fmSelSummary.textContent = 'Đã chọn ' + cnt + ' tệp (' + bytesStr + ')';
              gridSelText.textContent = 'Đã chọn ' + cnt + ' mục (' + bytesStr + ')';
              btnGridSelAll.textContent = cnt === items.length ? 'Bỏ chọn tất cả' : 'Chọn tất cả';
              btnGridSelRaw.textContent = 'Tải lẻ ' + cnt + ' tệp';
              btnGridSelZip.textContent = 'Tải ' + cnt + ' tệp (.zip)';
              btnZipSelected.textContent = 'Tải ' + cnt + ' tệp (.zip)';
              btnRawSelected.textContent = 'Tải lẻ ' + cnt + ' tệp';
              btnZipSelected.classList.remove('hidden');
              btnRawSelected.classList.remove('hidden');
            }
            fmSelectAll.checked = items.length > 0 && cnt === items.length;
          }

          fmSelectAll.addEventListener('change', () => {
            selectedIds.clear();
            if(fmSelectAll.checked) items.forEach(it => selectedIds.add(it.id));
            syncSelectionVisuals();
          });

          async function submitPin(){
            const pin = pinInput.value.trim();
            if(pin.length < 4){ pinErr.textContent = 'Vui lòng nhập đủ mã PIN 6 số.'; return; }
            pinSubmit.disabled = true; pinErr.textContent = '';
            try{
              const res = await fetch(base + '/auth', {
                method: 'POST',
                headers: {'Content-Type': 'application/json'},
                body: JSON.stringify({pin})
              });
              if(res.ok){
                authed = true;
                await loadGallery();
              } else {
                const data = await res.json().catch(()=>({}));
                pinErr.textContent = data.message || 'Mã PIN không đúng.';
                pinInput.select();
              }
            } catch {
              pinErr.textContent = 'Không kết nối được tới máy tính.';
            } finally {
              pinSubmit.disabled = false;
            }
          }
          pinSubmit.addEventListener('click', submitPin);
          pinInput.addEventListener('keydown', e => { if(e.key === 'Enter') submitPin(); });

          async function loadGallery(){
            pinView.classList.add('hidden');
            galleryView.classList.remove('hidden');
            const res = await fetch(base + '/api/items');
            if(res.status === 401){
              galleryView.classList.add('hidden');
              pinView.classList.remove('hidden');
              return;
            }
            if(!res.ok){
              itemCount.textContent = 'Liên kết đã hết hạn hoặc bị dừng.';
              return;
            }
            const data = await res.json();
            items = data.items || [];
            remain = data.remainingSeconds || remain;
            totalDur = data.totalDurationSeconds || totalDur;
            totalBytes = data.totalBytes || items.reduce((acc, x) => acc + (x.fileSize || 0), 0);
            updateRing();

            itemCount.textContent = items.length + ' mục';
            totalSizeText.textContent = fmtBytes(totalBytes) + ' tổng cộng';
            btnZip.classList.toggle('hidden', items.length === 0);

            grid.innerHTML = '';
            fmList.innerHTML = '';
            selectedIds.clear();
            tileMap.clear();
            cbMap.clear();
            const gFrag = document.createDocumentFragment();
            const fFrag = document.createDocumentFragment();

            items.forEach((it, idx) => {
              // Grid tile with long-press selection + desktop checkmark
              const div = document.createElement('div');
              div.className = 'tile';
              const chk = document.createElement('div');
              chk.className = 'tile-check';
              chk.title = 'Chọn mục này';
              chk.addEventListener('click', e => {
                e.stopPropagation();
                toggleItemSelection(it.id);
              });
              div.appendChild(chk);

              const img = document.createElement('img');
              img.loading = 'lazy';
              img.src = base + '/thumb/' + it.id;
              img.alt = it.fileName || '';
              div.appendChild(img);
              if(it.mediaType === 1){
                const b = document.createElement('div');
                b.className = 'vid-badge';
                b.textContent = '▶ ' + fmtDur(it.durationMs);
                div.appendChild(b);
              }

              let holdTimer = null;
              let longPressed = false;
              let startX = 0, startY = 0;
              const clearHold = () => { if(holdTimer){ clearTimeout(holdTimer); holdTimer = null; } };
              div.addEventListener('pointerdown', e => {
                if(e.button !== undefined && e.button !== 0) return;
                longPressed = false;
                startX = e.clientX; startY = e.clientY;
                clearHold();
                holdTimer = setTimeout(() => {
                  longPressed = true;
                  if(navigator.vibrate) try { navigator.vibrate(18); } catch {}
                  toggleItemSelection(it.id);
                }, 380);
              });
              div.addEventListener('pointermove', e => {
                if(holdTimer && (Math.abs(e.clientX - startX) > 10 || Math.abs(e.clientY - startY) > 10)) clearHold();
              });
              div.addEventListener('pointerup', clearHold);
              div.addEventListener('pointercancel', clearHold);
              div.addEventListener('contextmenu', e => e.preventDefault());
              div.addEventListener('click', () => {
                if(longPressed){ longPressed = false; return; }
                if(selectedIds.size > 0) toggleItemSelection(it.id);
                else openLightbox(idx);
              });

              tileMap.set(it.id, div);
              gFrag.appendChild(div);

              // File manager row
              const row = document.createElement('div');
              row.className = 'fm-row';
              const cb = document.createElement('input');
              cb.type = 'checkbox';
              cb.addEventListener('change', () => {
                if(cb.checked) selectedIds.add(it.id);
                else selectedIds.delete(it.id);
                syncSelectionVisuals();
              });
              cbMap.set(it.id, cb);
              const th = document.createElement('img');
              th.className = 'fm-thumb';
              th.loading = 'lazy';
              th.src = base + '/thumb/' + it.id;
              th.addEventListener('click', () => openLightbox(idx));

              const info = document.createElement('div');
              info.className = 'fm-info';
              info.addEventListener('click', () => openLightbox(idx));
              const nm = document.createElement('div');
              nm.className = 'fm-name';
              nm.textContent = it.fileName || ('#' + it.id);
              const mt = document.createElement('div');
              mt.className = 'fm-meta';
              const kindStr = it.mediaType === 1 ? ('Video · ' + fmtDur(it.durationMs)) : (it.mediaType === 2 ? 'Live Photo' : 'Ảnh');
              const dimStr = (it.width > 0 && it.height > 0) ? (' · ' + it.width + '×' + it.height) : '';
              mt.textContent = kindStr + dimStr + ' · ' + fmtBytes(it.fileSize);
              info.appendChild(nm);
              info.appendChild(mt);

              const dl = document.createElement('a');
              dl.className = 'btn btn-outline fm-dl';
              dl.href = base + '/file/' + it.id + '?download=1';
              dl.textContent = 'Tải gốc';

              row.appendChild(cb);
              row.appendChild(th);
              row.appendChild(info);
              row.appendChild(dl);
              fFrag.appendChild(row);
            });
            grid.appendChild(gFrag);
            fmList.appendChild(fFrag);
            updateSelectionUi();
          }

          function openLightbox(idx){
            if(idx < 0 || idx >= items.length) return;
            curIdx = idx;
            const it = items[idx];
            lbName.textContent = (idx + 1) + '/' + items.length + ' · ' + (it.fileName || ('#' + it.id));
            lbDownload.href = base + '/file/' + it.id + '?download=1';
            lbImg.style.transform = ''; lbImg.style.opacity = '';
            lbVid.style.transform = ''; lbVid.style.opacity = '';
            lbVid.pause(); lbVid.removeAttribute('src'); lbVid.load();
            if(it.mediaType === 1){
              lbImg.classList.add('hidden');
              lbVid.classList.remove('hidden');
              lbVid.src = base + '/file/' + it.id;
            } else {
              lbVid.classList.add('hidden');
              lbImg.classList.remove('hidden');
              lbImg.src = base + '/file/' + it.id;
            }
            lb.classList.add('open');
          }
          function closeLightbox(){
            lbVid.pause(); lbVid.removeAttribute('src'); lbVid.load();
            lb.classList.remove('open');
          }
          document.getElementById('lbClose').addEventListener('click', closeLightbox);
          document.getElementById('lbPrev').addEventListener('click', () => openLightbox((curIdx - 1 + items.length) % items.length));
          document.getElementById('lbNext').addEventListener('click', () => openLightbox((curIdx + 1) % items.length));

          // Smooth horizontal swipe / mouse-drag navigation in lightbox
          const lbStage = document.getElementById('lbStage');
          let swActive = false, swStartX = 0, swStartY = 0, swDx = 0, swLocked = false;
          function activeLbMedia(){ return lbVid.classList.contains('hidden') ? lbImg : lbVid; }
          lbStage.addEventListener('pointerdown', e => {
            if(items.length <= 1) return;
            if(e.target.closest('button') || (e.target === lbVid && e.clientY > lbVid.getBoundingClientRect().bottom - 52)) return;
            if(e.button !== undefined && e.button !== 0) return;
            swActive = true; swLocked = false; swDx = 0;
            swStartX = e.clientX; swStartY = e.clientY;
            lbStage.classList.add('dragging');
            try { lbStage.setPointerCapture(e.pointerId); } catch {}
          });
          lbStage.addEventListener('pointermove', e => {
            if(!swActive) return;
            const dx = e.clientX - swStartX;
            const dy = e.clientY - swStartY;
            if(!swLocked){
              if(Math.abs(dx) > 8 && Math.abs(dx) > Math.abs(dy)) swLocked = true;
              else if(Math.abs(dy) > 14){ swActive = false; lbStage.classList.remove('dragging'); return; }
              else return;
            }
            swDx = dx;
            const el = activeLbMedia();
            el.style.transform = 'translateX(' + (dx * 0.72) + 'px)';
            el.style.opacity = String(Math.max(0.35, 1 - Math.abs(dx) / 520));
          });
          function finishSwipe(e){
            if(!swActive) return;
            swActive = false;
            lbStage.classList.remove('dragging');
            try { if(e && e.pointerId !== undefined) lbStage.releasePointerCapture(e.pointerId); } catch {}
            const el = activeLbMedia();
            if(swLocked && Math.abs(swDx) > 55){
              if(swDx < 0) openLightbox((curIdx + 1) % items.length);
              else openLightbox((curIdx - 1 + items.length) % items.length);
            } else {
              el.style.transform = '';
              el.style.opacity = '';
            }
            swDx = 0; swLocked = false;
          }
          lbStage.addEventListener('pointerup', finishSwipe);
          lbStage.addEventListener('pointercancel', finishSwipe);
          document.addEventListener('keydown', e => {
            if(e.key === 'Escape' && !lb.classList.contains('open') && selectedIds.size > 0){
              selectedIds.clear();
              syncSelectionVisuals();
              return;
            }
            if(!lb.classList.contains('open')) return;
            if(e.key === 'Escape') closeLightbox();
            if(e.key === 'ArrowLeft') openLightbox((curIdx - 1 + items.length) % items.length);
            if(e.key === 'ArrowRight') openLightbox((curIdx + 1) % items.length);
          });

          if(authed) loadGallery();
          else pinInput.focus();
        })();
        </script>
        </body>
        </html>
        """;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _cleanupTimer.Dispose(); } catch { }
        try { Service.RevokeAll(); } catch { }
        var server = _app;
        _app = null;
        ActivePort = 0;
        if (server != null)
        {
            // Chạy trên ThreadPool với timeout ngắn để tuyệt đối không deadlock WPF UI thread khi đóng app
            try
            {
                Task.Run(async () =>
                {
                    using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(800));
                    try { await server.StopAsync(stopCts.Token).ConfigureAwait(false); } catch { }
                    try { await server.DisposeAsync().ConfigureAwait(false); } catch { }
                }).Wait(TimeSpan.FromSeconds(1));
            }
            catch { }
        }
        try { _lifecycleLock.Dispose(); } catch { }
        try { _thumbRenderGate.Dispose(); } catch { }
    }
}
