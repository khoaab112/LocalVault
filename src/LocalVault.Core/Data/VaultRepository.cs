using System.Globalization;
using LocalVault.Core.Models;
using Microsoft.Data.Sqlite;

namespace LocalVault.Core.Data;

public sealed class VaultRepository
{
    private readonly SqliteConnectionFactory _factory;

    public VaultRepository(SqliteConnectionFactory factory)
    {
        _factory = factory;
    }

    public long InsertMedia(MediaItem item)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO media_items (
                sha256, perceptual_hash, relative_path, live_video_relative_path, live_pair_key, thumbnail_relative_path,
                original_file_name, media_type, extension, file_size,
                width, height, duration_ms, orientation,
                date_taken_utc, date_taken_source, imported_at_utc, source_modified_at_utc,
                camera_make, camera_model, latitude, longitude, place_country, place_city,
                description, raw_takeout_json, takeout_match_key, waiting_takeout_metadata,
                is_favorite, is_archived, is_locked, trashed_at_utc
            ) VALUES (
                $sha256, $phash, $relPath, $liveRelPath, $livePairKey, $thumbPath,
                $origName, $mediaType, $ext, $fileSize,
                $width, $height, $durationMs, $orientation,
                $dateTaken, $dateSource, $importedAt, $srcMod,
                $camMake, $camModel, $lat, $lon, $country, $city,
                $desc, $rawJson, $matchKey, $waitingMeta,
                $fav, $arch, $locked, $trashed
            );
            SELECT last_insert_rowid();
            """;

        cmd.Parameters.AddWithValue("$sha256", item.Sha256);
        cmd.Parameters.AddWithValue("$phash", (object?)item.PerceptualHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$relPath", item.RelativePath);
        cmd.Parameters.AddWithValue("$liveRelPath", (object?)item.LiveVideoRelativePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$livePairKey", (object?)item.LivePairKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$thumbPath", (object?)item.ThumbnailRelativePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$origName", item.OriginalFileName);
        cmd.Parameters.AddWithValue("$mediaType", (int)item.MediaType);
        cmd.Parameters.AddWithValue("$ext", item.Extension);
        cmd.Parameters.AddWithValue("$fileSize", item.FileSize);
        cmd.Parameters.AddWithValue("$width", item.Width);
        cmd.Parameters.AddWithValue("$height", item.Height);
        cmd.Parameters.AddWithValue("$durationMs", (object?)item.DurationMs ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$orientation", item.Orientation);
        cmd.Parameters.AddWithValue("$dateTaken", ToIso(item.DateTakenUtc));
        cmd.Parameters.AddWithValue("$dateSource", item.DateTakenSource);
        cmd.Parameters.AddWithValue("$importedAt", item.ImportedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$srcMod", ToIso(item.SourceModifiedAtUtc));
        cmd.Parameters.AddWithValue("$camMake", (object?)item.CameraMake ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$camModel", (object?)item.CameraModel ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lat", (object?)item.Latitude ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lon", (object?)item.Longitude ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$country", (object?)item.PlaceCountry ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$city", (object?)item.PlaceCity ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$desc", (object?)item.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rawJson", (object?)item.RawTakeoutJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$matchKey", (object?)item.TakeoutMatchKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$waitingMeta", item.WaitingTakeoutMetadata ? 1 : 0);
        cmd.Parameters.AddWithValue("$fav", item.IsFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$arch", item.IsArchived ? 1 : 0);
        cmd.Parameters.AddWithValue("$locked", item.IsLocked ? 1 : 0);
        cmd.Parameters.AddWithValue("$trashed", ToIso(item.TrashedAtUtc));

        item.Id = Convert.ToInt64(cmd.ExecuteScalar());
        return item.Id;
    }

    public MediaItem? FindActiveBySha256(string sha256)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM media_items
            WHERE sha256 = $sha256 AND trashed_at_utc IS NULL
            ORDER BY id ASC
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$sha256", sha256);

        using var reader = cmd.ExecuteReader();
        return reader.Read() ? MapMediaItem(reader) : null;
    }

    public MediaItem? GetMediaById(long id)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM media_items WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);

        using var reader = cmd.ExecuteReader();
        return reader.Read() ? MapMediaItem(reader) : null;
    }

    public List<MediaItem> FindWaitingTakeoutMediaByKey(string matchKey)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM media_items
            WHERE takeout_match_key = $key AND waiting_takeout_metadata = 1 AND trashed_at_utc IS NULL;
            """;
        cmd.Parameters.AddWithValue("$key", matchKey);

