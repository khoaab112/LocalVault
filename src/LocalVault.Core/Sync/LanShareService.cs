using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LocalVault.Core.Models;

namespace LocalVault.Core.Sync;

public sealed record LanShareClientInfo(
    string Ip,
    string DeviceLabel,
    string BrowserLabel,
    DateTime FirstSeenUtc,
    DateTime LastSeenUtc,
    int Requests);

public sealed record LanShareSessionInfo(
    string Token,
    string Pin,
    bool RequirePin,
    long AlbumId,
    string AlbumName,
    DateTime CreatedAtUtc,
    DateTime ExpiresAtUtc,
    int MediaCount,
    long TotalBytes,
    int ViewCount,
    int DownloadCount,
    LanShareClientInfo[] Clients)
{
    public bool IsExpired => DateTime.UtcNow >= ExpiresAtUtc;
    public TimeSpan Remaining => IsExpired ? TimeSpan.Zero : ExpiresAtUtc - DateTime.UtcNow;
}

public sealed record LanShareMediaItem(
    long Id,
    string FileName,
    MediaKind MediaType,
    long FileSize,
    int Width,
    int Height,
    long? DurationMs,
    long DateTakenMs,
    bool HasThumbnail);

public sealed record AuthorizedShareMedia(
    MediaItem Item,
    string FullPath,
    string? ThumbnailFullPath);

public sealed record PinVerifyResult(
    bool Success,
    string? CookieValue,
    bool RateLimited,
    int RemainingAttempts,
    int RetryAfterSeconds = 0);

/// <summary>
/// Quản lý các phiên chia sẻ album tạm thời qua trình duyệt trong mạng LAN (không cần cài app).
/// Bảo vệ bằng token ngẫu nhiên, mã PIN 6 chữ số (so sánh thời gian hằng + chống dò mã),
/// cookie HttpOnly và tự động hết hạn. Tuyệt đối chặn album khóa, ảnh khóa và ảnh trong Thùng rác.
/// </summary>
public sealed class LanShareService
{
    public const int MaxPinAttempts = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan MinDuration = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(180);

    private readonly VaultSession _vault;
    private readonly ConcurrentDictionary<string, ShareRecord> _shares = new(StringComparer.Ordinal);
    private readonly Func<DateTime> _utcNow;

    public event Action? Changed;

