using System.Globalization;
using System.Text;
using System.Text.Json;
using LocalVault.Core.Models;
using Microsoft.Data.Sqlite;

namespace LocalVault.Core.Sync;

public record BrowsePermission(
    string DeviceId,
    string Mode,
    long[] AlbumIds,
    int Version,
    string UpdatedUtc)
{
    public bool Enabled => Mode is "all" or "albums" && (Mode == "all" || AlbumIds.Length > 0);
}

public record SelectableVaultAlbum(
    long Id,
    string Name,
    int ItemCount);

public record BrowseAlbumItem(
    long Id,
    string Name,
    int Count,
    long? CoverMediaId);

public record BrowseMediaQuery(
    string Filter = "all",
    long? AlbumId = null,
    string? Search = null,
    string? CursorDate = null,
    long? CursorId = null,
    int Limit = 60,
    long? PersonId = null,
    string? PlaceName = null,
    string? Direction = null);

public record BrowseExploreGroup(
    string Key,
    string Name,
    int Count,
    long? CoverMediaId,
    long? Id = null);

public record BrowseExploreSummary(
    int PermissionVersion,
    int FavoritesCount,
    int VideosCount,
    int ScreenshotsCount,
    int DocumentsCount,
    int LivePhotosCount,
    BrowseAlbumItem[] Albums,
    BrowseExploreGroup[] People,
    BrowseExploreGroup[] Places,
    int PhotosCount = 0,
    int LockedCount = 0,
    int TrashCount = 0,
    int ArchivedCount = 0);

public record BrowseMediaItem(
    long Id,
    string Name,
    string Sha256,
    long Size,
    MediaKind MediaType,
    int Width,
    int Height,
    long? DurationMs,
    long DateTakenMs,
    bool IsFavorite,
    bool HasThumbnail,
    bool LinkedOnPhone);

public record BrowseMediaPage(
    int PermissionVersion,
    int TotalCount,
    bool HasMore,
    string? NextCursorDate,
    long? NextCursorId,
    BrowseMediaItem[] Items,
    string? FirstCursorDate = null,
    long? FirstCursorId = null);

public record BrowseTimelineBucket(
    int Year,
    int Month,
    int Day,
    int Count,
    int Offset,
    string? JumpCursorDate);

public record BrowseTimelineResult(
    int PermissionVersion,
    int TotalCount,
    BrowseTimelineBucket[] Buckets);

public record AuthorizedBrowseMedia(
    MediaItem Item,
    string FullPath,
    string? ThumbnailFullPath,
    int PermissionVersion);

public record BrowsePermissionUpdateResult(
    BrowsePermission Permission,
    string[] AffectedDownloadJobIds);

public sealed partial class PhoneStore
{
    void InitBrowseSchema()
    {
        Write("""
            CREATE TABLE IF NOT EXISTS phone_browse_permissions(
                device TEXT PRIMARY KEY,
                mode TEXT NOT NULL DEFAULT 'none',
                album_ids TEXT NOT NULL DEFAULT '[]',
                version INTEGER NOT NULL DEFAULT 1,
                updated_utc TEXT NOT NULL
            );
            CREATE TRIGGER IF NOT EXISTS phone_browse_on_revoke AFTER UPDATE ON phones
            WHEN OLD.token IS NOT NULL AND NEW.token IS NULL BEGIN
                UPDATE phone_browse_permissions
                SET mode='none', album_ids='[]', version=version+1, updated_utc=datetime('now')
                WHERE device=NEW.id;
            END;
            """);
    }

    public BrowsePermission GetBrowsePermission(string deviceId)
    {
        var row = Query(
            "SELECT mode, album_ids, version, updated_utc FROM phone_browse_permissions WHERE device=$0",
            deviceId).FirstOrDefault();
        if (row == null)
            return new BrowsePermission(deviceId, "none", [], 1, "");

        long[] albumIds = [];
        try
        {
            albumIds = JsonSerializer.Deserialize<long[]>(row[1]) ?? [];
        }
        catch { }

        string mode = row[0] is "all" or "albums" ? row[0] : "none";
        if (mode == "albums")
            albumIds = FilterNonLockedAlbumIds(albumIds);
        else
            albumIds = [];

        return new BrowsePermission(deviceId, mode, albumIds, int.Parse(row[2]), row[3]);
    }