        var list = new List<MediaItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(MapMediaItem(reader));
        return list;
    }

    public List<MediaItem> FindPairingCandidateImages(string livePairKey)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM media_items
            WHERE live_pair_key = $key
              AND media_type = 0
              AND live_video_relative_path IS NULL
              AND trashed_at_utc IS NULL
            ORDER BY id DESC;
            """;
        cmd.Parameters.AddWithValue("$key", livePairKey);

        var list = new List<MediaItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(MapMediaItem(reader));
        return list;
    }

    public List<MediaItem> FindPairingCandidateShortVideos(string livePairKey, long maxDurationMs = 6500)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM media_items
            WHERE live_pair_key = $key
              AND media_type = 1
              AND trashed_at_utc IS NULL
              AND LOWER(extension) IN ('.mov', '.mp4')
              AND (duration_ms IS NULL OR duration_ms <= $maxDur)
            ORDER BY id DESC;
            """;
        cmd.Parameters.AddWithValue("$key", livePairKey);
        cmd.Parameters.AddWithValue("$maxDur", maxDurationMs);

        var list = new List<MediaItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(MapMediaItem(reader));
        return list;
    }

    public void AttachLiveVideoToImage(long imageMediaId, string liveVideoRelPath, long? durationMs)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE media_items SET
                media_type = 2,
                live_video_relative_path = $liveRel,
                duration_ms = COALESCE($dur, duration_ms)
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", imageMediaId);
        cmd.Parameters.AddWithValue("$liveRel", liveVideoRelPath);
        cmd.Parameters.AddWithValue("$dur", (object?)durationMs ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public List<MediaItem> GetItemsMissingLivePairKey()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM media_items WHERE live_pair_key IS NULL;";

        var list = new List<MediaItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(MapMediaItem(reader));
        return list;
    }

    public void UpdateLivePairKey(long mediaId, string livePairKey)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET live_pair_key = $key WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.Parameters.AddWithValue("$key", livePairKey);
        cmd.ExecuteNonQuery();
    }

    public void PromoteImageToEmbeddedLivePhoto(long mediaId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET media_type = 2 WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    }

    public void UpdateMediaAfterDeferredTakeout(MediaItem item)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE media_items SET
                relative_path = $relPath,
                live_video_relative_path = COALESCE($liveRelPath, live_video_relative_path),
                date_taken_utc = $dateTaken,
                date_taken_source = $dateSource,
                latitude = COALESCE($lat, latitude),
                longitude = COALESCE($lon, longitude),
                description = COALESCE($desc, description),
                raw_takeout_json = $rawJson,
                waiting_takeout_metadata = 0,
                is_favorite = CASE WHEN $fav = 1 THEN 1 ELSE is_favorite END,
                is_archived = CASE WHEN $arch = 1 THEN 1 ELSE is_archived END,
                trashed_at_utc = COALESCE($trashed, trashed_at_utc)
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", item.Id);
        cmd.Parameters.AddWithValue("$relPath", item.RelativePath);
        cmd.Parameters.AddWithValue("$liveRelPath", (object?)item.LiveVideoRelativePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$dateTaken", ToIso(item.DateTakenUtc));
        cmd.Parameters.AddWithValue("$dateSource", item.DateTakenSource);
        cmd.Parameters.AddWithValue("$lat", (object?)item.Latitude ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lon", (object?)item.Longitude ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$desc", (object?)item.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rawJson", (object?)item.RawTakeoutJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$fav", item.IsFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$arch", item.IsArchived ? 1 : 0);
        cmd.Parameters.AddWithValue("$locked", item.IsLocked ? 1 : 0);
        cmd.Parameters.AddWithValue("$trashed", ToIso(item.TrashedAtUtc));
        cmd.ExecuteNonQuery();
    }

    public List<MediaItem> QueryMedia(
        string? searchQuery = null,
        MediaKind? kindFilter = null,
        bool onlyFavorites = false,
        bool onlyArchived = false,
        bool onlyTrashed = false,
        bool onlyLocked = false,
        bool onlyWithGps = false,
        bool onlyScreenshotsHeuristic = false,
        long? albumId = null,
        bool sortByImportedAt = false,
        int limit = 500,
        int offset = 0)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();

        var clauses = new List<string>();
        string join = string.Empty;

        if (albumId.HasValue)
        {
            join = "INNER JOIN album_media am ON am.media_id = m.id";
            clauses.Add("am.album_id = $albumId");
            cmd.Parameters.AddWithValue("$albumId", albumId.Value);
        }

        if (onlyTrashed)
        {
            clauses.Add("m.trashed_at_utc IS NOT NULL");
        }
        else if (onlyLocked)
        {
            clauses.Add("m.trashed_at_utc IS NULL");
            clauses.Add("COALESCE(m.is_locked, 0) = 1");
        }
        else
        {
            clauses.Add("m.trashed_at_utc IS NULL");
            clauses.Add("COALESCE(m.is_locked, 0) = 0");
            if (onlyArchived)
                clauses.Add("m.is_archived = 1");
            else if (!albumId.HasValue && !onlyFavorites)
                clauses.Add("m.is_archived = 0");
        }

        if (onlyFavorites)
            clauses.Add("m.is_favorite = 1");

        if (onlyWithGps)
            clauses.Add("m.latitude IS NOT NULL AND m.longitude IS NOT NULL");

        if (onlyScreenshotsHeuristic)
            clauses.Add("(LOWER(m.original_file_name) LIKE '%screenshot%' OR LOWER(m.original_file_name) LIKE '%screen shot%' OR LOWER(m.original_file_name) LIKE 'snip%' OR LOWER(m.original_file_name) LIKE 'capture%' OR LOWER(m.original_file_name) LIKE '%anh chup man hinh%')");

        if (kindFilter.HasValue)
        {
            clauses.Add("m.media_type = $kind");
            cmd.Parameters.AddWithValue("$kind", (int)kindFilter.Value);
        }

        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            string normQ = LocalVault.Core.AI.VietnameseTextNormalizer.NormalizeForSearch(searchQuery);
            clauses.Add("(m.original_file_name LIKE $q OR COALESCE(m.description, '') LIKE $q OR COALESCE(m.camera_model, '') LIKE $q OR COALESCE(m.date_taken_utc, '') LIKE $q OR COALESCE(m.place_city, '') LIKE $q OR COALESCE(m.place_country, '') LIKE $q OR COALESCE(m.ocr_text, '') LIKE $q OR COALESCE(m.ocr_text_normalized, '') LIKE $nq)");
            cmd.Parameters.AddWithValue("$q", "%" + searchQuery.Trim() + "%");
            cmd.Parameters.AddWithValue("$nq", "%" + normQ + "%");
        }

        string where = clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : string.Empty;
        string orderBy = sortByImportedAt
            ? "ORDER BY m.imported_at_utc DESC, m.id DESC"
            : "ORDER BY COALESCE(m.date_taken_utc, m.imported_at_utc) DESC, m.id DESC";

        cmd.CommandText = $"""
            SELECT m.* FROM media_items m
            {join}
            {where}
            {orderBy}
            LIMIT $limit OFFSET $offset;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        cmd.Parameters.AddWithValue("$offset", offset);

        var items = new List<MediaItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            items.Add(MapMediaItem(reader));
        return items;
    }

    public void SetFavorite(long mediaId, bool isFavorite)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET is_favorite = $fav WHERE id = $id;";
        cmd.Parameters.AddWithValue("$fav", isFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    }

    public void SetArchived(long mediaId, bool isArchived)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET is_archived = $arch WHERE id = $id;";
        cmd.Parameters.AddWithValue("$arch", isArchived ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    }

    public void SetLocked(long mediaId, bool isLocked)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET is_locked = $locked WHERE id = $id;";
        cmd.Parameters.AddWithValue("$locked", isLocked ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    }

    public void UpdateDescription(long mediaId, string? description)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET description = $desc WHERE id = $id;";
        cmd.Parameters.AddWithValue("$desc", string.IsNullOrWhiteSpace(description) ? DBNull.Value : description.Trim());
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    }

    public void MoveToTrash(long mediaId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET trashed_at_utc = $now WHERE id = $id;";
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    }

    public void RestoreFromTrash(long mediaId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET trashed_at_utc = NULL WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    }

    public void DeleteMediaRecordPermanently(long mediaId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM media_items WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    }

    public List<MediaItem> GetExpiredTrashItems(int retentionDays)
    {
        DateTime cutoff = DateTime.UtcNow.AddDays(-retentionDays);
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM media_items
            WHERE trashed_at_utc IS NOT NULL AND trashed_at_utc <= $cutoff;
            """;
        cmd.Parameters.AddWithValue("$cutoff", cutoff.ToString("O"));

        var items = new List<MediaItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            items.Add(MapMediaItem(reader));
        return items;
    }

    // --- Albums ---

    public bool AlbumExists(string name, long? excludeAlbumId = null)
    {
        string trimmed = name.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return false;

        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        if (excludeAlbumId.HasValue)
        {
            cmd.CommandText = "SELECT 1 FROM albums WHERE name = $name COLLATE NOCASE AND id <> $excl LIMIT 1;";
            cmd.Parameters.AddWithValue("$excl", excludeAlbumId.Value);
        }
        else
        {
            cmd.CommandText = "SELECT 1 FROM albums WHERE name = $name COLLATE NOCASE LIMIT 1;";
        }
        cmd.Parameters.AddWithValue("$name", trimmed);
        return cmd.ExecuteScalar() is not null;
    }

    public long CreateAlbumStrict(string name)
    {
        string trimmed = name.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new ArgumentException("Tên album không được để trống.", nameof(name));

        if (AlbumExists(trimmed))
            throw new InvalidOperationException($"Album \"{trimmed}\" đã tồn tại.");

        using var conn = _factory.OpenConnection();
        using var ins = conn.CreateCommand();
        ins.CommandText = """
            INSERT INTO albums(name, created_at_utc) VALUES ($name, $now);
            SELECT last_insert_rowid();
            """;
        ins.Parameters.AddWithValue("$name", trimmed);
        ins.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        return Convert.ToInt64(ins.ExecuteScalar());
    }

    public void RenameAlbum(long albumId, string newName)
    {
        string trimmed = newName.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new ArgumentException("Tên album không được để trống.", nameof(newName));

        if (AlbumExists(trimmed, excludeAlbumId: albumId))
            throw new InvalidOperationException($"Album \"{trimmed}\" đã tồn tại.");

        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE albums SET name = $name WHERE id = $id;";
        cmd.Parameters.AddWithValue("$name", trimmed);
        cmd.Parameters.AddWithValue("$id", albumId);
        cmd.ExecuteNonQuery();
    }

    public void DeleteAlbum(long albumId)
    {
        // Chỉ xóa album ảo (liên kết album_media & albums), tuyệt đối không xóa ảnh/video gốc!
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        using (var cmd1 = conn.CreateCommand())
        {
            cmd1.Transaction = tx;
            cmd1.CommandText = "DELETE FROM album_media WHERE album_id = $id;";
            cmd1.Parameters.AddWithValue("$id", albumId);
            cmd1.ExecuteNonQuery();
        }
        using (var cmd2 = conn.CreateCommand())
        {
            cmd2.Transaction = tx;
            cmd2.CommandText = "DELETE FROM albums WHERE id = $id;";
            cmd2.Parameters.AddWithValue("$id", albumId);
            cmd2.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public long GetOrCreateAlbum(string name)
    {
        string trimmed = name.Trim();
        using var conn = _factory.OpenConnection();
        using (var find = conn.CreateCommand())
        {
            find.CommandText = "SELECT id FROM albums WHERE name = $name COLLATE NOCASE LIMIT 1;";
            find.Parameters.AddWithValue("$name", trimmed);
            object? existing = find.ExecuteScalar();
            if (existing is not null && existing != DBNull.Value)
                return Convert.ToInt64(existing);
        }

        using var ins = conn.CreateCommand();
        ins.CommandText = """
            INSERT INTO albums(name, created_at_utc) VALUES ($name, $now);
            SELECT last_insert_rowid();
            """;
        ins.Parameters.AddWithValue("$name", trimmed);
        ins.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        return Convert.ToInt64(ins.ExecuteScalar());
    }

    public void AddMediaToAlbum(long albumId, long mediaId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR IGNORE INTO album_media(album_id, media_id, added_at_utc)
            VALUES ($albumId, $mediaId, $now);
            """;
        cmd.Parameters.AddWithValue("$albumId", albumId);
        cmd.Parameters.AddWithValue("$mediaId", mediaId);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public List<Album> GetAlbums()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT a.id, a.name, a.created_at_utc,
                   COUNT(m.id) AS media_count,
                   (
                       SELECT m2.thumbnail_relative_path
                       FROM album_media am2
                       INNER JOIN media_items m2 ON m2.id = am2.media_id
                       WHERE am2.album_id = a.id AND m2.trashed_at_utc IS NULL AND COALESCE(m2.is_locked, 0) = 0 AND m2.thumbnail_relative_path IS NOT NULL
                       ORDER BY COALESCE(m2.date_taken_utc, m2.imported_at_utc) DESC, m2.id DESC
                       LIMIT 1
                   ) AS cover_thumb
            FROM albums a
            LEFT JOIN album_media am ON am.album_id = a.id
            LEFT JOIN media_items m ON m.id = am.media_id AND m.trashed_at_utc IS NULL AND COALESCE(m.is_locked, 0) = 0
            GROUP BY a.id, a.name, a.created_at_utc
            ORDER BY a.created_at_utc DESC, a.name COLLATE NOCASE ASC;
            """;
        var list = new List<Album>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new Album
            {
                Id = reader.GetInt64(0),
                Name = reader.GetString(1),
                CreatedAtUtc = ParseIso(reader.GetString(2)) ?? DateTime.UtcNow,
                MediaCount = reader.GetInt32(3),
                CoverThumbnailRelativePath = reader.IsDBNull(4) ? null : reader.GetString(4)
            });
        }
        return list;
    }

    // --- Import Jobs & Intent Journal ---

    public long CreateImportJob(string sourceType, string sourcePath, int totalFiles = 0)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO import_jobs(source_type, source_path, status, started_at_utc, total_files)
            VALUES ($type, $src, 'running', $now, $total);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$type", sourceType);
        cmd.Parameters.AddWithValue("$src", sourcePath);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$total", totalFiles);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public void UpdateImportJob(long jobId, string status, ImportReport report)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE import_jobs SET
                status = $status,
                completed_at_utc = $completed,
                total_files = $total,
                imported_count = $imported,
                duplicate_count = $dups,
                failed_count = $failed,
                deferred_metadata_matched_count = $deferred
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", jobId);
        cmd.Parameters.AddWithValue("$status", status);
        cmd.Parameters.AddWithValue("$completed", status is "completed" or "failed" ? DateTime.UtcNow.ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("$total", report.TotalSourceMediaFiles);
        cmd.Parameters.AddWithValue("$imported", report.ImportedCount);
        cmd.Parameters.AddWithValue("$dups", report.DuplicatePendingCount);
        cmd.Parameters.AddWithValue("$failed", report.FailedCount);
        cmd.Parameters.AddWithValue("$deferred", report.DeferredMetadataMatchedCount);
        cmd.ExecuteNonQuery();
    }

    public long CreateImportItem(long jobId, string sourceIdentifier)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO import_items(job_id, source_identifier, state, updated_at_utc)
            VALUES ($jobId, $src, $state, $now);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$jobId", jobId);
        cmd.Parameters.AddWithValue("$src", sourceIdentifier);
        cmd.Parameters.AddWithValue("$state", (int)ImportItemState.Pending);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public void UpdateImportItemState(
        long itemId,
        ImportItemState state,
        string? tempPartRelativePath = null,
        string? targetRelativePath = null,
        string? sha256 = null,
        string? errorMessage = null)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE import_items SET
                state = $state,
                temp_part_relative_path = COALESCE($tempPath, temp_part_relative_path),
                target_relative_path = COALESCE($targetPath, target_relative_path),
                sha256 = COALESCE($sha, sha256),
                error_message = $err,
                updated_at_utc = $now
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", itemId);
        cmd.Parameters.AddWithValue("$state", (int)state);
        cmd.Parameters.AddWithValue("$tempPath", (object?)tempPartRelativePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$targetPath", (object?)targetRelativePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sha", (object?)sha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$err", (object?)errorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public List<ImportItemRecord> GetUnfinishedImportItems()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, job_id, source_identifier, temp_part_relative_path, target_relative_path, sha256, state, error_message, updated_at_utc
            FROM import_items
            WHERE state IN (0, 1, 2, 3);
            """;
        var list = new List<ImportItemRecord>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ImportItemRecord
            {
                Id = reader.GetInt64(0),
                JobId = reader.GetInt64(1),
                SourceIdentifier = reader.GetString(2),
                TempPartRelativePath = reader.IsDBNull(3) ? null : reader.GetString(3),
                TargetRelativePath = reader.IsDBNull(4) ? null : reader.GetString(4),
                Sha256 = reader.IsDBNull(5) ? null : reader.GetString(5),
                State = (ImportItemState)reader.GetInt32(6),
                ErrorMessage = reader.IsDBNull(7) ? null : reader.GetString(7),
                UpdatedAtUtc = ParseIso(reader.GetString(8)) ?? DateTime.UtcNow
            });
        }
        return list;
    }

    public int MarkRunningJobsAsInterrupted()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE import_jobs SET status = 'paused' WHERE status = 'running';";
        return cmd.ExecuteNonQuery();
    }

    public bool MediaExistsByRelativePath(string relativePath)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM media_items WHERE relative_path = $path;";
        cmd.Parameters.AddWithValue("$path", relativePath);
        return Convert.ToInt32(cmd.ExecuteScalar()) > 0;
    }

    // --- Duplicates ---

    public long InsertDuplicateCandidate(DuplicateCandidate candidate)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO duplicate_candidates (
                existing_media_id, incoming_original_name, incoming_source_display,
                incoming_sha256, incoming_file_size, incoming_width, incoming_height,
                incoming_date_taken_utc, staging_relative_path, incoming_album_name,
                incoming_raw_takeout_json, match_type, similarity_percent, detected_at_utc, status
            ) VALUES (
                $existingId, $origName, $srcDisplay,
                $sha, $size, $w, $h,
                $dateTaken, $staging, $album,
                $rawJson, $matchType, $sim, $now, 'pending'
            );
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$existingId", candidate.ExistingMediaId);
        cmd.Parameters.AddWithValue("$origName", candidate.IncomingOriginalName);
        cmd.Parameters.AddWithValue("$srcDisplay", candidate.IncomingSourceDisplay);
        cmd.Parameters.AddWithValue("$sha", candidate.IncomingSha256);
        cmd.Parameters.AddWithValue("$size", candidate.IncomingFileSize);
        cmd.Parameters.AddWithValue("$w", candidate.IncomingWidth);
        cmd.Parameters.AddWithValue("$h", candidate.IncomingHeight);
        cmd.Parameters.AddWithValue("$dateTaken", ToIso(candidate.IncomingDateTakenUtc));
        cmd.Parameters.AddWithValue("$staging", (object?)candidate.StagingRelativePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$album", (object?)candidate.IncomingAlbumName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rawJson", (object?)candidate.IncomingRawTakeoutJson ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$matchType", (int)candidate.MatchType);
        cmd.Parameters.AddWithValue("$sim", candidate.SimilarityPercent);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));

        candidate.Id = Convert.ToInt64(cmd.ExecuteScalar());
        return candidate.Id;
    }

    public List<DuplicateCandidate> GetPendingDuplicates()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM duplicate_candidates
            WHERE status = 'pending'
            ORDER BY detected_at_utc DESC, id DESC;
            """;

        var list = new List<DuplicateCandidate>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var dup = new DuplicateCandidate
            {
                Id = reader.GetInt64(reader.GetOrdinal("id")),
                ExistingMediaId = reader.GetInt64(reader.GetOrdinal("existing_media_id")),
                IncomingOriginalName = reader.GetString(reader.GetOrdinal("incoming_original_name")),
                IncomingSourceDisplay = reader.GetString(reader.GetOrdinal("incoming_source_display")),
                IncomingSha256 = reader.GetString(reader.GetOrdinal("incoming_sha256")),
                IncomingFileSize = reader.GetInt64(reader.GetOrdinal("incoming_file_size")),
                IncomingWidth = reader.GetInt32(reader.GetOrdinal("incoming_width")),
                IncomingHeight = reader.GetInt32(reader.GetOrdinal("incoming_height")),
                IncomingDateTakenUtc = ParseIso(GetNullableString(reader, "incoming_date_taken_utc")),
                StagingRelativePath = GetNullableString(reader, "staging_relative_path"),
                IncomingAlbumName = GetNullableString(reader, "incoming_album_name"),
                IncomingRawTakeoutJson = GetNullableString(reader, "incoming_raw_takeout_json"),
                MatchType = (DuplicateMatchType)reader.GetInt32(reader.GetOrdinal("match_type")),
                SimilarityPercent = reader.GetDouble(reader.GetOrdinal("similarity_percent")),
                DetectedAtUtc = ParseIso(reader.GetString(reader.GetOrdinal("detected_at_utc"))) ?? DateTime.UtcNow,
                Status = reader.GetString(reader.GetOrdinal("status"))
            };
            list.Add(dup);
        }

        foreach (var dup in list)
        {
            dup.ExistingMedia = GetMediaById(dup.ExistingMediaId);
        }

        return list;
    }

    public void MarkDuplicateResolved(long candidateId, DuplicateDecisionAction action, string? note = null)
    {
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();

        using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = "UPDATE duplicate_candidates SET status = 'resolved' WHERE id = $id;";
            upd.Parameters.AddWithValue("$id", candidateId);
            upd.ExecuteNonQuery();
        }

        using (var log = conn.CreateCommand())
        {
            log.Transaction = tx;
            log.CommandText = """
                INSERT INTO duplicate_decisions(candidate_id, action, decided_at_utc, note)
                VALUES ($cid, $action, $now, $note);
                """;
            log.Parameters.AddWithValue("$cid", candidateId);
            log.Parameters.AddWithValue("$action", (int)action);
            log.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            log.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
            log.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public int GetDuplicateDecisionCount()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM duplicate_decisions;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    // --- Deferred Takeout Metadata ---

    public void InsertPendingTakeoutMetadata(PendingTakeoutMetadata meta)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO pending_takeout_metadata (
                match_key, original_title, album_name, raw_json,
                photo_taken_time_utc, latitude, longitude, description,
                is_favorite, is_archived, is_trashed, created_at_utc
            ) VALUES (
                $key, $title, $album, $rawJson,
                $taken, $lat, $lon, $desc,
                $fav, $arch, $trash, $now
            );
            """;
        cmd.Parameters.AddWithValue("$key", meta.MatchKey);
        cmd.Parameters.AddWithValue("$title", meta.OriginalTitle);
        cmd.Parameters.AddWithValue("$album", (object?)meta.AlbumName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rawJson", meta.RawJson);
        cmd.Parameters.AddWithValue("$taken", ToIso(meta.PhotoTakenTimeUtc));
        cmd.Parameters.AddWithValue("$lat", (object?)meta.Latitude ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$lon", (object?)meta.Longitude ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$desc", (object?)meta.Description ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$fav", meta.IsFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$arch", meta.IsArchived ? 1 : 0);
        cmd.Parameters.AddWithValue("$trash", meta.IsTrashed ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public List<PendingTakeoutMetadata> FindPendingTakeoutMetadataByKey(string matchKey)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM pending_takeout_metadata WHERE match_key = $key;";
        cmd.Parameters.AddWithValue("$key", matchKey);

        var list = new List<PendingTakeoutMetadata>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new PendingTakeoutMetadata
            {
                Id = reader.GetInt64(reader.GetOrdinal("id")),
                MatchKey = reader.GetString(reader.GetOrdinal("match_key")),
                OriginalTitle = reader.GetString(reader.GetOrdinal("original_title")),
                AlbumName = GetNullableString(reader, "album_name"),
                RawJson = reader.GetString(reader.GetOrdinal("raw_json")),
                PhotoTakenTimeUtc = ParseIso(GetNullableString(reader, "photo_taken_time_utc")),
                Latitude = GetNullableDouble(reader, "latitude"),
                Longitude = GetNullableDouble(reader, "longitude"),
                Description = GetNullableString(reader, "description"),
                IsFavorite = reader.GetInt32(reader.GetOrdinal("is_favorite")) == 1,
                IsArchived = reader.GetInt32(reader.GetOrdinal("is_archived")) == 1,
                IsTrashed = reader.GetInt32(reader.GetOrdinal("is_trashed")) == 1,
                CreatedAtUtc = ParseIso(reader.GetString(reader.GetOrdinal("created_at_utc"))) ?? DateTime.UtcNow
            });
        }
        return list;
    }

    public void DeletePendingTakeoutMetadata(long id)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM pending_takeout_metadata WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    // --- Backup & Stats ---

    public void BackupDatabaseTo(string backupFilePath)
    {
        string? dir = Path.GetDirectoryName(backupFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        using var source = _factory.OpenConnection();
        var destBuilder = new SqliteConnectionStringBuilder
        {
            DataSource = backupFilePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        };
        using var dest = new SqliteConnection(destBuilder.ToString());
        dest.Open();
        source.BackupDatabase(dest);
    }

    public VaultStorageStats GetSummaryCounts()
    {
        using var conn = _factory.OpenConnection();
        var stats = new VaultStorageStats();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT
                    COUNT(CASE WHEN trashed_at_utc IS NULL THEN 1 END),
                    COUNT(CASE WHEN trashed_at_utc IS NULL AND media_type = 0 THEN 1 END),
                    COUNT(CASE WHEN trashed_at_utc IS NULL AND media_type = 1 THEN 1 END),
                    COUNT(CASE WHEN trashed_at_utc IS NOT NULL THEN 1 END),
                    COALESCE(SUM(CASE WHEN trashed_at_utc IS NULL THEN file_size ELSE 0 END), 0)
                FROM media_items;
                """;
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                stats.TotalActiveMediaCount = r.GetInt32(0);
                stats.ImageCount = r.GetInt32(1);
                stats.VideoCount = r.GetInt32(2);
                stats.TrashCount = r.GetInt32(3);
                stats.MediaBytes = r.GetInt64(4);
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(1) FROM duplicate_candidates WHERE status = 'pending';";
            stats.PendingDuplicateCount = Convert.ToInt32(cmd.ExecuteScalar());
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(1) FROM albums;";
            stats.AlbumCount = Convert.ToInt32(cmd.ExecuteScalar());
        }

        return stats;
    }

    private static MediaItem MapMediaItem(SqliteDataReader r)
    {
        return new MediaItem
        {
            Id = r.GetInt64(r.GetOrdinal("id")),
            Sha256 = r.GetString(r.GetOrdinal("sha256")),
            PerceptualHash = GetNullableString(r, "perceptual_hash"),
            RelativePath = r.GetString(r.GetOrdinal("relative_path")),
            LiveVideoRelativePath = GetNullableString(r, "live_video_relative_path"),
            LivePairKey = GetNullableString(r, "live_pair_key"),
            ThumbnailRelativePath = GetNullableString(r, "thumbnail_relative_path"),
            OriginalFileName = r.GetString(r.GetOrdinal("original_file_name")),
            MediaType = (MediaKind)r.GetInt32(r.GetOrdinal("media_type")),
            Extension = r.GetString(r.GetOrdinal("extension")),
            FileSize = r.GetInt64(r.GetOrdinal("file_size")),
            Width = r.GetInt32(r.GetOrdinal("width")),
            Height = r.GetInt32(r.GetOrdinal("height")),
            DurationMs = GetNullableInt64(r, "duration_ms"),
            Orientation = r.GetInt32(r.GetOrdinal("orientation")),
            DateTakenUtc = ParseIso(GetNullableString(r, "date_taken_utc")),
            DateTakenSource = r.GetString(r.GetOrdinal("date_taken_source")),
            ImportedAtUtc = ParseIso(r.GetString(r.GetOrdinal("imported_at_utc"))) ?? DateTime.UtcNow,
            SourceModifiedAtUtc = ParseIso(GetNullableString(r, "source_modified_at_utc")),
            CameraMake = GetNullableString(r, "camera_make"),
            CameraModel = GetNullableString(r, "camera_model"),
            Latitude = GetNullableDouble(r, "latitude"),
            Longitude = GetNullableDouble(r, "longitude"),
            PlaceCountry = GetNullableString(r, "place_country"),
            PlaceCity = GetNullableString(r, "place_city"),
            Description = GetNullableString(r, "description"),
            RawTakeoutJson = GetNullableString(r, "raw_takeout_json"),
            TakeoutMatchKey = GetNullableString(r, "takeout_match_key"),
            WaitingTakeoutMetadata = r.GetInt32(r.GetOrdinal("waiting_takeout_metadata")) == 1,
            IsFavorite = r.GetInt32(r.GetOrdinal("is_favorite")) == 1,
            IsArchived = r.GetInt32(r.GetOrdinal("is_archived")) == 1,
            IsLocked = HasColumn(r, "is_locked") && !r.IsDBNull(r.GetOrdinal("is_locked")) && r.GetInt32(r.GetOrdinal("is_locked")) == 1,
            IsDocument = HasColumn(r, "is_document") && !r.IsDBNull(r.GetOrdinal("is_document")) && r.GetInt32(r.GetOrdinal("is_document")) == 1,
            OcrText = HasColumn(r, "ocr_text") ? GetNullableString(r, "ocr_text") : null,
            TrashedAtUtc = ParseIso(GetNullableString(r, "trashed_at_utc"))
        };
    }

    private static object ToIso(DateTime? dt) =>
        dt.HasValue ? dt.Value.ToUniversalTime().ToString("O") : DBNull.Value;

    private static DateTime? ParseIso(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var dt)
            ? dt.ToUniversalTime()
            : null;
    }

    private static bool HasColumn(SqliteDataReader r, string colName)
    {
        for (int i = 0; i < r.FieldCount; i++)
        {
            if (r.GetName(i).Equals(colName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string? GetNullableString(SqliteDataReader r, string col)
    {
        int idx = r.GetOrdinal(col);
        return r.IsDBNull(idx) ? null : r.GetString(idx);
    }

    private static double? GetNullableDouble(SqliteDataReader r, string col)
    {
        int idx = r.GetOrdinal(col);
        return r.IsDBNull(idx) ? null : r.GetDouble(idx);
    }

    private static long? GetNullableInt64(SqliteDataReader r, string col)
    {
        int idx = r.GetOrdinal(col);
        return r.IsDBNull(idx) ? null : r.GetInt64(idx);
    }

    // ==================== AI LOCAL: PEOPLE & PETS ====================

    public List<MediaItem> GetUnscannedMediaForFaces(int limit = 500)
    {
        var list = new List<MediaItem>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM media_items
            WHERE ai_faces_scanned = 0 AND trashed_at_utc IS NULL AND is_locked = 0
            ORDER BY COALESCE(date_taken_utc, imported_at_utc) DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(MapMediaItem(r));
        return list;
    }

    public List<MediaItem> GetUnscannedMediaForPets(int limit = 500)
    {
        var list = new List<MediaItem>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM media_items
            WHERE ai_pets_scanned = 0 AND trashed_at_utc IS NULL AND is_locked = 0
            ORDER BY COALESCE(date_taken_utc, imported_at_utc) DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(MapMediaItem(r));
        return list;
    }

    public (int UnscannedFaces, int UnscannedPets, int TotalActive) GetAiScanPendingCounts()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                SUM(CASE WHEN ai_faces_scanned = 0 THEN 1 ELSE 0 END),
                SUM(CASE WHEN ai_pets_scanned = 0 THEN 1 ELSE 0 END),
                COUNT(*)
            FROM media_items
            WHERE trashed_at_utc IS NULL AND is_locked = 0;
            """;
        using var r = cmd.ExecuteReader();
        if (!r.Read())
            return (0, 0, 0);
        int uf = r.IsDBNull(0) ? 0 : r.GetInt32(0);
        int up = r.IsDBNull(1) ? 0 : r.GetInt32(1);
        int tot = r.IsDBNull(2) ? 0 : r.GetInt32(2);
        return (uf, up, tot);
    }

    public void ResetAiScanFlags(bool resetFaces, bool resetPets)
    {
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;

        if (resetFaces)
        {
            cmd.CommandText = """
                DELETE FROM media_faces WHERE is_manual_override = 0;
                UPDATE media_items SET ai_faces_scanned = 0;
                """;
            cmd.ExecuteNonQuery();
        }
        if (resetPets)
        {
            cmd.CommandText = """
                DELETE FROM media_pets WHERE is_dismissed = 0;
                UPDATE media_items SET ai_pets_scanned = 0;
                """;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void MarkMediaFacesScanned(long mediaId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET ai_faces_scanned = 1 WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    }

    public void MarkMediaPetsScanned(long mediaId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET ai_pets_scanned = 1 WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    }

    public long InsertMediaFace(MediaFaceRecord face)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO media_faces (
                media_id, person_id, bbox_x, bbox_y, bbox_w, bbox_h,
                confidence, embedding, avatar_relative_path, is_manual_override, created_at_utc
            ) VALUES (
                $mediaId, $personId, $x, $y, $w, $h,
                $conf, $emb, $avatar, $manual, $created
            );
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$mediaId", face.MediaId);
        cmd.Parameters.AddWithValue("$personId", (object?)face.PersonId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$x", face.BboxX);
        cmd.Parameters.AddWithValue("$y", face.BboxY);
        cmd.Parameters.AddWithValue("$w", face.BboxW);
        cmd.Parameters.AddWithValue("$h", face.BboxH);
        cmd.Parameters.AddWithValue("$conf", face.Confidence);
        cmd.Parameters.AddWithValue("$emb", FloatArrayToBytes(face.Embedding));
        cmd.Parameters.AddWithValue("$avatar", (object?)face.AvatarRelativePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$manual", face.IsManualOverride ? 1 : 0);
        cmd.Parameters.AddWithValue("$created", DateTime.UtcNow.ToString("O"));
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public void UpdateFaceAvatarPath(long faceId, string avatarRelativePath)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_faces SET avatar_relative_path = $path WHERE id = $id;";
        cmd.Parameters.AddWithValue("$path", avatarRelativePath);
        cmd.Parameters.AddWithValue("$id", faceId);
        cmd.ExecuteNonQuery();
    }

    public long CreatePerson(string? name = null, long? coverFaceId = null)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO people (name, cover_face_id, is_hidden, created_at_utc)
            VALUES ($name, $cover, 0, $now);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(name) ? DBNull.Value : name.Trim());
        cmd.Parameters.AddWithValue("$cover", (object?)coverFaceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public void AssignFaceToPerson(long faceId, long? personId, bool isManual = false)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE media_faces
            SET person_id = $pid, is_manual_override = CASE WHEN $manual = 1 THEN 1 ELSE is_manual_override END
            WHERE id = $fid;
            """;
        cmd.Parameters.AddWithValue("$pid", (object?)personId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$manual", isManual ? 1 : 0);
        cmd.Parameters.AddWithValue("$fid", faceId);
        cmd.ExecuteNonQuery();
    }

    public void RenamePerson(long personId, string? newName)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE people SET name = $name WHERE id = $id;";
        cmd.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(newName) ? DBNull.Value : newName.Trim());
        cmd.Parameters.AddWithValue("$id", personId);
        cmd.ExecuteNonQuery();
    }

    public void SetPersonHidden(long personId, bool hidden)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE people SET is_hidden = $h WHERE id = $id;";
        cmd.Parameters.AddWithValue("$h", hidden ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", personId);
        cmd.ExecuteNonQuery();
    }

    public void MergePeople(long sourcePersonId, long targetPersonId)
    {
        if (sourcePersonId == targetPersonId)
            return;

        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE media_faces SET person_id = $target, is_manual_override = 1 WHERE person_id = $source;
            DELETE FROM people WHERE id = $source;
            """;
        cmd.Parameters.AddWithValue("$target", targetPersonId);
        cmd.Parameters.AddWithValue("$source", sourcePersonId);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public void RemoveMediaFromPerson(long personId, long mediaId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE media_faces
            SET person_id = NULL, is_manual_override = 1
            WHERE person_id = $pid AND media_id = $mid;
            """;
        cmd.Parameters.AddWithValue("$pid", personId);
        cmd.Parameters.AddWithValue("$mid", mediaId);
        cmd.ExecuteNonQuery();
    }

    public List<MediaFaceRecord> GetAllFacesForClustering()
    {
        var list = new List<MediaFaceRecord>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT f.* FROM media_faces f
            INNER JOIN media_items m ON m.id = f.media_id
            WHERE m.trashed_at_utc IS NULL AND m.is_locked = 0
            ORDER BY f.id ASC;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            byte[] blob = (byte[])r["embedding"];
            list.Add(new MediaFaceRecord
            {
                Id = r.GetInt64(r.GetOrdinal("id")),
                MediaId = r.GetInt64(r.GetOrdinal("media_id")),
                PersonId = GetNullableInt64(r, "person_id"),
                BboxX = Convert.ToSingle(r["bbox_x"]),
                BboxY = Convert.ToSingle(r["bbox_y"]),
                BboxW = Convert.ToSingle(r["bbox_w"]),
                BboxH = Convert.ToSingle(r["bbox_h"]),
                Confidence = Convert.ToSingle(r["confidence"]),
                Embedding = BytesToFloatArray(blob),
                AvatarRelativePath = GetNullableString(r, "avatar_relative_path"),
                IsManualOverride = r.GetInt32(r.GetOrdinal("is_manual_override")) == 1,
                CreatedAtUtc = ParseIso(GetNullableString(r, "created_at_utc")) ?? DateTime.UtcNow
            });
        }
        return list;
    }

    public List<PersonGroup> GetPeopleGroups(bool includeHidden = false)
    {
        var list = new List<PersonGroup>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT p.id, p.name, p.cover_face_id, p.is_hidden, p.created_at_utc,
                   COUNT(DISTINCT m.id) AS media_count,
                   COUNT(f.id) AS face_count,
                   COALESCE(
                       (SELECT cf.avatar_relative_path FROM media_faces cf WHERE cf.id = p.cover_face_id LIMIT 1),
                       (SELECT f2.avatar_relative_path FROM media_faces f2
                        INNER JOIN media_items m2 ON m2.id = f2.media_id
                        WHERE f2.person_id = p.id AND m2.trashed_at_utc IS NULL AND m2.is_locked = 0
                          AND f2.avatar_relative_path IS NOT NULL
                        ORDER BY (f2.bbox_w * f2.bbox_h) DESC, f2.confidence DESC
                        LIMIT 1)
                   ) AS cover_avatar
            FROM people p
            INNER JOIN media_faces f ON f.person_id = p.id
            INNER JOIN media_items m ON m.id = f.media_id AND m.trashed_at_utc IS NULL AND m.is_locked = 0
            WHERE {(includeHidden ? "1=1" : "p.is_hidden = 0")}
            GROUP BY p.id
            HAVING media_count > 0
            ORDER BY CASE WHEN p.name IS NOT NULL AND p.name != '' THEN 0 ELSE 1 END, media_count DESC, p.id ASC;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new PersonGroup
            {
                Id = r.GetInt64(0),
                Name = r.IsDBNull(1) ? null : r.GetString(1),
                CoverFaceId = r.IsDBNull(2) ? null : r.GetInt64(2),
                IsHidden = r.GetInt32(3) == 1,
                CreatedAtUtc = ParseIso(r.IsDBNull(4) ? null : r.GetString(4)) ?? DateTime.UtcNow,
                MediaCount = r.GetInt32(5),
                FaceCount = r.GetInt32(6),
                CoverAvatarRelativePath = r.IsDBNull(7) ? null : r.GetString(7)
            });
        }
        return list;
    }

    public List<MediaItem> QueryMediaByPerson(long personId, string? searchQuery = null, int limit = 2000)
    {
        var list = new List<MediaItem>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        string searchSql = string.IsNullOrWhiteSpace(searchQuery)
            ? string.Empty
            : " AND (m.original_file_name LIKE $q OR COALESCE(m.description,'') LIKE $q)";
        cmd.CommandText = $"""
            SELECT DISTINCT m.* FROM media_items m
            INNER JOIN media_faces f ON f.media_id = m.id
            WHERE f.person_id = $pid AND m.trashed_at_utc IS NULL AND m.is_locked = 0{searchSql}
            ORDER BY COALESCE(m.date_taken_utc, m.imported_at_utc) DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$pid", personId);
        cmd.Parameters.AddWithValue("$limit", limit);
        if (!string.IsNullOrWhiteSpace(searchQuery))
            cmd.Parameters.AddWithValue("$q", $"%{searchQuery.Trim()}%");

        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(MapMediaItem(r));
        return list;
    }

    public void InsertMediaPets(long mediaId, IReadOnlyList<MediaPetRecord> pets)
    {
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();

        // Không ghi đè nếu người dùng đã bấm "Không phải thú cưng" (is_dismissed = 1)
        using (var checkCmd = conn.CreateCommand())
        {
            checkCmd.Transaction = tx;
            checkCmd.CommandText = "SELECT COUNT(1) FROM media_pets WHERE media_id = $mid AND is_dismissed = 1;";
            checkCmd.Parameters.AddWithValue("$mid", mediaId);
            if (Convert.ToInt32(checkCmd.ExecuteScalar()) > 0)
            {
                tx.Commit();
                return;
            }
        }

        using (var delCmd = conn.CreateCommand())
        {
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM media_pets WHERE media_id = $mid AND is_dismissed = 0;";
            delCmd.Parameters.AddWithValue("$mid", mediaId);
            delCmd.ExecuteNonQuery();
        }

        foreach (var pet in pets)
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO media_pets (media_id, pet_kind, confidence, bbox_x, bbox_y, bbox_w, bbox_h, is_dismissed, created_at_utc)
                VALUES ($mid, $kind, $conf, $x, $y, $w, $h, 0, $now);
                """;
            ins.Parameters.AddWithValue("$mid", mediaId);
            ins.Parameters.AddWithValue("$kind", pet.PetKind);
            ins.Parameters.AddWithValue("$conf", pet.Confidence);
            ins.Parameters.AddWithValue("$x", pet.BboxX);
            ins.Parameters.AddWithValue("$y", pet.BboxY);
            ins.Parameters.AddWithValue("$w", pet.BboxW);
            ins.Parameters.AddWithValue("$h", pet.BboxH);
            ins.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            ins.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public void DismissPetForMedia(long mediaId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_pets SET is_dismissed = 1 WHERE media_id = $mid;";
        cmd.Parameters.AddWithValue("$mid", mediaId);
        cmd.ExecuteNonQuery();
    }

    public List<PetCategorySummary> GetPetCategorySummaries()
    {
        var list = new List<PetCategorySummary>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT p.pet_kind,
                   COUNT(DISTINCT m.id) AS media_count,
                   (SELECT m2.thumbnail_relative_path FROM media_pets p2
                    INNER JOIN media_items m2 ON m2.id = p2.media_id
                    WHERE p2.pet_kind = p.pet_kind AND p2.is_dismissed = 0
                      AND m2.trashed_at_utc IS NULL AND m2.is_locked = 0
                      AND m2.thumbnail_relative_path IS NOT NULL
                    ORDER BY p2.confidence DESC
                    LIMIT 1) AS cover_thumb
            FROM media_pets p
            INNER JOIN media_items m ON m.id = p.media_id
            WHERE p.is_dismissed = 0 AND m.trashed_at_utc IS NULL AND m.is_locked = 0
            GROUP BY p.pet_kind
            ORDER BY media_count DESC;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new PetCategorySummary
            {
                PetKind = r.GetString(0),
                MediaCount = r.GetInt32(1),
                CoverThumbnailRelativePath = r.IsDBNull(2) ? null : r.GetString(2)
            });
        }
        return list;
    }

    public List<MediaItem> QueryMediaByPets(string? petKindFilter = null, string? searchQuery = null, int limit = 2000)
    {
        var list = new List<MediaItem>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        string kindSql = string.IsNullOrWhiteSpace(petKindFilter) || petKindFilter == "all"
            ? string.Empty
            : " AND p.pet_kind = $kind";
        string searchSql = string.IsNullOrWhiteSpace(searchQuery)
            ? string.Empty
            : " AND (m.original_file_name LIKE $q OR COALESCE(m.description,'') LIKE $q)";
        cmd.CommandText = $"""
            SELECT DISTINCT m.* FROM media_items m
            INNER JOIN media_pets p ON p.media_id = m.id
            WHERE p.is_dismissed = 0 AND m.trashed_at_utc IS NULL AND m.is_locked = 0{kindSql}{searchSql}
            ORDER BY COALESCE(m.date_taken_utc, m.imported_at_utc) DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        if (!string.IsNullOrWhiteSpace(petKindFilter) && petKindFilter != "all")
            cmd.Parameters.AddWithValue("$kind", petKindFilter);
        if (!string.IsNullOrWhiteSpace(searchQuery))
            cmd.Parameters.AddWithValue("$q", $"%{searchQuery.Trim()}%");

        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(MapMediaItem(r));
        return list;
    }

    private static byte[] FloatArrayToBytes(float[] values)
    {
        byte[] bytes = new byte[values.Length * sizeof(float)];
        Buffer.BlockCopy(values, 0, bytes, 0, bytes.Length);
        return bytes;
    }

    private static float[] BytesToFloatArray(byte[] bytes)
    {
        float[] values = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, values, 0, bytes.Length);
        return values;
    }

    // ==================== OFFLINE PLACES (REVERSE GEOCODING) ====================

    public List<(long MediaId, double Latitude, double Longitude)> GetMediaWithMissingPlaceNames(int limit = 10000)
    {
        var list = new List<(long, double, double)>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, latitude, longitude FROM media_items
            WHERE latitude IS NOT NULL AND longitude IS NOT NULL
              AND (place_city IS NULL OR TRIM(place_city) = '')
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add((r.GetInt64(0), r.GetDouble(1), r.GetDouble(2)));
        }
        return list;
    }

    public List<(long MediaId, double Latitude, double Longitude)> GetAllMediaWithGps(int limit = 50000)
    {
        var list = new List<(long, double, double)>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, latitude, longitude FROM media_items
            WHERE latitude IS NOT NULL AND longitude IS NOT NULL
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add((r.GetInt64(0), r.GetDouble(1), r.GetDouble(2)));
        }
        return list;
    }

    public void UpdateMediaPlace(long mediaId, string? city, string? country)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET place_city = $city, place_country = $country WHERE id = $id;";
        cmd.Parameters.AddWithValue("$city", string.IsNullOrWhiteSpace(city) ? DBNull.Value : city.Trim());
        cmd.Parameters.AddWithValue("$country", string.IsNullOrWhiteSpace(country) ? DBNull.Value : country.Trim());
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    }

    public List<PlaceGroup> GetPlaceGroups()
    {
        var list = new List<PlaceGroup>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                COALESCE(NULLIF(TRIM(place_city), ''), '__unknown_gps__') AS pkey,
                COALESCE(NULLIF(TRIM(place_country), ''), '') AS pcountry,
                COUNT(*) AS cnt,
                (SELECT m2.thumbnail_relative_path FROM media_items m2
                 WHERE COALESCE(NULLIF(TRIM(m2.place_city), ''), '__unknown_gps__') = COALESCE(NULLIF(TRIM(m.place_city), ''), '__unknown_gps__')
                   AND m2.latitude IS NOT NULL AND m2.longitude IS NOT NULL
                   AND m2.trashed_at_utc IS NULL AND m2.is_locked = 0
                   AND m2.thumbnail_relative_path IS NOT NULL
                 ORDER BY COALESCE(m2.date_taken_utc, m2.imported_at_utc) DESC
                 LIMIT 1) AS cover_thumb
            FROM media_items m
            WHERE m.latitude IS NOT NULL AND m.longitude IS NOT NULL
              AND m.trashed_at_utc IS NULL AND m.is_locked = 0
            GROUP BY pkey
            ORDER BY CASE WHEN pkey = '__unknown_gps__' THEN 1 ELSE 0 END, cnt DESC, pkey ASC;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string key = r.GetString(0);
            string country = r.IsDBNull(1) ? string.Empty : r.GetString(1);
            list.Add(new PlaceGroup
            {
                PlaceKey = key,
                DisplayName = key == "__unknown_gps__" ? "Tọa độ GPS khác" : key,
                Country = string.IsNullOrWhiteSpace(country) ? null : country,
                MediaCount = r.GetInt32(2),
                CoverThumbnailRelativePath = r.IsDBNull(3) ? null : r.GetString(3)
            });
        }
        return list;
    }

    public List<MediaItem> QueryMediaByPlace(string placeKey, string? searchQuery = null, int limit = 2000)
    {
        var list = new List<MediaItem>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        string placeClause = placeKey == "__unknown_gps__"
            ? "(place_city IS NULL OR TRIM(place_city) = '')"
            : "TRIM(place_city) = $placeKey";
        string searchSql = string.IsNullOrWhiteSpace(searchQuery)
            ? string.Empty
            : " AND (original_file_name LIKE $q OR COALESCE(description,'') LIKE $q)";

        cmd.CommandText = $"""
            SELECT * FROM media_items
            WHERE latitude IS NOT NULL AND longitude IS NOT NULL
              AND trashed_at_utc IS NULL AND is_locked = 0
              AND {placeClause}{searchSql}
            ORDER BY COALESCE(date_taken_utc, imported_at_utc) DESC
            LIMIT $limit;
            """;
        if (placeKey != "__unknown_gps__")
            cmd.Parameters.AddWithValue("$placeKey", placeKey);
        if (!string.IsNullOrWhiteSpace(searchQuery))
            cmd.Parameters.AddWithValue("$q", $"%{searchQuery.Trim()}%");
        cmd.Parameters.AddWithValue("$limit", limit);

        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(MapMediaItem(r));
        return list;
    }

    // ==================== DOCUMENTS & OFFLINE OCR (FTS5) ====================

    public List<MediaItem> GetUnscannedMediaForDocuments(int limit = 500)
    {
        var list = new List<MediaItem>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM media_items
            WHERE ai_doc_scanned = 0 AND trashed_at_utc IS NULL AND is_locked = 0 AND media_type != 1
            ORDER BY COALESCE(date_taken_utc, imported_at_utc) DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(MapMediaItem(r));
        return list;
    }

    public (int UnscannedDocs, int TotalImages) GetDocumentScanPendingCounts()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                SUM(CASE WHEN ai_doc_scanned = 0 THEN 1 ELSE 0 END),
                COUNT(*)
            FROM media_items
            WHERE trashed_at_utc IS NULL AND is_locked = 0 AND media_type != 1;
            """;
        using var r = cmd.ExecuteReader();
        if (!r.Read())
            return (0, 0);
        return (r.IsDBNull(0) ? 0 : r.GetInt32(0), r.IsDBNull(1) ? 0 : r.GetInt32(1));
    }

    public void ResetDocumentScanFlags()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE media_items SET ai_doc_scanned = 0 WHERE media_type != 1;
            """;
        cmd.ExecuteNonQuery();
    }

    public void SaveMediaOcrResult(long mediaId, string cleanedText, string normalizedText, bool isDocument)
    {
        using var conn = _factory.OpenConnection();
        using var tx = conn.BeginTransaction();

        using (var upd = conn.CreateCommand())
        {
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE media_items
                SET ai_doc_scanned = 1,
                    ocr_text = $ocr,
                    ocr_text_normalized = $norm,
                    is_document = CASE WHEN is_doc_manual_override = 1 THEN is_document ELSE $isDoc END
                WHERE id = $id;
                """;
            upd.Parameters.AddWithValue("$id", mediaId);
            upd.Parameters.AddWithValue("$ocr", string.IsNullOrWhiteSpace(cleanedText) ? DBNull.Value : cleanedText);
            upd.Parameters.AddWithValue("$norm", string.IsNullOrWhiteSpace(normalizedText) ? DBNull.Value : normalizedText);
            upd.Parameters.AddWithValue("$isDoc", isDocument ? 1 : 0);
            upd.ExecuteNonQuery();
        }

        // Đồng bộ bảng chỉ mục toàn văn SQLite FTS5
        using (var delFts = conn.CreateCommand())
        {
            delFts.Transaction = tx;
            delFts.CommandText = "DELETE FROM media_ocr_fts WHERE media_id = $id;";
            delFts.Parameters.AddWithValue("$id", mediaId);
            delFts.ExecuteNonQuery();
        }

        if (!string.IsNullOrWhiteSpace(cleanedText))
        {
            using var insFts = conn.CreateCommand();
            insFts.Transaction = tx;
            insFts.CommandText = "INSERT INTO media_ocr_fts(media_id, ocr_text, ocr_text_normalized) VALUES ($id, $ocr, $norm);";
            insFts.Parameters.AddWithValue("$id", mediaId);
            insFts.Parameters.AddWithValue("$ocr", cleanedText);
            insFts.Parameters.AddWithValue("$norm", normalizedText);
            insFts.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public void SetMediaDocumentManualOverride(long mediaId, bool isDocument)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET is_document = $isDoc, is_doc_manual_override = 1 WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.Parameters.AddWithValue("$isDoc", isDocument ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    public List<MediaItem> QueryDocuments(string? filterMode = "docs", string? searchQuery = null, int limit = 100000)
    {
        var list = new List<MediaItem>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();

        string filterSql = filterMode switch
        {
            "has_text" => " AND m.ocr_text IS NOT NULL AND TRIM(m.ocr_text) != ''",
            _ => " AND m.is_document = 1"
        };

        string searchSql = string.Empty;
        if (!string.IsNullOrWhiteSpace(searchQuery))
        {
            string normQ = LocalVault.Core.AI.VietnameseTextNormalizer.NormalizeForSearch(searchQuery);
            string ftsToken = BuildSafeFtsPrefixQuery(normQ);
            if (!string.IsNullOrEmpty(ftsToken))
            {
                searchSql = """
                     AND (m.id IN (SELECT media_id FROM media_ocr_fts WHERE media_ocr_fts MATCH $fts)
                          OR m.original_file_name LIKE $q
                          OR COALESCE(m.description, '') LIKE $q
                          OR COALESCE(m.ocr_text_normalized, '') LIKE $nq)
                    """;
                cmd.Parameters.AddWithValue("$fts", ftsToken);
            }
            else
            {
                searchSql = " AND (m.original_file_name LIKE $q OR COALESCE(m.description, '') LIKE $q OR COALESCE(m.ocr_text_normalized, '') LIKE $nq)";
            }
            cmd.Parameters.AddWithValue("$q", "%" + searchQuery.Trim() + "%");
            cmd.Parameters.AddWithValue("$nq", "%" + normQ + "%");
        }

        cmd.CommandText = $"""
            SELECT m.* FROM media_items m
            WHERE m.trashed_at_utc IS NULL AND m.is_locked = 0{filterSql}{searchSql}
            ORDER BY COALESCE(m.date_taken_utc, m.imported_at_utc) DESC, m.id DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);

        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(MapMediaItem(r));
        return list;
    }

    private static string BuildSafeFtsPrefixQuery(string normalized)
    {
        var tokens = normalized
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => new string(t.Where(char.IsLetterOrDigit).ToArray()))
            .Where(t => t.Length >= 2)
            .Take(6)
            .Select(t => $"{t}*")
            .ToList();
        return string.Join(" AND ", tokens);
    }
}
