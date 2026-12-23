using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LocalVault.Core.Configuration;
using LocalVault.Core.Import;
using LocalVault.Core.Media;
using LocalVault.Core.Models;
using Microsoft.Data.Sqlite;

namespace LocalVault.Core.Sync;

public record Album(string Id, string Name, int Count, long Bytes, bool Selected = false, string? Status = null);
public record Source(string Id, string Album, string Name, long Size, long Modified, string? Hash = null);
public record Phone(string Id, string Name, int Revision, bool Paused, int Scan, Album[] Albums, bool Revoked,
    string? DeviceKey = null, string? Model = null);
public record PhoneIdentity(string Name, string? DeviceKey, string? Model)
{
    public bool Valid => !string.IsNullOrWhiteSpace(Name) && Name.Length <= 100 && !Name.Any(char.IsControl)
        && (DeviceKey == null || DeviceKey.Length == 64 && DeviceKey.All(char.IsAsciiHexDigitLower))
        && (Model == null || Model.Length <= 100 && !Model.Any(char.IsControl));
    public static string Code(string key) => (key[..4] + "-" + key[4..8]).ToUpperInvariant();
}
public record Summary(Phone Phone, long Count, long Bytes, string Last, string Error);
public record Plan(string State, long Offset = 0);
public record PhoneJob(Phone Device, bool Pending);

/// Calls are serialized by the host. Remote names are metadata only.
public sealed class PhoneStore
{
    readonly VaultSession vault;
    readonly string staging;
    public event Action? Changed;
    public event Action? QueueChanged;
    int folderVersion;
    public int FolderVersion => Volatile.Read(ref folderVersion);

