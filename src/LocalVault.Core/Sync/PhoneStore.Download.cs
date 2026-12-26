using System.Globalization;
using System.Text.Json;
using LocalVault.Core.Models;

namespace LocalVault.Core.Sync;

public record DownloadCandidate(
    long MediaId,
    string Sha256,
    string FileName,
    long FileSize,
    MediaKind MediaType,
    long DateTakenMs,
    bool IsCompanion = false);

public record DownloadJobItem(
    string JobId,
    int Seq,
    long MediaId,
    string Sha256,
    string Name,
    string RelativePath,
    long Size,
    MediaKind MediaType,
    long DateTakenMs,
    long? CompanionOfMediaId,
    string State,
    string? Error,
    string? AndroidUri,
    string UpdatedUtc);

public record DownloadJobSummary(
    string Id,
    string DeviceId,
    string DeviceName,
    string DeviceCode,
    string Status,
    string CreatedUtc,
    string UpdatedUtc,
    int TotalItems,
    long TotalBytes,
    int CompletedItems,
    int SkippedItems,
    int FailedItems,
    int PendingItems,
    long CompletedBytes,
    string? LastError,
    bool ForceRedownload = false,
    string Source = "pc");

public record DownloadLink(
    string DeviceId,
    string Sha256,
    long MediaId,
    string AndroidUri,
    string? AndroidMediaId,
    string? RelativePath,
    string? FileName,
    long Size,
    long Modified,
    string LinkedUtc);

public record AuthorizedDownload(
    string FullPath,
    DownloadJobItem Item);

public sealed partial class PhoneStore
{
    void InitDownloadSchema()
    {
        Write("""
            CREATE TABLE IF NOT EXISTS phone_download_jobs(
                id TEXT PRIMARY KEY,
                device TEXT NOT NULL,
                status TEXT NOT NULL,
                created_utc TEXT NOT NULL,
                updated_utc TEXT NOT NULL,
                total_items INTEGER NOT NULL,
                total_bytes INTEGER NOT NULL,
                error TEXT,
                dismissed INTEGER NOT NULL DEFAULT 0,
                force_redownload INTEGER NOT NULL DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_phone_dl_jobs_device ON phone_download_jobs(device, status);
            CREATE TABLE IF NOT EXISTS phone_download_items(
                job_id TEXT NOT NULL,
                seq INTEGER NOT NULL,
                media_id INTEGER NOT NULL,
                sha256 TEXT NOT NULL,
                name TEXT NOT NULL,
                relative_path TEXT NOT NULL,
                size INTEGER NOT NULL,
                media_type INTEGER NOT NULL,
                date_taken_ms INTEGER NOT NULL,
                companion_of_media_id INTEGER,
                state TEXT NOT NULL,
                error TEXT,
                android_uri TEXT,
                updated_utc TEXT NOT NULL,
                PRIMARY KEY(job_id, seq)
            );
            CREATE INDEX IF NOT EXISTS idx_phone_dl_items_job_state ON phone_download_items(job_id, state);
            CREATE TABLE IF NOT EXISTS phone_download_links(
                device TEXT NOT NULL,
                sha256 TEXT NOT NULL,
                media_id INTEGER NOT NULL,
                android_uri TEXT NOT NULL,
                android_media_id TEXT,
                relative_path TEXT,
                file_name TEXT,
                size INTEGER NOT NULL,
                modified INTEGER NOT NULL,
                linked_utc TEXT NOT NULL,
                PRIMARY KEY(device, sha256, android_uri)
            );
            CREATE INDEX IF NOT EXISTS idx_phone_dl_links_device_hash ON phone_download_links(device, sha256);
            CREATE TRIGGER IF NOT EXISTS phone_download_on_revoke AFTER UPDATE ON phones
            WHEN OLD.token IS NOT NULL AND NEW.token IS NULL BEGIN
                UPDATE phone_download_jobs
                SET status='revoked', updated_utc=datetime('now'), error='Thiết bị đã bị thu hồi quyền'
                WHERE device=NEW.id AND status IN ('queued','running','paused');
                UPDATE phone_download_items
                SET state='cancelled', updated_utc=datetime('now'), error='Thiết bị đã bị thu hồi quyền'
                WHERE job_id IN (SELECT id FROM phone_download_jobs WHERE device=NEW.id AND status='revoked')
                  AND state='pending';
            END;
            """);
        try { Write("ALTER TABLE phone_download_jobs ADD COLUMN force_redownload INTEGER NOT NULL DEFAULT 0;"); }
        catch { /* Column already exists */ }
        try { Write("ALTER TABLE phone_download_jobs ADD COLUMN source TEXT NOT NULL DEFAULT 'pc';"); }
        catch { /* Column already exists */ }
    }