    public LanShareService(VaultSession vault, Func<DateTime>? utcNow = null)
    {
        _vault = vault ?? throw new ArgumentNullException(nameof(vault));
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public bool HasActiveShares
    {
        get
        {
            CleanupExpired();
            return !_shares.IsEmpty;
        }
    }

    public LanShareSessionInfo CreateOrGetShare(long albumId, TimeSpan duration, bool requirePin = true)
    {
        CleanupExpired();
        var clamped = ClampDuration(duration);

        var album = LoadNormalAlbum(albumId)
            ?? throw new UnauthorizedAccessException("Album không tồn tại hoặc là Album khóa (không thể chia sẻ LAN).");

        // Nếu album này đang có phiên chia sẻ còn hiệu lực thì trả về luôn
        foreach (var existing in _shares.Values)
        {
            if (existing.AlbumId == albumId && !existing.IsExpired(_utcNow()))
                return ToInfo(existing);
        }

        string token = GenerateUrlSafeToken(24);
        string pin = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        DateTime now = _utcNow();
        var record = new ShareRecord(token, pin, requirePin, album.Id, album.Name, now, now.Add(clamped));
        _shares[token] = record;
        Changed?.Invoke();
        return ToInfo(record);
    }

    public LanShareSessionInfo CreateCustomShare(string title, IReadOnlyCollection<long> mediaIds, TimeSpan duration, bool requirePin = true)
    {
        CleanupExpired();
        var clamped = ClampDuration(duration);
        var cleanIds = FilterNormalMediaIds(mediaIds);
        if (cleanIds.Length == 0)
            throw new UnauthorizedAccessException("Không có ảnh/video thường hợp lệ để chia sẻ (ảnh khóa và Thùng rác luôn bị chặn).");

        string safeTitle = string.IsNullOrWhiteSpace(title)
            ? $"Chia sẻ nhanh ({cleanIds.Length} mục)"
            : title.Trim();

        string token = GenerateUrlSafeToken(24);
        string pin = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        DateTime now = _utcNow();
        var record = new ShareRecord(token, pin, requirePin, albumId: 0, safeTitle, now, now.Add(clamped), cleanIds);
        _shares[token] = record;
        Changed?.Invoke();
        return ToInfo(record);
    }

    public LanShareSessionInfo? SetRequirePin(string token, bool requirePin)
    {
        if (string.IsNullOrWhiteSpace(token) || !_shares.TryGetValue(token, out var rec))
            return null;
        if (rec.IsExpired(_utcNow()))
        {
            _shares.TryRemove(token, out _);
            Changed?.Invoke();
            return null;
        }
        lock (rec.SyncRoot)
        {
            rec.RequirePin = requirePin;
        }
        Changed?.Invoke();
        return ToInfo(rec);
    }

    public int AddMediaToShare(string token, IReadOnlyCollection<long> mediaIds)
    {
        var rec = RequireActiveRecord(token);
        var cleanIds = FilterNormalMediaIds(mediaIds);
        if (cleanIds.Length == 0) return 0;

        int added = 0;
        lock (rec.SyncRoot)
        {
            foreach (long id in cleanIds)
            {
                if (rec.ExtraMediaIds.Add(id))
                    added++;
            }
        }
        if (added > 0) Changed?.Invoke();
        return added;
    }

    public LanShareSessionInfo? GetActiveShareForAlbum(long albumId)
    {
        if (albumId <= 0) return null;
        CleanupExpired();
        foreach (var rec in _shares.Values)
        {
            if (rec.AlbumId == albumId && !rec.IsExpired(_utcNow()))
                return ToInfo(rec);
        }
        return null;
    }

    public LanShareSessionInfo? GetActiveShare(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        if (!_shares.TryGetValue(token, out var rec)) return null;
        if (rec.IsExpired(_utcNow()))
        {
            _shares.TryRemove(token, out _);
            Changed?.Invoke();
            return null;
        }
        return ToInfo(rec);
    }

    public LanShareSessionInfo[] ListActiveShares()
    {
        CleanupExpired();
        DateTime now = _utcNow();
        return _shares.Values
            .Where(s => !s.IsExpired(now))
            .OrderByDescending(s => s.CreatedAtUtc)
            .Select(ToInfo)
            .ToArray();
    }

    public LanShareSessionInfo? ExtendShare(string token, TimeSpan extra)
    {
        if (string.IsNullOrWhiteSpace(token) || !_shares.TryGetValue(token, out var rec))
            return null;

        DateTime now = _utcNow();
        if (rec.IsExpired(now))
        {
            _shares.TryRemove(token, out _);
            Changed?.Invoke();
            return null;
        }

        DateTime nextExpiry = rec.ExpiresAtUtc.Add(extra);
        DateTime maxAllowed = now.Add(MaxDuration);
        if (nextExpiry > maxAllowed) nextExpiry = maxAllowed;
        rec.SetExpiry(nextExpiry);
        Changed?.Invoke();
        return ToInfo(rec);
    }

    public bool Revoke(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return false;
        bool removed = _shares.TryRemove(token, out var rec);
        if (removed)
        {
            rec?.ClearCookies();
            Changed?.Invoke();
        }
        return removed;
    }

    public void RevokeAll()
    {
        if (_shares.IsEmpty) return;
        foreach (var rec in _shares.Values)
            rec.ClearCookies();
        _shares.Clear();
        Changed?.Invoke();
    }

    public int CleanupExpired()
    {
        DateTime now = _utcNow();
        int removed = 0;
        foreach (var kv in _shares)
        {
            if (kv.Value.IsExpired(now) && _shares.TryRemove(kv.Key, out var rec))
            {
                rec.ClearCookies();
                removed++;
            }
        }
        if (removed > 0) Changed?.Invoke();
        return removed;
    }

    public PinVerifyResult VerifyPin(string token, string? pin, string remoteIp, string? userAgent = null)
    {
        if (string.IsNullOrWhiteSpace(token) || !_shares.TryGetValue(token, out var rec))
            return new PinVerifyResult(false, null, false, 0);

        DateTime now = _utcNow();
        if (rec.IsExpired(now))
        {
            _shares.TryRemove(token, out _);
            Changed?.Invoke();
            return new PinVerifyResult(false, null, false, 0);
        }

        string ipKey = NormalizeIp(remoteIp);
        lock (rec.SyncRoot)
        {
            if (rec.Attempts.TryGetValue(ipKey, out var state))
            {
                if (state.LockoutUntilUtc.HasValue && now < state.LockoutUntilUtc.Value)
                {
                    int retrySec = Math.Max(1, (int)Math.Ceiling((state.LockoutUntilUtc.Value - now).TotalSeconds));
                    return new PinVerifyResult(false, null, true, 0, retrySec);
                }
                if (state.LockoutUntilUtc.HasValue && now >= state.LockoutUntilUtc.Value)
                {
                    rec.Attempts.Remove(ipKey);
                }
            }

            string candidate = (pin ?? string.Empty).Trim();
            byte[] expectedBytes = Encoding.UTF8.GetBytes(rec.Pin);
            byte[] actualBytes = Encoding.UTF8.GetBytes(candidate);
            bool match = actualBytes.Length == expectedBytes.Length &&
                         CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);

            if (match)
            {
                rec.Attempts.Remove(ipKey);
                string cookie = GenerateUrlSafeToken(32);
                rec.ValidCookies.Add(cookie);
                rec.ViewCount++;
                UpsertClientLocked(rec, ipKey, userAgent, now);
                Changed?.Invoke();
                return new PinVerifyResult(true, cookie, false, MaxPinAttempts);
            }

            int failedCount = rec.Attempts.TryGetValue(ipKey, out var prev) ? prev.FailedCount + 1 : 1;
            if (failedCount >= MaxPinAttempts)
            {
                rec.Attempts[ipKey] = new AttemptState(failedCount, now.Add(LockoutDuration));
                return new PinVerifyResult(false, null, true, 0, (int)LockoutDuration.TotalSeconds);
            }

            rec.Attempts[ipKey] = new AttemptState(failedCount, null);
            return new PinVerifyResult(false, null, false, MaxPinAttempts - failedCount);
        }
    }

