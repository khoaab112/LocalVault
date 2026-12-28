using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using ImageMagick;
using LocalVault.Core.Models;
using LocalVault.Core.Sync;
using Microsoft.AspNetCore.Http;

namespace LocalVault.App;

internal sealed partial class PhoneHost
{
    readonly ConcurrentDictionary<string, CancellationTokenSource> browseCancels = new();

    public void NotifyBrowsePermissionChanged(string deviceId, IReadOnlyList<string>? affectedJobIds = null)
    {
        if (browseCancels.TryRemove(deviceId, out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
        if (affectedJobIds != null)
        {
            foreach (var jobId in affectedJobIds)
                CancelDownloadStream(jobId);
        }
    }

    CancellationToken GetBrowseToken(string deviceId)
    {
        var cts = browseCancels.GetOrAdd(deviceId, _ => new CancellationTokenSource());
        if (cts.IsCancellationRequested)
        {
            browseCancels.TryRemove(deviceId, out _);
            cts = browseCancels.GetOrAdd(deviceId, _ => new CancellationTokenSource());
        }
        return cts.Token;
    }

    object BuildBrowseConfigSummary(string deviceId)
    {
        var perm = Store.GetBrowsePermission(deviceId);
        return new
        {
            enabled = perm.Enabled,
            mode = perm.Mode,
            version = perm.Version,
            albumCount = perm.AlbumIds.Length
        };
    }

    record BrowseAlbumsRequest(string? Search);
    record BrowseItemsRequest(string? Filter, long? AlbumId, string? Search, string? CursorDate, long? CursorId, int Limit = 60, long? PersonId = null, string? PlaceName = null, string? Direction = null);
    record BrowseMediaRequest(long MediaId, bool LiveVideo = false);
    record BrowseStreamRequest(long MediaId, long Offset, int Length, bool LiveVideo = false);
    record BrowseDownloadRequest(long[]? MediaIds, string[]? ExistingHashes);

    object HandleBrowseJsonEndpoint(Phone p, string path, JsonDocument body)
    {
        switch (path)
        {
            case "/browse/albums":
            {
                var q = body.Deserialize<BrowseAlbumsRequest>(JsonSerializerOptions.Web) ?? new BrowseAlbumsRequest(null);
                var (ver, albums) = Store.BrowseAlbums(p, q.Search);
                return new
                {
                    permissionVersion = ver,
                    albums = albums.Select(a => new
                    {
                        id = a.Id,
                        name = a.Name,
                        count = a.Count,
                        coverMediaId = a.CoverMediaId
                    }).ToArray()
                };
            }
            case "/browse/explore":
            {
                var ex = Store.BrowseExplore(p);
                return new
                {
                    permissionVersion = ex.PermissionVersion,
                    counts = new
                    {
                        photos = ex.PhotosCount,
                        favorites = ex.FavoritesCount,
                        videos = ex.VideosCount,
                        screenshots = ex.ScreenshotsCount,
                        documents = ex.DocumentsCount,
                        livePhotos = ex.LivePhotosCount,
                        locked = ex.LockedCount,
                        trash = ex.TrashCount,
                        archived = ex.ArchivedCount
                    },
                    albums = ex.Albums.Select(a => new { id = a.Id, name = a.Name, count = a.Count, coverMediaId = a.CoverMediaId }).ToArray(),
                    people = ex.People.Select(g => new { id = g.Id, name = g.Name, count = g.Count, coverMediaId = g.CoverMediaId }).ToArray(),
                    places = ex.Places.Select(g => new { name = g.Name, count = g.Count, coverMediaId = g.CoverMediaId }).ToArray()
                };
            }
            case "/browse/timeline":
            {
                var q = body.Deserialize<BrowseItemsRequest>(JsonSerializerOptions.Web) ?? new BrowseItemsRequest(null, null, null, null, null);
                var tl = Store.BrowseTimeline(p, new BrowseMediaQuery(
                    Filter: q.Filter ?? "all",
                    AlbumId: q.AlbumId,
                    Search: q.Search,
                    CursorDate: null,
                    CursorId: null,
                    Limit: 1,
                    PersonId: q.PersonId,
                    PlaceName: q.PlaceName));
                return new
                {
                    permissionVersion = tl.PermissionVersion,
                    totalCount = tl.TotalCount,
                    buckets = tl.Buckets.Select(b => new
                    {
                        year = b.Year,
                        month = b.Month,
                        day = b.Day,
                        count = b.Count,
                        offset = b.Offset,
                        jumpCursorDate = b.JumpCursorDate
                    })
                };
            }

            case "/browse/items":
            {
                var q = body.Deserialize<BrowseItemsRequest>(JsonSerializerOptions.Web) ?? new BrowseItemsRequest(null, null, null, null, null);
                var page = Store.BrowseMedia(p, new BrowseMediaQuery(
                    q.Filter ?? "all",
                    q.AlbumId,
                    q.Search,
                    q.CursorDate,
                    q.CursorId,
                    q.Limit,
                    q.PersonId,
                    q.PlaceName,
                    q.Direction));
                return new
                {
                    permissionVersion = page.PermissionVersion,
                    totalCount = page.TotalCount,
                    hasMore = page.HasMore,
                    nextCursorDate = page.NextCursorDate,
                    nextCursorId = page.NextCursorId,
                    firstCursorDate = page.FirstCursorDate,
                    firstCursorId = page.FirstCursorId,
                    items = page.Items.Select(i => new
                    {
                        id = i.Id,
                        name = i.Name,
                        sha256 = i.Sha256,
                        size = i.Size,
                        mediaType = (int)i.MediaType,
                        width = i.Width,
                        height = i.Height,
                        durationMs = i.DurationMs,
                        dateTakenMs = i.DateTakenMs,
                        isFavorite = i.IsFavorite,
                        hasThumb = i.HasThumbnail,
                        linkedOnPhone = i.LinkedOnPhone
                    }).ToArray()
                };
            }
            case "/browse/download":
            {
                var q = body.Deserialize<BrowseDownloadRequest>(JsonSerializerOptions.Web)
                    ?? throw new InvalidDataException("Thiếu danh sách mục cần tải.");
                if (q.MediaIds == null || q.MediaIds.Length == 0 || q.MediaIds.Length > 2000)
                    throw new InvalidDataException("Danh sách mục cần tải không hợp lệ.");
                var existing = q.ExistingHashes != null
                    ? new HashSet<string>(q.ExistingHashes, StringComparer.OrdinalIgnoreCase)
                    : null;
                var job = Store.CreateOrMergeBrowseDownloadJob(p, q.MediaIds, existing);
                RequestUsbDownload(p.Id);
                return new
                {
                    ok = true,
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
                        lastError = job.LastError
                    }
                };
            }
            default:
                throw new InvalidDataException();
        }
    }

    async Task StreamBrowseThumbnailAsync(HttpContext context, Phone p, JsonDocument body, CancellationToken ct)
    {
        var q = body.Deserialize<BrowseMediaRequest>(JsonSerializerOptions.Web)
            ?? throw new InvalidDataException();

        // LV-018: AuthorizeBrowseMedia is read-only (SQLite WAL); no need to block on the global PhoneHost write gate.
        p = Store.Get(p.Id);
        AuthorizedBrowseMedia auth = Store.AuthorizeBrowseMedia(p, q.MediaId);
        CancellationToken browseCt = GetBrowseToken(p.Id);
        Activity[p.Id] = Activity.TryGetValue(p.Id, out var prior)
            ? prior with { Seen = DateTime.UtcNow }
            : new(DateTime.UtcNow, "Đang duyệt thư viện");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, browseCt);
        string? thumbPath = auth.ThumbnailFullPath;

        if (thumbPath == null)
        {
            var generatedRel = await vault.Thumbnails.GenerateThumbnailAsync(
                auth.FullPath, auth.Item.Sha256, auth.Item.MediaType, linked.Token);
            if (!string.IsNullOrEmpty(generatedRel))
            {
                var candidate = vault.Paths.ToFullPath(generatedRel);
                if (File.Exists(candidate))
                    thumbPath = candidate;
            }
        }

        if (thumbPath != null && File.Exists(thumbPath))
        {
            var fi = new FileInfo(thumbPath);
            context.Response.StatusCode = 200;
            context.Response.ContentType = thumbPath.EndsWith(".webp", StringComparison.OrdinalIgnoreCase)
                ? "image/webp" : "image/jpeg";
            context.Response.ContentLength = fi.Length;
            context.Response.Headers["X-Browse-Version"] = auth.PermissionVersion.ToString();
            await using var fs = new FileStream(thumbPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await fs.CopyToAsync(context.Response.Body, 64 * 1024, linked.Token);
            return;
        }

        // Fallback: render quick 360px JPEG for images
        if (auth.Item.MediaType != MediaKind.Video)
        {
            byte[] jpegBytes = await Task.Run(() =>
            {
                using var img = new MagickImage(auth.FullPath);
                img.AutoOrient();
                img.Thumbnail(new MagickGeometry(360, 360) { Greater = true });
                img.Format = MagickFormat.Jpeg;
                img.Quality = 80;
                return img.ToByteArray();
            }, linked.Token);

            context.Response.StatusCode = 200;
            context.Response.ContentType = "image/jpeg";
            context.Response.ContentLength = jpegBytes.Length;
            context.Response.Headers["X-Browse-Version"] = auth.PermissionVersion.ToString();
            await context.Response.Body.WriteAsync(jpegBytes, linked.Token);
            return;
        }

        throw new FileNotFoundException("Không có ảnh thu nhỏ.");
    }

    async Task StreamBrowsePreviewAsync(HttpContext context, Phone p, JsonDocument body, CancellationToken ct)
    {
        var q = body.Deserialize<BrowseMediaRequest>(JsonSerializerOptions.Web)
            ?? throw new InvalidDataException();

        // LV-018: AuthorizeBrowseMedia is read-only (SQLite WAL); avoid blocking preview delivery on the global write gate.
        p = Store.Get(p.Id);
        AuthorizedBrowseMedia auth = Store.AuthorizeBrowseMedia(p, q.MediaId);
        CancellationToken browseCt = GetBrowseToken(p.Id);
        Activity[p.Id] = Activity.TryGetValue(p.Id, out var prior)
            ? prior with { Seen = DateTime.UtcNow }
            : new(DateTime.UtcNow, "Đang xem ảnh");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, browseCt);

        if (auth.Item.MediaType == MediaKind.Video)
        {
            await StreamBrowseThumbnailAsync(context, p, body, ct);
            return;
        }

        var fi = new FileInfo(auth.FullPath);
        string ext = Path.GetExtension(auth.FullPath).ToLowerInvariant();
        bool androidNativeFast = ext is ".jpg" or ".jpeg" or ".png" or ".webp" && fi.Length <= 6 * 1024 * 1024;

        if (androidNativeFast)
        {
            context.Response.StatusCode = 200;
            context.Response.ContentType = ext switch
            {
                ".png" => "image/png",
                ".webp" => "image/webp",
                _ => "image/jpeg"
            };
            context.Response.ContentLength = fi.Length;
            context.Response.Headers["X-Browse-Version"] = auth.PermissionVersion.ToString();
            await using var fs = new FileStream(auth.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await fs.CopyToAsync(context.Response.Body, 128 * 1024, linked.Token);
            return;
        }

        // Convert HEIC/RAW/huge images to max 2048px JPEG for fast LAN preview (original untouched)
        byte[] previewBytes = await Task.Run(() =>
        {
            using var img = new MagickImage(auth.FullPath);
            img.AutoOrient();
            if (img.Width > 2048 || img.Height > 2048)
                img.Resize(new MagickGeometry(2048, 2048) { Greater = true });
            img.Format = MagickFormat.Jpeg;
            img.Quality = 88;
            return img.ToByteArray();
        }, linked.Token);

        context.Response.StatusCode = 200;
        context.Response.ContentType = "image/jpeg";
        context.Response.ContentLength = previewBytes.Length;
        context.Response.Headers["X-Browse-Version"] = auth.PermissionVersion.ToString();
        await context.Response.Body.WriteAsync(previewBytes, linked.Token);
    }

    async Task StreamBrowseVideoRangeAsync(HttpContext context, Phone p, JsonDocument body, CancellationToken ct)
    {
        var q = body.Deserialize<BrowseStreamRequest>(JsonSerializerOptions.Web)
            ?? throw new InvalidDataException();

        // LV-018: AuthorizeBrowseMedia is read-only (SQLite WAL); avoid stalling video range requests behind uploads.
        p = Store.Get(p.Id);
        AuthorizedBrowseMedia auth = Store.AuthorizeBrowseMedia(p, q.MediaId);
        CancellationToken browseCt = GetBrowseToken(p.Id);
        string targetPath = auth.FullPath;
        long baseOffset = 0;
        if (q.LiveVideo)
        {
            bool foundLive = false;
            if (!string.IsNullOrWhiteSpace(auth.Item.LiveVideoRelativePath))
            {
                var candidate = vault.Paths.ToFullPath(auth.Item.LiveVideoRelativePath);
                if (File.Exists(candidate))
                {
                    targetPath = candidate;
                    foundLive = true;
                }
            }
            if (!foundLive)
            {
                long? embeddedOffset = LocalVault.Core.Media.MotionPhotoExtractor.FindEmbeddedMp4Offset(targetPath);
                if (embeddedOffset is > 0)
                    baseOffset = embeddedOffset.Value;
                else
                    throw new FileNotFoundException("Ảnh động này không có luồng video.");
            }
        }
        Activity[p.Id] = Activity.TryGetValue(p.Id, out var prior)
            ? prior with { Seen = DateTime.UtcNow }
            : new(DateTime.UtcNow, "Đang phát video");

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, browseCt);
        var fi = new FileInfo(targetPath);
        long totalSize = Math.Max(0, fi.Length - baseOffset);
        long offset = Math.Max(0, q.Offset);
        if (offset >= totalSize)
        {
            context.Response.StatusCode = 200;
            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength = 0;
            context.Response.Headers["X-Total-Size"] = totalSize.ToString();
            context.Response.Headers["X-Offset"] = offset.ToString();
            context.Response.Headers["X-Browse-Version"] = auth.PermissionVersion.ToString();
            return;
        }

        int requested = Math.Clamp(q.Length <= 0 ? 1024 * 1024 : q.Length, 1, 4 * 1024 * 1024);
        int toRead = (int)Math.Min(requested, totalSize - offset);

        context.Response.StatusCode = 200;
        context.Response.ContentType = "application/octet-stream";
        context.Response.ContentLength = toRead;
        context.Response.Headers["X-Total-Size"] = totalSize.ToString();
        context.Response.Headers["X-Offset"] = offset.ToString();
        context.Response.Headers["X-Browse-Version"] = auth.PermissionVersion.ToString();

        await using var fs = new FileStream(
            targetPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            128 * 1024,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
        fs.Seek(baseOffset + offset, SeekOrigin.Begin);

        var buffer = new byte[Math.Min(toRead, 128 * 1024)];
        int remaining = toRead;
        while (remaining > 0)
        {
            int n = await fs.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), linked.Token);
            if (n == 0) break;
            await context.Response.Body.WriteAsync(buffer.AsMemory(0, n), linked.Token);
            remaining -= n;
        }
        await context.Response.Body.FlushAsync(linked.Token);
    }
}