    public SelectableVaultAlbum[] ListSelectableVaultAlbums()
    {
        var rows = Query("""
            SELECT a.id, a.name,
                   COUNT(DISTINCT CASE WHEN m.id IS NOT NULL AND m.trashed_at_utc IS NULL AND COALESCE(m.is_locked, 0) = 0 THEN m.id END) AS cnt
            FROM albums a
            LEFT JOIN album_media am ON am.album_id = a.id
            LEFT JOIN media_items m ON m.id = am.media_id
            WHERE COALESCE(a.is_locked, 0) = 0
            GROUP BY a.id, a.name
            ORDER BY a.name COLLATE NOCASE ASC
            """);
        return rows.Select(r => new SelectableVaultAlbum(long.Parse(r[0]), r[1], int.Parse(r[2]))).ToArray();
    }

    long[] FilterNonLockedAlbumIds(IEnumerable<long> candidateIds)
    {
        var distinct = candidateIds.Where(id => id > 0).Distinct().ToArray();
        if (distinct.Length == 0) return [];
        var allowedSet = Query("SELECT id FROM albums WHERE COALESCE(is_locked, 0) = 0")
            .Select(r => long.Parse(r[0]))
            .ToHashSet();
        return distinct.Where(allowedSet.Contains).OrderBy(x => x).ToArray();
    }

    public BrowsePermissionUpdateResult SetBrowsePermission(
        string deviceId,
        string mode,
        IReadOnlyCollection<long>? albumIds = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var phone = FindById(deviceId) ?? throw new UnauthorizedAccessException("Thiết bị không tồn tại.");
        if (phone.Revoked) throw new UnauthorizedAccessException("Thiết bị đã bị thu hồi quyền.");

        string normalizedMode = mode?.Trim().ToLowerInvariant() switch
        {
            "all" => "all",
            "albums" => "albums",
            _ => "none"
        };

        long[] cleanAlbums = normalizedMode == "albums" && albumIds != null
            ? FilterNonLockedAlbumIds(albumIds)
            : [];

        if (normalizedMode == "albums" && cleanAlbums.Length == 0)
            normalizedMode = "none";

        string now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        string albumsJson = JsonSerializer.Serialize(cleanAlbums);
        int nextVersion = 1;

        vault.ConnectionFactory.ExecuteWriteTransaction((db, tx) =>
        {
            using (var verCmd = Command(db, "SELECT version FROM phone_browse_permissions WHERE device=$0", deviceId))
            {
                verCmd.Transaction = tx;
                var existing = verCmd.ExecuteScalar();
                if (existing != null && existing != DBNull.Value)
                    nextVersion = Convert.ToInt32(existing) + 1;
            }

            using var upsert = Command(db, """
                INSERT INTO phone_browse_permissions(device, mode, album_ids, version, updated_utc)
                VALUES($0, $1, $2, $3, $4)
                ON CONFLICT(device) DO UPDATE SET
                    mode = excluded.mode,
                    album_ids = excluded.album_ids,
                    version = excluded.version,
                    updated_utc = excluded.updated_utc
                """, deviceId, normalizedMode, albumsJson, nextVersion, now);
            upsert.Transaction = tx;
            upsert.ExecuteNonQuery();
        });

        var updated = new BrowsePermission(deviceId, normalizedMode, cleanAlbums, nextVersion, now);
        string[] affectedJobs = EnforceBrowsePermissionOnActiveJobs(phone, updated);

        string summaryMsg = normalizedMode switch
        {
            "all" => "Bật quyền xem toàn bộ thư viện thường",
            "albums" => $"Cấp quyền xem {cleanAlbums.Length} album thư viện",
            _ => "Tắt quyền xem thư viện"
        };
        Log(deviceId, summaryMsg);
        Changed?.Invoke();
        if (affectedJobs.Length > 0) QueueChanged?.Invoke();
        return new BrowsePermissionUpdateResult(updated, affectedJobs);
    }