    public void RecordClientActivity(string token, string remoteIp, string? userAgent)
    {
        if (string.IsNullOrWhiteSpace(token) || !_shares.TryGetValue(token, out var rec))
            return;
        DateTime now = _utcNow();
        if (rec.IsExpired(now)) return;

        string ipKey = NormalizeIp(remoteIp);
        bool added = false;
        lock (rec.SyncRoot)
        {
            added = UpsertClientLocked(rec, ipKey, userAgent, now);
        }
        if (added)
        {
            lock (rec.SyncRoot)
            {
                if (!rec.RequirePin) rec.ViewCount++;
            }
            Changed?.Invoke();
        }
    }

    private static bool UpsertClientLocked(ShareRecord rec, string ipKey, string? userAgent, DateTime now)
    {
        var (device, browser) = ParseUserAgent(userAgent);
        string clientKey = $"{ipKey}|{device}|{browser}";
        if (rec.Clients.TryGetValue(clientKey, out var existing))
        {
            rec.Clients[clientKey] = existing with { LastSeenUtc = now, Requests = existing.Requests + 1 };
            return false;
        }
        rec.Clients[clientKey] = new LanShareClientInfo(ipKey, device, browser, now, now, 1);
        return true;
    }

    private static string NormalizeIp(string? remoteIp)
    {
        if (string.IsNullOrWhiteSpace(remoteIp)) return "unknown";
        string s = remoteIp.Trim();
        if (s.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        return s;
    }

    public static (string Device, string Browser) ParseUserAgent(string? ua)
    {
        if (string.IsNullOrWhiteSpace(ua)) return ("Thiết bị LAN", "Trình duyệt");
        string s = ua;

        string device =
            s.Contains("iPhone", StringComparison.OrdinalIgnoreCase) ? "iPhone"
            : s.Contains("iPad", StringComparison.OrdinalIgnoreCase) ? "iPad"
            : s.Contains("Android", StringComparison.OrdinalIgnoreCase) ? "Android"
            : s.Contains("Windows", StringComparison.OrdinalIgnoreCase) ? "Windows"
            : s.Contains("Macintosh", StringComparison.OrdinalIgnoreCase) || s.Contains("Mac OS X", StringComparison.OrdinalIgnoreCase) ? "macOS"
            : s.Contains("Linux", StringComparison.OrdinalIgnoreCase) ? "Linux"
            : "Thiết bị LAN";

        string browser =
            s.Contains("Edg/", StringComparison.OrdinalIgnoreCase) || s.Contains("EdgA/", StringComparison.OrdinalIgnoreCase) || s.Contains("EdgiOS/", StringComparison.OrdinalIgnoreCase) ? "Edge"
            : s.Contains("coc_coc", StringComparison.OrdinalIgnoreCase) ? "Cốc Cốc"
            : s.Contains("OPR/", StringComparison.OrdinalIgnoreCase) || s.Contains("Opera", StringComparison.OrdinalIgnoreCase) ? "Opera"
            : s.Contains("Firefox/", StringComparison.OrdinalIgnoreCase) || s.Contains("FxiOS/", StringComparison.OrdinalIgnoreCase) ? "Firefox"
            : s.Contains("CriOS/", StringComparison.OrdinalIgnoreCase) || (s.Contains("Chrome/", StringComparison.OrdinalIgnoreCase) && !s.Contains("Edg/", StringComparison.OrdinalIgnoreCase)) ? "Chrome"
            : s.Contains("Safari/", StringComparison.OrdinalIgnoreCase) ? "Safari"
            : "Trình duyệt";

        return (device, browser);
    }

    public bool ValidateCookie(string token, string? cookieValue)
    {
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(cookieValue))
            return false;
        if (!_shares.TryGetValue(token, out var rec))
            return false;
        if (rec.IsExpired(_utcNow()))
        {
            _shares.TryRemove(token, out _);
            Changed?.Invoke();
            return false;
        }

        lock (rec.SyncRoot)
        {
            return rec.ValidCookies.Contains(cookieValue);
        }
    }