    public PhoneStore(VaultSession session)
    {
        vault = session;
        staging = Path.Combine(session.Paths.StagingDirectory, "phone");
        Directory.CreateDirectory(staging);
        Write("""
            CREATE TABLE IF NOT EXISTS phones(id TEXT PRIMARY KEY, token TEXT UNIQUE, config TEXT NOT NULL);
            CREATE TABLE IF NOT EXISTS phone_revocations(
                id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT, code TEXT, model TEXT, revoked TEXT);
            INSERT INTO phone_revocations(name,code,model,revoked)
                SELECT json_extract(config,'$.Name'),coalesce(json_extract(config,'$.DeviceKey'),id),
                    json_extract(config,'$.Model'),'' FROM phones
                WHERE json_extract(config,'$.Revoked')=1 AND NOT EXISTS
                    (SELECT 1 FROM sqlite_master WHERE type='trigger' AND name='phone_on_revoke');
            CREATE TRIGGER IF NOT EXISTS phone_on_revoke AFTER UPDATE ON phones
            WHEN OLD.token IS NOT NULL AND NEW.token IS NULL BEGIN
                INSERT INTO phone_revocations(name,code,model,revoked)
                VALUES(json_extract(NEW.config,'$.Name'),coalesce(json_extract(NEW.config,'$.DeviceKey'),NEW.id),
                    json_extract(NEW.config,'$.Model'),datetime('now','localtime'));
            END;
            CREATE TABLE IF NOT EXISTS phone_queue(device TEXT PRIMARY KEY);
            CREATE TRIGGER IF NOT EXISTS phone_scan_queue AFTER UPDATE ON phones
            WHEN json_extract(NEW.config,'$.Scan') <> json_extract(OLD.config,'$.Scan') BEGIN
                INSERT OR IGNORE INTO phone_queue VALUES(NEW.id);
            END;
            CREATE UNIQUE INDEX IF NOT EXISTS phone_device_key ON phones(json_extract(config,'$.DeviceKey'));
            CREATE TABLE IF NOT EXISTS phone_sources(
              device TEXT, album TEXT, source TEXT, name TEXT, size INTEGER, modified INTEGER,
              hash TEXT, stamp INTEGER, saved TEXT, PRIMARY KEY(device,album,source));
            CREATE INDEX IF NOT EXISTS phone_hash ON phone_sources(hash);
            CREATE TABLE IF NOT EXISTS phone_inventory(
              device TEXT, album TEXT, source TEXT, pending INTEGER, PRIMARY KEY(device,album,source));
            CREATE INDEX IF NOT EXISTS phone_companion ON media_items(live_video_sha256);
            CREATE TABLE IF NOT EXISTS phone_deleted(hash TEXT PRIMARY KEY);
            CREATE TRIGGER IF NOT EXISTS phone_trash AFTER UPDATE OF trashed_at_utc ON media_items
            WHEN NEW.trashed_at_utc IS NOT NULL BEGIN
              INSERT OR IGNORE INTO phone_deleted VALUES(NEW.sha256);
              INSERT OR IGNORE INTO phone_deleted SELECT NEW.live_video_sha256 WHERE NEW.live_video_sha256 IS NOT NULL;
            END;
            CREATE TRIGGER IF NOT EXISTS phone_purge AFTER DELETE ON media_items
            WHEN OLD.trashed_at_utc IS NOT NULL BEGIN
              INSERT OR IGNORE INTO phone_deleted VALUES(OLD.sha256);
            END;
            CREATE TABLE IF NOT EXISTS phone_moves(hash TEXT PRIMARY KEY, target TEXT, item TEXT);
            CREATE TABLE IF NOT EXISTS phone_events(device TEXT, time TEXT, message TEXT, error INTEGER);
            CREATE TABLE IF NOT EXISTS phone_thumbs(id INTEGER PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS phone_embedded(hash TEXT PRIMARY KEY, image INTEGER REFERENCES media_items(id) ON DELETE CASCADE);
            CREATE TRIGGER IF NOT EXISTS phone_embedded_trash AFTER UPDATE OF trashed_at_utc ON media_items
            WHEN NEW.trashed_at_utc IS NOT NULL BEGIN
                INSERT OR IGNORE INTO phone_deleted SELECT hash FROM phone_embedded WHERE image=NEW.id;
            END;
            CREATE TRIGGER IF NOT EXISTS phone_restore AFTER UPDATE OF trashed_at_utc ON media_items
            WHEN NEW.trashed_at_utc IS NULL AND OLD.trashed_at_utc IS NOT NULL BEGIN
                DELETE FROM phone_deleted WHERE hash=NEW.sha256 OR hash=NEW.live_video_sha256
                    OR hash IN (SELECT hash FROM phone_embedded WHERE image=NEW.id);
            END;
            """);
        foreach (var row in Query("SELECT hash,target,item FROM phone_moves"))
        {
            var item = JsonSerializer.Deserialize<MediaItem>(row[2])!;
            var path = vault.Paths.ToFullPath(row[1]);
            if (File.Exists(path) && Sha256Hasher.ComputeFileHashAsync(path).GetAwaiter().GetResult() == row[0])
                FinishMove(item);
        }
    }