    string[] EnforceBrowsePermissionOnActiveJobs(Phone phone, BrowsePermission perm)
    {
        var activeBrowseJobs = Query("""
            SELECT id FROM phone_download_jobs
            WHERE device=$0 AND source='browse' AND status IN ('queued','running','paused')
            """, phone.Id).Select(r => r[0]).ToArray();

        if (activeBrowseJobs.Length == 0) return [];

        var affected = new List<string>();
        string now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        foreach (var jobId in activeBrowseJobs)
        {
            var pendingItems = GetDownloadJobItems(jobId, "pending", 100000);
            var blockedSeqs = new List<int>();
            foreach (var it in pendingItems)
            {
                if (!IsMediaAuthorizedForBrowse(phone, it.MediaId, perm))
                    blockedSeqs.Add(it.Seq);
            }

            if (blockedSeqs.Count == 0 && perm.Enabled) continue;

            affected.Add(jobId);
            vault.ConnectionFactory.ExecuteWriteTransaction((db, tx) =>
            {
                foreach (var seq in blockedSeqs)
                {
                    using var icmd = Command(db, """
                        UPDATE phone_download_items
                        SET state='cancelled', error='Quyền xem thư viện đã thay đổi', updated_utc=$2
                        WHERE job_id=$0 AND seq=$1 AND state='pending'
                        """, jobId, seq, now);
                    icmd.Transaction = tx;
                    icmd.ExecuteNonQuery();
                }

                using var countCmd = Command(db, """
                    SELECT
                        sum(CASE WHEN state='pending' THEN 1 ELSE 0 END),
                        sum(CASE WHEN state='completed' THEN 1 ELSE 0 END),
                        sum(CASE WHEN state='failed' THEN 1 ELSE 0 END)
                    FROM phone_download_items WHERE job_id=$0
                    """, jobId);
                countCmd.Transaction = tx;
                using var r = countCmd.ExecuteReader();
                r.Read();
                int pending = r.IsDBNull(0) ? 0 : r.GetInt32(0);
                int completed = r.IsDBNull(1) ? 0 : r.GetInt32(1);
                int failed = r.IsDBNull(2) ? 0 : r.GetInt32(2);
                r.Close();

                if (pending == 0)
                {
                    string nextStatus = completed > 0 && failed > 0 ? "completed_with_errors"
                        : completed > 0 ? "cancelled"
                        : "cancelled";
                    using var jcmd = Command(db, """
                        UPDATE phone_download_jobs
                        SET status=$1, error='Quyền xem thư viện đã bị thu hẹp hoặc tắt', updated_utc=$2
                        WHERE id=$0
                        """, jobId, nextStatus, now);
                    jcmd.Transaction = tx;
                    jcmd.ExecuteNonQuery();
                }
            });
        }

        return affected.ToArray();
    }

    public bool IsMediaAuthorizedForBrowse(Phone phone, long mediaId, BrowsePermission? permission = null)
    {
        if (phone.Revoked) return false;
        var perm = permission ?? GetBrowsePermission(phone.Id);
        if (!perm.Enabled) return false;

        var item = vault.Repository.GetMediaById(mediaId);
        if (item == null) return false;
        if (item.IsLocked || item.TrashedAtUtc != null) return false;
        if (perm.Mode == "all") return true;
        if (perm.Mode != "albums" || perm.AlbumIds.Length == 0) return false;

        string idList = string.Join(",", perm.AlbumIds);
        var rows = Query($"""
            SELECT 1
            FROM album_media am
            INNER JOIN albums a ON a.id = am.album_id
            WHERE am.media_id = $0
              AND COALESCE(a.is_locked, 0) = 0
              AND a.id IN ({idList})
            LIMIT 1
            """, mediaId);
        return rows.Count > 0;
    }

    static string BuildBrowseScopeWhere(BrowsePermission perm, string mediaAlias = "m")
    {
        var baseFilter = $"{mediaAlias}.trashed_at_utc IS NULL AND COALESCE({mediaAlias}.is_locked, 0) = 0";
        if (perm.Mode == "all") return baseFilter;
        string idList = string.Join(",", perm.AlbumIds);
        return $"""
            {baseFilter} AND EXISTS (
                SELECT 1 FROM album_media am_scope
                INNER JOIN albums al_scope ON al_scope.id = am_scope.album_id
                WHERE am_scope.media_id = {mediaAlias}.id
                  AND COALESCE(al_scope.is_locked, 0) = 0
                  AND al_scope.id IN ({idList})
            )
            """;
    }