    public LanShareMediaItem[] GetAlbumItems(string token)
    {
        var rec = RequireActiveRecord(token);
        var items = LoadShareMedia(rec);
        return items.Select(m =>
        {
            long dateMs = m.DateTakenUtc.HasValue
                ? new DateTimeOffset(DateTime.SpecifyKind(m.DateTakenUtc.Value, DateTimeKind.Utc)).ToUnixTimeMilliseconds()
                : new DateTimeOffset(DateTime.SpecifyKind(m.ImportedAtUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
            bool hasThumb = !string.IsNullOrWhiteSpace(m.ThumbnailRelativePath);
            return new LanShareMediaItem(
                m.Id,
                m.OriginalFileName,
                m.MediaType,
                m.FileSize,
                m.Width,
                m.Height,
                m.DurationMs,
                dateMs,
                hasThumb);
        }).ToArray();
    }

    public AuthorizedShareMedia? AuthorizeMedia(string token, long mediaId, bool countDownload = false)
    {
        var rec = RequireActiveRecord(token);

        bool belongs = false;
        lock (rec.SyncRoot)
        {
            if (rec.ExtraMediaIds.Contains(mediaId))
                belongs = true;
        }
        if (!belongs && rec.AlbumId > 0)
        {
            if (LoadNormalAlbum(rec.AlbumId) != null)
                belongs = CheckMediaInNormalAlbum(rec.AlbumId, mediaId);
        }
        if (!belongs)
            return null;

        var item = _vault.Repository.GetMediaById(mediaId);
        if (item == null || item.IsLocked || item.TrashedAtUtc != null)
            return null;

        string fullPath = _vault.Paths.ToFullPath(item.RelativePath);
        if (!IsInsideVaultRoot(fullPath) || !File.Exists(fullPath))
            return null;

        string? thumbPath = null;
        if (!string.IsNullOrWhiteSpace(item.ThumbnailRelativePath))
        {
            string candidateThumb = _vault.Paths.ToFullPath(item.ThumbnailRelativePath);
            if (IsInsideVaultRoot(candidateThumb) && File.Exists(candidateThumb))
                thumbPath = candidateThumb;
        }

        if (countDownload)
        {
            lock (rec.SyncRoot) { rec.DownloadCount++; }
            Changed?.Invoke();
        }

        return new AuthorizedShareMedia(item, fullPath, thumbPath);
    }

    public IReadOnlyList<AuthorizedShareMedia> AuthorizeAllMediaForZip(string token)
    {
        var rec = RequireActiveRecord(token);
        var items = LoadShareMedia(rec);
        var result = new List<AuthorizedShareMedia>(items.Count);
        foreach (var item in items)
        {
            if (item.IsLocked || item.TrashedAtUtc != null) continue;
            string fullPath = _vault.Paths.ToFullPath(item.RelativePath);
            if (!IsInsideVaultRoot(fullPath) || !File.Exists(fullPath)) continue;
            result.Add(new AuthorizedShareMedia(item, fullPath, null));
        }

        if (result.Count > 0)
        {
            lock (rec.SyncRoot) { rec.DownloadCount++; }
            Changed?.Invoke();
        }
        return result;
    }

    private ShareRecord RequireActiveRecord(string token)
    {
        if (string.IsNullOrWhiteSpace(token) || !_shares.TryGetValue(token, out var rec))
            throw new UnauthorizedAccessException("Liên kết chia sẻ không tồn tại hoặc đã bị dừng.");
        if (rec.IsExpired(_utcNow()))
        {
            _shares.TryRemove(token, out _);
            Changed?.Invoke();
            throw new UnauthorizedAccessException("Liên kết chia sẻ đã hết hạn.");
        }
        return rec;
    }

    private (long Id, string Name)? LoadNormalAlbum(long albumId)
    {
        using var conn = _vault.ConnectionFactory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, name
            FROM albums
            WHERE id = $id AND COALESCE(is_locked, 0) = 0
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$id", albumId);
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return null;
        return (r.GetInt64(0), r.GetString(1));
    }

    private bool CheckMediaInNormalAlbum(long albumId, long mediaId)
    {
        using var conn = _vault.ConnectionFactory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT 1
            FROM album_media am
            INNER JOIN albums a ON a.id = am.album_id
            INNER JOIN media_items m ON m.id = am.media_id
            WHERE am.album_id = $aid
              AND am.media_id = $mid
              AND COALESCE(a.is_locked, 0) = 0
              AND COALESCE(m.is_locked, 0) = 0
              AND m.trashed_at_utc IS NULL
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$aid", albumId);
        cmd.Parameters.AddWithValue("$mid", mediaId);
        return cmd.ExecuteScalar() != null;
    }

    private List<MediaItem> LoadNormalAlbumMedia(long albumId)
    {
        var list = new List<MediaItem>();
        using var conn = _vault.ConnectionFactory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT m.id, m.sha256, m.relative_path, m.thumbnail_relative_path,
                   m.original_file_name, m.media_type, m.extension, m.file_size,
                   m.width, m.height, m.duration_ms, m.date_taken_utc, m.imported_at_utc
            FROM album_media am
            INNER JOIN albums a ON a.id = am.album_id
            INNER JOIN media_items m ON m.id = am.media_id
            WHERE am.album_id = $aid
              AND COALESCE(a.is_locked, 0) = 0
              AND COALESCE(m.is_locked, 0) = 0
              AND m.trashed_at_utc IS NULL
            ORDER BY COALESCE(m.date_taken_utc, m.imported_at_utc) DESC, m.id DESC
            LIMIT 20000
            """;
        cmd.Parameters.AddWithValue("$aid", albumId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new MediaItem
            {
                Id = r.GetInt64(0),
                Sha256 = r.GetString(1),
                RelativePath = r.GetString(2),
                ThumbnailRelativePath = r.IsDBNull(3) ? null : r.GetString(3),
                OriginalFileName = r.GetString(4),
                MediaType = (MediaKind)r.GetInt32(5),
                Extension = r.GetString(6),
                FileSize = r.GetInt64(7),
                Width = r.GetInt32(8),
                Height = r.GetInt32(9),
                DurationMs = r.IsDBNull(10) ? null : r.GetInt64(10),
                DateTakenUtc = r.IsDBNull(11) ? null : DateTime.Parse(r.GetString(11), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                ImportedAtUtc = DateTime.Parse(r.GetString(12), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
            });
        }
        return list;
    }

    private long[] FilterNormalMediaIds(IReadOnlyCollection<long> candidateIds)
    {
        var distinct = candidateIds.Where(id => id > 0).Distinct().ToArray();
        if (distinct.Length == 0) return [];
        var valid = new List<long>(distinct.Length);
        using var conn = _vault.ConnectionFactory.OpenConnection();
        foreach (var chunk in distinct.Chunk(500))
        {
            string idList = string.Join(",", chunk);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                SELECT id FROM media_items
                WHERE id IN ({idList})
                  AND COALESCE(is_locked, 0) = 0
                  AND trashed_at_utc IS NULL
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read()) valid.Add(r.GetInt64(0));
        }
        return valid.ToArray();
    }

    private List<MediaItem> LoadShareMedia(ShareRecord rec)
    {
        long[] extraIds;
        lock (rec.SyncRoot) { extraIds = rec.ExtraMediaIds.ToArray(); }

        var byId = new Dictionary<long, MediaItem>();
        if (rec.AlbumId > 0 && LoadNormalAlbum(rec.AlbumId) != null)
        {
            foreach (var m in LoadNormalAlbumMedia(rec.AlbumId))
                byId[m.Id] = m;
        }

        if (extraIds.Length > 0)
        {
            using var conn = _vault.ConnectionFactory.OpenConnection();
            foreach (var chunk in extraIds.Chunk(500))
            {
                string idList = string.Join(",", chunk);
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"""
                    SELECT m.id, m.sha256, m.relative_path, m.thumbnail_relative_path,
                           m.original_file_name, m.media_type, m.extension, m.file_size,
                           m.width, m.height, m.duration_ms, m.date_taken_utc, m.imported_at_utc
                    FROM media_items m
                    WHERE m.id IN ({idList})
                      AND COALESCE(m.is_locked, 0) = 0
                      AND m.trashed_at_utc IS NULL
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    long id = r.GetInt64(0);
                    if (byId.ContainsKey(id)) continue;
                    byId[id] = new MediaItem
                    {
                        Id = id,
                        Sha256 = r.GetString(1),
                        RelativePath = r.GetString(2),
                        ThumbnailRelativePath = r.IsDBNull(3) ? null : r.GetString(3),
                        OriginalFileName = r.GetString(4),
                        MediaType = (MediaKind)r.GetInt32(5),
                        Extension = r.GetString(6),
                        FileSize = r.GetInt64(7),
                        Width = r.GetInt32(8),
                        Height = r.GetInt32(9),
                        DurationMs = r.IsDBNull(10) ? null : r.GetInt64(10),
                        DateTakenUtc = r.IsDBNull(11) ? null : DateTime.Parse(r.GetString(11), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                        ImportedAtUtc = DateTime.Parse(r.GetString(12), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)
                    };
                }
            }
        }

        return byId.Values
            .OrderByDescending(m => m.DateTakenUtc ?? m.ImportedAtUtc)
            .ThenByDescending(m => m.Id)
            .ToList();
    }