    static SqliteCommand Command(SqliteConnection db, string sql, params object?[] args)
    {
        var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        for (int i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$" + i, args[i] ?? DBNull.Value);
        return cmd;
    }

    void Write(string sql, params object?[] args) => vault.ConnectionFactory.ExecuteWrite(db =>
    {
        using var cmd = Command(db, sql, args);
        cmd.ExecuteNonQuery();
    });

    List<string[]> Query(string sql, params object[] args)
    {
        using var db = vault.ConnectionFactory.OpenConnection();
        using var cmd = Command(db, sql, args);
        using var r = cmd.ExecuteReader();
        var rows = new List<string[]>();
        while (r.Read()) rows.Add(Enumerable.Range(0, r.FieldCount).Select(i => r[i].ToString()!).ToArray());
        return rows;
    }

    static string Digest(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    public Phone? Authenticate(string token) => Query("SELECT config FROM phones WHERE token=$0", Digest(token))
        .Select(r => JsonSerializer.Deserialize<Phone>(r[0])).FirstOrDefault();
    public Phone Get(string id) => JsonSerializer.Deserialize<Phone>(Query("SELECT config FROM phones WHERE id=$0", id).Single()[0])!;
    public record Revocation(long Id, string Name, string Code, string Model, string Time);
    public Revocation[] Revocations() => Query("SELECT id,name,code,model,revoked FROM phone_revocations ORDER BY id DESC")
        .Select(r => new Revocation(long.Parse(r[0]), r[1], PhoneIdentity.Code(r[2]), r[3], r[4])).ToArray();
    public void DeleteRevocation(long id) => Write("DELETE FROM phone_revocations WHERE id=$0",id);
    public void ClearRevocations(long throughId) => Write("DELETE FROM phone_revocations WHERE id<=$0",throughId);
    public PhoneJob[] Jobs() => Query("""
        SELECT p.config, q.device FROM phones p LEFT JOIN phone_queue q ON q.device=p.id
        WHERE p.token IS NOT NULL ORDER BY p.rowid
        """).Select(row => {
            var phone = JsonSerializer.Deserialize<Phone>(row[0])!;
            return new PhoneJob(phone, row[1].Length != 0 || phone.Albums.Any(a => a.Selected && a.Status == null));
        }).Where(j => !j.Device.Revoked && j.Device.Albums.Any(a => a.Selected)).ToArray();

    public void Enqueue(Phone phone)
    {
        Write("INSERT OR IGNORE INTO phone_queue SELECT id FROM phones WHERE id=$0 AND token IS NOT NULL AND json_extract(config,'$.Revision')=$1", phone.Id, phone.Revision);
        QueueChanged?.Invoke();
    }
    public List<Summary> List() => Query("""
        SELECT config,count(s.hash),coalesce(sum(s.size),0),max(s.saved),
          (SELECT time||'  '||message FROM phone_events WHERE device=p.id AND error=1 ORDER BY rowid DESC LIMIT 1)
        FROM phones p LEFT JOIN phone_sources s ON p.id=s.device GROUP BY p.id
        """).Select(r => new Summary(JsonSerializer.Deserialize<Phone>(r[0])!, long.Parse(r[1]), long.Parse(r[2]), r[3], r[4])).ToList();
    public record ActivityEntry(long Id,string Time,string Message,bool Error);
    public ActivityEntry[] Events(string id) => Query("SELECT rowid,time,message,error FROM phone_events WHERE device=$0 ORDER BY rowid DESC",id)
        .Select(r=>new ActivityEntry(long.Parse(r[0]),r[1],r[2],r[3]=="1")).ToArray();
    public void ClearEvents(string id,long through) => Write("DELETE FROM phone_events WHERE device=$0 AND rowid<=$1",id,through);
    public string History(string id) => string.Join("\n", Query("SELECT time,message FROM phone_events WHERE device=$0 ORDER BY rowid DESC LIMIT 30", id)
        .Select(r => r[0] + "  " + r[1]));
    public void Log(string id, string message, bool error = false) =>
        Write("INSERT INTO phone_events VALUES($0,datetime('now','localtime'),$1,$2)", id, message, error);

    public Phone? FindDevice(string? key) => key == null ? null :
        Query("SELECT config FROM phones WHERE json_extract(config,'$.DeviceKey')=$0", key)
            .Select(r => JsonSerializer.Deserialize<Phone>(r[0])).SingleOrDefault();

    public Phone Identify(Phone p, PhoneIdentity identity)
    {
        if (!identity.Valid || identity.DeviceKey == null ||
            (p.DeviceKey != null && identity.DeviceKey != p.DeviceKey)) throw new UnauthorizedAccessException();
        var next = p with { DeviceKey = identity.DeviceKey, Name = identity.Name, Model = identity.Model };
        if (next == p) return p;
        if (FindDevice(identity.DeviceKey) is Phone other && other.Id != p.Id) throw new UnauthorizedAccessException();
        return Save(next);
    }

    public string Pair(string name, string? restoreId = null, string? deviceKey = null, string? model = null)
    {
        if (!new PhoneIdentity(name, deviceKey, model).Valid) throw new InvalidDataException();
        // An identifier only selects a record after explicit PC approval. Never use it as a credential.
        var match = FindDevice(deviceKey);
        if (match != null && match.Id != restoreId) throw new InvalidOperationException("Thiết bị đã có hồ sơ riêng.");
        var previous = restoreId == null ? null : Get(restoreId);
        if (previous?.DeviceKey != null && previous.DeviceKey != deviceKey)
            throw new InvalidOperationException("Mã thiết bị không khớp.");
        var p = previous == null ? new Phone(Guid.NewGuid().ToString("N"), name, 1, false, 0, [], false, deviceKey, model)
            : previous with { Name = name, Revoked = false, DeviceKey = deviceKey, Model = model, Revision = previous.Revision + 1 };
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        Write("""
            INSERT INTO phones(id,token,config) VALUES($0,$1,$2)
            ON CONFLICT(id) DO UPDATE SET token=excluded.token, config=excluded.config
            """, p.Id, Digest(token), JsonSerializer.Serialize(p));
        Log(p.Id, restoreId == null ? "Ghép nối mới" : "Khôi phục thiết bị");
        QueueChanged?.Invoke();
        return token;
    }

    public Phone Save(Phone p)
    {
        var updated = p with { Revision = p.Revision + 1 };
        vault.ConnectionFactory.ExecuteWrite(db =>
        {
            using var cmd = Command(db, """
                UPDATE phones SET config=$1,token=CASE WHEN $2 THEN NULL ELSE token END
                WHERE id=$0 AND json_extract(config,'$.Revision')=$3
                """, p.Id, JsonSerializer.Serialize(updated), updated.Revoked, p.Revision);
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Cấu hình vừa thay đổi. Vui lòng thử lại.");
        });
        QueueChanged?.Invoke();
        return updated;
    }

    public Phone Configure(Phone p, Album[]? catalog, int revision, string? album, bool selected, bool? paused, bool scan,
        IReadOnlyDictionary<string,bool>? selections = null)
    {
        var albums = p.Albums.ToList();
        if (catalog != null)
        {
            if (catalog.Length > 5000 || catalog.Any(a => string.IsNullOrEmpty(a.Id) || a.Name == null || a.Count < 0 || a.Bytes < 0)
                || catalog.DistinctBy(a => a.Id).Count() != catalog.Length) throw new InvalidDataException();
            foreach (var a in catalog)
            {
                int i = albums.FindIndex(b => b.Id == a.Id);
                if (i < 0) albums.Add(a with { Selected = false, Status = null });
                else albums[i] = a with { Selected = albums[i].Selected, Status = albums[i].Count == a.Count && albums[i].Bytes == a.Bytes ? albums[i].Status : null };
            }
        }
        if (revision == p.Revision)
        {
            if (selections != null)
                albums = albums.Select(a => selections.TryGetValue(a.Id, out bool value) && value != a.Selected
                    ? a with { Selected = value, Status = null } : a).ToList();
            if (album != null) albums = albums.Select(a => a.Id == album ? a with { Selected = selected, Status = null } : a).ToList();
            if (paused.HasValue && p.Paused != paused.Value || scan || !albums.SequenceEqual(p.Albums))
                return Save(p with { Albums = albums.ToArray(), Paused = paused ?? p.Paused, Scan = p.Scan + (scan ? 1 : 0) });
        }
        else if (!albums.SequenceEqual(p.Albums)) return Save(p with { Albums = albums.ToArray() });
        return p;
    }

    public Phone AlbumResults(Phone p, int revision, Dictionary<string, string> results)
    {
        if (p.Revision != revision) return p;
        var albums = p.Albums.Select(a => a.Selected && results.TryGetValue(a.Id, out var status) && status is { Length: < 80 }
            ? a with { Status = status } : a).ToArray();
        var updated = albums.SequenceEqual(p.Albums) ? p : Save(p with { Albums = albums });
        if (albums.Where(a => a.Selected).All(a => results.ContainsKey(a.Id)))
        {
            Write("DELETE FROM phone_queue WHERE device=$0 AND EXISTS(SELECT 1 FROM phones WHERE id=$0 AND json_extract(config,'$.Revision')=$1)", p.Id, updated.Revision);
            QueueChanged?.Invoke();
        }
        return updated;
    }

    public void AllowReimport(string id) => Write("""
        DELETE FROM phone_deleted WHERE hash IN (SELECT hash FROM phone_sources WHERE device=$0)
        AND hash NOT IN (SELECT sha256 FROM media_items WHERE trashed_at_utc IS NOT NULL)
        """, id);

    static void Check(Phone p, Source f)
    {
        if (p.Paused || p.Revoked || !p.Albums.Any(a => a.Selected && a.Id == f.Album)) throw new UnauthorizedAccessException();
        if (string.IsNullOrEmpty(f.Id) || string.IsNullOrEmpty(f.Name) || f.Name.Length > 255 ||
            f.Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !MediaFormats.IsSupportedMedia(f.Name) ||
            f.Size is <= 0 or > 1L << 40 || f.Modified is < 0 or > 253402300799 ||
            f.Hash != null && (f.Hash.Length != 64 || !f.Hash.All(char.IsAsciiHexDigitLower))) throw new InvalidDataException();
    }

    // One prepared lookup per batch. A metadata hit is only a shortcut for a previously verified source.
    public string[] Compare(Phone p, Source[] files, bool verify)
    {
        using var db = vault.ConnectionFactory.OpenConnection();
        using var cmd = Command(db, """
            SELECT s.hash,s.stamp,CASE WHEN m.sha256=s.hash OR e.image IS NOT NULL THEN m.relative_path ELSE m.live_video_relative_path END,
              m.trashed_at_utc,d.hash,e.image FROM phone_sources s
            LEFT JOIN phone_embedded e ON e.hash=s.hash
            LEFT JOIN media_items m ON m.sha256=s.hash OR m.live_video_sha256=s.hash OR m.id=e.image
            LEFT JOIN phone_deleted d ON d.hash=s.hash
            WHERE s.device=$0 AND s.album=$1 AND s.source=$2 AND s.size=$3 AND s.modified=$4 AND s.name=$5
            """, p.Id, "", "", 0L, 0L, "");
        cmd.Prepare();
        return files.Select(f =>
        {
            try { Check(p, f); } catch (InvalidDataException) { return "unsupported"; }
            if (verify || f.Modified == 0) return "hash";
            cmd.Parameters[1].Value = f.Album;
            cmd.Parameters[2].Value = f.Id;
            cmd.Parameters[3].Value = f.Size;
            cmd.Parameters[4].Value = f.Modified;
            cmd.Parameters[5].Value = f.Name;
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return "hash";
            if (!r.IsDBNull(3) || !r.IsDBNull(4)) return "deleted";
            if (r.IsDBNull(2)) return "hash";
            var info = new FileInfo(vault.Paths.ToFullPath(r.GetString(2)));
            return info.Exists && (!r.IsDBNull(5) || info.Length == f.Size) && info.LastWriteTimeUtc.Ticks == r.GetInt64(1) ? "saved" : "hash";
        }).ToArray();
    }

    public void StartInventory(Phone p)
    {
        Write("DELETE FROM phone_inventory WHERE device=$0",p.Id);
        Interlocked.Increment(ref folderVersion);
    }

    public void TrackInventory(Phone p, Source[] files, string[] states)
    {
        var rows = files.Select((f,i) => new { f.Album, f.Id, pending = states[i] == "saved" ? 0 : 1 });
        Write("""
            INSERT OR REPLACE INTO phone_inventory(device,album,source,pending)
            SELECT $0,json_extract(value,'$.Album'),json_extract(value,'$.Id'),json_extract(value,'$.pending')
            FROM json_each($1)
            """,p.Id,JsonSerializer.Serialize(rows));
        Interlocked.Increment(ref folderVersion);
    }

    public record FolderRemaining(int Count, bool Estimated);
    public Dictionary<string,FolderRemaining> Remaining(Phone p)
    {
        var counts = Query("""
            SELECT album,count(*),sum(pending) FROM phone_inventory WHERE device=$0 GROUP BY album
            """,p.Id).ToDictionary(r=>r[0]);
        var known = Query("""
            SELECT album,count(*) FROM phone_sources s WHERE device=$0
            AND NOT EXISTS(SELECT 1 FROM phone_deleted d WHERE d.hash=s.hash) GROUP BY album
            """,p.Id).ToDictionary(r=>r[0],r=>int.Parse(r[1]));
        return p.Albums.ToDictionary(a=>a.Id,a=>
            counts.TryGetValue(a.Id,out var row) && int.Parse(row[1])==a.Count
                ? new FolderRemaining(int.Parse(row[2]),false)
                : new FolderRemaining(Math.Max(0,a.Count-known.GetValueOrDefault(a.Id)),true));
    }

    string Part(Phone p, Source f) => Path.Combine(staging, p.Id + "-" + f.Hash + ".part");
    void Record(Phone p, Source f, string path)
    {
        Write("""
            INSERT OR REPLACE INTO phone_sources VALUES($0,$1,$2,$3,$4,$5,$6,$7,datetime('now','localtime'))
            ; UPDATE phone_inventory SET pending=0 WHERE device=$0 AND album=$1 AND source=$2
            """, p.Id, f.Album, f.Id, f.Name, f.Size, f.Modified, f.Hash, File.GetLastWriteTimeUtc(path).Ticks);
        Interlocked.Increment(ref folderVersion);
    }

    public async Task<Plan> Begin(Phone p, Source f, CancellationToken ct = default)
    {
        Check(p, f);
        if (f.Hash == null) throw new InvalidDataException();
        if (Query("SELECT 1 FROM phone_deleted WHERE hash=$0", f.Hash).Count > 0) return new("deleted");
        var embedded = Query("SELECT relative_path,sha256 FROM phone_embedded e JOIN media_items m ON m.id=e.image WHERE e.hash=$0 AND trashed_at_utc IS NULL", f.Hash).FirstOrDefault();
        if (embedded != null)
        {
            string image = vault.Paths.ToFullPath(embedded[0]);
            if (File.Exists(image) && await Sha256Hasher.ComputeFileHashAsync(image, ct) == embedded[1] &&
                MotionPhotoExtractor.ComputeEmbeddedMp4Sha256(image) == f.Hash)
            {
                Record(p, f, image);
                return new("saved");
            }
            Write("DELETE FROM phone_embedded WHERE hash=$0", f.Hash);
        }
        var old = Existing(f.Hash);
        if (old != null)
        {
            if (old[1] != "") return new("deleted");
            var path = vault.Paths.ToFullPath(old[0]);
            if (File.Exists(path) && new FileInfo(path).Length == f.Size && await Sha256Hasher.ComputeFileHashAsync(path, ct) == f.Hash)
            {
                Record(p, f, path);
                return new("saved");
            }
        }
        var part = new FileInfo(Part(p, f));
        long offset = part.Exists ? part.Length : 0;
        if (offset > f.Size) throw new InvalidDataException();
        if (!vault.ImportService.CheckAvailableDiskSpace(f.Size - offset).HasEnoughSpace) throw new IOException("Không đủ dung lượng");
        if (offset == f.Size) return await Commit(p, f, ct);
        return new("send", offset);
    }

    string[]? Existing(string hash) => Query("""
        SELECT CASE WHEN sha256=$0 THEN relative_path ELSE live_video_relative_path END,trashed_at_utc
        FROM media_items WHERE sha256=$0 OR live_video_sha256=$0 ORDER BY trashed_at_utc IS NULL DESC LIMIT 1
        """, hash).FirstOrDefault();

    public async Task<Plan> Append(Phone p, Source f, long offset, ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        Check(p, f);
        if (f.Hash == null || data.Length is 0 or > 4194304 || offset < 0 || offset > f.Size - data.Length) throw new InvalidDataException();
        if (!vault.ImportService.CheckAvailableDiskSpace(f.Size - offset).HasEnoughSpace) throw new IOException("Không đủ dung lượng");
        using (var file = new FileStream(Part(p, f), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
        {
            if (file.Length != offset) throw new InvalidDataException();
            file.Position = offset;
            await file.WriteAsync(data, ct);
            file.Flush(true);
        }
        return offset + data.Length == f.Size ? await Commit(p, f, ct) : new("send", offset + data.Length);
    }

    async Task<Plan> Commit(Phone p, Source f, CancellationToken ct)
    {
        var temp = Part(p, f);
        if (new FileInfo(temp).Length != f.Size || await Sha256Hasher.ComputeFileHashAsync(temp, ct) != f.Hash)
        {
            File.Delete(temp);
            throw new InvalidDataException("SHA-256 không khớp");
        }
        var old = Existing(f.Hash!);
        if (old?[1] is { Length: > 0 } || Query("SELECT 1 FROM phone_deleted WHERE hash=$0", f.Hash!).Count > 0)
            return new("deleted");
        string path;
        if (old != null)
        {
            path = vault.Paths.ToFullPath(old[0]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path) && await Sha256Hasher.ComputeFileHashAsync(path, ct) == f.Hash) File.Delete(temp);
            else if (File.Exists(path))
            {
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
                try { File.Replace(temp, path, Path.Combine(staging, Guid.NewGuid() + ".damaged")); }
                finally { vault.ImportService.ApplyReadOnlyProtectionIfEnabled(path); }
            }
            else File.Move(temp, path);
        }
        else
        {
            var kind = MediaFormats.DetectKind(f.Name)!.Value;
            var ext = Path.GetExtension(f.Name).ToLowerInvariant();
            var meta = await vault.MediaInspector.InspectAsync(temp, kind, f.Name, ct);
            var modified = DateTimeOffset.FromUnixTimeSeconds(f.Modified).UtcDateTime;
            var taken = meta.DateTakenUtc ?? modified;
            string rel = VaultPaths.GetQuarterRelativeFolder(taken) + "/" + VaultImportService.BuildVaultFileName(taken, f.Hash!, ext);
            path = vault.Paths.ToFullPath(rel);
            if (File.Exists(path))
            {
                rel = rel[..^ext.Length] + "_" + Guid.NewGuid().ToString("N") + ext;
                path = vault.Paths.ToFullPath(rel);
            }
            var item = new MediaItem
            {
                Sha256 = f.Hash!,
                RelativePath = rel,
                OriginalFileName = f.Name,
                Extension = ext,
                FileSize = f.Size,
                LivePairKey = PairKey(p, f),
                MediaType = meta.IsLivePhoto ? MediaKind.LivePhoto : kind,
                Width = meta.Width,
                Height = meta.Height,
                Orientation = meta.Orientation,
                DurationMs = meta.DurationMs,
                DateTakenUtc = taken,
                DateTakenSource = meta.DateTakenUtc == null ? "file_mtime" : meta.DateTakenSource,
                CameraMake = meta.CameraMake,
                CameraModel = meta.CameraModel,
                Latitude = meta.Latitude,
                Longitude = meta.Longitude,
                SourceModifiedAtUtc = modified,
                ImportedAtUtc = DateTime.UtcNow,
                TakeoutMatchKey = TakeoutMetadataParser.ComputeMatchKey(f.Name),
                WaitingTakeoutMetadata = true
            };
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            ct.ThrowIfCancellationRequested();
            Write("INSERT OR REPLACE INTO phone_moves VALUES($0,$1,$2)", f.Hash, rel, JsonSerializer.Serialize(item));
            File.Move(temp, path);
            FinishMove(item);
        }
        vault.ImportService.ApplyReadOnlyProtectionIfEnabled(path);
        Record(p, f, path);
        await PairLivePhoto(p, f, ct);
        Changed?.Invoke();
        return new("saved");
    }

    static string PairKey(Phone p, Source f) => "phone:" + Digest(p.Id + "\n" + f.Album + "\n" + VaultImportService.ComputeLivePairKey(f.Name));

    async Task PairLivePhoto(Phone p, Source f, CancellationToken ct)
    {
        string key = PairKey(p, f);
        var images = vault.Repository.FindPairingCandidateImages(key);
        var videos = vault.Repository.FindPairingCandidateShortVideos(key);
        if (images.Count != 1 || videos.Count != 1) return;
        var img = images[0];
        var vid = videos[0];
        var photo = vault.Paths.ToFullPath(img.RelativePath);
        var video = vault.Paths.ToFullPath(vid.RelativePath);
        if (!File.Exists(photo) || !File.Exists(video)) return;
        var embedded = MotionPhotoExtractor.ComputeEmbeddedMp4Sha256(photo);
        if (embedded != null && embedded != vid.Sha256) return;
        if (embedded == null && (img.MediaType == MediaKind.LivePhoto || vid.DurationMs is not (> 0 and <= 6500) ||
            !string.Equals(Path.GetFileNameWithoutExtension(img.OriginalFileName), Path.GetFileNameWithoutExtension(vid.OriginalFileName), StringComparison.OrdinalIgnoreCase) ||
            Math.Abs((img.DateTakenUtc!.Value - vid.DateTakenUtc!.Value).TotalSeconds) > 10)) return;
        if (await Sha256Hasher.ComputeFileHashAsync(photo, ct) != img.Sha256 ||
           await Sha256Hasher.ComputeFileHashAsync(video, ct) != vid.Sha256) return;
        // Keep a separate companion in its original managed location. Only an identical embedded stream can replace it.
        vault.ConnectionFactory.ExecuteWriteTransaction((db, tx) =>
        {
            using var cmd = Command(db, """
                UPDATE media_items SET media_type=2,live_video_relative_path=$1,live_video_sha256=$2,
                    live_video_file_size=$3,duration_ms=$4 WHERE id=$0 AND trashed_at_utc IS NULL AND live_video_relative_path IS NULL
                """, img.Id, embedded == null ? vid.RelativePath : null, embedded == null ? vid.Sha256 : null, embedded == null ? vid.FileSize : null, vid.DurationMs);
            cmd.Transaction = tx;
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException();
            if (embedded != null)
            {
                using var alias = Command(db, """
                    INSERT OR REPLACE INTO phone_embedded VALUES($0,$1);
                    UPDATE phone_sources SET stamp=$2 WHERE hash=$0
                    """, vid.Sha256, img.Id, File.GetLastWriteTimeUtc(photo).Ticks);
                alias.Transaction = tx;
                alias.ExecuteNonQuery();
            }
            using var del = Command(db, "DELETE FROM media_items WHERE id=$0 AND trashed_at_utc IS NULL", vid.Id);
            del.Transaction = tx;
            if (del.ExecuteNonQuery() != 1) throw new InvalidOperationException();
        });
        if (embedded != null)
        {
            File.SetAttributes(video, File.GetAttributes(video) & ~FileAttributes.ReadOnly);
            File.Delete(video);
        }
        if (vid.ThumbnailRelativePath != null && vault.Repository.CountMediaUsingThumbnail(vid.ThumbnailRelativePath) == 0)
            File.Delete(vault.Paths.ToFullPath(vid.ThumbnailRelativePath));
    }

    void FinishMove(MediaItem item)
    {
        if (!vault.Repository.MediaExistsByRelativePath(item.RelativePath))
        {
            var id = vault.Repository.InsertMedia(item);
            Write("INSERT OR IGNORE INTO phone_thumbs VALUES($0)", id);
        }
        Write("DELETE FROM phone_moves WHERE hash=$0", item.Sha256);
    }

    public async Task<bool> Thumbnail(CancellationToken ct)
    {
        var row = Query("SELECT id FROM phone_thumbs LIMIT 1").FirstOrDefault();
        if (row == null) return false;
        var id = long.Parse(row[0]);
        var item = vault.Repository.GetMediaById(id);
        if (item != null)
        {
            string? thumb = await vault.Thumbnails.GenerateThumbnailAsync(vault.Paths.ToFullPath(item.RelativePath),
                item.Sha256, item.MediaType == MediaKind.Video ? MediaKind.Video : MediaKind.Image, ct);
            Write("UPDATE media_items SET thumbnail_relative_path=$1 WHERE id=$0", id, thumb);
        }
        Write("DELETE FROM phone_thumbs WHERE id=$0", id);
        Changed?.Invoke();
        return true;
    }
}
