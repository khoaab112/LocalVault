using Microsoft.Data.Sqlite;

namespace LocalVault.Core.Data;

public static class SchemaMigrator
{
    public const int LatestSchemaVersion = 16;

    public static void EnsureSchema(SqliteConnectionFactory factory, string? backupsDirectory = null)
    {
        int currentVersion = factory.ExecuteWrite(conn =>
        {
            using (var init = conn.CreateCommand())
            {
                init.CommandText = """
                    CREATE TABLE IF NOT EXISTS schema_migrations (
                        version INTEGER PRIMARY KEY,
                        applied_at_utc TEXT NOT NULL
                    );
                    """;
                init.ExecuteNonQuery();
            }

            return GetCurrentVersion(conn);
        });

        if (currentVersion >= LatestSchemaVersion)
            return;

        // Bảo vệ dữ liệu thực tế: tự động tạo snapshot nguyên tử trước khi nâng cấp DB cũ lên schema mới.
        if (currentVersion > 0 && !string.IsNullOrWhiteSpace(backupsDirectory))
        {
            var repo = new VaultRepository(factory);
            repo.BackupBeforeUpgrade(backupsDirectory);
        }

        if (currentVersion < 1)
        {
            factory.ExecuteWriteTransaction(ApplyV1);
        }

        if (currentVersion < 2)
        {
            factory.ExecuteWriteTransaction(ApplyV2);
        }

        if (currentVersion < 3)
        {
            factory.ExecuteWriteTransaction(ApplyV3);
        }

        if (currentVersion < 4)
        {
            factory.ExecuteWriteTransaction(ApplyV4);
        }

        if (currentVersion < 5)
        {
            factory.ExecuteWriteTransaction(ApplyV5);
        }

        if (currentVersion < 6)
        {
            factory.ExecuteWriteTransaction(ApplyV6);
        }

        if (currentVersion < 7)
        {
            factory.ExecuteWriteTransaction(ApplyV7);
        }

        if (currentVersion < 8)
        {
            factory.ExecuteWriteTransaction(ApplyV8);
        }

        if (currentVersion < 9)
        {
            factory.ExecuteWriteTransaction(ApplyV9);
        }

        if (currentVersion < 10)
        {
            factory.ExecuteWriteTransaction(ApplyV10);
        }

        if (currentVersion < 11)
        {
            factory.ExecuteWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    ALTER TABLE media_items ADD COLUMN screenshot_dismissed INTEGER NOT NULL DEFAULT 0;
                    INSERT INTO schema_migrations(version, applied_at_utc) VALUES (11, datetime('now'));
                    """;
                cmd.ExecuteNonQuery();
            });
        }

        if (currentVersion < 12)
        {
            factory.ExecuteWriteTransaction(ApplyV12);
        }

        if (currentVersion < 13)
        {
            factory.ExecuteWriteTransaction(ApplyV13);
        }

        if (currentVersion < 14)
        {
            factory.ExecuteWriteTransaction(ApplyV14);
        }

        if (currentVersion < 15)
        {
            factory.ExecuteWriteTransaction(ApplyV15);
        }

        if (currentVersion < 16)
        {
            factory.ExecuteWriteTransaction(ApplyV16);
        }
    }

    private static int GetCurrentVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM schema_migrations;";
        object? result = cmd.ExecuteScalar();
        return result is null || result == DBNull.Value ? 0 : Convert.ToInt32(result);
    }

    private static void ApplyV1(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS media_items (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                sha256 TEXT NOT NULL,
                perceptual_hash TEXT NULL,
                relative_path TEXT NOT NULL UNIQUE,
                thumbnail_relative_path TEXT NULL,
                original_file_name TEXT NOT NULL,
                media_type INTEGER NOT NULL,
                extension TEXT NOT NULL,
                file_size INTEGER NOT NULL,
                width INTEGER NOT NULL DEFAULT 0,
                height INTEGER NOT NULL DEFAULT 0,
                duration_ms INTEGER NULL,
                orientation INTEGER NOT NULL DEFAULT 1,
                date_taken_utc TEXT NULL,
                date_taken_source TEXT NOT NULL DEFAULT 'unknown',
                imported_at_utc TEXT NOT NULL,
                source_modified_at_utc TEXT NULL,
                camera_make TEXT NULL,
                camera_model TEXT NULL,
                latitude REAL NULL,
                longitude REAL NULL,
                place_country TEXT NULL,
                place_city TEXT NULL,
                description TEXT NULL,
                raw_takeout_json TEXT NULL,
                takeout_match_key TEXT NULL,
                waiting_takeout_metadata INTEGER NOT NULL DEFAULT 0,
                is_favorite INTEGER NOT NULL DEFAULT 0,
                is_archived INTEGER NOT NULL DEFAULT 0,
                trashed_at_utc TEXT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_media_sha256 ON media_items(sha256);
            CREATE INDEX IF NOT EXISTS idx_media_date_taken ON media_items(date_taken_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_media_imported_at ON media_items(imported_at_utc DESC);
            CREATE INDEX IF NOT EXISTS idx_media_trashed ON media_items(trashed_at_utc);
            CREATE INDEX IF NOT EXISTS idx_media_takeout_key ON media_items(takeout_match_key);

            CREATE TABLE IF NOT EXISTS albums (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL UNIQUE COLLATE NOCASE,
                created_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS album_media (
                album_id INTEGER NOT NULL,
                media_id INTEGER NOT NULL,
                added_at_utc TEXT NOT NULL,
                PRIMARY KEY (album_id, media_id),
                FOREIGN KEY (album_id) REFERENCES albums(id) ON DELETE CASCADE,
                FOREIGN KEY (media_id) REFERENCES media_items(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS import_jobs (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                source_type TEXT NOT NULL,
                source_path TEXT NOT NULL,
                status TEXT NOT NULL,
                started_at_utc TEXT NOT NULL,
                completed_at_utc TEXT NULL,
                total_files INTEGER NOT NULL DEFAULT 0,
                imported_count INTEGER NOT NULL DEFAULT 0,
                duplicate_count INTEGER NOT NULL DEFAULT 0,
                failed_count INTEGER NOT NULL DEFAULT 0,
                deferred_metadata_matched_count INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS import_items (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                job_id INTEGER NOT NULL,
                source_identifier TEXT NOT NULL,
                temp_part_relative_path TEXT NULL,
                target_relative_path TEXT NULL,
                sha256 TEXT NULL,
                state INTEGER NOT NULL,
                error_message TEXT NULL,
                updated_at_utc TEXT NOT NULL,
                FOREIGN KEY (job_id) REFERENCES import_jobs(id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_import_items_state ON import_items(state);

            CREATE TABLE IF NOT EXISTS duplicate_candidates (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                existing_media_id INTEGER NOT NULL,
                incoming_original_name TEXT NOT NULL,
                incoming_source_display TEXT NOT NULL,
                incoming_sha256 TEXT NOT NULL,
                incoming_file_size INTEGER NOT NULL,
                incoming_width INTEGER NOT NULL DEFAULT 0,
                incoming_height INTEGER NOT NULL DEFAULT 0,
                incoming_date_taken_utc TEXT NULL,
                staging_relative_path TEXT NULL,
                incoming_album_name TEXT NULL,
                incoming_raw_takeout_json TEXT NULL,
                match_type INTEGER NOT NULL,
                similarity_percent REAL NOT NULL,
                detected_at_utc TEXT NOT NULL,
                status TEXT NOT NULL DEFAULT 'pending',
                FOREIGN KEY (existing_media_id) REFERENCES media_items(id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_dup_status ON duplicate_candidates(status);

            CREATE TABLE IF NOT EXISTS duplicate_decisions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                candidate_id INTEGER NOT NULL,
                action INTEGER NOT NULL,
                decided_at_utc TEXT NOT NULL,
                note TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS pending_takeout_metadata (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                match_key TEXT NOT NULL,
                original_title TEXT NOT NULL,
                album_name TEXT NULL,
                raw_json TEXT NOT NULL,
                photo_taken_time_utc TEXT NULL,
                latitude REAL NULL,
                longitude REAL NULL,
                description TEXT NULL,
                is_favorite INTEGER NOT NULL DEFAULT 0,
                is_archived INTEGER NOT NULL DEFAULT 0,
                is_trashed INTEGER NOT NULL DEFAULT 0,
                created_at_utc TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS idx_pending_takeout_key ON pending_takeout_metadata(match_key);

            INSERT INTO schema_migrations(version, applied_at_utc) VALUES (1, datetime('now'));
            """;
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV2(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            ALTER TABLE media_items ADD COLUMN live_video_relative_path TEXT NULL;
            ALTER TABLE media_items ADD COLUMN live_pair_key TEXT NULL;
            CREATE INDEX IF NOT EXISTS idx_media_live_pair ON media_items(live_pair_key);
            INSERT INTO schema_migrations(version, applied_at_utc) VALUES (2, datetime('now'));
            """;
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV3(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            ALTER TABLE media_items ADD COLUMN is_locked INTEGER NOT NULL DEFAULT 0;
            CREATE INDEX IF NOT EXISTS idx_media_locked ON media_items(is_locked);
            INSERT INTO schema_migrations(version, applied_at_utc) VALUES (3, datetime('now'));
            """;
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV4(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            ALTER TABLE media_items ADD COLUMN ai_faces_scanned INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE media_items ADD COLUMN ai_pets_scanned INTEGER NOT NULL DEFAULT 0;
            CREATE INDEX IF NOT EXISTS idx_media_ai_faces ON media_items(ai_faces_scanned);
            CREATE INDEX IF NOT EXISTS idx_media_ai_pets ON media_items(ai_pets_scanned);

            CREATE TABLE IF NOT EXISTS people (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NULL,
                cover_face_id INTEGER NULL,
                is_hidden INTEGER NOT NULL DEFAULT 0,
                created_at_utc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS media_faces (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                media_id INTEGER NOT NULL,
                person_id INTEGER NULL,
                bbox_x REAL NOT NULL,
                bbox_y REAL NOT NULL,
                bbox_w REAL NOT NULL,
                bbox_h REAL NOT NULL,
                confidence REAL NOT NULL,
                embedding BLOB NOT NULL,
                avatar_relative_path TEXT NULL,
                is_manual_override INTEGER NOT NULL DEFAULT 0,
                created_at_utc TEXT NOT NULL,
                FOREIGN KEY (media_id) REFERENCES media_items(id) ON DELETE CASCADE,
                FOREIGN KEY (person_id) REFERENCES people(id) ON DELETE SET NULL
            );

            CREATE INDEX IF NOT EXISTS idx_media_faces_media ON media_faces(media_id);
            CREATE INDEX IF NOT EXISTS idx_media_faces_person ON media_faces(person_id);

            CREATE TABLE IF NOT EXISTS media_pets (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                media_id INTEGER NOT NULL,
                pet_kind TEXT NOT NULL,
                confidence REAL NOT NULL,
                bbox_x REAL NOT NULL,
                bbox_y REAL NOT NULL,
                bbox_w REAL NOT NULL,
                bbox_h REAL NOT NULL,
                is_dismissed INTEGER NOT NULL DEFAULT 0,
                created_at_utc TEXT NOT NULL,
                FOREIGN KEY (media_id) REFERENCES media_items(id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_media_pets_media ON media_pets(media_id);
            CREATE INDEX IF NOT EXISTS idx_media_pets_kind ON media_pets(pet_kind);

            INSERT INTO schema_migrations(version, applied_at_utc) VALUES (4, datetime('now'));
            """;
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV5(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            ALTER TABLE media_items ADD COLUMN ai_doc_scanned INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE media_items ADD COLUMN is_document INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE media_items ADD COLUMN is_doc_manual_override INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE media_items ADD COLUMN ocr_text TEXT NULL;
            ALTER TABLE media_items ADD COLUMN ocr_text_normalized TEXT NULL;

            CREATE INDEX IF NOT EXISTS idx_media_ai_doc ON media_items(ai_doc_scanned);
            CREATE INDEX IF NOT EXISTS idx_media_is_doc ON media_items(is_document);

            CREATE VIRTUAL TABLE IF NOT EXISTS media_ocr_fts USING fts5(
                media_id UNINDEXED,
                ocr_text,
                ocr_text_normalized
            );

            INSERT INTO schema_migrations(version, applied_at_utc) VALUES (5, datetime('now'));
            """;
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV6(SqliteConnection conn, SqliteTransaction tx)
    {
        bool hasIsLocked = false;
        using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "PRAGMA table_info(albums);";
            using var r = check.ExecuteReader();
            while (r.Read())
            {
                if (string.Equals(r.GetString(1), "is_locked", StringComparison.OrdinalIgnoreCase))
                {
                    hasIsLocked = true;
                    break;
                }
            }
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = hasIsLocked
            ? "INSERT INTO schema_migrations(version, applied_at_utc) VALUES (6, datetime('now'));"
            : """
              ALTER TABLE albums ADD COLUMN is_locked INTEGER NOT NULL DEFAULT 0;
              CREATE INDEX IF NOT EXISTS idx_albums_is_locked ON albums(is_locked);
              INSERT INTO schema_migrations(version, applied_at_utc) VALUES (6, datetime('now'));
              """;
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV7(SqliteConnection conn, SqliteTransaction tx)
    {
        bool hasPartialHash = false;
        using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "PRAGMA table_info(media_items);";
            using var r = check.ExecuteReader();
            while (r.Read())
            {
                if (string.Equals(r.GetString(1), "partial_hash", StringComparison.OrdinalIgnoreCase))
                {
                    hasPartialHash = true;
                    break;
                }
            }
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = hasPartialHash
            ? """
              CREATE INDEX IF NOT EXISTS idx_media_file_size ON media_items(file_size);
              CREATE INDEX IF NOT EXISTS idx_media_partial_hash ON media_items(partial_hash);
              CREATE INDEX IF NOT EXISTS idx_media_phash ON media_items(perceptual_hash);
              INSERT INTO schema_migrations(version, applied_at_utc) VALUES (7, datetime('now'));
              """
            : """
              ALTER TABLE media_items ADD COLUMN partial_hash TEXT NULL;
              CREATE INDEX IF NOT EXISTS idx_media_file_size ON media_items(file_size);
              CREATE INDEX IF NOT EXISTS idx_media_partial_hash ON media_items(partial_hash);
              CREATE INDEX IF NOT EXISTS idx_media_phash ON media_items(perceptual_hash);
              INSERT INTO schema_migrations(version, applied_at_utc) VALUES (7, datetime('now'));
              """;
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV8(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS media_semantic_embeddings (
                media_id INTEGER PRIMARY KEY,
                model_id TEXT NOT NULL,
                dim INTEGER NOT NULL,
                embedding BLOB NOT NULL,
                indexed_at_utc TEXT NOT NULL,
                FOREIGN KEY (media_id) REFERENCES media_items(id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_semantic_model ON media_semantic_embeddings(model_id);
            INSERT INTO schema_migrations(version, applied_at_utc) VALUES (8, datetime('now'));
            """;
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV9(SqliteConnection conn, SqliteTransaction tx)
    {
        bool hasLiveSha = false;
        bool hasLiveSize = false;
        using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "PRAGMA table_info(media_items);";
            using var r = check.ExecuteReader();
            while (r.Read())
            {
                string col = r.GetString(1);
                if (string.Equals(col, "live_video_sha256", StringComparison.OrdinalIgnoreCase))
                    hasLiveSha = true;
                else if (string.Equals(col, "live_video_file_size", StringComparison.OrdinalIgnoreCase))
                    hasLiveSize = true;
            }
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        var sb = new System.Text.StringBuilder();
        if (!hasLiveSha)
            sb.AppendLine("ALTER TABLE media_items ADD COLUMN live_video_sha256 TEXT NULL;");
        if (!hasLiveSize)
            sb.AppendLine("ALTER TABLE media_items ADD COLUMN live_video_file_size INTEGER NULL;");
        sb.AppendLine("INSERT INTO schema_migrations(version, applied_at_utc) VALUES (9, datetime('now'));");
        cmd.CommandText = sb.ToString();
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV10(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE INDEX IF NOT EXISTS idx_media_library_feed
                ON media_items(trashed_at_utc, is_locked, is_archived, date_taken_utc DESC, id DESC);
            CREATE INDEX IF NOT EXISTS idx_media_gps_place
                ON media_items(place_city, date_taken_utc DESC)
                WHERE latitude IS NOT NULL AND longitude IS NOT NULL AND trashed_at_utc IS NULL;
            CREATE INDEX IF NOT EXISTS idx_media_doc_active
                ON media_items(is_document, date_taken_utc DESC)
                WHERE trashed_at_utc IS NULL AND is_locked = 0;
            CREATE INDEX IF NOT EXISTS idx_media_pets_active
                ON media_pets(is_dismissed, pet_kind, media_id);
            CREATE INDEX IF NOT EXISTS idx_media_faces_person_media
                ON media_faces(person_id, media_id);
            INSERT INTO schema_migrations(version, applied_at_utc) VALUES (10, datetime('now'));
            """;
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV12(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE INDEX IF NOT EXISTS idx_dup_existing_source
                ON duplicate_candidates(existing_media_id, incoming_source_display);
            CREATE INDEX IF NOT EXISTS idx_dup_incoming_source
                ON duplicate_candidates(incoming_source_display);
            CREATE INDEX IF NOT EXISTS idx_import_items_job_state
                ON import_items(job_id, state);
            INSERT INTO schema_migrations(version, applied_at_utc) VALUES (12, datetime('now'));
            """;
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV13(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE INDEX IF NOT EXISTS idx_media_live_video_sha256
                ON media_items(live_video_sha256)
                WHERE live_video_sha256 IS NOT NULL;
            CREATE INDEX IF NOT EXISTS idx_media_live_video_path
                ON media_items(live_video_relative_path)
                WHERE live_video_relative_path IS NOT NULL;
            CREATE INDEX IF NOT EXISTS idx_album_media_media_id
                ON album_media(media_id, album_id);
            INSERT INTO schema_migrations(version, applied_at_utc) VALUES (13, datetime('now'));
            """;
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV14(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS person_negative_faces (
                person_id INTEGER NOT NULL,
                face_id INTEGER NOT NULL,
                created_at_utc TEXT NOT NULL,
                PRIMARY KEY (person_id, face_id),
                FOREIGN KEY (person_id) REFERENCES people(id) ON DELETE CASCADE,
                FOREIGN KEY (face_id) REFERENCES media_faces(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_person_neg_person ON person_negative_faces(person_id);
            INSERT INTO schema_migrations(version, applied_at_utc) VALUES (14, datetime('now'));
            """;
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV15(SqliteConnection conn, SqliteTransaction tx)
    {
        bool hasCol = false;
        using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "PRAGMA table_info(people);";
            using var r = check.ExecuteReader();
            while (r.Read())
            {
                if (string.Equals(r.GetString(1), "cover_is_manual", StringComparison.OrdinalIgnoreCase))
                {
                    hasCol = true;
                    break;
                }
            }
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        var sb = new System.Text.StringBuilder();
        if (!hasCol)
            sb.AppendLine("ALTER TABLE people ADD COLUMN cover_is_manual INTEGER NOT NULL DEFAULT 0;");
        sb.AppendLine("INSERT INTO schema_migrations(version, applied_at_utc) VALUES (15, datetime('now'));");
        cmd.CommandText = sb.ToString();
        cmd.ExecuteNonQuery();
    }

    private static void ApplyV16(SqliteConnection conn, SqliteTransaction tx)
    {
        bool hasCol = false;
        using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "PRAGMA table_info(people);";
            using var r = check.ExecuteReader();
            while (r.Read())
            {
                if (string.Equals(r.GetString(1), "demoted_order", StringComparison.OrdinalIgnoreCase))
                {
                    hasCol = true;
                    break;
                }
            }
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        var sb = new System.Text.StringBuilder();
        if (!hasCol)
            sb.AppendLine("ALTER TABLE people ADD COLUMN demoted_order INTEGER NOT NULL DEFAULT 0;");
        sb.AppendLine("INSERT INTO schema_migrations(version, applied_at_utc) VALUES (16, datetime('now'));");
        cmd.CommandText = sb.ToString();
        cmd.ExecuteNonQuery();
    }
}