    bool IsInsideVault(string fullPath)
    {
        try
        {
            var root = Path.GetFullPath(vault.Paths.VaultRoot);
            if (!root.EndsWith(Path.DirectorySeparatorChar))
                root += Path.DirectorySeparatorChar;
            var candidate = Path.GetFullPath(fullPath);
            return candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    string? TryResolveVaultPath(string relativePath)
    {
        try
        {
            var fullPath = vault.Paths.ToFullPath(relativePath);
            return IsInsideVault(fullPath) ? fullPath : null;
        }
        catch
        {
            return null;
        }
    }

    public List<DownloadCandidate> BuildDownloadCandidates(IReadOnlyList<long> mediaIds)
    {
        var result = new List<DownloadCandidate>();
        var seenMedia = new HashSet<long>();
        var seenHash = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in mediaIds)
        {
            if (!seenMedia.Add(id)) continue;
            var item = vault.Repository.GetMediaById(id);
            if (item == null || item.IsLocked || item.TrashedAtUtc != null) continue;
            if (string.IsNullOrWhiteSpace(item.RelativePath) || string.IsNullOrWhiteSpace(item.Sha256)) continue;
            var fullPath = TryResolveVaultPath(item.RelativePath);
            if (fullPath == null || !File.Exists(fullPath)) continue;
            var size = new FileInfo(fullPath).Length;
            if (size <= 0) continue;
            long takenMs = item.DateTakenUtc.HasValue
                ? new DateTimeOffset(DateTime.SpecifyKind(item.DateTakenUtc.Value, DateTimeKind.Utc)).ToUnixTimeMilliseconds()
                : 0;
            var name = string.IsNullOrWhiteSpace(item.OriginalFileName) ? Path.GetFileName(fullPath) : item.OriginalFileName;
            if (seenHash.Add(item.Sha256))
                result.Add(new DownloadCandidate(item.Id, item.Sha256, name, size, item.MediaType, takenMs, false));

            if (item.MediaType == MediaKind.LivePhoto
                && !string.IsNullOrWhiteSpace(item.LiveVideoRelativePath)
                && !string.IsNullOrWhiteSpace(item.LiveVideoSha256))
            {
                var vidPath = TryResolveVaultPath(item.LiveVideoRelativePath);
                if (vidPath != null && File.Exists(vidPath))
                {
                    var vidSize = new FileInfo(vidPath).Length;
                    if (vidSize > 0 && seenHash.Add(item.LiveVideoSha256))
                    {
                        var vidExt = Path.GetExtension(item.LiveVideoRelativePath);
                        if (string.IsNullOrEmpty(vidExt)) vidExt = ".mp4";
                        var vidName = Path.GetFileNameWithoutExtension(name) + vidExt;
                        result.Add(new DownloadCandidate(item.Id, item.LiveVideoSha256, vidName, vidSize, MediaKind.Video, takenMs, true));
                    }
                }
            }
        }
        return result;
    }

    public DownloadJobSummary CreateDownloadJob(
        string deviceId,
        IReadOnlyList<long> mediaIds,
        IReadOnlySet<string>? alreadyOnPhoneHashes = null,
        bool forceRedownload = false)
        => CreateOrMergeDownloadJobInternal(deviceId, mediaIds, alreadyOnPhoneHashes, forceRedownload, "pc");

    internal DownloadJobSummary CreateOrMergeDownloadJobInternal(
        string deviceId,
        IReadOnlyList<long> mediaIds,
        IReadOnlySet<string>? alreadyOnPhoneHashes,
        bool forceRedownload,
        string source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var phone = FindById(deviceId) ?? throw new UnauthorizedAccessException("Thiết bị không tồn tại.");
        if (phone.Revoked || (!HasLanToken(deviceId) && !IsUsbBound(deviceId)))
            throw new UnauthorizedAccessException("Thiết bị chưa kết nối Wi-Fi/USB hoặc đã bị thu hồi quyền.");

        var candidates = BuildDownloadCandidates(mediaIds);
        if (candidates.Count == 0)
            throw new InvalidOperationException("Không có tệp hợp lệ để tải về điện thoại (tệp khóa, thùng rác hoặc bị thiếu đã bị loại).");

        // Shared queue deduplication (v2.1 + v2.2): if an active job exists for this device,
        // reuse/merge into it so PC and Android requesting the same file share the same task.
        var existingActive = GetActiveDownloadJobForDevice(deviceId);
        if (existingActive != null && !forceRedownload && !existingActive.ForceRedownload)
        {
            var existingItems = GetDownloadJobItems(existingActive.Id, limit: 100000);
            var activeHashes = existingItems
                .Where(i => i.State is "pending" or "completed" or "skipped_existing")
                .Select(i => i.Sha256)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            int nextSeq = existingItems.Length == 0 ? 0 : existingItems.Max(i => i.Seq);
            var toAppend = new List<(int Seq, long MediaId, string Sha256, string Name, string RelPath, long Size, int MediaType, long TakenMs, long? CompanionOf, string State)>();
            int appendedPending = 0;
            long appendedBytes = 0;

            foreach (var c in candidates)
            {
                if (activeHashes.Contains(c.Sha256)) continue;
                var media = vault.Repository.GetMediaById(c.MediaId);
                if (media == null || media.IsLocked || media.TrashedAtUtc != null) continue;
                string relPath = c.IsCompanion ? media.LiveVideoRelativePath! : media.RelativePath;
                bool exists = alreadyOnPhoneHashes != null && alreadyOnPhoneHashes.Contains(c.Sha256);
                string state = exists ? "skipped_existing" : "pending";
                if (!exists) appendedPending++;
                appendedBytes += c.FileSize;
                activeHashes.Add(c.Sha256);
                toAppend.Add((++nextSeq, c.MediaId, c.Sha256, c.FileName, relPath, c.FileSize,
                    (int)c.MediaType, c.DateTakenMs, c.IsCompanion ? c.MediaId : null, state));
            }

            string nowMerge = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            if (toAppend.Count > 0)
            {
                vault.ConnectionFactory.ExecuteWriteTransaction((db, tx) =>
                {
                    foreach (var it in toAppend)
                    {
                        using var icmd = Command(db, """
                            INSERT INTO phone_download_items(
                                job_id,seq,media_id,sha256,name,relative_path,size,media_type,date_taken_ms,
                                companion_of_media_id,state,error,android_uri,updated_utc)
                            VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8,$9,$10,NULL,NULL,$11)
                            """, existingActive.Id, it.Seq, it.MediaId, it.Sha256, it.Name, it.RelPath, it.Size,
                            it.MediaType, it.TakenMs, it.CompanionOf, it.State, nowMerge);
                        icmd.Transaction = tx;
                        icmd.ExecuteNonQuery();
                    }

                    // If either side initiated from PC or browse, keep 'browse' if Android also approved,
                    // or 'shared' when both contributed.
                    string nextSource = existingActive.Source == source ? existingActive.Source : "shared";
                    using var ucmd = Command(db, """
                        UPDATE phone_download_jobs
                        SET total_items = total_items + $1,
                            total_bytes = total_bytes + $2,
                            source = $3,
                            updated_utc = $4
                        WHERE id = $0
                        """, existingActive.Id, toAppend.Count, appendedBytes, nextSource, nowMerge);
                    ucmd.Transaction = tx;
                    ucmd.ExecuteNonQuery();
                });

                if (appendedPending > 0)
                    Log(deviceId, $"Gộp thêm {appendedPending} tệp vào tác vụ tải đang chờ");
                QueueChanged?.Invoke();
            }
            else if (existingActive.Source != source && source == "browse")
            {
                Write("UPDATE phone_download_jobs SET source='shared', updated_utc=$1 WHERE id=$0", existingActive.Id, nowMerge);
                QueueChanged?.Invoke();
            }

            return GetDownloadJob(existingActive.Id)!;
        }

        var itemsToInsert = new List<(int Seq, long MediaId, string Sha256, string Name, string RelPath, long Size, int MediaType, long TakenMs, long? CompanionOf, string State)>();
        int seq = 0;
        int pendingCount = 0;
        long totalBytes = 0;
        foreach (var c in candidates)
        {
            var media = vault.Repository.GetMediaById(c.MediaId);
            if (media == null || media.IsLocked || media.TrashedAtUtc != null) continue;
            string relPath = c.IsCompanion ? media.LiveVideoRelativePath! : media.RelativePath;
            bool exists = !forceRedownload && alreadyOnPhoneHashes != null && alreadyOnPhoneHashes.Contains(c.Sha256);
            string state = exists ? "skipped_existing" : "pending";
            if (!exists) pendingCount++;
            totalBytes += c.FileSize;
            itemsToInsert.Add((++seq, c.MediaId, c.Sha256, c.FileName, relPath, c.FileSize,
                (int)c.MediaType, c.DateTakenMs, c.IsCompanion ? c.MediaId : null, state));
        }

        if (pendingCount == 0)
            throw new InvalidOperationException("Tất cả tệp đã chọn đều đã có trên điện thoại.");

        string jobId = Guid.NewGuid().ToString("N");
        string now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        vault.ConnectionFactory.ExecuteWriteTransaction((db, tx) =>
        {
            using (var jcmd = Command(db, """
                INSERT INTO phone_download_jobs(id,device,status,created_utc,updated_utc,total_items,total_bytes,error,dismissed,force_redownload,source)
                VALUES($0,$1,'queued',$2,$2,$3,$4,NULL,0,$5,$6)
                """, jobId, deviceId, now, itemsToInsert.Count, totalBytes, forceRedownload ? 1 : 0, source))
            {
                jcmd.Transaction = tx;
                jcmd.ExecuteNonQuery();
            }
            foreach (var it in itemsToInsert)
            {
                using var icmd = Command(db, """
                    INSERT INTO phone_download_items(
                        job_id,seq,media_id,sha256,name,relative_path,size,media_type,date_taken_ms,
                        companion_of_media_id,state,error,android_uri,updated_utc)
                    VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8,$9,$10,NULL,NULL,$11)
                    """, jobId, it.Seq, it.MediaId, it.Sha256, it.Name, it.RelPath, it.Size,
                    it.MediaType, it.TakenMs, it.CompanionOf, it.State, now);
                icmd.Transaction = tx;
                icmd.ExecuteNonQuery();
            }
        });

        int skippedCount = itemsToInsert.Count - pendingCount;
        string origin = source == "browse" ? "Tạo tác vụ tải từ điện thoại" : "Tạo tác vụ tải về điện thoại";
        Log(deviceId, skippedCount > 0
            ? $"{origin} · {pendingCount} tệp cần tải ({skippedCount} đã có)"
            : $"{origin} · {pendingCount} tệp");
        QueueChanged?.Invoke();
        return GetDownloadJob(jobId)!;
    }

    public DownloadJobSummary? GetDownloadJob(string jobId) =>
        QueryDownloadJobs("WHERE j.id=$0", jobId).FirstOrDefault();

    public DownloadJobSummary[] ListDownloadJobs(bool includeDismissed = false) =>
        QueryDownloadJobs(includeDismissed ? "" : "WHERE j.dismissed=0").ToArray();

    public DownloadJobSummary? GetActiveDownloadJobForDevice(string deviceId) =>
        QueryDownloadJobs(
            "WHERE j.device=$0 AND j.status IN ('queued','running','paused') ORDER BY j.created_utc ASC LIMIT 1",
            deviceId).FirstOrDefault();

    public DownloadJobSummary? GetLatestDownloadJobForDevice(string deviceId) =>
        QueryDownloadJobs(
            "WHERE j.device=$0 AND j.dismissed=0 ORDER BY j.created_utc DESC LIMIT 1",
            deviceId).FirstOrDefault();

    List<DownloadJobSummary> QueryDownloadJobs(string whereAndOrder, params object[] args)
    {
        var rows = Query($"""
            SELECT j.id, j.device, coalesce(json_extract(p.config,'$.Name'), j.device),
                   coalesce(json_extract(p.config,'$.DeviceKey'), j.device),
                   j.status, j.created_utc, j.updated_utc, j.total_items, j.total_bytes,
                   coalesce((SELECT count(*) FROM phone_download_items i WHERE i.job_id=j.id AND i.state='completed'),0),
                   coalesce((SELECT count(*) FROM phone_download_items i WHERE i.job_id=j.id AND i.state='skipped_existing'),0),
                   coalesce((SELECT count(*) FROM phone_download_items i WHERE i.job_id=j.id AND i.state='failed'),0),
                   coalesce((SELECT count(*) FROM phone_download_items i WHERE i.job_id=j.id AND i.state='pending'),0),
                   coalesce((SELECT sum(i.size) FROM phone_download_items i WHERE i.job_id=j.id AND i.state IN ('completed','skipped_existing')),0),
                   coalesce(j.error, (SELECT i.error FROM phone_download_items i WHERE i.job_id=j.id AND i.state='failed' AND i.error IS NOT NULL ORDER BY i.seq DESC LIMIT 1), ''),
                   coalesce(j.force_redownload, 0),
                   coalesce(j.source, 'pc')
            FROM phone_download_jobs j
            LEFT JOIN phones p ON p.id=j.device
            {whereAndOrder}
            """, args);
        return rows.Select(r => new DownloadJobSummary(
            r[0], r[1], r[2], PhoneIdentity.Code(r[3]), r[4], r[5], r[6],
            int.Parse(r[7]), long.Parse(r[8]),
            int.Parse(r[9]), int.Parse(r[10]), int.Parse(r[11]), int.Parse(r[12]),
            long.Parse(r[13]), string.IsNullOrEmpty(r[14]) ? null : r[14], r[15] == "1", r[16])).ToList();
    }

    public DownloadJobItem[] GetDownloadJobItems(string jobId, string? stateFilter = null, int limit = 200)
    {
        var sql = stateFilter == null
            ? """
              SELECT job_id,seq,media_id,sha256,name,relative_path,size,media_type,date_taken_ms,
                     companion_of_media_id,state,error,android_uri,updated_utc
              FROM phone_download_items WHERE job_id=$0 ORDER BY seq ASC LIMIT $1
              """
            : """
              SELECT job_id,seq,media_id,sha256,name,relative_path,size,media_type,date_taken_ms,
                     companion_of_media_id,state,error,android_uri,updated_utc
              FROM phone_download_items WHERE job_id=$0 AND state=$1 ORDER BY seq ASC LIMIT $2
              """;
        var rows = stateFilter == null ? Query(sql, jobId, limit) : Query(sql, jobId, stateFilter, limit);
        return rows.Select(r => new DownloadJobItem(
            r[0], int.Parse(r[1]), long.Parse(r[2]), r[3], r[4], r[5], long.Parse(r[6]),
            (MediaKind)int.Parse(r[7]), long.Parse(r[8]),
            string.IsNullOrEmpty(r[9]) ? null : long.Parse(r[9]),
            r[10], string.IsNullOrEmpty(r[11]) ? null : r[11],
            string.IsNullOrEmpty(r[12]) ? null : r[12], r[13])).ToArray();
    }

    public DownloadJobItem? GetDownloadJobItem(string jobId, int seq)
    {
        var row = Query("""
            SELECT job_id,seq,media_id,sha256,name,relative_path,size,media_type,date_taken_ms,
                   companion_of_media_id,state,error,android_uri,updated_utc
            FROM phone_download_items WHERE job_id=$0 AND seq=$1 LIMIT 1
            """, jobId, seq).FirstOrDefault();
        if (row == null) return null;
        return new DownloadJobItem(
            row[0], int.Parse(row[1]), long.Parse(row[2]), row[3], row[4], row[5], long.Parse(row[6]),
            (MediaKind)int.Parse(row[7]), long.Parse(row[8]),
            string.IsNullOrEmpty(row[9]) ? null : long.Parse(row[9]),
            row[10], string.IsNullOrEmpty(row[11]) ? null : row[11],
            string.IsNullOrEmpty(row[12]) ? null : row[12], row[13]);
    }

    public AuthorizedDownload AuthorizeDownloadFile(Phone phone, string jobId, int seq)
    {
        if (phone.Revoked) throw new UnauthorizedAccessException("Thiết bị đã bị thu hồi quyền.");
        var jobRow = Query("SELECT device,status,coalesce(source,'pc') FROM phone_download_jobs WHERE id=$0", jobId).FirstOrDefault()
            ?? throw new UnauthorizedAccessException("Không tìm thấy tác vụ tải xuống.");
        if (jobRow[0] != phone.Id)
            throw new UnauthorizedAccessException("Tác vụ không thuộc thiết bị này.");
        if (jobRow[1] is not ("queued" or "running"))
            throw new InvalidOperationException($"Tác vụ đang ở trạng thái {jobRow[1]}.");

        // LV-012: Direct PK lookup (O(log M)) instead of loading up to 100,000 rows per file
        var item = GetDownloadJobItem(jobId, seq)
            ?? throw new FileNotFoundException("Không tìm thấy mục cần tải.");
        if (item.State is "cancelled" or "completed" or "skipped_existing")
            throw new InvalidOperationException($"Mục đang ở trạng thái {item.State}.");

        if (jobRow[2] == "browse" && !IsMediaAuthorizedForBrowse(phone, item.MediaId))
        {
            MarkDownloadItemFailed(phone, jobId, seq, "Quyền xem thư viện đã thay đổi");
            throw new UnauthorizedAccessException("Mục này không còn nằm trong quyền xem thư viện.");
        }

        var media = vault.Repository.GetMediaById(item.MediaId);
        if (media == null)
        {
            MarkDownloadItemFailed(phone, jobId, seq, "Tệp không còn tồn tại trong kho");
            throw new FileNotFoundException("Tệp không còn tồn tại trong kho.");
        }
        if (media.IsLocked || media.TrashedAtUtc != null)
        {
            MarkDownloadItemFailed(phone, jobId, seq, media.IsLocked ? "Tệp đang ở Thư mục khóa" : "Tệp đang ở Thùng rác");
            throw new UnauthorizedAccessException("Không được phép tải tệp khóa hoặc tệp trong thùng rác.");
        }

        string relPath = item.CompanionOfMediaId.HasValue
            ? (media.LiveVideoRelativePath ?? string.Empty)
            : media.RelativePath;
        if (string.IsNullOrWhiteSpace(relPath))
        {
            MarkDownloadItemFailed(phone, jobId, seq, "Không tìm thấy đường dẫn tệp trong kho");
            throw new FileNotFoundException("Không tìm thấy đường dẫn tệp trong kho.");
        }

        string? fullPath = TryResolveVaultPath(relPath);
        if (fullPath == null)
        {
            MarkDownloadItemFailed(phone, jobId, seq, "Đường dẫn ngoài kho bị chặn");
            throw new UnauthorizedAccessException("Chặn truy cập tệp ngoài kho.");
        }
        if (!File.Exists(fullPath))
        {
            MarkDownloadItemFailed(phone, jobId, seq, "Tệp gốc bị thiếu trên ổ đĩa");
            throw new FileNotFoundException("Tệp gốc bị thiếu trên ổ đĩa.");
        }
        if (new FileInfo(fullPath).Length != item.Size)
        {
            MarkDownloadItemFailed(phone, jobId, seq, "Kích thước tệp gốc đã thay đổi");
            throw new IOException("Kích thước tệp gốc đã thay đổi.");
        }

        if (jobRow[1] == "queued")
        {
            Write("UPDATE phone_download_jobs SET status='running', updated_utc=$1 WHERE id=$0 AND status='queued'",
                jobId, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            QueueChanged?.Invoke();
        }
        return new AuthorizedDownload(fullPath, item);
    }

    void MarkDownloadItemFailed(Phone phone, string jobId, int seq, string reason)
    {
        RecordDownloadAck(phone, jobId, seq, "failed", null, null, null, null, 0, 0, reason);
    }

    public DownloadJobSummary RecordDownloadAck(
        Phone phone,
        string jobId,
        int seq,
        string state,
        string? androidUri = null,
        string? androidMediaId = null,
        string? relativePath = null,
        string? fileName = null,
        long size = 0,
        long modified = 0,
        string? error = null)
    {
        if (phone.Revoked) throw new UnauthorizedAccessException("Thiết bị đã bị thu hồi quyền.");
        if (state is not ("completed" or "skipped_existing" or "failed"))
            throw new InvalidDataException("Trạng thái xác nhận không hợp lệ.");

        var jobRow = Query("SELECT device,status FROM phone_download_jobs WHERE id=$0", jobId).FirstOrDefault()
            ?? throw new UnauthorizedAccessException("Không tìm thấy tác vụ tải xuống.");
        if (jobRow[0] != phone.Id) throw new UnauthorizedAccessException("Tác vụ không thuộc thiết bị này.");

        var itemRow = Query(
            "SELECT media_id,sha256,name,relative_path,size,state FROM phone_download_items WHERE job_id=$0 AND seq=$1",
            jobId, seq).FirstOrDefault() ?? throw new InvalidDataException("Không tìm thấy mục trong tác vụ.");

        long mediaId = long.Parse(itemRow[0]);
        string sha256 = itemRow[1];
        string origName = itemRow[2];
        string vaultRelPath = itemRow[3];
        long origSize = long.Parse(itemRow[4]);
        string prevState = itemRow[5];
        string now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        // Idempotency: if already completed/skipped_existing, do not regress to failed.
        if (prevState is "completed" or "skipped_existing" && state == "failed")
            return GetDownloadJob(jobId)!;

        string? finalJobStatus = null;
        vault.ConnectionFactory.ExecuteWriteTransaction((db, tx) =>
        {
            using (var cmd = Command(db, """
                UPDATE phone_download_items
                SET state=$2, error=$3, android_uri=coalesce($4, android_uri), updated_utc=$5
                WHERE job_id=$0 AND seq=$1
                """, jobId, seq, state, state == "failed" ? error : null, androidUri, now))
            {
                cmd.Transaction = tx;
                cmd.ExecuteNonQuery();
            }

            if (state == "completed" && !string.IsNullOrWhiteSpace(androidUri))
            {
                using var linkCmd = Command(db, """
                    INSERT OR REPLACE INTO phone_download_links(
                        device,sha256,media_id,android_uri,android_media_id,relative_path,file_name,size,modified,linked_utc)
                    VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8,$9)
                    """, phone.Id, sha256, mediaId, androidUri, androidMediaId, relativePath,
                    string.IsNullOrWhiteSpace(fileName) ? origName : fileName,
                    size > 0 ? size : origSize, modified, now);
                linkCmd.Transaction = tx;
                linkCmd.ExecuteNonQuery();

                // Record in phone_sources so even if the user later enables Pictures/LocalVault/ for backup,
                // Compare() immediately recognizes it as saved and prevents loopback re-upload.
                if (!string.IsNullOrWhiteSpace(androidMediaId) && !string.IsNullOrWhiteSpace(relativePath))
                {
                    var fullPath = TryResolveVaultPath(vaultRelPath);
                    long stamp = fullPath != null && File.Exists(fullPath) ? File.GetLastWriteTimeUtc(fullPath).Ticks : 0;
                    string volume = androidMediaId.Contains('/') ? androidMediaId[..androidMediaId.IndexOf('/')] : "external_primary";
                    string cleanRel = relativePath.Replace('\\', '/').TrimStart('/');
                    string albumKey = cleanRel.StartsWith(volume + "/", StringComparison.OrdinalIgnoreCase)
                        ? cleanRel
                        : volume + "/" + cleanRel;
                    if (!albumKey.EndsWith('/')) albumKey += "/";
                    using var srcCmd = Command(db, """
                        INSERT OR REPLACE INTO phone_sources(device,album,source,name,size,modified,hash,stamp,saved)
                        VALUES($0,$1,$2,$3,$4,$5,$6,$7,datetime('now','localtime'))
                        """, phone.Id, albumKey, androidMediaId,
                        string.IsNullOrWhiteSpace(fileName) ? origName : fileName,
                        size > 0 ? size : origSize, modified, sha256, stamp);
                    srcCmd.Transaction = tx;
                    srcCmd.ExecuteNonQuery();
                }
            }

            using var countsCmd = Command(db, """
                SELECT
                    sum(CASE WHEN state='pending' THEN 1 ELSE 0 END),
                    sum(CASE WHEN state='failed' THEN 1 ELSE 0 END),
                    sum(CASE WHEN state='completed' THEN 1 ELSE 0 END),
                    sum(CASE WHEN state='skipped_existing' THEN 1 ELSE 0 END)
                FROM phone_download_items WHERE job_id=$0
                """, jobId);
            countsCmd.Transaction = tx;
            using var r = countsCmd.ExecuteReader();
            r.Read();
            int pending = r.IsDBNull(0) ? 0 : r.GetInt32(0);
            int failed = r.IsDBNull(1) ? 0 : r.GetInt32(1);
            int completed = r.IsDBNull(2) ? 0 : r.GetInt32(2);
            int skipped = r.IsDBNull(3) ? 0 : r.GetInt32(3);
            r.Close();

            string currentStatus = jobRow[1];
            if (currentStatus is "queued" or "running")
            {
                string nextStatus = pending > 0
                    ? "running"
                    : failed > 0 ? "completed_with_errors" : "completed";
                if (nextStatus != currentStatus) finalJobStatus = nextStatus;
                using var upd = Command(db, "UPDATE phone_download_jobs SET status=$1, updated_utc=$2 WHERE id=$0",
                    jobId, nextStatus, now);
                upd.Transaction = tx;
                upd.ExecuteNonQuery();
            }
        });

        if (finalJobStatus is "completed" or "completed_with_errors")
        {
            var summary = GetDownloadJob(jobId)!;
            if (finalJobStatus == "completed")
                Log(phone.Id, summary.SkippedItems > 0
                    ? $"Tải về điện thoại hoàn tất · {summary.CompletedItems} tệp mới ({summary.SkippedItems} đã có)"
                    : $"Tải về điện thoại hoàn tất · {summary.CompletedItems} tệp");
            else
                Log(phone.Id, $"Tải về điện thoại xong với {summary.FailedItems} lỗi · {summary.CompletedItems} thành công", true);
        }

        QueueChanged?.Invoke();
        return GetDownloadJob(jobId)!;
    }

    public DownloadJobSummary? PauseDownloadJob(string jobId, string? deviceId = null)
    {
        var job = GetDownloadJob(jobId);
        if (job == null || (deviceId != null && job.DeviceId != deviceId)) return null;
        if (job.Status is not ("queued" or "running")) return job;
        Write("UPDATE phone_download_jobs SET status='paused', updated_utc=$1 WHERE id=$0 AND status IN ('queued','running')",
            jobId, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        Log(job.DeviceId, "Tạm dừng tải về điện thoại");
        QueueChanged?.Invoke();
        return GetDownloadJob(jobId);
    }

    public DownloadJobSummary? ResumeDownloadJob(string jobId, string? deviceId = null)
    {
        var job = GetDownloadJob(jobId);
        if (job == null || (deviceId != null && job.DeviceId != deviceId)) return null;
        if (job.Status != "paused") return job;
        var phone = FindById(job.DeviceId);
        if (phone == null || phone.Revoked || (!HasLanToken(job.DeviceId) && !IsUsbBound(job.DeviceId)))
            throw new UnauthorizedAccessException("Thiết bị đã bị thu hồi quyền.");
        Write("UPDATE phone_download_jobs SET status='queued', updated_utc=$1 WHERE id=$0 AND status='paused'",
            jobId, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        Log(job.DeviceId, "Tiếp tục tải về điện thoại");
        QueueChanged?.Invoke();
        return GetDownloadJob(jobId);
    }

    public DownloadJobSummary? CancelDownloadJob(string jobId, string? deviceId = null)
    {
        var job = GetDownloadJob(jobId);
        if (job == null || (deviceId != null && job.DeviceId != deviceId)) return null;
        if (job.Status is "completed" or "cancelled" or "revoked") return job;
        string now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        vault.ConnectionFactory.ExecuteWriteTransaction((db, tx) =>
        {
            using (var jcmd = Command(db, "UPDATE phone_download_jobs SET status='cancelled', updated_utc=$1 WHERE id=$0", jobId, now))
            {
                jcmd.Transaction = tx;
                jcmd.ExecuteNonQuery();
            }
            using var icmd = Command(db, "UPDATE phone_download_items SET state='cancelled', updated_utc=$1 WHERE job_id=$0 AND state='pending'", jobId, now);
            icmd.Transaction = tx;
            icmd.ExecuteNonQuery();
        });
        Log(job.DeviceId, "Đã hủy tải về điện thoại");
        QueueChanged?.Invoke();
        return GetDownloadJob(jobId);
    }

    public DownloadJobSummary? RetryFailedDownloadItems(string jobId, string? deviceId = null)
    {
        var job = GetDownloadJob(jobId);
        if (job == null || (deviceId != null && job.DeviceId != deviceId)) return null;
        var phone = FindById(job.DeviceId);
        if (phone == null || phone.Revoked || (!HasLanToken(job.DeviceId) && !IsUsbBound(job.DeviceId)))
            throw new UnauthorizedAccessException("Thiết bị đã bị thu hồi quyền.");
        string now = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        int retried = 0;
        vault.ConnectionFactory.ExecuteWriteTransaction((db, tx) =>
        {
            using (var icmd = Command(db, "UPDATE phone_download_items SET state='pending', error=NULL, updated_utc=$1 WHERE job_id=$0 AND state='failed'", jobId, now))
            {
                icmd.Transaction = tx;
                retried = icmd.ExecuteNonQuery();
            }
            if (retried > 0)
            {
                using var jcmd = Command(db, "UPDATE phone_download_jobs SET status='queued', error=NULL, dismissed=0, updated_utc=$1 WHERE id=$0", jobId, now);
                jcmd.Transaction = tx;
                jcmd.ExecuteNonQuery();
            }
        });
        if (retried > 0)
        {
            Log(job.DeviceId, $"Thử lại {retried} tệp tải về điện thoại bị lỗi");
            QueueChanged?.Invoke();
        }
        return GetDownloadJob(jobId);
    }

    public void DismissDownloadJob(string jobId)
    {
        Write("UPDATE phone_download_jobs SET dismissed=1 WHERE id=$0 AND status IN ('completed','completed_with_errors','cancelled','revoked')", jobId);
        QueueChanged?.Invoke();
    }

    public DownloadLink[] GetDownloadLinks(string deviceId, string? sha256 = null)
    {
        var rows = sha256 == null
            ? Query("SELECT device,sha256,media_id,android_uri,android_media_id,relative_path,file_name,size,modified,linked_utc FROM phone_download_links WHERE device=$0", deviceId)
            : Query("SELECT device,sha256,media_id,android_uri,android_media_id,relative_path,file_name,size,modified,linked_utc FROM phone_download_links WHERE device=$0 AND sha256=$1", deviceId, sha256);
        return rows.Select(r => new DownloadLink(
            r[0], r[1], long.Parse(r[2]), r[3],
            string.IsNullOrEmpty(r[4]) ? null : r[4],
            string.IsNullOrEmpty(r[5]) ? null : r[5],
            string.IsNullOrEmpty(r[6]) ? null : r[6],
            long.Parse(r[7]), long.Parse(r[8]), r[9])).ToArray();
    }
}
