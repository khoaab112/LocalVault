using System.Globalization;
using LocalVault.Core.Import;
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

    public long InsertMedia(MediaItem item) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO media_items (
                sha256, partial_hash, perceptual_hash, relative_path,
                live_video_relative_path, live_video_sha256, live_video_file_size,
                live_pair_key, thumbnail_relative_path,
                original_file_name, media_type, extension, file_size,
                width, height, duration_ms, orientation,
                date_taken_utc, date_taken_source, imported_at_utc, source_modified_at_utc,
                camera_make, camera_model, latitude, longitude, place_country, place_city,
                description, raw_takeout_json, takeout_match_key, waiting_takeout_metadata,
                is_favorite, is_archived, is_locked, trashed_at_utc
            ) VALUES (
                $sha256, $partialHash, $phash, $relPath,
                $liveRelPath, $liveSha, $liveSize,
                $livePairKey, $thumbPath,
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
        cmd.Parameters.AddWithValue("$partialHash", (object?)item.PartialHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$phash", (object?)item.PerceptualHash ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$relPath", item.RelativePath);
        cmd.Parameters.AddWithValue("$liveRelPath", (object?)item.LiveVideoRelativePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$liveSha", (object?)item.LiveVideoSha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$liveSize", (object?)item.LiveVideoFileSize ?? DBNull.Value);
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
    });

    public MediaItem? FindActiveBySha256(string sha256, bool? onlyLocked = null)
    {
        using var conn = _factory.OpenConnection();
        string lockFilter = onlyLocked.HasValue ? " AND is_locked = $locked" : string.Empty;

        // LV-010: Split OR into 2 indexed lookups so SQLite uses idx_media_sha256 & idx_media_live_video_sha256 (O(log N))
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT * FROM media_items
                WHERE sha256 = $sha256
                  AND trashed_at_utc IS NULL{lockFilter}
                ORDER BY id ASC
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$sha256", sha256);
            if (onlyLocked.HasValue)
                cmd.Parameters.AddWithValue("$locked", onlyLocked.Value ? 1 : 0);

            using var reader = cmd.ExecuteReader();
            if (reader.Read())
                return MapMediaItem(reader);
        }

        using (var liveCmd = conn.CreateCommand())
        {
            liveCmd.CommandText = $"""
                SELECT * FROM media_items
                WHERE live_video_sha256 = $sha256
                  AND trashed_at_utc IS NULL{lockFilter}
                ORDER BY id ASC
                LIMIT 1;
                """;
            liveCmd.Parameters.AddWithValue("$sha256", sha256);
            if (onlyLocked.HasValue)
                liveCmd.Parameters.AddWithValue("$locked", onlyLocked.Value ? 1 : 0);

            using var reader = liveCmd.ExecuteReader();
            return reader.Read() ? MapMediaItem(reader) : null;
        }
    }

    public List<MediaItem> FindActiveByFileSize(long fileSize, bool? onlyLocked = null)
    {
        var list = new List<MediaItem>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        string lockFilter = onlyLocked.HasValue ? " AND COALESCE(is_locked, 0) = $locked" : string.Empty;
        cmd.CommandText = $"""
            SELECT * FROM media_items
            WHERE file_size = $size AND trashed_at_utc IS NULL{lockFilter}
            ORDER BY id ASC;
            """;
        cmd.Parameters.AddWithValue("$size", fileSize);
        if (onlyLocked.HasValue)
            cmd.Parameters.AddWithValue("$locked", onlyLocked.Value ? 1 : 0);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(MapMediaItem(reader));
        return list;
    }

    public void UpdateMediaPartialHash(long mediaId, string partialHash) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET partial_hash = $ph WHERE id = $id;";
        cmd.Parameters.AddWithValue("$ph", partialHash);
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    });

    public void UpdateMediaPerceptualHash(long mediaId, string perceptualHash) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET perceptual_hash = $ph WHERE id = $id;";
        cmd.Parameters.AddWithValue("$ph", perceptualHash);
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    });

    public void UpdateMediaPerceptualHashesBatch(IReadOnlyList<(long MediaId, string PerceptualHash)> updates)
    {
        if (updates.Count == 0)
            return;

        _factory.ExecuteWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE media_items SET perceptual_hash = $ph WHERE id = $id;";
            var phParam = cmd.Parameters.Add("$ph", SqliteType.Text);
            var idParam = cmd.Parameters.Add("$id", SqliteType.Integer);
            foreach (var (mediaId, perceptualHash) in updates)
            {
                phParam.Value = perceptualHash;
                idParam.Value = mediaId;
                cmd.ExecuteNonQuery();
            }
        });
    }

    public List<MediaItem> GetActiveImagesForPerceptualScan(bool onlyLocked = false)
    {
        var list = new List<MediaItem>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {LightweightMediaColumns} FROM media_items m
            WHERE m.trashed_at_utc IS NULL
              AND m.media_type IN (0, 2)
              AND COALESCE(m.is_locked, 0) = $locked
            ORDER BY m.id ASC;
            """;
        cmd.Parameters.AddWithValue("$locked", onlyLocked ? 1 : 0);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(MapMediaItem(reader));
        return list;
    }

    public bool HasExistingSimilarPairRecord(long mediaIdA, long mediaIdB)
    {
        string tagA = $"vault_media:{mediaIdA}";
        string tagB = $"vault_media:{mediaIdB}";
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM duplicate_candidates
                WHERE (existing_media_id = $idA AND incoming_source_display = $tagB)
                   OR (existing_media_id = $idB AND incoming_source_display = $tagA)
            );
            """;
        cmd.Parameters.AddWithValue("$idA", mediaIdA);
        cmd.Parameters.AddWithValue("$idB", mediaIdB);
        cmd.Parameters.AddWithValue("$tagA", tagA);
        cmd.Parameters.AddWithValue("$tagB", tagB);
        return Convert.ToInt64(cmd.ExecuteScalar()) != 0;
    }

    public HashSet<(long MinId, long MaxId)> GetExistingSimilarPairSet()
    {
        var pairs = new HashSet<(long, long)>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT existing_media_id, incoming_source_display
            FROM duplicate_candidates
            WHERE incoming_source_display LIKE 'vault_media:%';
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            long idA = r.GetInt64(0);
            string src = r.GetString(1);
            if (DuplicateManagerService.TryParseVaultMediaSourceId(src, out long idB))
            {
                pairs.Add(idA <= idB ? (idA, idB) : (idB, idA));
            }
        }
        return pairs;
    }

    public void InsertDuplicateCandidatesBatch(IReadOnlyList<DuplicateCandidate> candidates)
    {
        if (candidates.Count == 0)
            return;

        _factory.ExecuteWriteTransaction((conn, tx) =>
        {
            string nowIso = DateTime.UtcNow.ToString("O");
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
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

            var pExisting = cmd.Parameters.Add("$existingId", SqliteType.Integer);
            var pOrigName = cmd.Parameters.Add("$origName", SqliteType.Text);
            var pSrcDisplay = cmd.Parameters.Add("$srcDisplay", SqliteType.Text);
            var pSha = cmd.Parameters.Add("$sha", SqliteType.Text);
            var pSize = cmd.Parameters.Add("$size", SqliteType.Integer);
            var pW = cmd.Parameters.Add("$w", SqliteType.Integer);
            var pH = cmd.Parameters.Add("$h", SqliteType.Integer);
            var pDateTaken = cmd.Parameters.Add("$dateTaken", SqliteType.Text);
            var pStaging = cmd.Parameters.Add("$staging", SqliteType.Text);
            var pAlbum = cmd.Parameters.Add("$album", SqliteType.Text);
            var pRawJson = cmd.Parameters.Add("$rawJson", SqliteType.Text);
            var pMatchType = cmd.Parameters.Add("$matchType", SqliteType.Integer);
            var pSim = cmd.Parameters.Add("$sim", SqliteType.Real);
            cmd.Parameters.AddWithValue("$now", nowIso);

            foreach (var c in candidates)
            {
                pExisting.Value = c.ExistingMediaId;
                pOrigName.Value = c.IncomingOriginalName;
                pSrcDisplay.Value = c.IncomingSourceDisplay;
                pSha.Value = c.IncomingSha256;
                pSize.Value = c.IncomingFileSize;
                pW.Value = c.IncomingWidth;
                pH.Value = c.IncomingHeight;
                pDateTaken.Value = ToIso(c.IncomingDateTakenUtc);
                pStaging.Value = (object?)c.StagingRelativePath ?? DBNull.Value;
                pAlbum.Value = (object?)c.IncomingAlbumName ?? DBNull.Value;
                pRawJson.Value = (object?)c.IncomingRawTakeoutJson ?? DBNull.Value;
                pMatchType.Value = (int)c.MatchType;
                pSim.Value = c.SimilarityPercent;
                c.Id = Convert.ToInt64(cmd.ExecuteScalar());
            }
        });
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

    public List<MediaItem> FindWaitingTakeoutMediaByKey(string matchKey, bool isLocked = false)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM media_items
            WHERE takeout_match_key = $key
              AND waiting_takeout_metadata = 1
              AND trashed_at_utc IS NULL
              AND COALESCE(is_locked, 0) = $locked;
            """;
        cmd.Parameters.AddWithValue("$key", matchKey);
        cmd.Parameters.AddWithValue("$locked", isLocked ? 1 : 0);

        var list = new List<MediaItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(MapMediaItem(reader));
        return list;
    }

    public List<MediaItem> FindPairingCandidateImages(string livePairKey, bool isLocked = false)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM media_items
            WHERE live_pair_key = $key
              AND media_type IN (0, 2)
              AND live_video_relative_path IS NULL
              AND trashed_at_utc IS NULL
              AND COALESCE(is_locked, 0) = $locked
            ORDER BY id DESC;
            """;
        cmd.Parameters.AddWithValue("$key", livePairKey);
        cmd.Parameters.AddWithValue("$locked", isLocked ? 1 : 0);

        var list = new List<MediaItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(MapMediaItem(reader));
        return list;
    }

    /// <summary>
    /// Tìm nhanh các video ngắn (.mov/.mp4 &lt;= 6.5s) còn đứng độc lập (media_type = 1)
    /// nhưng đã có ảnh/Motion Photo cùng live_pair_key (chưa gắn live_video_relative_path) để tự ghép cặp lại.
    /// </summary>
    public List<MediaItem> FindOrphanedShortVideosWithMatchingImage(long maxDurationMs = 6500)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT v.* FROM media_items v
            WHERE v.media_type = 1
              AND v.trashed_at_utc IS NULL
              AND v.live_pair_key IS NOT NULL
              AND v.live_pair_key != ''
              AND LOWER(v.extension) IN ('.mov', '.mp4')
              AND (v.duration_ms IS NULL OR (v.duration_ms > 0 AND v.duration_ms <= $maxDur))
              AND EXISTS (
                  SELECT 1 FROM media_items img
                  WHERE img.live_pair_key = v.live_pair_key
                    AND img.media_type IN (0, 2)
                    AND img.live_video_relative_path IS NULL
                    AND img.trashed_at_utc IS NULL
                    AND COALESCE(img.is_locked, 0) = COALESCE(v.is_locked, 0)
              )
            ORDER BY v.id ASC;
            """;
        cmd.Parameters.AddWithValue("$maxDur", maxDurationMs);

        var list = new List<MediaItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(MapMediaItem(reader));
        return list;
    }

    public List<MediaItem> FindPairingCandidateShortVideos(string livePairKey, long maxDurationMs = 6500, bool isLocked = false)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT * FROM media_items
            WHERE live_pair_key = $key
              AND media_type = 1
              AND trashed_at_utc IS NULL
              AND COALESCE(is_locked, 0) = $locked
              AND LOWER(extension) IN ('.mov', '.mp4')
              AND (duration_ms IS NULL OR duration_ms <= $maxDur)
            ORDER BY id DESC;
            """;
        cmd.Parameters.AddWithValue("$key", livePairKey);
        cmd.Parameters.AddWithValue("$locked", isLocked ? 1 : 0);
        cmd.Parameters.AddWithValue("$maxDur", maxDurationMs);

        var list = new List<MediaItem>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(MapMediaItem(reader));
        return list;
    }

    public void AttachLiveVideoToImage(
        long imageMediaId,
        string liveVideoRelPath,
        long? durationMs,
        string? liveVideoSha256 = null,
        long? liveVideoFileSize = null) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE media_items SET
                media_type = 2,
                live_video_relative_path = $liveRel,
                live_video_sha256 = COALESCE($liveSha, live_video_sha256),
                live_video_file_size = COALESCE($liveSize, live_video_file_size),
                duration_ms = COALESCE($dur, duration_ms)
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", imageMediaId);
        cmd.Parameters.AddWithValue("$liveRel", liveVideoRelPath);
        cmd.Parameters.AddWithValue("$liveSha", (object?)liveVideoSha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$liveSize", (object?)liveVideoFileSize ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$dur", (object?)durationMs ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    });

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

    public void UpdateLivePairKey(long mediaId, string livePairKey) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET live_pair_key = $key WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.Parameters.AddWithValue("$key", livePairKey);
        cmd.ExecuteNonQuery();
    });

    public void PromoteImageToEmbeddedLivePhoto(long mediaId) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET media_type = 2 WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    });

    public void UpdateMediaAfterDeferredTakeout(MediaItem item) => _factory.ExecuteWrite(conn =>
    {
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
    });

    private const string LightweightMediaColumns = """
        m.id, m.sha256, m.partial_hash, m.perceptual_hash, m.relative_path,
        m.live_video_relative_path, m.live_video_sha256, m.live_video_file_size,
        m.live_pair_key, m.thumbnail_relative_path, m.original_file_name,
        m.media_type, m.extension, m.file_size, m.width, m.height,
        m.duration_ms, m.orientation, m.date_taken_utc, m.date_taken_source,
        m.imported_at_utc, m.source_modified_at_utc, m.camera_make, m.camera_model,
        m.latitude, m.longitude, m.place_country, m.place_city, m.description,
        NULL AS raw_takeout_json, m.takeout_match_key, m.waiting_takeout_metadata,
        m.is_favorite, m.is_archived, m.is_locked, m.is_document,
        NULL AS ocr_text, m.trashed_at_utc
        """;

    public sealed record YearBucketInfo(
        int Year,
        int Month,
        int StartOffset,
        int Count,
        int PhotoCount = 0,
        int VideoCount = 0,
        int LivePhotoCount = 0);

    /// <summary>
    /// v1.0.0: Truy vấn Khung xương Năm-Tháng siêu nhẹ (GROUP BY YYYY-MM, ~100 dòng cho 10 năm)
    /// kèm tổng chính xác Ảnh / Video / Live Photos của toàn tab để thanh Scrubber hiện đủ Tháng + Năm và nhảy cóc tức thì.
    /// </summary>
    public List<YearBucketInfo> GetYearBuckets(
        MediaKind? kindFilter = null,
        bool onlyFavorites = false,
        bool onlyArchived = false,
        bool onlyTrashed = false,
        bool onlyLocked = false,
        long? albumId = null)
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

        if (kindFilter.HasValue)
        {
            clauses.Add("m.media_type = $kind");
            cmd.Parameters.AddWithValue("$kind", (int)kindFilter.Value);
        }

        string where = clauses.Count > 0 ? "WHERE " + string.Join(" AND ", clauses) : string.Empty;
        cmd.CommandText = $"""
            SELECT substr(COALESCE(m.date_taken_utc, m.imported_at_utc), 1, 7) AS ym,
                   COUNT(*) AS cnt,
                   SUM(CASE WHEN m.media_type = 0 THEN 1 ELSE 0 END) AS img_cnt,
                   SUM(CASE WHEN m.media_type = 1 THEN 1 ELSE 0 END) AS vid_cnt,
                   SUM(CASE WHEN m.media_type = 2 THEN 1 ELSE 0 END) AS live_cnt
            FROM media_items m
            {join}
            {where}
            GROUP BY ym
            ORDER BY ym DESC;
            """;

        var result = new List<YearBucketInfo>();
        int runningOffset = 0;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string ym = r.IsDBNull(0) ? string.Empty : r.GetString(0);
            int yr = 0, mo = 0;
            if (ym.Length >= 7 &&
                int.TryParse(ym.AsSpan(0, 4), out int parsedYr) &&
                int.TryParse(ym.AsSpan(5, 2), out int parsedMo))
            {
                yr = parsedYr;
                mo = parsedMo;
            }
            int cnt = r.GetInt32(1);
            if (cnt <= 0) continue;
            int imgCnt = r.IsDBNull(2) ? 0 : r.GetInt32(2);
            int vidCnt = r.IsDBNull(3) ? 0 : r.GetInt32(3);
            int liveCnt = r.IsDBNull(4) ? 0 : r.GetInt32(4);
            result.Add(new YearBucketInfo(yr, mo, runningOffset, cnt, imgCnt, vidCnt, liveCnt));
            runningOffset += cnt;
        }
        return result;
    }

    private const string ScreenshotMatchCondition = """
        (
            LOWER(m.original_file_name) LIKE '%screenshot%'
            OR LOWER(m.original_file_name) LIKE '%screen shot%'
            OR LOWER(m.original_file_name) LIKE '%screen_shot%'
            OR LOWER(m.original_file_name) LIKE '%screencap%'
            OR LOWER(m.original_file_name) LIKE '%scrcpy%'
            OR LOWER(m.original_file_name) LIKE 'snip%'
            OR LOWER(m.original_file_name) LIKE 'capture%'
            OR LOWER(m.original_file_name) LIKE '%anh chup man hinh%'
            OR LOWER(m.original_file_name) LIKE '%ảnh chụp màn hình%'
            OR (
                m.media_type = 0
                AND (m.camera_make IS NULL OR TRIM(m.camera_make) = '')
                AND (m.camera_model IS NULL OR TRIM(m.camera_model) = '')
                AND m.width > 0 AND m.height > 0
                AND (
                    (m.height > m.width AND m.width >= 360 AND CAST(m.height AS REAL) / m.width >= 1.85 AND CAST(m.height AS REAL) / m.width <= 2.45)
                    OR (
                        LOWER(m.extension) = '.png'
                        AND (
                            (m.width = 1920 AND m.height = 1080) OR (m.width = 1080 AND m.height = 1920)
                            OR (m.width = 2560 AND m.height = 1440) OR (m.width = 1440 AND m.height = 2560)
                            OR (m.width = 3840 AND m.height = 2160) OR (m.width = 2160 AND m.height = 3840)
                            OR (m.width = 1366 AND m.height = 768) OR (m.width = 1280 AND m.height = 720)
                            OR (m.width = 750 AND m.height = 1334) OR (m.width = 828 AND m.height = 1792)
                        )
                    )
                )
            )
        )
        """;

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
        int? yearFilter = null,
        string? cameraFilter = null,
        string? placeFilter = null,
        int limit = 500,
        int offset = 0,
        bool lightweightForGrid = false)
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
            clauses.Add($"m.screenshot_dismissed = 0 AND {ScreenshotMatchCondition}");

        if (kindFilter.HasValue)
        {
            clauses.Add("m.media_type = $kind");
            cmd.Parameters.AddWithValue("$kind", (int)kindFilter.Value);
        }

        if (yearFilter.HasValue)
        {
            // TB-09: Quy đổi khoảng năm theo múi giờ địa phương sang mốc UTC chính xác
            // (tránh lệch ảnh chụp lúc 00:00–06:59 ngày 01/01 UTC+7 bị đẩy sang năm trước!)
            var localStart = new DateTime(yearFilter.Value, 1, 1, 0, 0, 0, DateTimeKind.Local);
            var localEnd = new DateTime(yearFilter.Value + 1, 1, 1, 0, 0, 0, DateTimeKind.Local);
            clauses.Add("COALESCE(m.date_taken_utc, m.imported_at_utc) >= $yearStartUtc AND COALESCE(m.date_taken_utc, m.imported_at_utc) < $yearEndUtc");
            cmd.Parameters.AddWithValue("$yearStartUtc", localStart.ToUniversalTime().ToString("O"));
            cmd.Parameters.AddWithValue("$yearEndUtc", localEnd.ToUniversalTime().ToString("O"));
        }

        if (!string.IsNullOrWhiteSpace(cameraFilter))
        {
            clauses.Add("COALESCE(m.camera_model, '') = $camFilter");
            cmd.Parameters.AddWithValue("$camFilter", cameraFilter.Trim());
        }

        if (!string.IsNullOrWhiteSpace(placeFilter))
        {
            clauses.Add("COALESCE(m.place_city, '') = $placeFilter");
            cmd.Parameters.AddWithValue("$placeFilter", placeFilter.Trim());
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

        string selectCols = lightweightForGrid
            ? LightweightMediaColumns
            : "m.*";

        cmd.CommandText = $"""
            SELECT {selectCols} FROM media_items m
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

    public void SetFavorite(long mediaId, bool isFavorite) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET is_favorite = $fav WHERE id = $id;";
        cmd.Parameters.AddWithValue("$fav", isFavorite ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    });

    public void SetArchived(long mediaId, bool isArchived) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET is_archived = $arch WHERE id = $id;";
        cmd.Parameters.AddWithValue("$arch", isArchived ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    });

    public void SetLocked(long mediaId, bool isLocked) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET is_locked = $locked WHERE id = $id;";
        cmd.Parameters.AddWithValue("$locked", isLocked ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    });

    public void UpdateDescription(long mediaId, string? description) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET description = $desc WHERE id = $id;";
        cmd.Parameters.AddWithValue("$desc", string.IsNullOrWhiteSpace(description) ? DBNull.Value : description.Trim());
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    });

    public void MoveToTrash(long mediaId) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET trashed_at_utc = $now WHERE id = $id;";
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    });

    public void RestoreFromTrash(long mediaId) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET trashed_at_utc = NULL WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    });

    public bool DeleteMediaRecordPermanently(long mediaId, bool requireTrashed = false) => _factory.ExecuteWriteTransaction((conn, tx) =>
    {
        int deletedRows;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            // LV-003: Atomic guard when purging from Trash so an item restored mid-purge is never deleted.
            cmd.CommandText = requireTrashed
                ? "DELETE FROM media_items WHERE id = $id AND trashed_at_utc IS NOT NULL;"
                : "DELETE FROM media_items WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", mediaId);
            deletedRows = cmd.ExecuteNonQuery();
        }
        if (deletedRows > 0)
        {
            using var delFts = conn.CreateCommand();
            delFts.Transaction = tx;
            delFts.CommandText = "DELETE FROM media_ocr_fts WHERE media_id = $id;";
            delFts.Parameters.AddWithValue("$id", mediaId);
            try { delFts.ExecuteNonQuery(); } catch { }
        }
        return deletedRows > 0;
    });

    public int CountMediaUsingThumbnail(string thumbnailRelativePath)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM media_items WHERE thumbnail_relative_path = $thumb;";
        cmd.Parameters.AddWithValue("$thumb", thumbnailRelativePath);
        return Convert.ToInt32(cmd.ExecuteScalar());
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

    public long CreateAlbumStrict(string name, bool isLocked = false)
    {
        string trimmed = name.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new ArgumentException("Tên album không được để trống.", nameof(name));

        if (AlbumExists(trimmed))
            throw new InvalidOperationException($"Album \"{trimmed}\" đã tồn tại.");

        return _factory.ExecuteWrite(conn =>
        {
            using var ins = conn.CreateCommand();
            ins.CommandText = """
                INSERT INTO albums(name, created_at_utc, is_locked) VALUES ($name, $now, $locked);
                SELECT last_insert_rowid();
                """;
            ins.Parameters.AddWithValue("$name", trimmed);
            ins.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            ins.Parameters.AddWithValue("$locked", isLocked ? 1 : 0);
            return Convert.ToInt64(ins.ExecuteScalar());
        });
    }

    public void RenameAlbum(long albumId, string newName)
    {
        string trimmed = newName.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new ArgumentException("Tên album không được để trống.", nameof(newName));

        if (AlbumExists(trimmed, excludeAlbumId: albumId))
            throw new InvalidOperationException($"Album \"{trimmed}\" đã tồn tại.");

        _factory.ExecuteWrite(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE albums SET name = $name WHERE id = $id;";
            cmd.Parameters.AddWithValue("$name", trimmed);
            cmd.Parameters.AddWithValue("$id", albumId);
            cmd.ExecuteNonQuery();
        });
    }

    public void DeleteAlbum(long albumId) => _factory.ExecuteWriteTransaction((conn, tx) =>
    {
        // Chỉ xóa album ảo (liên kết album_media & albums), tuyệt đối không xóa ảnh/video gốc!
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
    });

    public long GetOrCreateAlbum(string name, bool isLocked = false) => _factory.ExecuteWrite(conn =>
    {
        string trimmed = name.Trim();
        using (var find = conn.CreateCommand())
        {
            find.CommandText = "SELECT id, COALESCE(is_locked, 0) FROM albums WHERE name = $name COLLATE NOCASE LIMIT 1;";
            find.Parameters.AddWithValue("$name", trimmed);
            using var r = find.ExecuteReader();
            if (r.Read())
            {
                bool existingLocked = r.GetInt32(1) == 1;
                if (existingLocked == isLocked)
                    return r.GetInt64(0);
                throw new InvalidOperationException($"Tên album \"{trimmed}\" đang được dùng ở vùng khác.");
            }
        }

        using var ins = conn.CreateCommand();
        ins.CommandText = """
            INSERT INTO albums(name, created_at_utc, is_locked) VALUES ($name, $now, $locked);
            SELECT last_insert_rowid();
            """;
        ins.Parameters.AddWithValue("$name", trimmed);
        ins.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        ins.Parameters.AddWithValue("$locked", isLocked ? 1 : 0);
        return Convert.ToInt64(ins.ExecuteScalar());
    });

    public void RemoveFromAlbum(long albumId, IEnumerable<long> mediaIds) =>
        UpdateMediaSelection(mediaIds, "DELETE FROM album_media WHERE album_id = $album AND media_id = $id;", albumId);

    public void DismissScreenshots(IEnumerable<long> mediaIds) =>
        UpdateMediaSelection(mediaIds, "UPDATE media_items SET screenshot_dismissed = 1 WHERE id = $id;");

    private void UpdateMediaSelection(IEnumerable<long> ids, string sql, long? albumId = null) =>
        _factory.ExecuteWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            if (albumId.HasValue)
                cmd.Parameters.AddWithValue("$album", albumId.Value);
            var id = cmd.Parameters.Add("$id", SqliteType.Integer);
            foreach (long mediaId in ids)
            {
                id.Value = mediaId;
                cmd.ExecuteNonQuery();
            }
        });

    public void SetAlbumLocked(long albumId, bool locked) => _factory.ExecuteWriteTransaction((conn, tx) =>
    {
        // Media belongs to the same Locked Folder even when shared by several albums.
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE media_items SET is_locked = $locked
            WHERE trashed_at_utc IS NULL AND is_locked <> $locked
              AND id IN (SELECT media_id FROM album_media WHERE album_id = $albumId)
              AND EXISTS (SELECT 1 FROM albums WHERE id = $albumId AND is_locked <> $locked);

            UPDATE albums SET is_locked = $locked WHERE id = $albumId AND is_locked <> $locked;
            """;
        cmd.Parameters.AddWithValue("$albumId", albumId);
        cmd.Parameters.AddWithValue("$locked", locked ? 1 : 0);
        cmd.ExecuteNonQuery();
    });

    public void AddMediaToAlbum(long albumId, long mediaId) => _factory.ExecuteWrite(conn =>
        LinkAlbumMedia(conn, null, albumId, mediaId, DateTime.UtcNow.ToString("O")));

    private static void LinkAlbumMedia(SqliteConnection conn, SqliteTransaction? tx, long albumId, long mediaId, string addedAt)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO album_media(album_id, media_id, added_at_utc)
            SELECT a.id, m.id, $now FROM albums a JOIN media_items m ON m.id = $mediaId
            WHERE a.id = $albumId AND a.is_locked = m.is_locked
              AND (a.is_locked = 0 OR m.trashed_at_utc IS NULL);
            """;
        cmd.Parameters.AddWithValue("$albumId", albumId);
        cmd.Parameters.AddWithValue("$mediaId", mediaId);
        cmd.Parameters.AddWithValue("$now", addedAt);
        cmd.ExecuteNonQuery();
    }

    public List<Album> GetAlbums(bool isLocked = false)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT a.id, a.name, a.created_at_utc, COALESCE(a.is_locked, 0),
                   COUNT(m.id) AS media_count,
                   (
                       SELECT m2.thumbnail_relative_path
                       FROM album_media am2
                       INNER JOIN media_items m2 ON m2.id = am2.media_id
                       WHERE am2.album_id = a.id
                         AND m2.trashed_at_utc IS NULL
                         AND COALESCE(m2.is_locked, 0) = $locked
                         AND m2.thumbnail_relative_path IS NOT NULL
                       ORDER BY COALESCE(m2.date_taken_utc, m2.imported_at_utc) DESC, m2.id DESC
                       LIMIT 1
                   ) AS cover_thumb
            FROM albums a
            LEFT JOIN album_media am ON am.album_id = a.id
            LEFT JOIN media_items m ON m.id = am.media_id
                AND m.trashed_at_utc IS NULL
                AND COALESCE(m.is_locked, 0) = $locked
            WHERE COALESCE(a.is_locked, 0) = $locked
            GROUP BY a.id, a.name, a.created_at_utc, a.is_locked
            ORDER BY a.created_at_utc DESC, a.name COLLATE NOCASE ASC;
            """;
        cmd.Parameters.AddWithValue("$locked", isLocked ? 1 : 0);
        var list = new List<Album>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new Album
            {
                Id = reader.GetInt64(0),
                Name = reader.GetString(1),
                CreatedAtUtc = ParseIso(reader.GetString(2)) ?? DateTime.UtcNow,
                IsLocked = reader.GetInt32(3) == 1,
                MediaCount = reader.GetInt32(4),
                CoverThumbnailRelativePath = reader.IsDBNull(5) ? null : reader.GetString(5)
            });
        }
        return list;
    }

    // --- Import Jobs & Intent Journal ---

    public long CreateImportJob(string sourceType, string sourcePath, int totalFiles = 0) => _factory.ExecuteWrite(conn =>
    {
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
    });

    public void UpdateImportJob(long jobId, string status, ImportReport report) => _factory.ExecuteWrite(conn =>
    {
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
        cmd.Parameters.AddWithValue("$completed", status is "completed" or "completed_with_errors" or "failed" ? DateTime.UtcNow.ToString("O") : DBNull.Value);
        cmd.Parameters.AddWithValue("$total", report.TotalSourceMediaFiles);
        cmd.Parameters.AddWithValue("$imported", report.ImportedCount);
        cmd.Parameters.AddWithValue("$dups", report.DuplicatePendingCount);
        cmd.Parameters.AddWithValue("$failed", report.FailedCount);
        cmd.Parameters.AddWithValue("$deferred", report.DeferredMetadataMatchedCount);
        cmd.ExecuteNonQuery();
    });

    public List<ImportJob> GetImportJobHistory(int limit = 200)
    {
        var list = new List<ImportJob>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, source_type, source_path, status, started_at_utc, completed_at_utc,
                   total_files, imported_count, duplicate_count, failed_count, deferred_metadata_matched_count
            FROM import_jobs
            ORDER BY id DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 1000));
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new ImportJob
            {
                Id = r.GetInt64(0),
                SourceType = r.IsDBNull(1) ? string.Empty : r.GetString(1),
                SourcePath = r.IsDBNull(2) ? string.Empty : r.GetString(2),
                Status = r.IsDBNull(3) ? "completed" : r.GetString(3),
                StartedAtUtc = DateTime.TryParse(r.IsDBNull(4) ? null : r.GetString(4), out var st)
                    ? DateTime.SpecifyKind(st, DateTimeKind.Utc)
                    : DateTime.UtcNow,
                CompletedAtUtc = !r.IsDBNull(5) && DateTime.TryParse(r.GetString(5), out var ct)
                    ? DateTime.SpecifyKind(ct, DateTimeKind.Utc)
                    : null,
                TotalFiles = r.IsDBNull(6) ? 0 : r.GetInt32(6),
                ImportedCount = r.IsDBNull(7) ? 0 : r.GetInt32(7),
                DuplicateCount = r.IsDBNull(8) ? 0 : r.GetInt32(8),
                FailedCount = r.IsDBNull(9) ? 0 : r.GetInt32(9),
                DeferredMetadataMatchedCount = r.IsDBNull(10) ? 0 : r.GetInt32(10)
            });
        }
        return list;
    }

    public int ClearCompletedImportJobHistory() => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM import_jobs WHERE status != 'running';";
        return cmd.ExecuteNonQuery();
    });

    public long CreateImportItem(
        long jobId,
        string sourceIdentifier,
        ImportItemState initialState = ImportItemState.Pending,
        string? tempPartRelativePath = null) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO import_items(job_id, source_identifier, temp_part_relative_path, state, updated_at_utc)
            VALUES ($jobId, $src, $tempPath, $state, $now);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$jobId", jobId);
        cmd.Parameters.AddWithValue("$src", sourceIdentifier);
        cmd.Parameters.AddWithValue("$tempPath", (object?)tempPartRelativePath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$state", (int)initialState);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
        return Convert.ToInt64(cmd.ExecuteScalar());
    });

    /// <summary>
    /// Chốt trọn gói một mục trùng lặp (insert duplicate_candidates + cập nhật import_items -> DuplicatePending + xóa pending metadata)
    /// trong 1 transaction BEGIN IMMEDIATE duy nhất để giảm tối đa số lần ghi WAL trên ổ HDD cơ.
    /// </summary>
    public long CommitDuplicateCandidateTransaction(
        long importItemId,
        DuplicateCandidate candidate,
        long? matchedPendingMetadataId = null) => _factory.ExecuteWriteTransaction((conn, tx) =>
    {
        string nowIso = DateTime.UtcNow.ToString("O");

        using (var dupCmd = conn.CreateCommand())
        {
            dupCmd.Transaction = tx;
            dupCmd.CommandText = """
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
            dupCmd.Parameters.AddWithValue("$existingId", candidate.ExistingMediaId);
            dupCmd.Parameters.AddWithValue("$origName", candidate.IncomingOriginalName);
            dupCmd.Parameters.AddWithValue("$srcDisplay", candidate.IncomingSourceDisplay);
            dupCmd.Parameters.AddWithValue("$sha", candidate.IncomingSha256);
            dupCmd.Parameters.AddWithValue("$size", candidate.IncomingFileSize);
            dupCmd.Parameters.AddWithValue("$w", candidate.IncomingWidth);
            dupCmd.Parameters.AddWithValue("$h", candidate.IncomingHeight);
            dupCmd.Parameters.AddWithValue("$dateTaken", ToIso(candidate.IncomingDateTakenUtc));
            dupCmd.Parameters.AddWithValue("$staging", (object?)candidate.StagingRelativePath ?? DBNull.Value);
            dupCmd.Parameters.AddWithValue("$album", (object?)candidate.IncomingAlbumName ?? DBNull.Value);
            dupCmd.Parameters.AddWithValue("$rawJson", (object?)candidate.IncomingRawTakeoutJson ?? DBNull.Value);
            dupCmd.Parameters.AddWithValue("$matchType", (int)candidate.MatchType);
            dupCmd.Parameters.AddWithValue("$sim", candidate.SimilarityPercent);
            dupCmd.Parameters.AddWithValue("$now", nowIso);
            candidate.Id = Convert.ToInt64(dupCmd.ExecuteScalar());
        }

        using (var stateCmd = conn.CreateCommand())
        {
            stateCmd.Transaction = tx;
            stateCmd.CommandText = """
                UPDATE import_items SET
                    state = $state,
                    sha256 = COALESCE($sha, sha256),
                    error_message = NULL,
                    updated_at_utc = $now
                WHERE id = $id;
                """;
            stateCmd.Parameters.AddWithValue("$id", importItemId);
            stateCmd.Parameters.AddWithValue("$state", (int)ImportItemState.DuplicatePending);
            stateCmd.Parameters.AddWithValue("$sha", candidate.IncomingSha256);
            stateCmd.Parameters.AddWithValue("$now", nowIso);
            stateCmd.ExecuteNonQuery();
        }

        if (matchedPendingMetadataId.HasValue)
        {
            using var delCmd = conn.CreateCommand();
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM pending_takeout_metadata WHERE id = $id;";
            delCmd.Parameters.AddWithValue("$id", matchedPendingMetadataId.Value);
            delCmd.ExecuteNonQuery();
        }

        return candidate.Id;
    });

    /// <summary>
    /// Chốt trọn gói một mục media mới vào SQLite (insert media_items + xóa video ngắn đã gộp Live Photo + gắn album +
    /// cập nhật import_items -> Committed + xóa pending metadata) trong 1 transaction BEGIN IMMEDIATE duy nhất.
    /// </summary>
    public long CommitImportedMediaTransaction(
        long importItemId,
        MediaItem item,
        string targetRelativePath,
        long? absorbedShortVideoId = null,
        long? explicitAlbumId = null,
        string? takeoutAlbumName = null,
        bool targetIsLocked = false,
        long? matchedPendingMetadataId = null) => _factory.ExecuteWriteTransaction((conn, tx) =>
    {
        string nowIso = DateTime.UtcNow.ToString("O");

        using (var insCmd = conn.CreateCommand())
        {
            insCmd.Transaction = tx;
            insCmd.CommandText = """
                INSERT INTO media_items (
                    sha256, partial_hash, perceptual_hash, relative_path,
                    live_video_relative_path, live_video_sha256, live_video_file_size,
                    live_pair_key, thumbnail_relative_path,
                    original_file_name, media_type, extension, file_size,
                    width, height, duration_ms, orientation,
                    date_taken_utc, date_taken_source, imported_at_utc, source_modified_at_utc,
                    camera_make, camera_model, latitude, longitude, place_country, place_city,
                    description, raw_takeout_json, takeout_match_key, waiting_takeout_metadata,
                    is_favorite, is_archived, is_locked, trashed_at_utc
                ) VALUES (
                    $sha256, $partialHash, $phash, $relPath,
                    $liveRelPath, $liveSha, $liveSize,
                    $livePairKey, $thumbPath,
                    $origName, $mediaType, $ext, $fileSize,
                    $width, $height, $durationMs, $orientation,
                    $dateTaken, $dateSource, $importedAt, $srcMod,
                    $camMake, $camModel, $lat, $lon, $country, $city,
                    $desc, $rawJson, $matchKey, $waitingMeta,
                    $fav, $arch, $locked, $trashed
                );
                SELECT last_insert_rowid();
                """;
            insCmd.Parameters.AddWithValue("$sha256", item.Sha256);
            insCmd.Parameters.AddWithValue("$partialHash", (object?)item.PartialHash ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$phash", (object?)item.PerceptualHash ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$relPath", item.RelativePath);
            insCmd.Parameters.AddWithValue("$liveRelPath", (object?)item.LiveVideoRelativePath ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$liveSha", (object?)item.LiveVideoSha256 ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$liveSize", (object?)item.LiveVideoFileSize ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$livePairKey", (object?)item.LivePairKey ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$thumbPath", (object?)item.ThumbnailRelativePath ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$origName", item.OriginalFileName);
            insCmd.Parameters.AddWithValue("$mediaType", (int)item.MediaType);
            insCmd.Parameters.AddWithValue("$ext", item.Extension);
            insCmd.Parameters.AddWithValue("$fileSize", item.FileSize);
            insCmd.Parameters.AddWithValue("$width", item.Width);
            insCmd.Parameters.AddWithValue("$height", item.Height);
            insCmd.Parameters.AddWithValue("$durationMs", (object?)item.DurationMs ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$orientation", item.Orientation);
            insCmd.Parameters.AddWithValue("$dateTaken", ToIso(item.DateTakenUtc));
            insCmd.Parameters.AddWithValue("$dateSource", item.DateTakenSource);
            insCmd.Parameters.AddWithValue("$importedAt", item.ImportedAtUtc.ToString("O"));
            insCmd.Parameters.AddWithValue("$srcMod", ToIso(item.SourceModifiedAtUtc));
            insCmd.Parameters.AddWithValue("$camMake", (object?)item.CameraMake ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$camModel", (object?)item.CameraModel ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$lat", (object?)item.Latitude ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$lon", (object?)item.Longitude ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$country", (object?)item.PlaceCountry ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$city", (object?)item.PlaceCity ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$desc", (object?)item.Description ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$rawJson", (object?)item.RawTakeoutJson ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$matchKey", (object?)item.TakeoutMatchKey ?? DBNull.Value);
            insCmd.Parameters.AddWithValue("$waitingMeta", item.WaitingTakeoutMetadata ? 1 : 0);
            insCmd.Parameters.AddWithValue("$fav", item.IsFavorite ? 1 : 0);
            insCmd.Parameters.AddWithValue("$arch", item.IsArchived ? 1 : 0);
            insCmd.Parameters.AddWithValue("$locked", item.IsLocked ? 1 : 0);
            insCmd.Parameters.AddWithValue("$trashed", ToIso(item.TrashedAtUtc));
            item.Id = Convert.ToInt64(insCmd.ExecuteScalar());
        }

        if (absorbedShortVideoId.HasValue)
        {
            using (var delFts = conn.CreateCommand())
            {
                delFts.Transaction = tx;
                delFts.CommandText = "DELETE FROM media_ocr_fts WHERE media_id = $id;";
                delFts.Parameters.AddWithValue("$id", absorbedShortVideoId.Value);
                try { delFts.ExecuteNonQuery(); } catch { }
            }
            using (var delMed = conn.CreateCommand())
            {
                delMed.Transaction = tx;
                delMed.CommandText = "DELETE FROM media_items WHERE id = $id;";
                delMed.Parameters.AddWithValue("$id", absorbedShortVideoId.Value);
                delMed.ExecuteNonQuery();
            }
        }

        // The media row already belongs to Library or Locked Folder at this point.
        void LinkAlbum(long albId) => LinkAlbumMedia(conn, tx, albId, item.Id, nowIso);

        if (explicitAlbumId.HasValue)
            LinkAlbum(explicitAlbumId.Value);

        if (!string.IsNullOrWhiteSpace(takeoutAlbumName) && !targetIsLocked)
        {
            string trimmed = takeoutAlbumName.Trim();
            long? albumId = null;
            using (var findAlb = conn.CreateCommand())
            {
                findAlb.Transaction = tx;
                findAlb.CommandText = "SELECT id, COALESCE(is_locked, 0) FROM albums WHERE name = $name COLLATE NOCASE LIMIT 1;";
                findAlb.Parameters.AddWithValue("$name", trimmed);
                using var r = findAlb.ExecuteReader();
                if (r.Read())
                {
                    bool existingLocked = r.GetInt32(1) == 1;
                    if (!existingLocked)
                        albumId = r.GetInt64(0);
                    else
                        throw new InvalidOperationException($"Tên album \"{trimmed}\" đang được dùng ở vùng khác.");
                }
            }

            if (!albumId.HasValue)
            {
                using var insAlb = conn.CreateCommand();
                insAlb.Transaction = tx;
                insAlb.CommandText = """
                    INSERT INTO albums(name, created_at_utc, is_locked) VALUES ($name, $now, 0);
                    SELECT last_insert_rowid();
                    """;
                insAlb.Parameters.AddWithValue("$name", trimmed);
                insAlb.Parameters.AddWithValue("$now", nowIso);
                albumId = Convert.ToInt64(insAlb.ExecuteScalar());
            }

            LinkAlbum(albumId.Value);
        }

        using (var stateCmd = conn.CreateCommand())
        {
            stateCmd.Transaction = tx;
            stateCmd.CommandText = """
                UPDATE import_items SET
                    state = $state,
                    target_relative_path = COALESCE($targetPath, target_relative_path),
                    sha256 = COALESCE($sha, sha256),
                    error_message = NULL,
                    updated_at_utc = $now
                WHERE id = $id;
                """;
            stateCmd.Parameters.AddWithValue("$id", importItemId);
            stateCmd.Parameters.AddWithValue("$state", (int)ImportItemState.Committed);
            stateCmd.Parameters.AddWithValue("$targetPath", targetRelativePath);
            stateCmd.Parameters.AddWithValue("$sha", item.Sha256);
            stateCmd.Parameters.AddWithValue("$now", nowIso);
            stateCmd.ExecuteNonQuery();
        }

        if (matchedPendingMetadataId.HasValue)
        {
            using var delCmd = conn.CreateCommand();
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM pending_takeout_metadata WHERE id = $id;";
            delCmd.Parameters.AddWithValue("$id", matchedPendingMetadataId.Value);
            delCmd.ExecuteNonQuery();
        }

        return item.Id;
    });

    public void RetargetImportItemPaths(string oldRelativePath, string newRelativePath)
    {
        if (string.IsNullOrWhiteSpace(oldRelativePath) || string.IsNullOrWhiteSpace(newRelativePath))
            return;

        _factory.ExecuteWrite(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                UPDATE import_items
                SET target_relative_path = $newPath,
                    updated_at_utc = $now
                WHERE target_relative_path = $oldPath;
                """;
            cmd.Parameters.AddWithValue("$oldPath", oldRelativePath);
            cmd.Parameters.AddWithValue("$newPath", newRelativePath);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        });
    }

    public bool IsThumbnailReferencedByOtherMedia(string thumbnailRelativePath, long excludeMediaId)
    {
        if (string.IsNullOrWhiteSpace(thumbnailRelativePath))
            return false;

        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM media_items
                WHERE thumbnail_relative_path = $thumb
                  AND id != $excludeId
            );
            """;
        cmd.Parameters.AddWithValue("$thumb", thumbnailRelativePath);
        cmd.Parameters.AddWithValue("$excludeId", excludeMediaId);
        return Convert.ToInt64(cmd.ExecuteScalar()) != 0;
    }

    public void UpdateImportItemState(
        long itemId,
        ImportItemState state,
        string? tempPartRelativePath = null,
        string? targetRelativePath = null,
        string? sha256 = null,
        string? errorMessage = null) => _factory.ExecuteWrite(conn =>
    {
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
    });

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

    public int MarkRunningJobsAsInterrupted() => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE import_jobs SET status = 'paused' WHERE status = 'running';";
        return cmd.ExecuteNonQuery();
    });

    public bool MediaExistsByRelativePath(string relativePath)
    {
        using var conn = _factory.OpenConnection();
        // LV-002: Check both relative_path (UNIQUE) and live_video_relative_path (indexed) so StartupRecoveryService
        // never deletes or rolls back a committed Live Photo companion video.
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT 1 FROM media_items WHERE relative_path = $path LIMIT 1;";
            cmd.Parameters.AddWithValue("$path", relativePath);
            if (cmd.ExecuteScalar() is not null)
                return true;
        }
        using (var liveCmd = conn.CreateCommand())
        {
            liveCmd.CommandText = "SELECT 1 FROM media_items WHERE live_video_relative_path = $path LIMIT 1;";
            liveCmd.Parameters.AddWithValue("$path", relativePath);
            return liveCmd.ExecuteScalar() is not null;
        }
    }

    // --- Duplicates ---

    public long InsertDuplicateCandidate(DuplicateCandidate candidate) => _factory.ExecuteWrite(conn =>
    {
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
    });

    public string? GetDuplicateCandidateStatus(long candidateId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT status FROM duplicate_candidates WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", candidateId);
        return cmd.ExecuteScalar() as string;
    }

    public List<long> GetAlbumIdsForMedia(long mediaId)
    {
        var list = new List<long>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT album_id FROM album_media WHERE media_id = $mid;";
        cmd.Parameters.AddWithValue("$mid", mediaId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(r.GetInt64(0));
        return list;
    }

    public List<(string TargetRelativePath, string? Sha256)> GetCommittedTargetsForJob(long jobId)
    {
        var list = new List<(string, string?)>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT target_relative_path, sha256
            FROM import_items
            WHERE job_id = $jid AND state = $committedState AND target_relative_path IS NOT NULL AND target_relative_path != '';
            """;
        cmd.Parameters.AddWithValue("$jid", jobId);
        cmd.Parameters.AddWithValue("$committedState", (int)ImportItemState.Committed);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1)));
        return list;
    }

    private HashSet<long> FindLockedOrTrashedIds(SqliteConnection conn, IEnumerable<long> ids)
    {
        var blocked = new HashSet<long>();
        var distinct = ids.Distinct().ToList();
        if (distinct.Count == 0)
            return blocked;

        // TB-12: Tra trực tiếp theo PRIMARY KEY INTEGER (index O(log N)) thay vì NOT EXISTS nối chuỗi quét toàn bảng!
        const int chunkSize = 400;
        for (int i = 0; i < distinct.Count; i += chunkSize)
        {
            var chunk = distinct.GetRange(i, Math.Min(chunkSize, distinct.Count - i));
            using var cmd = conn.CreateCommand();
            var paramNames = new List<string>(chunk.Count);
            for (int j = 0; j < chunk.Count; j++)
            {
                string pName = $"$id{j}";
                paramNames.Add(pName);
                cmd.Parameters.AddWithValue(pName, chunk[j]);
            }
            cmd.CommandText = $"""
                SELECT id FROM media_items
                WHERE id IN ({string.Join(",", paramNames)})
                  AND (COALESCE(is_locked, 0) = 1 OR trashed_at_utc IS NOT NULL);
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
                blocked.Add(r.GetInt64(0));
        }

        return blocked;
    }

    public List<DuplicateCandidate> GetPendingDuplicates()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT d.* FROM duplicate_candidates d
            INNER JOIN media_items m ON m.id = d.existing_media_id
            WHERE d.status = 'pending'
              AND COALESCE(m.is_locked, 0) = 0
              AND m.trashed_at_utc IS NULL
            ORDER BY d.detected_at_utc DESC, d.id DESC;
            """;

        var rawList = new List<DuplicateCandidate>();
        var secondaryVaultIds = new List<long>();
        using (var reader = cmd.ExecuteReader())
        {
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
                rawList.Add(dup);
                if (DuplicateManagerService.TryParseVaultMediaSourceId(dup.IncomingSourceDisplay, out long secId))
                    secondaryVaultIds.Add(secId);
            }
        }

        var blockedSecIds = FindLockedOrTrashedIds(conn, secondaryVaultIds);
        var list = blockedSecIds.Count == 0
            ? rawList
            : rawList.Where(d => !DuplicateManagerService.TryParseVaultMediaSourceId(d.IncomingSourceDisplay, out long secId) || !blockedSecIds.Contains(secId)).ToList();

        // LV-012: Batch-fetch ExistingMedia in chunks of 400 instead of N+1 GetMediaById() queries
        var mediaCache = new Dictionary<long, MediaItem>();
        var distinctExistingIds = list.Select(d => d.ExistingMediaId).Distinct().ToList();
        const int batchSize = 400;
        for (int offset = 0; offset < distinctExistingIds.Count; offset += batchSize)
        {
            var chunk = distinctExistingIds.GetRange(offset, Math.Min(batchSize, distinctExistingIds.Count - offset));
            using var batchCmd = conn.CreateCommand();
            var paramNames = new string[chunk.Count];
            for (int i = 0; i < chunk.Count; i++)
            {
                paramNames[i] = $"$id{i}";
                batchCmd.Parameters.AddWithValue(paramNames[i], chunk[i]);
            }
            batchCmd.CommandText = $"SELECT * FROM media_items WHERE id IN ({string.Join(",", paramNames)});";
            using var mr = batchCmd.ExecuteReader();
            while (mr.Read())
            {
                var item = MapMediaItem(mr);
                mediaCache[item.Id] = item;
            }
        }
        foreach (var dup in list)
        {
            mediaCache.TryGetValue(dup.ExistingMediaId, out var cached);
            dup.ExistingMedia = cached;
        }

        return list;
    }

    public void MarkDuplicateResolved(long candidateId, DuplicateDecisionAction action, string? note = null) => _factory.ExecuteWriteTransaction((conn, tx) =>
    {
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
    });

    public int GetDuplicateDecisionCount()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM duplicate_decisions;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    // --- Deferred Takeout Metadata ---

    public void InsertPendingTakeoutMetadata(PendingTakeoutMetadata meta) => _factory.ExecuteWrite(conn =>
    {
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
    });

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

    public void DeletePendingTakeoutMetadata(long id) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM pending_takeout_metadata WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    });

    // --- Backup & Stats ---

    private const string LatestUpgrade = "pre_upgrade_latest.db";
    private const string PreviousUpgrade = "pre_upgrade_previous.db";

    public static (int Deleted, int Failed, long Bytes) TrimUpgradeBackups(string backupsDirectory)
    {
        var dir = new DirectoryInfo(backupsDirectory);
        if (!dir.Exists)
            return default;
        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("Không thể dọn bản sao qua liên kết thư mục.");

        static bool IsUpgradeBackup(FileInfo file) =>
            !file.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
            (file.Name is LatestUpgrade or PreviousUpgrade ||
             DateTime.TryParseExact(file.Name, "'pre_upgrade_'yyyyMMdd_HHmmss'.db'",
                 CultureInfo.InvariantCulture, DateTimeStyles.None, out _));

        var expired = dir.EnumerateFiles("pre_upgrade_*.db", SearchOption.TopDirectoryOnly)
            .Where(IsUpgradeBackup)
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ThenByDescending(f => f.Name, StringComparer.Ordinal)
            .Skip(2).ToList();

        int deleted = 0, failed = 0;
        long bytes = 0;
        foreach (var file in expired)
        {
            try
            {
                long size = file.Length;
                file.Delete();
                bytes += size;
                deleted++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
            }
        }
        return (deleted, failed, bytes);
    }

    public string BackupBeforeUpgrade(string backupsDirectory)
    {
        Directory.CreateDirectory(backupsDirectory);
        string latest = Path.Combine(backupsDirectory, LatestUpgrade);
        string staging = Path.Combine(backupsDirectory, $"pre_upgrade_{Guid.NewGuid():N}.tmp");
        try
        {
            BackupDatabaseTo(staging);
            // Publish only a complete SQLite snapshot, on the same volume as the previous one.
            if (File.Exists(latest))
                File.Replace(staging, latest, Path.Combine(backupsDirectory, PreviousUpgrade));
            else
                File.Move(staging, latest);
            return latest;
        }
        finally
        {
            File.Delete(staging);
        }
    }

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

    public void VacuumDatabase() => _factory.ExecuteWrite(conn =>
    {
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            cmd.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "VACUUM;";
            cmd.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA optimize;";
            cmd.ExecuteNonQuery();
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            cmd.ExecuteNonQuery();
        }
    });

    public List<MediaItem> GetUnindexedMediaForSemantic(string modelId, bool reindexAll = false)
    {
        var list = new List<MediaItem>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        const string visualFilter = "NOT (m.media_type = 1 AND (m.thumbnail_relative_path IS NULL OR m.thumbnail_relative_path = ''))";
        cmd.CommandText = reindexAll
            ? $"""
               SELECT {LightweightMediaColumns} FROM media_items m
               WHERE m.trashed_at_utc IS NULL AND {visualFilter}
               ORDER BY m.id ASC;
               """
            : $"""
               SELECT {LightweightMediaColumns} FROM media_items m
               LEFT JOIN media_semantic_embeddings s
                 ON s.media_id = m.id AND s.model_id = $modelId
               WHERE m.trashed_at_utc IS NULL AND {visualFilter} AND s.media_id IS NULL
               ORDER BY m.id ASC;
               """;
        if (!reindexAll)
            cmd.Parameters.AddWithValue("$modelId", modelId);

        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(MapMediaItem(r));
        return list;
    }

    public void SaveSemanticEmbedding(long mediaId, string modelId, ReadOnlySpan<float> embedding)
    {
        int dim = embedding.Length;
        byte[] blob = new byte[dim * sizeof(float)];
        Buffer.BlockCopy(embedding.ToArray(), 0, blob, 0, blob.Length);

        _factory.ExecuteWrite(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO media_semantic_embeddings(media_id, model_id, dim, embedding, indexed_at_utc)
                VALUES ($mid, $model, $dim, $blob, $now)
                ON CONFLICT(media_id) DO UPDATE SET
                    model_id = excluded.model_id,
                    dim = excluded.dim,
                    embedding = excluded.embedding,
                    indexed_at_utc = excluded.indexed_at_utc;
                """;
            cmd.Parameters.AddWithValue("$mid", mediaId);
            cmd.Parameters.AddWithValue("$model", modelId);
            cmd.Parameters.AddWithValue("$dim", dim);
            cmd.Parameters.AddWithValue("$blob", blob);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        });
    }

    public void SaveSemanticEmbeddingsBatch(IReadOnlyList<(long MediaId, string ModelId, float[] Embedding)> batch)
    {
        if (batch.Count == 0)
            return;

        _factory.ExecuteWriteTransaction((conn, tx) =>
        {
            string nowIso = DateTime.UtcNow.ToString("O");
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO media_semantic_embeddings(media_id, model_id, dim, embedding, indexed_at_utc)
                VALUES ($mid, $model, $dim, $blob, $now)
                ON CONFLICT(media_id) DO UPDATE SET
                    model_id = excluded.model_id,
                    dim = excluded.dim,
                    embedding = excluded.embedding,
                    indexed_at_utc = excluded.indexed_at_utc;
                """;
            var pMid = cmd.Parameters.Add("$mid", SqliteType.Integer);
            var pModel = cmd.Parameters.Add("$model", SqliteType.Text);
            var pDim = cmd.Parameters.Add("$dim", SqliteType.Integer);
            var pBlob = cmd.Parameters.Add("$blob", SqliteType.Blob);
            cmd.Parameters.AddWithValue("$now", nowIso);

            foreach (var (mediaId, modelId, embedding) in batch)
            {
                int dim = embedding.Length;
                byte[] blob = new byte[dim * sizeof(float)];
                Buffer.BlockCopy(embedding, 0, blob, 0, blob.Length);
                pMid.Value = mediaId;
                pModel.Value = modelId;
                pDim.Value = dim;
                pBlob.Value = blob;
                cmd.ExecuteNonQuery();
            }
        });
    }

    public List<(long MediaId, bool IsLocked, float[] Embedding)> LoadAllSemanticEmbeddings(string modelId)
    {
        var list = new List<(long, bool, float[])>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.media_id, COALESCE(m.is_locked, 0), s.dim, s.embedding
            FROM media_semantic_embeddings s
            INNER JOIN media_items m ON m.id = s.media_id
            WHERE s.model_id = $model AND m.trashed_at_utc IS NULL;
            """;
        cmd.Parameters.AddWithValue("$model", modelId);

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            long mediaId = r.GetInt64(0);
            bool isLocked = r.GetInt32(1) != 0;
            int dim = r.GetInt32(2);
            byte[] blob = (byte[])r[3];
            if (dim <= 0 || blob.Length != dim * sizeof(float))
                continue;

            float[] vec = new float[dim];
            Buffer.BlockCopy(blob, 0, vec, 0, blob.Length);
            list.Add((mediaId, isLocked, vec));
        }
        return list;
    }

    public (int IndexedCount, int TotalActiveCount) GetSemanticIndexCounts(string modelId)
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                (SELECT COUNT(1) FROM media_semantic_embeddings s INNER JOIN media_items m ON m.id = s.media_id WHERE s.model_id = $model AND m.trashed_at_utc IS NULL),
                (SELECT COUNT(1) FROM media_items WHERE trashed_at_utc IS NULL AND NOT (media_type = 1 AND (thumbnail_relative_path IS NULL OR thumbnail_relative_path = '')));
            """;
        cmd.Parameters.AddWithValue("$model", modelId);
        using var r = cmd.ExecuteReader();
        if (r.Read())
            return (r.GetInt32(0), r.GetInt32(1));
        return (0, 0);
    }

    /// <summary>
    /// Lấy toàn bộ ảnh/video công khai chụp vào đúng ngày/tháng này của các năm về trước ("Ngày này năm xưa").
    /// Lọc chính xác theo múi giờ địa phương (không bị lệch múi giờ UTC+7) và tuyệt đối không rò rỉ Locked Folder.
    /// </summary>
    public List<MediaItem> QueryMemoriesOnThisDay(DateTime? localNowOverride = null, int? filterYear = null)
    {
        DateTime today = (localNowOverride ?? DateTime.Now).Date;
        string prevMmDd = today.AddDays(-1).ToString("MM-dd");
        string currMmDd = today.ToString("MM-dd");
        string nextMmDd = today.AddDays(1).ToString("MM-dd");

        var candidates = new List<MediaItem>();
        using (var conn = _factory.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT {LightweightMediaColumns} FROM media_items m
                WHERE m.trashed_at_utc IS NULL
                  AND COALESCE(m.is_locked, 0) = 0
                  AND m.is_archived = 0
                  AND substr(COALESCE(m.date_taken_utc, m.imported_at_utc), 6, 5) IN ($dPrev, $dCurr, $dNext)
                ORDER BY COALESCE(m.date_taken_utc, m.imported_at_utc) DESC, m.id DESC;
                """;
            cmd.Parameters.AddWithValue("$dPrev", prevMmDd);
            cmd.Parameters.AddWithValue("$dCurr", currMmDd);
            cmd.Parameters.AddWithValue("$dNext", nextMmDd);

            using var r = cmd.ExecuteReader();
            while (r.Read())
                candidates.Add(MapMediaItem(r));
        }

        var result = new List<MediaItem>();
        foreach (var m in candidates)
        {
            DateTime localDt = (m.DateTakenUtc ?? m.ImportedAtUtc).ToLocalTime();
            if (localDt.Year < today.Year && localDt.Month == today.Month && localDt.Day == today.Day)
            {
                if (!filterYear.HasValue || localDt.Year == filterYear.Value)
                    result.Add(m);
            }
        }

        return result;
    }

    /// <summary>
    /// Truy vấn siêu nhẹ chỉ để hiện badge & tooltip nút Kỷ niệm ở sidebar (chỉ đọc cột ngày từ index, không SELECT *).
    /// </summary>
    public (int Count, List<int> Years) QueryMemoriesOnThisDaySummary(DateTime? localNowOverride = null)
    {
        DateTime today = (localNowOverride ?? DateTime.Now).Date;
        string prevMmDd = today.AddDays(-1).ToString("MM-dd");
        string currMmDd = today.ToString("MM-dd");
        string nextMmDd = today.AddDays(1).ToString("MM-dd");

        int count = 0;
        var years = new HashSet<int>();

        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(date_taken_utc, imported_at_utc)
            FROM media_items
            WHERE trashed_at_utc IS NULL
              AND COALESCE(is_locked, 0) = 0
              AND is_archived = 0
              AND substr(COALESCE(date_taken_utc, imported_at_utc), 6, 5) IN ($dPrev, $dCurr, $dNext);
            """;
        cmd.Parameters.AddWithValue("$dPrev", prevMmDd);
        cmd.Parameters.AddWithValue("$dCurr", currMmDd);
        cmd.Parameters.AddWithValue("$dNext", nextMmDd);

        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (r.IsDBNull(0)) continue;
            var dt = ParseIso(r.GetString(0));
            if (!dt.HasValue) continue;
            DateTime localDt = dt.Value.ToLocalTime();
            if (localDt.Year < today.Year && localDt.Month == today.Month && localDt.Day == today.Day)
            {
                count++;
                years.Add(localDt.Year);
            }
        }

        return (count, years.OrderByDescending(y => y).ToList());
    }

    public sealed record MemoriesDateSummary(
        DateTime SelectedDateLocal,
        int MonthTotalCount,
        int? NearestMonth,
        int? NearestDay,
        int NearestCount,
        List<int> NearestYears,
        Dictionary<int, int> MonthDayCounts);

    /// <summary>
    /// Lấy ảnh/video công khai chụp trong cùng tháng của các năm trước.
    /// </summary>
    public List<MediaItem> QueryMemoriesInMonth(int month, int? filterYear = null, int? maxYearExclusive = null)
    {
        int cutoffYear = maxYearExclusive ?? DateTime.Now.Year;
        int prevMonth = month == 1 ? 12 : month - 1;
        int nextMonth = month == 12 ? 1 : month + 1;
        string mPrev = prevMonth.ToString("00");
        string mCurr = month.ToString("00");
        string mNext = nextMonth.ToString("00");

        var candidates = new List<MediaItem>();
        using (var conn = _factory.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT {LightweightMediaColumns} FROM media_items m
                WHERE m.trashed_at_utc IS NULL
                  AND COALESCE(m.is_locked, 0) = 0
                  AND m.is_archived = 0
                  AND substr(COALESCE(m.date_taken_utc, m.imported_at_utc), 6, 2) IN ($mPrev, $mCurr, $mNext)
                ORDER BY COALESCE(m.date_taken_utc, m.imported_at_utc) DESC, m.id DESC;
                """;
            cmd.Parameters.AddWithValue("$mPrev", mPrev);
            cmd.Parameters.AddWithValue("$mCurr", mCurr);
            cmd.Parameters.AddWithValue("$mNext", mNext);

            using var r = cmd.ExecuteReader();
            while (r.Read())
                candidates.Add(MapMediaItem(r));
        }

        var result = new List<MediaItem>();
        foreach (var m in candidates)
        {
            DateTime localDt = (m.DateTakenUtc ?? m.ImportedAtUtc).ToLocalTime();
            if (localDt.Year < cutoffYear && localDt.Month == month)
            {
                if (!filterYear.HasValue || localDt.Year == filterYear.Value)
                    result.Add(m);
            }
        }
        return result;
    }

    /// <summary>
    /// Tổng hợp nhanh số lượng kỷ niệm theo từng ngày của tháng đang xem và tìm ngày gần nhất có kỷ niệm.
    /// </summary>
    public MemoriesDateSummary GetMemoriesSummaryForDate(DateTime selectedDateLocal, int? referenceCurrentYear = null)
    {
        DateTime sel = selectedDateLocal.Date;
        int currentYear = referenceCurrentYear ?? DateTime.Now.Year;

        var countsByMmDd = new Dictionary<(int Month, int Day), (int Count, HashSet<int> Years)>();
        using (var conn = _factory.OpenConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT COALESCE(date_taken_utc, imported_at_utc)
                FROM media_items
                WHERE trashed_at_utc IS NULL
                  AND COALESCE(is_locked, 0) = 0
                  AND is_archived = 0;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (r.IsDBNull(0)) continue;
                if (!DateTime.TryParse(r.GetString(0), null, System.Globalization.DateTimeStyles.RoundtripKind, out var utcDt))
                    continue;
                var localDt = DateTime.SpecifyKind(utcDt, DateTimeKind.Utc).ToLocalTime();
                if (localDt.Year >= currentYear)
                    continue;

                var key = (localDt.Month, localDt.Day);
                if (!countsByMmDd.TryGetValue(key, out var bucket))
                    countsByMmDd[key] = bucket = (0, new HashSet<int>());
                countsByMmDd[key] = (bucket.Count + 1, bucket.Years);
                bucket.Years.Add(localDt.Year);
            }
        }

        int monthTotal = 0;
        var monthDayCounts = new Dictionary<int, int>();
        foreach (var kv in countsByMmDd)
        {
            if (kv.Key.Month == sel.Month)
            {
                monthTotal += kv.Value.Count;
                monthDayCounts[kv.Key.Day] = kv.Value.Count;
            }
        }

        int? bestM = null, bestD = null;
        int bestCount = 0;
        int bestDist = int.MaxValue;
        List<int> bestYears = new();

        int selDayOfYear = sel.DayOfYear;
        foreach (var kv in countsByMmDd)
        {
            if (kv.Key.Month == sel.Month && kv.Key.Day == sel.Day)
                continue;

            DateTime probe;
            try
            {
                probe = new DateTime(2024, kv.Key.Month, kv.Key.Day); // leap-year safe for 29/02
            }
            catch { continue; }

            int diff = Math.Abs(probe.DayOfYear - selDayOfYear);
            int circDist = Math.Min(diff, 366 - diff);
            if (circDist < bestDist || (circDist == bestDist && kv.Value.Count > bestCount))
            {
                bestDist = circDist;
                bestM = kv.Key.Month;
                bestD = kv.Key.Day;
                bestCount = kv.Value.Count;
                bestYears = kv.Value.Years.OrderByDescending(y => y).ToList();
            }
        }

        return new MemoriesDateSummary(sel, monthTotal, bestM, bestD, bestCount, bestYears, monthDayCounts);
    }

    public List<MediaItem> GetAllActiveMediaForIntegrityCheck()
    {
        var list = new List<MediaItem>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {LightweightMediaColumns} FROM media_items m
            WHERE m.trashed_at_utc IS NULL
            ORDER BY m.relative_path ASC;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(MapMediaItem(r));
        return list;
    }

    public (List<int> Years, List<string> Cameras, List<string> Places) GetFilterFacets(bool onlyLocked = false)
    {
        var years = new List<int>();
        var cameras = new List<string>();
        var places = new List<string>();
        using var conn = _factory.OpenConnection();
        int lockedInt = onlyLocked ? 1 : 0;

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT DISTINCT substr(COALESCE(date_taken_utc, imported_at_utc), 1, 4) AS y
                FROM media_items
                WHERE trashed_at_utc IS NULL AND COALESCE(is_locked, 0) = $locked
                ORDER BY y DESC;
                """;
            cmd.Parameters.AddWithValue("$locked", lockedInt);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (!r.IsDBNull(0) && int.TryParse(r.GetString(0), out int y) && y >= 1970 && y <= 2100)
                    years.Add(y);
            }
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT DISTINCT camera_model
                FROM media_items
                WHERE trashed_at_utc IS NULL AND COALESCE(is_locked, 0) = $locked
                  AND camera_model IS NOT NULL AND TRIM(camera_model) != ''
                ORDER BY camera_model ASC;
                """;
            cmd.Parameters.AddWithValue("$locked", lockedInt);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                cameras.Add(r.GetString(0).Trim());
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT DISTINCT place_city
                FROM media_items
                WHERE trashed_at_utc IS NULL AND COALESCE(is_locked, 0) = $locked
                  AND place_city IS NOT NULL AND TRIM(place_city) != ''
                ORDER BY place_city ASC;
                """;
            cmd.Parameters.AddWithValue("$locked", lockedInt);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                places.Add(r.GetString(0).Trim());
        }

        return (years, cameras, places);
    }

    public HashSet<(long FileSize, string OriginalFileName)> GetActiveFileSizeNameIndex()
    {
        var set = new HashSet<(long, string)>(new FileSizeNameComparer());
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT file_size, original_file_name FROM media_items WHERE trashed_at_utc IS NULL;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            set.Add((r.GetInt64(0), r.GetString(1)));
        }
        return set;
    }

    private sealed class FileSizeNameComparer : IEqualityComparer<(long FileSize, string OriginalFileName)>
    {
        public bool Equals((long FileSize, string OriginalFileName) x, (long FileSize, string OriginalFileName) y) =>
            x.FileSize == y.FileSize &&
            string.Equals(x.OriginalFileName, y.OriginalFileName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((long FileSize, string OriginalFileName) obj) =>
            HashCode.Combine(obj.FileSize, StringComparer.OrdinalIgnoreCase.GetHashCode(obj.OriginalFileName));
    }

    public int GetPendingDuplicateCount()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT d.incoming_source_display
            FROM duplicate_candidates d
            INNER JOIN media_items m ON m.id = d.existing_media_id
            WHERE d.status = 'pending'
              AND COALESCE(m.is_locked, 0) = 0
              AND m.trashed_at_utc IS NULL;
            """;
        var sources = new List<string>();
        var secondaryIds = new List<long>();
        using (var r = cmd.ExecuteReader())
        {
            while (r.Read())
            {
                string src = r.GetString(0);
                sources.Add(src);
                if (DuplicateManagerService.TryParseVaultMediaSourceId(src, out long secId))
                    secondaryIds.Add(secId);
            }
        }
        if (secondaryIds.Count == 0)
            return sources.Count;

        var blocked = FindLockedOrTrashedIds(conn, secondaryIds);
        return sources.Count(s => !DuplicateManagerService.TryParseVaultMediaSourceId(s, out long secId) || !blocked.Contains(secId));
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
                    COUNT(CASE WHEN trashed_at_utc IS NULL AND media_type = 2 THEN 1 END),
                    COUNT(CASE WHEN trashed_at_utc IS NOT NULL THEN 1 END),
                    COALESCE(SUM(CASE WHEN trashed_at_utc IS NULL THEN file_size ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN trashed_at_utc IS NULL AND media_type = 0 THEN file_size ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN trashed_at_utc IS NULL AND media_type = 1 THEN file_size ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN trashed_at_utc IS NULL AND media_type = 2 THEN file_size ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN trashed_at_utc IS NOT NULL THEN file_size ELSE 0 END), 0)
                FROM media_items;
                """;
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                stats.TotalActiveMediaCount = r.GetInt32(0);
                stats.ImageCount = r.GetInt32(1);
                stats.VideoCount = r.GetInt32(2);
                stats.LivePhotoCount = r.GetInt32(3);
                stats.TrashCount = r.GetInt32(4);
                stats.MediaBytes = r.GetInt64(5);
                stats.PhotoBytes = r.GetInt64(6);
                stats.VideoBytes = r.GetInt64(7);
                stats.LivePhotoBytes = r.GetInt64(8);
                stats.TrashBytes = r.GetInt64(9);
            }
        }

        // LV-012 & TB-10: Lightweight duplicate count matching GetPendingDuplicates without hydrating MediaItem rows
        var dupPairs = new List<(long ExistingId, string SourceDisplay)>();
        var secIds = new List<long>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT d.existing_media_id, d.incoming_source_display
                FROM duplicate_candidates d
                INNER JOIN media_items m ON m.id = d.existing_media_id
                WHERE d.status = 'pending'
                  AND m.is_locked = 0
                  AND m.trashed_at_utc IS NULL;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long exId = r.GetInt64(0);
                string src = r.GetString(1);
                dupPairs.Add((exId, src));
                if (DuplicateManagerService.TryParseVaultMediaSourceId(src, out long secId))
                    secIds.Add(secId);
            }
        }
        var blockedSecs = FindLockedOrTrashedIds(conn, secIds);
        int pendingDupCount = 0;
        var pendingDupGroups = new HashSet<long>();
        foreach (var (exId, src) in dupPairs)
        {
            if (blockedSecs.Count > 0 && DuplicateManagerService.TryParseVaultMediaSourceId(src, out long secId) && blockedSecs.Contains(secId))
                continue;
            pendingDupCount++;
            pendingDupGroups.Add(exId);
        }
        stats.PendingDuplicateCount = pendingDupCount;
        stats.PendingDuplicateGroupCount = pendingDupGroups.Count;

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(1) FROM albums;";
            stats.AlbumCount = Convert.ToInt32(cmd.ExecuteScalar());
        }

        return stats;
    }

    public List<(string RelativePath, bool IsTrashed)> GetLiveCompanionVideoPaths()
    {
        var list = new List<(string, bool)>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT live_video_relative_path, CASE WHEN trashed_at_utc IS NOT NULL THEN 1 ELSE 0 END
            FROM media_items
            WHERE live_video_relative_path IS NOT NULL AND live_video_relative_path != '';
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string rel = r.GetString(0);
            bool trashed = r.GetInt32(1) != 0;
            list.Add((rel, trashed));
        }
        return list;
    }

    private static MediaItem MapMediaItem(SqliteDataReader r)
    {
        return new MediaItem
        {
            Id = r.GetInt64(r.GetOrdinal("id")),
            Sha256 = r.GetString(r.GetOrdinal("sha256")),
            PartialHash = HasColumn(r, "partial_hash") ? GetNullableString(r, "partial_hash") : null,
            PerceptualHash = GetNullableString(r, "perceptual_hash"),
            RelativePath = r.GetString(r.GetOrdinal("relative_path")),
            LiveVideoRelativePath = GetNullableString(r, "live_video_relative_path"),
            LiveVideoSha256 = HasColumn(r, "live_video_sha256") ? GetNullableString(r, "live_video_sha256") : null,
            LiveVideoFileSize = HasColumn(r, "live_video_file_size") ? GetNullableInt64(r, "live_video_file_size") : null,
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

    public List<MediaItem> GetUnscannedMediaForFaces(int limit = 500, long afterId = 0)
    {
        var list = new List<MediaItem>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {LightweightMediaColumns} FROM media_items m
            WHERE m.ai_faces_scanned = 0 AND m.trashed_at_utc IS NULL AND m.is_locked = 0 AND m.id > $afterId
            ORDER BY m.id ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$afterId", afterId);
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(MapMediaItem(r));
        return list;
    }

    public List<MediaItem> GetUnscannedMediaForPets(int limit = 500, long afterId = 0)
    {
        var list = new List<MediaItem>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {LightweightMediaColumns} FROM media_items m
            WHERE m.ai_pets_scanned = 0 AND m.trashed_at_utc IS NULL AND m.is_locked = 0 AND m.id > $afterId
            ORDER BY m.id ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$afterId", afterId);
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

    public void ResetAiScanFlags(bool resetFaces, bool resetPets) => _factory.ExecuteWriteTransaction((conn, tx) =>
    {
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
    });

    public void MarkMediaFacesScanned(long mediaId) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET ai_faces_scanned = 1 WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    });

    public void MarkMediaFacesScannedBatch(IReadOnlyList<long> mediaIds)
    {
        if (mediaIds.Count == 0)
            return;

        UpdateMediaSelection(mediaIds, "UPDATE media_items SET ai_faces_scanned = 1 WHERE id = $id;");
    }

    public void MarkMediaPetsScanned(long mediaId) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET ai_pets_scanned = 1 WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    });

    public void MarkMediaPetsScannedBatch(IReadOnlyList<long> mediaIds)
    {
        if (mediaIds.Count == 0)
            return;

        UpdateMediaSelection(mediaIds, "UPDATE media_items SET ai_pets_scanned = 1 WHERE id = $id;");
    }

    public long InsertMediaFace(MediaFaceRecord face) => _factory.ExecuteWrite(conn =>
    {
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
    });

    public void UpdateFaceAvatarPath(long faceId, string avatarRelativePath) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_faces SET avatar_relative_path = $path WHERE id = $id;";
        cmd.Parameters.AddWithValue("$path", avatarRelativePath);
        cmd.Parameters.AddWithValue("$id", faceId);
        cmd.ExecuteNonQuery();
    });

    /// <summary>
    /// Ghi toàn bộ kết quả quét AI (khuôn mặt, thú cưng và cờ đã quét) của 1 lô ảnh
    /// trong DUY NHẤT 1 transaction SQLite để giảm >95% lượt fsync xuống ổ HDD cơ.
    /// </summary>
    public void SaveAiScanResultsBatch(
        IReadOnlyList<MediaFaceRecord> faces,
        IReadOnlyList<long> scannedFaceMediaIds,
        IReadOnlyList<(long MediaId, IReadOnlyList<MediaPetRecord> Pets)> petRows,
        IReadOnlyList<long> scannedPetMediaIds)
    {
        if (faces.Count == 0 && scannedFaceMediaIds.Count == 0 && petRows.Count == 0 && scannedPetMediaIds.Count == 0)
            return;

        _factory.ExecuteWriteTransaction((conn, tx) =>
        {
            string nowIso = DateTime.UtcNow.ToString("O");

            if (faces.Count > 0)
            {
                using var insFace = conn.CreateCommand();
                insFace.Transaction = tx;
                insFace.CommandText = """
                    INSERT INTO media_faces (
                        media_id, person_id, bbox_x, bbox_y, bbox_w, bbox_h,
                        confidence, embedding, avatar_relative_path, is_manual_override, created_at_utc
                    ) VALUES (
                        $mediaId, $personId, $x, $y, $w, $h,
                        $conf, $emb, $avatar, $manual, $created
                    );
                    """;
                var pMid = insFace.Parameters.Add("$mediaId", SqliteType.Integer);
                var pPid = insFace.Parameters.Add("$personId", SqliteType.Integer);
                var pX = insFace.Parameters.Add("$x", SqliteType.Real);
                var pY = insFace.Parameters.Add("$y", SqliteType.Real);
                var pW = insFace.Parameters.Add("$w", SqliteType.Real);
                var pH = insFace.Parameters.Add("$h", SqliteType.Real);
                var pConf = insFace.Parameters.Add("$conf", SqliteType.Real);
                var pEmb = insFace.Parameters.Add("$emb", SqliteType.Blob);
                var pAvatar = insFace.Parameters.Add("$avatar", SqliteType.Text);
                var pManual = insFace.Parameters.Add("$manual", SqliteType.Integer);
                insFace.Parameters.AddWithValue("$created", nowIso);

                foreach (var face in faces)
                {
                    pMid.Value = face.MediaId;
                    pPid.Value = (object?)face.PersonId ?? DBNull.Value;
                    pX.Value = face.BboxX;
                    pY.Value = face.BboxY;
                    pW.Value = face.BboxW;
                    pH.Value = face.BboxH;
                    pConf.Value = face.Confidence;
                    pEmb.Value = FloatArrayToBytes(face.Embedding);
                    pAvatar.Value = (object?)face.AvatarRelativePath ?? DBNull.Value;
                    pManual.Value = face.IsManualOverride ? 1 : 0;
                    insFace.ExecuteNonQuery();
                }
            }

            if (scannedFaceMediaIds.Count > 0)
            {
                using var markFace = conn.CreateCommand();
                markFace.Transaction = tx;
                markFace.CommandText = "UPDATE media_items SET ai_faces_scanned = 1 WHERE id = $id;";
                var pId = markFace.Parameters.Add("$id", SqliteType.Integer);
                foreach (long id in scannedFaceMediaIds)
                {
                    pId.Value = id;
                    markFace.ExecuteNonQuery();
                }
            }

            if (petRows.Count > 0)
            {
                using var checkCmd = conn.CreateCommand();
                checkCmd.Transaction = tx;
                checkCmd.CommandText = "SELECT COUNT(1) FROM media_pets WHERE media_id = $mid AND is_dismissed = 1;";
                var pCheckMid = checkCmd.Parameters.Add("$mid", SqliteType.Integer);

                using var delCmd = conn.CreateCommand();
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM media_pets WHERE media_id = $mid AND is_dismissed = 0;";
                var pDelMid = delCmd.Parameters.Add("$mid", SqliteType.Integer);

                using var insPet = conn.CreateCommand();
                insPet.Transaction = tx;
                insPet.CommandText = """
                    INSERT INTO media_pets (media_id, pet_kind, confidence, bbox_x, bbox_y, bbox_w, bbox_h, is_dismissed, created_at_utc)
                    VALUES ($mid, $kind, $conf, $x, $y, $w, $h, 0, $now);
                    """;
                var pPetMid = insPet.Parameters.Add("$mid", SqliteType.Integer);
                var pKind = insPet.Parameters.Add("$kind", SqliteType.Text);
                var pPetConf = insPet.Parameters.Add("$conf", SqliteType.Real);
                var pPetX = insPet.Parameters.Add("$x", SqliteType.Real);
                var pPetY = insPet.Parameters.Add("$y", SqliteType.Real);
                var pPetW = insPet.Parameters.Add("$w", SqliteType.Real);
                var pPetH = insPet.Parameters.Add("$h", SqliteType.Real);
                insPet.Parameters.AddWithValue("$now", nowIso);

                foreach (var (mediaId, pets) in petRows)
                {
                    if (pets.Count == 0) continue;
                    pCheckMid.Value = mediaId;
                    if (Convert.ToInt32(checkCmd.ExecuteScalar()) > 0)
                        continue;

                    pDelMid.Value = mediaId;
                    delCmd.ExecuteNonQuery();

                    pPetMid.Value = mediaId;
                    foreach (var pet in pets)
                    {
                        pKind.Value = pet.PetKind;
                        pPetConf.Value = pet.Confidence;
                        pPetX.Value = pet.BboxX;
                        pPetY.Value = pet.BboxY;
                        pPetW.Value = pet.BboxW;
                        pPetH.Value = pet.BboxH;
                        insPet.ExecuteNonQuery();
                    }
                }
            }

            if (scannedPetMediaIds.Count > 0)
            {
                using var markPet = conn.CreateCommand();
                markPet.Transaction = tx;
                markPet.CommandText = "UPDATE media_items SET ai_pets_scanned = 1 WHERE id = $id;";
                var pId = markPet.Parameters.Add("$id", SqliteType.Integer);
                foreach (long id in scannedPetMediaIds)
                {
                    pId.Value = id;
                    markPet.ExecuteNonQuery();
                }
            }
        });
    }

    public long CreatePerson(string? name = null, long? coverFaceId = null) => _factory.ExecuteWrite(conn =>
    {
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
    });

    public void AssignFaceToPerson(long faceId, long? personId, bool isManual = false) => _factory.ExecuteWrite(conn =>
    {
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
    });

    public void RenamePerson(long personId, string? newName) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE people SET name = $name WHERE id = $id;";
        cmd.Parameters.AddWithValue("$name", string.IsNullOrWhiteSpace(newName) ? DBNull.Value : newName.Trim());
        cmd.Parameters.AddWithValue("$id", personId);
        cmd.ExecuteNonQuery();
    });

    public void SetPersonHidden(long personId, bool hidden) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE people SET is_hidden = $h WHERE id = $id;";
        cmd.Parameters.AddWithValue("$h", hidden ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", personId);
        cmd.ExecuteNonQuery();
    });

    /// <summary>
    /// Đưa một người xuống vị trí cuối cùng của danh sách Người (gán demoted_order = MAX + 1).
    /// </summary>
    public int MovePersonToBottom(long personId) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE people
            SET demoted_order = COALESCE((SELECT MAX(demoted_order) FROM people), 0) + 1
            WHERE id = $id;
            SELECT COALESCE(demoted_order, 0) FROM people WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", personId);
        return Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
    });

    /// <summary>
    /// Đưa người đã bị đẩy xuống cuối trở về thứ tự sắp xếp bình thường.
    /// </summary>
    public void RestorePersonSortOrder(long personId) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE people SET demoted_order = 0 WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", personId);
        cmd.ExecuteNonQuery();
    });

    /// <summary>
    /// Loại bỏ hoàn toàn nhóm người này khỏi mục Người (KHÔNG xóa ảnh/video gốc).
    /// Toàn bộ khuôn mặt thuộc nhóm được đánh dấu is_manual_override = 1 và person_id = NULL để AI không tự gom lại.
    /// </summary>
    public void DismissPersonGroup(long personId) => _factory.ExecuteWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE media_faces
            SET person_id = NULL, is_manual_override = 1
            WHERE person_id = $pid;
            DELETE FROM people WHERE id = $pid;
            """;
        cmd.Parameters.AddWithValue("$pid", personId);
        cmd.ExecuteNonQuery();
    });

    public sealed record PersonFaceOption(
        long FaceId,
        long MediaId,
        string AvatarRelativePath,
        DateTime? DateTakenUtc,
        bool IsCurrentCover);

    public List<PersonFaceOption> GetFaceAvatarsForPerson(long personId, int limit = 600)
    {
        var list = new List<PersonFaceOption>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT f.id, f.media_id, f.avatar_relative_path,
                   COALESCE(m.date_taken_utc, m.imported_at_utc) AS sort_date,
                   CASE WHEN f.id = p.cover_face_id THEN 1 ELSE 0 END AS is_cover
            FROM media_faces f
            INNER JOIN people p ON p.id = f.person_id
            INNER JOIN media_items m ON m.id = f.media_id
            WHERE f.person_id = $pid
              AND m.trashed_at_utc IS NULL
              AND COALESCE(m.is_locked, 0) = 0
              AND f.avatar_relative_path IS NOT NULL
              AND TRIM(f.avatar_relative_path) != ''
            ORDER BY is_cover DESC,
                     (f.bbox_w * f.bbox_h) DESC,
                     f.confidence DESC,
                     sort_date DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$pid", personId);
        cmd.Parameters.AddWithValue("$limit", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new PersonFaceOption(
                FaceId: r.GetInt64(0),
                MediaId: r.GetInt64(1),
                AvatarRelativePath: r.GetString(2),
                DateTakenUtc: ParseIso(r.IsDBNull(3) ? null : r.GetString(3)),
                IsCurrentCover: r.GetInt32(4) == 1));
        }
        return list;
    }

    public void SetPersonCoverFace(long personId, long faceId) => _factory.ExecuteWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE people SET cover_face_id = $fid, cover_is_manual = 1 WHERE id = $pid;
            UPDATE media_faces SET is_manual_override = 1 WHERE id = $fid AND person_id = $pid;
            """;
        cmd.Parameters.AddWithValue("$fid", faceId);
        cmd.Parameters.AddWithValue("$pid", personId);
        cmd.ExecuteNonQuery();
    });

    public void MergePeople(long sourcePersonId, long targetPersonId)
    {
        if (sourcePersonId == targetPersonId)
            return;

        _factory.ExecuteWriteTransaction((conn, tx) =>
        {
            string? srcName = null, tgtName = null;
            long? srcCover = null, tgtCover = null;
            bool srcManualCover = false, tgtManualCover = false;
            int srcFaces = 0, tgtFaces = 0;

            using (var infoCmd = conn.CreateCommand())
            {
                infoCmd.Transaction = tx;
                infoCmd.CommandText = """
                    SELECT p.id, p.name, p.cover_face_id, COALESCE(p.cover_is_manual, 0),
                           (SELECT COUNT(*) FROM media_faces f WHERE f.person_id = p.id) AS fcnt
                    FROM people p
                    WHERE p.id IN ($source, $target);
                    """;
                infoCmd.Parameters.AddWithValue("$source", sourcePersonId);
                infoCmd.Parameters.AddWithValue("$target", targetPersonId);
                using var r = infoCmd.ExecuteReader();
                while (r.Read())
                {
                    long pid = r.GetInt64(0);
                    string? name = r.IsDBNull(1) ? null : r.GetString(1);
                    long? cover = r.IsDBNull(2) ? null : r.GetInt64(2);
                    bool manualCover = r.GetInt32(3) == 1;
                    int fcnt = r.GetInt32(4);
                    if (pid == sourcePersonId)
                    {
                        srcName = name;
                        srcCover = cover;
                        srcManualCover = manualCover;
                        srcFaces = fcnt;
                    }
                    else if (pid == targetPersonId)
                    {
                        tgtName = name;
                        tgtCover = cover;
                        tgtManualCover = manualCover;
                        tgtFaces = fcnt;
                    }
                }
            }

            // Bảo toàn ảnh bìa: ưu tiên ảnh bìa do người dùng tự chọn (cover_is_manual = 1),
            // sau đó giữ ảnh bìa của nhóm lớn hơn (tránh kéo nhóm lớn vào nhóm nhỏ làm mất ảnh bìa đẹp!)
            bool adoptSourceCover = srcCover.HasValue && (
                !tgtCover.HasValue
                || (!tgtManualCover && srcManualCover)
                || (!tgtManualCover && !srcManualCover && srcFaces > tgtFaces));
            bool adoptSourceName = string.IsNullOrWhiteSpace(tgtName) && !string.IsNullOrWhiteSpace(srcName);

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    DELETE FROM person_negative_faces
                    WHERE person_id = $target
                      AND face_id IN (SELECT id FROM media_faces WHERE person_id = $source);
                    INSERT OR IGNORE INTO person_negative_faces (person_id, face_id, created_at_utc)
                    SELECT $target, face_id, created_at_utc
                    FROM person_negative_faces
                    WHERE person_id = $source
                      AND face_id NOT IN (SELECT id FROM media_faces WHERE person_id = $target);
                    UPDATE media_faces SET person_id = $target, is_manual_override = 1 WHERE person_id = $source;
                    """;
                cmd.Parameters.AddWithValue("$target", targetPersonId);
                cmd.Parameters.AddWithValue("$source", sourcePersonId);
                cmd.ExecuteNonQuery();
            }

            if (adoptSourceCover || adoptSourceName)
            {
                using var updCmd = conn.CreateCommand();
                updCmd.Transaction = tx;
                updCmd.CommandText = """
                    UPDATE people
                    SET cover_face_id = CASE WHEN $adoptCover = 1 THEN $srcCover ELSE cover_face_id END,
                        cover_is_manual = CASE WHEN $adoptCover = 1 AND $srcManualCover = 1 THEN 1 ELSE cover_is_manual END,
                        name = CASE WHEN $adoptName = 1 THEN $srcName ELSE name END
                    WHERE id = $target;
                    """;
                updCmd.Parameters.AddWithValue("$adoptCover", adoptSourceCover ? 1 : 0);
                updCmd.Parameters.AddWithValue("$srcCover", (object?)srcCover ?? DBNull.Value);
                updCmd.Parameters.AddWithValue("$srcManualCover", srcManualCover ? 1 : 0);
                updCmd.Parameters.AddWithValue("$adoptName", adoptSourceName ? 1 : 0);
                updCmd.Parameters.AddWithValue("$srcName", (object?)srcName ?? DBNull.Value);
                updCmd.Parameters.AddWithValue("$target", targetPersonId);
                updCmd.ExecuteNonQuery();
            }

            using (var delCmd = conn.CreateCommand())
            {
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM people WHERE id = $source;";
                delCmd.Parameters.AddWithValue("$source", sourcePersonId);
                delCmd.ExecuteNonQuery();
            }
        });
    }

    public void RemoveMediaFromPerson(long personId, long mediaId) => _factory.ExecuteWriteTransaction((conn, tx) =>
    {
        using (var negCmd = conn.CreateCommand())
        {
            negCmd.Transaction = tx;
            negCmd.CommandText = """
                INSERT OR IGNORE INTO person_negative_faces (person_id, face_id, created_at_utc)
                SELECT $pid, id, $now FROM media_faces WHERE person_id = $pid AND media_id = $mid;
                """;
            negCmd.Parameters.AddWithValue("$pid", personId);
            negCmd.Parameters.AddWithValue("$mid", mediaId);
            negCmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            negCmd.ExecuteNonQuery();
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE media_faces
            SET person_id = NULL, is_manual_override = 1
            WHERE person_id = $pid AND media_id = $mid;
            """;
        cmd.Parameters.AddWithValue("$pid", personId);
        cmd.Parameters.AddWithValue("$mid", mediaId);
        cmd.ExecuteNonQuery();
    });

    /// <summary>
    /// Ghi nhận phản hồi âm: các khuôn mặt của nhóm rejectedPersonId KHÔNG PHẢI là personId.
    /// Giúp AI tự học ranh giới giữa hai người giống nhau và không gợi ý/gộp nhầm về sau.
    /// </summary>
    public void RecordPersonRejectedGroup(long personId, long rejectedPersonId)
    {
        if (personId == rejectedPersonId)
            return;

        _factory.ExecuteWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR IGNORE INTO person_negative_faces (person_id, face_id, created_at_utc)
                SELECT $pid, id, $now FROM media_faces WHERE person_id = $rej
                ORDER BY (bbox_w * bbox_h) DESC, confidence DESC
                LIMIT 24;
                INSERT OR IGNORE INTO person_negative_faces (person_id, face_id, created_at_utc)
                SELECT $rej, id, $now FROM media_faces WHERE person_id = $pid
                ORDER BY (bbox_w * bbox_h) DESC, confidence DESC
                LIMIT 24;
                """;
            cmd.Parameters.AddWithValue("$pid", personId);
            cmd.Parameters.AddWithValue("$rej", rejectedPersonId);
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("O"));
            cmd.ExecuteNonQuery();
        });
    }

    public Dictionary<long, HashSet<long>> GetAllPersonNegativeFaces()
    {
        var map = new Dictionary<long, HashSet<long>>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT person_id, face_id FROM person_negative_faces;";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            long pid = r.GetInt64(0);
            long fid = r.GetInt64(1);
            if (!map.TryGetValue(pid, out var set))
            {
                set = new HashSet<long>();
                map[pid] = set;
            }
            set.Add(fid);
        }
        return map;
    }

    public HashSet<long> GetProtectedPersonIds()
    {
        var ids = new HashSet<long>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id FROM people
            WHERE (name IS NOT NULL AND TRIM(name) != '') OR is_hidden = 1
            UNION
            SELECT DISTINCT person_id FROM media_faces
            WHERE person_id IS NOT NULL AND is_manual_override = 1;
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
            ids.Add(r.GetInt64(0));
        return ids;
    }

    /// <summary>
    /// Đặt lại toàn bộ phân nhóm tự động (chỉ những người chưa đặt tên, chưa ẩn và không bị gán thủ công)
    /// để chạy lại thuật toán gom nhóm mới mà không cần quét lại ONNX trên hàng chục nghìn ảnh.
    /// </summary>
    public void ResetAutoFaceAssignmentsForRecluster() => _factory.ExecuteWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE media_faces
            SET person_id = NULL
            WHERE is_manual_override = 0
              AND person_id IS NOT NULL
              AND person_id NOT IN (
                  SELECT id FROM people
                  WHERE (name IS NOT NULL AND TRIM(name) != '') OR is_hidden = 1
              );

            DELETE FROM people
            WHERE (name IS NULL OR TRIM(name) = '')
              AND is_hidden = 0
              AND id NOT IN (
                  SELECT DISTINCT person_id FROM media_faces WHERE person_id IS NOT NULL
              );
            """;
        cmd.ExecuteNonQuery();
    });

    public sealed record NewPersonClusterBatch(long CoverFaceId, List<long> FaceIds);

    /// <summary>
    /// Áp dụng toàn bộ kết quả gom nhóm khuôn mặt (gộp nhóm trùng, tạo nhóm mới, gán mặt, cập nhật ảnh đại diện)
    /// trong DUY NHẤT 1 transaction SQLite để đạt tốc độ tức thì trên ổ HDD cơ.
    /// </summary>
    public void ApplyFaceClusteringBatch(
        IReadOnlyList<(long SourcePersonId, long TargetPersonId)> autoMerges,
        IReadOnlyList<NewPersonClusterBatch> newPeople,
        IReadOnlyList<(long FaceId, long PersonId)> existingAssignments,
        IReadOnlyList<(long PersonId, long CoverFaceId)> coverUpdates)
    {
        if (autoMerges.Count == 0 && newPeople.Count == 0 && existingAssignments.Count == 0 && coverUpdates.Count == 0)
            return;

        _factory.ExecuteWriteTransaction((conn, tx) =>
        {
            string nowIso = DateTime.UtcNow.ToString("O");

            if (autoMerges.Count > 0)
            {
                using var mergeFacesCmd = conn.CreateCommand();
                mergeFacesCmd.Transaction = tx;
                mergeFacesCmd.CommandText = "UPDATE media_faces SET person_id = $target WHERE person_id = $source;";
                var pTarget = mergeFacesCmd.Parameters.Add("$target", SqliteType.Integer);
                var pSource = mergeFacesCmd.Parameters.Add("$source", SqliteType.Integer);

                using var delPersonCmd = conn.CreateCommand();
                delPersonCmd.Transaction = tx;
                delPersonCmd.CommandText = "DELETE FROM people WHERE id = $source;";
                var pDelSource = delPersonCmd.Parameters.Add("$source", SqliteType.Integer);

                foreach (var (srcPid, dstPid) in autoMerges)
                {
                    if (srcPid == dstPid) continue;
                    pTarget.Value = dstPid;
                    pSource.Value = srcPid;
                    mergeFacesCmd.ExecuteNonQuery();

                    pDelSource.Value = srcPid;
                    delPersonCmd.ExecuteNonQuery();
                }
            }

            using var assignCmd = conn.CreateCommand();
            assignCmd.Transaction = tx;
            assignCmd.CommandText = "UPDATE media_faces SET person_id = $pid WHERE id = $fid AND is_manual_override = 0;";
            var pAssignPid = assignCmd.Parameters.Add("$pid", SqliteType.Integer);
            var pAssignFid = assignCmd.Parameters.Add("$fid", SqliteType.Integer);

            if (newPeople.Count > 0)
            {
                using var insertPersonCmd = conn.CreateCommand();
                insertPersonCmd.Transaction = tx;
                insertPersonCmd.CommandText = """
                    INSERT INTO people (name, cover_face_id, is_hidden, created_at_utc)
                    VALUES (NULL, $cover, 0, $now);
                    SELECT last_insert_rowid();
                    """;
                var pCover = insertPersonCmd.Parameters.Add("$cover", SqliteType.Integer);
                insertPersonCmd.Parameters.AddWithValue("$now", nowIso);

                foreach (var np in newPeople)
                {
                    if (np.FaceIds.Count == 0) continue;
                    pCover.Value = np.CoverFaceId;
                    long newPid = Convert.ToInt64(insertPersonCmd.ExecuteScalar());
                    pAssignPid.Value = newPid;
                    foreach (long fid in np.FaceIds)
                    {
                        pAssignFid.Value = fid;
                        assignCmd.ExecuteNonQuery();
                    }
                }
            }

            foreach (var (fid, pid) in existingAssignments)
            {
                pAssignPid.Value = pid;
                pAssignFid.Value = fid;
                assignCmd.ExecuteNonQuery();
            }

            if (coverUpdates.Count > 0)
            {
                using var coverCmd = conn.CreateCommand();
                coverCmd.Transaction = tx;
                coverCmd.CommandText = """
                    UPDATE people
                    SET cover_face_id = $cover
                    WHERE id = $pid
                      AND COALESCE(cover_is_manual, 0) = 0;
                    """;
                var pCovFace = coverCmd.Parameters.Add("$cover", SqliteType.Integer);
                var pCovPid = coverCmd.Parameters.Add("$pid", SqliteType.Integer);
                foreach (var (pid, coverFid) in coverUpdates)
                {
                    pCovFace.Value = coverFid;
                    pCovPid.Value = pid;
                    coverCmd.ExecuteNonQuery();
                }
            }
        });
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

    public List<PersonGroup> GetPeopleGroups(bool includeHidden = false, bool includeSingletons = true)
    {
        var list = new List<PersonGroup>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        string havingClause = includeSingletons
            ? "HAVING media_count > 0"
            : "HAVING media_count >= 2 OR (p.name IS NOT NULL AND TRIM(p.name) != '') OR p.is_hidden = 1";
        cmd.CommandText = $"""
            SELECT p.id, p.name, p.cover_face_id, p.is_hidden, p.created_at_utc,
                   COUNT(DISTINCT m.id) AS media_count,
                   COUNT(f.id) AS face_count,
                   COALESCE(
                       (SELECT cf.avatar_relative_path FROM media_faces cf
                        INNER JOIN media_items cm ON cm.id = cf.media_id
                        WHERE cf.id = p.cover_face_id
                          AND cm.trashed_at_utc IS NULL
                          AND COALESCE(cm.is_locked, 0) = 0
                        LIMIT 1),
                       (SELECT f2.avatar_relative_path FROM media_faces f2
                        INNER JOIN media_items m2 ON m2.id = f2.media_id
                        WHERE f2.person_id = p.id AND m2.trashed_at_utc IS NULL AND COALESCE(m2.is_locked, 0) = 0
                          AND f2.avatar_relative_path IS NOT NULL
                        ORDER BY (f2.bbox_w * f2.bbox_h) DESC, f2.confidence DESC
                        LIMIT 1)
                   ) AS cover_avatar,
                   COALESCE(p.demoted_order, 0) AS demoted_order
            FROM people p
            INNER JOIN media_faces f ON f.person_id = p.id
            INNER JOIN media_items m ON m.id = f.media_id AND m.trashed_at_utc IS NULL AND m.is_locked = 0
            WHERE {(includeHidden ? "1=1" : "p.is_hidden = 0")}
            GROUP BY p.id
            {havingClause}
            ORDER BY {(includeHidden ? "p.is_hidden DESC, " : "")}CASE WHEN COALESCE(p.demoted_order, 0) > 0 THEN 1 ELSE 0 END ASC, COALESCE(p.demoted_order, 0) ASC, CASE WHEN p.name IS NOT NULL AND p.name != '' THEN 0 ELSE 1 END, media_count DESC, p.id ASC;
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
                CoverAvatarRelativePath = r.IsDBNull(7) ? null : r.GetString(7),
                DemotedOrder = r.GetInt32(8)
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
            SELECT DISTINCT {LightweightMediaColumns} FROM media_items m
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

    public void InsertMediaPets(long mediaId, IReadOnlyList<MediaPetRecord> pets) => _factory.ExecuteWriteTransaction((conn, tx) =>
    {
        // Không ghi đè nếu người dùng đã bấm "Không phải thú cưng" (is_dismissed = 1)
        using (var checkCmd = conn.CreateCommand())
        {
            checkCmd.Transaction = tx;
            checkCmd.CommandText = "SELECT COUNT(1) FROM media_pets WHERE media_id = $mid AND is_dismissed = 1;";
            checkCmd.Parameters.AddWithValue("$mid", mediaId);
            if (Convert.ToInt32(checkCmd.ExecuteScalar()) > 0)
                return;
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
    });

    public void DismissPetForMedia(long mediaId) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_pets SET is_dismissed = 1 WHERE media_id = $mid;";
        cmd.Parameters.AddWithValue("$mid", mediaId);
        cmd.ExecuteNonQuery();
    });

    private const string PetQualityCondition = """
        ((p.pet_kind IN ('dog', 'cat') AND p.confidence >= 0.58)
         OR (p.pet_kind NOT IN ('dog', 'cat') AND p.confidence >= 0.65))
        AND ((p.bbox_w = 0 AND p.bbox_h = 0)
             OR ((p.bbox_w * p.bbox_h) >= 0.012 AND p.bbox_w >= 0.05 AND p.bbox_h >= 0.05))
        """;

    public List<PetCategorySummary> GetPetCategorySummaries()
    {
        var list = new List<PetCategorySummary>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        string p2Quality = PetQualityCondition.Replace("p.", "p2.");
        string m2NotScreenshot = ScreenshotMatchCondition.Replace("m.", "m2.");
        cmd.CommandText = $"""
            SELECT p.pet_kind,
                   COUNT(DISTINCT m.id) AS media_count,
                   (SELECT m2.thumbnail_relative_path FROM media_pets p2
                    INNER JOIN media_items m2 ON m2.id = p2.media_id
                    WHERE p2.pet_kind = p.pet_kind AND p2.is_dismissed = 0
                      AND m2.trashed_at_utc IS NULL AND m2.is_locked = 0
                      AND {p2Quality}
                      AND NOT {m2NotScreenshot}
                      AND m2.thumbnail_relative_path IS NOT NULL
                    ORDER BY p2.confidence DESC
                    LIMIT 1) AS cover_thumb
            FROM media_pets p
            INNER JOIN media_items m ON m.id = p.media_id
            WHERE p.is_dismissed = 0 AND m.trashed_at_utc IS NULL AND m.is_locked = 0
              AND {PetQualityCondition}
              AND NOT {ScreenshotMatchCondition}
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

    public int GetTotalPetsMediaCount()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT COUNT(DISTINCT m.id)
            FROM media_pets p
            INNER JOIN media_items m ON m.id = p.media_id
            WHERE p.is_dismissed = 0 AND m.trashed_at_utc IS NULL AND m.is_locked = 0
              AND {PetQualityCondition}
              AND NOT {ScreenshotMatchCondition};
            """;
        object? res = cmd.ExecuteScalar();
        return res is null || res == DBNull.Value ? 0 : Convert.ToInt32(res);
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
            SELECT DISTINCT {LightweightMediaColumns} FROM media_items m
            INNER JOIN media_pets p ON p.media_id = m.id
            WHERE p.is_dismissed = 0 AND m.trashed_at_utc IS NULL AND m.is_locked = 0
              AND {PetQualityCondition}
              AND NOT {ScreenshotMatchCondition}{kindSql}{searchSql}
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

    public void UpdateMediaPlace(long mediaId, string? city, string? country) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET place_city = $city, place_country = $country WHERE id = $id;";
        cmd.Parameters.AddWithValue("$city", string.IsNullOrWhiteSpace(city) ? DBNull.Value : city.Trim());
        cmd.Parameters.AddWithValue("$country", string.IsNullOrWhiteSpace(country) ? DBNull.Value : country.Trim());
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.ExecuteNonQuery();
    });

    public List<PlaceGroup> GetPlaceGroups()
    {
        var list = new List<PlaceGroup>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH agg AS (
                SELECT
                    COALESCE(NULLIF(TRIM(place_city), ''), '__unknown_gps__') AS pkey,
                    COALESCE(NULLIF(TRIM(place_country), ''), '') AS pcountry,
                    COUNT(*) AS cnt,
                    MAX(CASE WHEN thumbnail_relative_path IS NOT NULL
                             THEN COALESCE(date_taken_utc, imported_at_utc, '') || char(1) || thumbnail_relative_path
                        END) AS latest_packed
                FROM media_items
                WHERE latitude IS NOT NULL AND longitude IS NOT NULL
                  AND trashed_at_utc IS NULL AND is_locked = 0
                GROUP BY pkey
            )
            SELECT
                pkey,
                pcountry,
                cnt,
                CASE WHEN latest_packed IS NOT NULL
                     THEN SUBSTR(latest_packed, INSTR(latest_packed, char(1)) + 1)
                     ELSE NULL
                END AS cover_thumb
            FROM agg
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
            : "place_city = $placeKey";
        string searchSql = string.IsNullOrWhiteSpace(searchQuery)
            ? string.Empty
            : " AND (original_file_name LIKE $q OR COALESCE(description,'') LIKE $q)";

        cmd.CommandText = $"""
            SELECT {LightweightMediaColumns} FROM media_items m
            WHERE m.latitude IS NOT NULL AND m.longitude IS NOT NULL
              AND m.trashed_at_utc IS NULL AND m.is_locked = 0
              AND {placeClause}{searchSql}
            ORDER BY COALESCE(m.date_taken_utc, m.imported_at_utc) DESC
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

    public List<MediaItem> GetUnscannedMediaForDocuments(int limit = 500, long afterId = 0)
    {
        var list = new List<MediaItem>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {LightweightMediaColumns} FROM media_items m
            WHERE m.ai_doc_scanned = 0 AND m.trashed_at_utc IS NULL AND m.is_locked = 0 AND m.media_type != 1 AND m.id > $afterId
            ORDER BY m.id ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$afterId", afterId);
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

    public void ResetDocumentScanFlags() => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE media_items SET ai_doc_scanned = 0 WHERE media_type != 1;
            """;
        cmd.ExecuteNonQuery();
    });

    public void SaveMediaOcrResult(long mediaId, string cleanedText, string normalizedText, bool isDocument) => _factory.ExecuteWriteTransaction((conn, tx) =>
    {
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
    });

    public void SaveMediaOcrResultsBatch(IReadOnlyList<(long MediaId, string CleanedText, string NormalizedText, bool IsDocument)> batch)
    {
        if (batch.Count == 0)
            return;

        _factory.ExecuteWriteTransaction((conn, tx) =>
        {
            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE media_items
                SET ai_doc_scanned = 1,
                    ocr_text = $ocr,
                    ocr_text_normalized = $norm,
                    is_document = CASE WHEN is_doc_manual_override = 1 THEN is_document ELSE $isDoc END
                WHERE id = $id;
                """;
            var pUpdId = upd.Parameters.Add("$id", SqliteType.Integer);
            var pUpdOcr = upd.Parameters.Add("$ocr", SqliteType.Text);
            var pUpdNorm = upd.Parameters.Add("$norm", SqliteType.Text);
            var pUpdIsDoc = upd.Parameters.Add("$isDoc", SqliteType.Integer);

            using var delFts = conn.CreateCommand();
            delFts.Transaction = tx;
            delFts.CommandText = "DELETE FROM media_ocr_fts WHERE media_id = $id;";
            var pDelId = delFts.Parameters.Add("$id", SqliteType.Integer);

            using var insFts = conn.CreateCommand();
            insFts.Transaction = tx;
            insFts.CommandText = "INSERT INTO media_ocr_fts(media_id, ocr_text, ocr_text_normalized) VALUES ($id, $ocr, $norm);";
            var pInsId = insFts.Parameters.Add("$id", SqliteType.Integer);
            var pInsOcr = insFts.Parameters.Add("$ocr", SqliteType.Text);
            var pInsNorm = insFts.Parameters.Add("$norm", SqliteType.Text);

            foreach (var (mediaId, cleanedText, normalizedText, isDocument) in batch)
            {
                bool hasText = !string.IsNullOrWhiteSpace(cleanedText);
                pUpdId.Value = mediaId;
                pUpdOcr.Value = hasText ? cleanedText : DBNull.Value;
                pUpdNorm.Value = !string.IsNullOrWhiteSpace(normalizedText) ? normalizedText : DBNull.Value;
                pUpdIsDoc.Value = isDocument ? 1 : 0;
                upd.ExecuteNonQuery();

                pDelId.Value = mediaId;
                delFts.ExecuteNonQuery();

                if (hasText)
                {
                    pInsId.Value = mediaId;
                    pInsOcr.Value = cleanedText;
                    pInsNorm.Value = normalizedText;
                    insFts.ExecuteNonQuery();
                }
            }
        });
    }

    public void SetMediaDocumentManualOverride(long mediaId, bool isDocument) => _factory.ExecuteWrite(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE media_items SET is_document = $isDoc, is_doc_manual_override = 1 WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", mediaId);
        cmd.Parameters.AddWithValue("$isDoc", isDocument ? 1 : 0);
        cmd.ExecuteNonQuery();
    });

    public (int DocsCount, int HasTextCount) GetDocumentFilterCounts()
    {
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT
                SUM(CASE WHEN m.is_document = 1 AND (m.is_doc_manual_override = 1 OR NOT {ScreenshotMatchCondition}) THEN 1 ELSE 0 END),
                SUM(CASE WHEN m.ocr_text IS NOT NULL AND TRIM(m.ocr_text) != '' AND (m.is_doc_manual_override = 1 OR NOT {ScreenshotMatchCondition}) THEN 1 ELSE 0 END)
            FROM media_items m
            WHERE m.trashed_at_utc IS NULL AND m.is_locked = 0;
            """;
        using var r = cmd.ExecuteReader();
        if (!r.Read())
            return (0, 0);
        return (
            r.IsDBNull(0) ? 0 : r.GetInt32(0),
            r.IsDBNull(1) ? 0 : r.GetInt32(1)
        );
    }

    public List<MediaItem> QueryDocuments(string? filterMode = "docs", string? searchQuery = null, int limit = 100000)
    {
        var list = new List<MediaItem>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();

        string notScreenshotSql = $"(m.is_doc_manual_override = 1 OR NOT {ScreenshotMatchCondition})";

        string filterSql = filterMode switch
        {
            "has_text" => $" AND m.ocr_text IS NOT NULL AND TRIM(m.ocr_text) != '' AND {notScreenshotSql}",
            _ => $" AND m.is_document = 1 AND {notScreenshotSql}"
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
            SELECT {LightweightMediaColumns} FROM media_items m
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

    public List<MediaItem> GetAllMediaForBackup()
    {
        var list = new List<MediaItem>();
        using var conn = _factory.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT {LightweightMediaColumns} FROM media_items m
            ORDER BY m.id ASC;
            """;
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