    public (int PermissionVersion, BrowseAlbumItem[] Albums) BrowseAlbums(Phone phone, string? search = null)
    {
        if (phone.Revoked) throw new UnauthorizedAccessException("Thiết bị đã bị thu hồi quyền.");
        var perm = GetBrowsePermission(phone.Id);
        if (!perm.Enabled) throw new UnauthorizedAccessException("Thiết bị chưa được cấp quyền xem thư viện.");

        using var db = vault.ConnectionFactory.OpenConnection();
        using var cmd = db.CreateCommand();

        var sb = new StringBuilder();
        sb.Append("""
            SELECT a.id, a.name,
                   COUNT(DISTINCT m.id) AS cnt,
                   (
                       SELECT m2.id
                       FROM album_media am2
                       INNER JOIN media_items m2 ON m2.id = am2.media_id
                       WHERE am2.album_id = a.id
                         AND m2.trashed_at_utc IS NULL
                         AND COALESCE(m2.is_locked, 0) = 0
                       ORDER BY COALESCE(m2.date_taken_utc, m2.imported_at_utc) DESC, m2.id DESC
                       LIMIT 1
                   ) AS cover_id
            FROM albums a
            INNER JOIN album_media am ON am.album_id = a.id
            INNER JOIN media_items m ON m.id = am.media_id
            WHERE COALESCE(a.is_locked, 0) = 0
              AND m.trashed_at_utc IS NULL
              AND COALESCE(m.is_locked, 0) = 0
            """);

        if (perm.Mode == "albums")
        {
            sb.Append($" AND a.id IN ({string.Join(",", perm.AlbumIds)})");
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            sb.Append(" AND a.name LIKE $search COLLATE NOCASE");
            cmd.Parameters.AddWithValue("$search", "%" + search.Trim() + "%");
        }

        sb.Append(" GROUP BY a.id, a.name HAVING cnt > 0 ORDER BY a.name COLLATE NOCASE ASC;");
        cmd.CommandText = sb.ToString();

        var items = new List<BrowseAlbumItem>();
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            items.Add(new BrowseAlbumItem(
                r.GetInt64(0),
                r.GetString(1),
                r.GetInt32(2),
                r.IsDBNull(3) ? null : r.GetInt64(3)));
        }