    private (int Count, long TotalBytes) GetShareStats(ShareRecord rec)
    {
        var items = LoadShareMedia(rec);
        long totalBytes = 0;
        foreach (var item in items) totalBytes += item.FileSize;
        return (items.Count, totalBytes);
    }

    private LanShareSessionInfo ToInfo(ShareRecord rec)
    {
        int views, downloads;
        DateTime expires;
        bool requirePin;
        LanShareClientInfo[] clients;
        lock (rec.SyncRoot)
        {
            views = rec.ViewCount;
            downloads = rec.DownloadCount;
            expires = rec.ExpiresAtUtc;
            requirePin = rec.RequirePin;
            clients = rec.Clients.Values.OrderByDescending(c => c.LastSeenUtc).ToArray();
        }
        var (count, totalBytes) = GetShareStats(rec);
        return new LanShareSessionInfo(
            rec.Token,
            rec.Pin,
            requirePin,
            rec.AlbumId,
            rec.AlbumName,
            rec.CreatedAtUtc,
            expires,
            count,
            totalBytes,
            views,
            downloads,
            clients);
    }

    private bool IsInsideVaultRoot(string fullPath)
    {
        string root = Path.GetFullPath(_vault.Paths.VaultRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        string normalized = Path.GetFullPath(fullPath);
        return normalized.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static TimeSpan ClampDuration(TimeSpan duration)
    {
        if (duration < MinDuration) return MinDuration;
        if (duration > MaxDuration) return MaxDuration;
        return duration;
    }

    private static string GenerateUrlSafeToken(int byteCount)
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(byteCount);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');
    }

    private sealed record AttemptState(int FailedCount, DateTime? LockoutUntilUtc);

    private sealed class ShareRecord
    {
        public object SyncRoot { get; } = new();
        public string Token { get; }
        public string Pin { get; }
        public bool RequirePin { get; set; }
        public long AlbumId { get; }
        public string AlbumName { get; }
        public DateTime CreatedAtUtc { get; }
        public DateTime ExpiresAtUtc { get; private set; }
        public int ViewCount { get; set; }
        public int DownloadCount { get; set; }
        public HashSet<string> ValidCookies { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, AttemptState> Attempts { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, LanShareClientInfo> Clients { get; } = new(StringComparer.Ordinal);
        public HashSet<long> ExtraMediaIds { get; } = new();

        public ShareRecord(string token, string pin, bool requirePin, long albumId, string albumName, DateTime createdAtUtc, DateTime expiresAtUtc, IEnumerable<long>? initialMediaIds = null)
        {
            Token = token;
            Pin = pin;
            RequirePin = requirePin;
            AlbumId = albumId;
            AlbumName = albumName;
            CreatedAtUtc = createdAtUtc;
            ExpiresAtUtc = expiresAtUtc;
            if (initialMediaIds != null)
            {
                foreach (long id in initialMediaIds) ExtraMediaIds.Add(id);
            }
        }

        public bool IsExpired(DateTime utcNow)
        {
            lock (SyncRoot) return utcNow >= ExpiresAtUtc;
        }

        public void SetExpiry(DateTime utcExpiry)
        {
            lock (SyncRoot) ExpiresAtUtc = utcExpiry;
        }

        public void ClearCookies()
        {
            lock (SyncRoot)
            {
                ValidCookies.Clear();
                Attempts.Clear();
            }
        }
    }
}