        return (perm.Version, items.ToArray());
    }

    public BrowseTimelineResult BrowseTimeline(Phone phone, BrowseMediaQuery query)
    {
        if (phone.Revoked) throw new UnauthorizedAccessException("Thiết bị đã bị thu hồi quyền.");
        var perm = GetBrowsePermission(phone.Id);
        if (!perm.Enabled) throw new UnauthorizedAccessException("Thiết bị chưa được cấp quyền xem thư viện.");

        var (fullWhere, parameters, sortExpr) = BuildBrowseMediaWhere(perm, query);
        using var db = vault.ConnectionFactory.OpenConnection();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT substr({sortExpr}, 1, 10) AS ymd, COUNT(*) AS cnt
            FROM media_items m
            WHERE {fullWhere}
            GROUP BY ymd
            ORDER BY ymd DESC;
            """;
        foreach (var (k, v) in parameters) cmd.Parameters.AddWithValue(k, v);

        var buckets = new List<BrowseTimelineBucket>();
        int offset = 0;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string ymd = r.IsDBNull(0) ? "" : r.GetString(0);
            int cnt = r.GetInt32(1);
            if (cnt <= 0) continue;

            int year = 0, month = 0, day = 0;
            if (ymd.Length >= 10
                && int.TryParse(ymd.AsSpan(0, 4), out int y)
                && int.TryParse(ymd.AsSpan(5, 2), out int mo) && mo is >= 1 and <= 12
                && int.TryParse(ymd.AsSpan(8, 2), out int d) && d is >= 1 and <= 31)
            {
                year = y;
                month = mo;
                day = d;
            }

            string? jumpCursor = null;
            if (offset > 0 && year >= 1970 && month is >= 1 and <= 12 && day is >= 1 and <= 31)
            {
                try
                {
                    var nextDay = new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc).AddDays(1);
                    jumpCursor = nextDay.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                }
                catch { }
            }

            buckets.Add(new BrowseTimelineBucket(year, month, day, cnt, offset, jumpCursor));
            offset += cnt;
        }

        return new BrowseTimelineResult(perm.Version, offset, buckets.ToArray());
    }

    private (string FullWhere, Dictionary<string, object> Parameters, string SortExpr) BuildBrowseMediaWhere(BrowsePermission perm, BrowseMediaQuery query)
    {
        string filter = (query.Filter ?? "all").Trim().ToLowerInvariant();
        if (filter == "album" && query.AlbumId.HasValue)
        {
            long reqAlbumId = query.AlbumId.Value;
            if (perm.Mode == "albums" && !perm.AlbumIds.Contains(reqAlbumId))
                throw new UnauthorizedAccessException("Album không nằm trong phạm vi được cấp quyền.");
            var lockedCheck = Query("SELECT 1 FROM albums WHERE id=$0 AND COALESCE(is_locked, 0) = 0", reqAlbumId);
            if (lockedCheck.Count == 0)
                throw new UnauthorizedAccessException("Album không tồn tại hoặc đang bị khóa.");
        }

        string scopeWhere = BuildBrowseScopeWhere(perm, "m");
        var whereParts = new List<string> { scopeWhere };
        var parameters = new Dictionary<string, object>();

        if (filter == "photos")
        {
            whereParts.Add("m.media_type = 0");
        }
        else if (filter == "videos")
        {
            whereParts.Add("m.media_type = 1");
        }
        else if (filter == "locked")
        {
            if (perm.Mode != "all")
                throw new UnauthorizedAccessException("Thư mục khóa chỉ khả dụng khi cấp quyền toàn bộ thư viện.");
            whereParts[0] = "m.trashed_at_utc IS NULL AND COALESCE(m.is_locked, 0) = 1";
        }
        else if (filter == "trash")
        {
            if (perm.Mode != "all")
                throw new UnauthorizedAccessException("Thùng rác chỉ khả dụng khi cấp quyền toàn bộ thư viện.");
            whereParts[0] = "m.trashed_at_utc IS NOT NULL AND COALESCE(m.is_locked, 0) = 0";
        }
        else if (filter == "archive")
        {
            whereParts.Add("COALESCE(m.is_archived, 0) = 1");
        }
        else if (filter == "favorites")
        {
            whereParts.Add("COALESCE(m.is_favorite, 0) = 1");
        }
        else if (filter == "screenshots")
        {
            whereParts.Add("(COALESCE(m.screenshot_dismissed, 0) = 0 AND (m.original_file_name LIKE '%screenshot%' COLLATE NOCASE OR m.original_file_name LIKE '%screen_%' COLLATE NOCASE OR m.original_file_name LIKE '%anh chup%' COLLATE NOCASE OR m.original_file_name LIKE '%ảnh chụp%' COLLATE NOCASE))");
        }
        else if (filter == "documents")
        {
            whereParts.Add("COALESCE(m.is_document, 0) = 1");
        }
        else if (filter == "live")
        {
            whereParts.Add("m.media_type = 2");
        }
        else if (filter == "person" && query.PersonId.HasValue)
        {
            whereParts.Add("""
                EXISTS (
                    SELECT 1 FROM media_faces mf
                    INNER JOIN people pe ON pe.id = mf.person_id
                    WHERE mf.media_id = m.id
                      AND mf.person_id = $personId
                      AND COALESCE(pe.is_hidden, 0) = 0
                )
                """);
            parameters["$personId"] = query.PersonId.Value;
        }
        else if (filter == "place" && !string.IsNullOrWhiteSpace(query.PlaceName))
        {
            whereParts.Add("(COALESCE(NULLIF(TRIM(m.place_city), ''), NULLIF(TRIM(m.place_country), '')) = $placeName)");
            parameters["$placeName"] = query.PlaceName.Trim();
        }
        else if (filter == "album" && query.AlbumId.HasValue)
        {
            whereParts.Add("""
                EXISTS (
                    SELECT 1 FROM album_media am_f
                    INNER JOIN albums al_f ON al_f.id = am_f.album_id
                    WHERE am_f.media_id = m.id
                      AND am_f.album_id = $albumId
                      AND COALESCE(al_f.is_locked, 0) = 0
                )
                """);
            parameters["$albumId"] = query.AlbumId.Value;
        }

        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            string albumScopeFilter = perm.Mode == "albums"
                ? $"AND al_s.id IN ({string.Join(",", perm.AlbumIds)})"
                : "";
            whereParts.Add($"""
                (
                    m.original_file_name LIKE $search COLLATE NOCASE
                    OR EXISTS (
                        SELECT 1 FROM album_media am_s
                        INNER JOIN albums al_s ON al_s.id = am_s.album_id
                        WHERE am_s.media_id = m.id
                          AND COALESCE(al_s.is_locked, 0) = 0
                          {albumScopeFilter}
                          AND al_s.name LIKE $search COLLATE NOCASE
                    )
                )
                """);
            parameters["$search"] = "%" + query.Search.Trim() + "%";
        }

        string sortExpr = filter == "recent"
            ? "m.imported_at_utc"
            : "COALESCE(m.date_taken_utc, m.imported_at_utc)";

        return (string.Join(" AND ", whereParts), parameters, sortExpr);
    }

    public BrowseMediaPage BrowseMedia(Phone phone, BrowseMediaQuery query)
    {
        if (phone.Revoked) throw new UnauthorizedAccessException("Thiết bị đã bị thu hồi quyền.");
        var perm = GetBrowsePermission(phone.Id);
        if (!perm.Enabled) throw new UnauthorizedAccessException("Thiết bị chưa được cấp quyền xem thư viện.");

        int limit = Math.Clamp(query.Limit <= 0 ? 60 : query.Limit, 1, 120);
        var (fullWhere, parameters, sortExpr) = BuildBrowseMediaWhere(perm, query);
        using var db = vault.ConnectionFactory.OpenConnection();

        // 1. Filtered total count BEFORE pagination
        int totalCount;
        using (var countCmd = db.CreateCommand())
        {
            countCmd.CommandText = $"SELECT COUNT(*) FROM media_items m WHERE {fullWhere};";
            foreach (var (k, v) in parameters) countCmd.Parameters.AddWithValue(k, v);
            totalCount = Convert.ToInt32(countCmd.ExecuteScalar());
        }

        // 2. Keyset pagination (supports both "next" older items and "prev" newer items for bi-directional scrolling)
        bool isPrev = string.Equals(query.Direction, "prev", StringComparison.OrdinalIgnoreCase);
        string pageWhere = fullWhere;
        if (!string.IsNullOrWhiteSpace(query.CursorDate) && query.CursorId.HasValue)
        {
            string op = isPrev ? ">" : "<";
            pageWhere = $"""
                ({fullWhere}) AND (
                    {sortExpr} {op} $cursorDate
                    OR ({sortExpr} = $cursorDate AND m.id {op} $cursorId)
                )
                """;
        }
        string orderBy = isPrev ? "ORDER BY sort_date ASC, m.id ASC" : "ORDER BY sort_date DESC, m.id DESC";
        var items = new List<BrowseMediaItem>();
        var sortDates = new List<string>();
        bool hasMore = false;

        using (var pageCmd = db.CreateCommand())
        {
            pageCmd.CommandText = $"""
                SELECT m.id, m.original_file_name, m.sha256, m.file_size, m.media_type,
                       m.width, m.height, m.duration_ms,
                       {sortExpr} AS sort_date,
                       COALESCE(m.is_favorite, 0),
                       CASE WHEN m.thumbnail_relative_path IS NOT NULL AND m.thumbnail_relative_path <> '' THEN 1 ELSE 0 END,
                       EXISTS (
                           SELECT 1 FROM phone_download_links dl
                           WHERE dl.device = $device AND dl.sha256 = m.sha256
                       ) OR EXISTS (
                           SELECT 1 FROM phone_sources ps
                           WHERE ps.device = $device AND ps.hash = m.sha256
                       ) AS linked
                FROM media_items m
                WHERE {pageWhere}
                {orderBy}
                LIMIT $limitPlusOne;
                """;
            foreach (var (k, v) in parameters) pageCmd.Parameters.AddWithValue(k, v);
            pageCmd.Parameters.AddWithValue("$device", phone.Id);
            pageCmd.Parameters.AddWithValue("$limitPlusOne", limit + 1);
            if (!string.IsNullOrWhiteSpace(query.CursorDate) && query.CursorId.HasValue)
            {
                pageCmd.Parameters.AddWithValue("$cursorDate", query.CursorDate);
                pageCmd.Parameters.AddWithValue("$cursorId", query.CursorId.Value);
            }

            using var r = pageCmd.ExecuteReader();
            while (r.Read())
            {
                long id = r.GetInt64(0);
                string name = r.GetString(1);
                string sha = r.GetString(2);
                long size = r.GetInt64(3);
                var kind = (MediaKind)r.GetInt32(4);
                int width = r.IsDBNull(5) ? 0 : r.GetInt32(5);
                int height = r.IsDBNull(6) ? 0 : r.GetInt32(6);
                long? dur = r.IsDBNull(7) ? null : r.GetInt64(7);
                string sortDate = r.IsDBNull(8) ? "" : r.GetString(8);
                bool fav = r.GetInt32(9) != 0;
                bool hasThumb = r.GetInt32(10) != 0;
                bool linked = r.GetInt32(11) != 0;

                long takenMs = 0;
                if (DateTime.TryParse(sortDate, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var dt))
                    takenMs = new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

                if (items.Count < limit)
                {
                    items.Add(new BrowseMediaItem(id, name, sha, size, kind, width, height, dur, takenMs, fav, hasThumb, linked));
                    sortDates.Add(sortDate);
                }
                else
                {
                    hasMore = true;
                    break;
                }
            }
        }

        if (isPrev && items.Count > 1)
        {
            items.Reverse();
            sortDates.Reverse();
        }

        string? firstDate = sortDates.Count > 0 ? sortDates[0] : null;
        long? firstId = items.Count > 0 ? items[0].Id : null;
        string? lastDate = hasMore && sortDates.Count > 0 ? sortDates[^1] : null;
        long? lastId = hasMore && items.Count > 0 ? items[^1].Id : null;
        return new BrowseMediaPage(perm.Version, totalCount, hasMore, lastDate, lastId, items.ToArray(), firstDate, firstId);
    }

    public BrowseExploreSummary BrowseExplore(Phone phone)
    {
        if (phone.Revoked) throw new UnauthorizedAccessException("Thiết bị đã bị thu hồi quyền.");
        var perm = GetBrowsePermission(phone.Id);
        if (!perm.Enabled) throw new UnauthorizedAccessException("Thiết bị chưa được cấp quyền xem thư viện.");

        string scope = BuildBrowseScopeWhere(perm, "m");
        int favs = 0, vids = 0, shots = 0, docs = 0, lives = 0, photos = 0, locked = 0, trash = 0, archived = 0;

        using var db = vault.ConnectionFactory.OpenConnection();
        using (var c = db.CreateCommand())
        {
            c.CommandText = $"""
                SELECT
                    SUM(CASE WHEN COALESCE(m.is_favorite, 0) = 1 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN m.media_type = 1 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN COALESCE(m.screenshot_dismissed, 0) = 0 AND (m.original_file_name LIKE '%screenshot%' COLLATE NOCASE OR m.original_file_name LIKE '%screen_%' COLLATE NOCASE OR m.original_file_name LIKE '%anh chup%' COLLATE NOCASE OR m.original_file_name LIKE '%ảnh chụp%' COLLATE NOCASE) THEN 1 ELSE 0 END),
                    SUM(CASE WHEN COALESCE(m.is_document, 0) = 1 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN m.media_type = 2 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN m.media_type = 0 THEN 1 ELSE 0 END),
                    SUM(CASE WHEN COALESCE(m.is_archived, 0) = 1 THEN 1 ELSE 0 END)
                FROM media_items m
                WHERE {scope};
                """;
            using var r = c.ExecuteReader();
            if (r.Read())
            {
                favs = r.IsDBNull(0) ? 0 : r.GetInt32(0);
                vids = r.IsDBNull(1) ? 0 : r.GetInt32(1);
                shots = r.IsDBNull(2) ? 0 : r.GetInt32(2);
                docs = r.IsDBNull(3) ? 0 : r.GetInt32(3);
                lives = r.IsDBNull(4) ? 0 : r.GetInt32(4);
                photos = r.IsDBNull(5) ? 0 : r.GetInt32(5);
                archived = r.IsDBNull(6) ? 0 : r.GetInt32(6);
            }
        }

        if (perm.Mode == "all")
        {
            using (var lc = db.CreateCommand())
            {
                lc.CommandText = "SELECT COUNT(*) FROM media_items m WHERE m.trashed_at_utc IS NULL AND COALESCE(m.is_locked, 0) = 1;";
                var obj = lc.ExecuteScalar();
                locked = obj == null || obj == DBNull.Value ? 0 : Convert.ToInt32(obj);
            }
            using (var tc = db.CreateCommand())
            {
                tc.CommandText = "SELECT COUNT(*) FROM media_items m WHERE m.trashed_at_utc IS NOT NULL AND COALESCE(m.is_locked, 0) = 0;";
                var obj = tc.ExecuteScalar();
                trash = obj == null || obj == DBNull.Value ? 0 : Convert.ToInt32(obj);
            }
        }

        var (_, albums) = BrowseAlbums(phone);

        var people = new List<BrowseExploreGroup>();
        try
        {
            using var pCmd = db.CreateCommand();
            pCmd.CommandText = $"""
                SELECT pe.id,
                       COALESCE(NULLIF(TRIM(pe.name), ''), 'Chưa đặt tên'),
                       COUNT(DISTINCT m.id) AS cnt,
                       MAX(m.id) AS cover_id
                FROM people pe
                INNER JOIN media_faces mf ON mf.person_id = pe.id
                INNER JOIN media_items m ON m.id = mf.media_id
                WHERE COALESCE(pe.is_hidden, 0) = 0
                  AND {scope}
                GROUP BY pe.id
                HAVING cnt > 0
                ORDER BY cnt DESC, pe.id ASC
                LIMIT 16;
                """;
            using var r = pCmd.ExecuteReader();
            while (r.Read())
            {
                long pid = r.GetInt64(0);
                people.Add(new BrowseExploreGroup("person:" + pid, r.GetString(1), r.GetInt32(2), r.IsDBNull(3) ? null : r.GetInt64(3), pid));
            }
        }
        catch { /* people/media_faces optional in minimal vaults */ }

        var places = new List<BrowseExploreGroup>();
        try
        {
            using var plCmd = db.CreateCommand();
            plCmd.CommandText = $"""
                SELECT COALESCE(NULLIF(TRIM(m.place_city), ''), NULLIF(TRIM(m.place_country), '')) AS place_name,
                       COUNT(*) AS cnt,
                       MAX(m.id) AS cover_id
                FROM media_items m
                WHERE {scope}
                  AND COALESCE(NULLIF(TRIM(m.place_city), ''), NULLIF(TRIM(m.place_country), '')) IS NOT NULL
                GROUP BY place_name
                ORDER BY cnt DESC, place_name COLLATE NOCASE ASC
                LIMIT 16;
                """;
            using var r = plCmd.ExecuteReader();
            while (r.Read())
            {
                string name = r.GetString(0);
                places.Add(new BrowseExploreGroup("place:" + name, name, r.GetInt32(1), r.IsDBNull(2) ? null : r.GetInt64(2)));
            }
        }
        catch { }

        return new BrowseExploreSummary(
            perm.Version,
            favs, vids, shots, docs, lives,
            albums.Take(16).ToArray(),
            people.ToArray(),
            places.ToArray(),
            photos,
            locked,
            trash,
            archived);
    }

    public AuthorizedBrowseMedia AuthorizeBrowseMedia(Phone phone, long mediaId)
    {
        if (phone.Revoked) throw new UnauthorizedAccessException("Thiết bị đã bị thu hồi quyền.");
        var perm = GetBrowsePermission(phone.Id);
        if (!perm.Enabled) throw new UnauthorizedAccessException("Thiết bị chưa được cấp quyền xem thư viện.");

        if (!IsMediaAuthorizedForBrowse(phone, mediaId, perm))
            throw new UnauthorizedAccessException("Không có quyền truy cập mục này.");

        var item = vault.Repository.GetMediaById(mediaId)
            ?? throw new FileNotFoundException("Tệp không còn tồn tại trong kho.");

        string? fullPath = TryResolveVaultPath(item.RelativePath);
        if (fullPath == null)
            throw new UnauthorizedAccessException("Chặn truy cập đường dẫn ngoài kho.");
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("Tệp gốc không tồn tại trên ổ đĩa.");

        string? thumbPath = null;
        if (!string.IsNullOrWhiteSpace(item.ThumbnailRelativePath))
        {
            var resolvedThumb = TryResolveVaultPath(item.ThumbnailRelativePath);
            if (resolvedThumb != null && File.Exists(resolvedThumb))
                thumbPath = resolvedThumb;
        }

        return new AuthorizedBrowseMedia(item, fullPath, thumbPath, perm.Version);
    }

    public DownloadJobSummary CreateOrMergeBrowseDownloadJob(
        Phone phone,
        IReadOnlyList<long> mediaIds,
        IReadOnlySet<string>? alreadyOnPhoneHashes = null)
    {
        if (phone.Revoked) throw new UnauthorizedAccessException("Thiết bị đã bị thu hồi quyền.");
        var perm = GetBrowsePermission(phone.Id);
        if (!perm.Enabled) throw new UnauthorizedAccessException("Thiết bị chưa được cấp quyền xem thư viện.");

        var authorizedIds = new List<long>();
        foreach (var id in mediaIds.Distinct())
        {
            if (IsMediaAuthorizedForBrowse(phone, id, perm))
                authorizedIds.Add(id);
        }

        if (authorizedIds.Count == 0)
            throw new UnauthorizedAccessException("Không có mục nào nằm trong phạm vi được cấp quyền.");

        return CreateOrMergeDownloadJobInternal(
            phone.Id,
            authorizedIds,
            alreadyOnPhoneHashes,
            forceRedownload: false,
            source: "browse");
    }
}
