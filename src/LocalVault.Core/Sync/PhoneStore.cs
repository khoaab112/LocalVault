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
public record Plan(string State, long Offset = 0)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public bool AlreadyStored { get; init; }
}
public record PhoneJob(Phone Device, bool Pending);

/// Calls are serialized by the host. Remote names are metadata only.
public sealed partial class PhoneStore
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
            CREATE TABLE IF NOT EXISTS phone_usb_bindings(
              device TEXT PRIMARY KEY, locator_hash TEXT NOT NULL UNIQUE, installation TEXT NOT NULL,
              public_key_digest TEXT NOT NULL, enabled INTEGER NOT NULL DEFAULT 1,
              FOREIGN KEY(device) REFERENCES phones(id));
            CREATE TABLE IF NOT EXISTS phone_usb_control_state(
              device TEXT PRIMARY KEY, installation TEXT NOT NULL, seq INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS phone_usb_requests(
              device TEXT PRIMARY KEY, installation TEXT NOT NULL, seq INTEGER NOT NULL, digest TEXT NOT NULL);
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
            CREATE INDEX IF NOT EXISTS idx_phone_events_device ON phone_events(device);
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
        // Tự động thu gọn bảng phone_events cũ (nếu đã tích lũy lớn trên kho thực tế) nhưng bảo toàn 100% mốc vòng đời USB/ghép nối
        Write($"""
            DELETE FROM phone_events
            WHERE message NOT IN ({LifecycleEventMessagesSql})
              AND rowid NOT IN (
                  SELECT rowid FROM (
                      SELECT rowid, ROW_NUMBER() OVER (PARTITION BY device ORDER BY rowid DESC) AS rn
                      FROM phone_events
                      WHERE message NOT IN ({LifecycleEventMessagesSql})
                  ) WHERE rn <= {MaxStatusEventsPerDevice}
              );
            """);
        foreach (var row in Query("SELECT hash,target,item FROM phone_moves"))
        {
            var item = JsonSerializer.Deserialize<MediaItem>(row[2])!;
            var path = vault.Paths.ToFullPath(row[1]);
            if (File.Exists(path) && Sha256Hasher.ComputeFileHashAsync(path).GetAwaiter().GetResult() == row[0])
                FinishMove(item);
        }
        InitDownloadSchema();
        InitBrowseSchema();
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
        SELECT p.config, q.device, p.token IS NOT NULL FROM phones p LEFT JOIN phone_queue q ON q.device=p.id
        LEFT JOIN phone_usb_bindings u ON u.device=p.id
        WHERE p.token IS NOT NULL OR u.enabled=1 ORDER BY p.rowid
        """).Select(row => {
            var phone = JsonSerializer.Deserialize<Phone>(row[0])!;
            return new PhoneJob(phone, row[2] == "1" && (row[1].Length != 0 || phone.Albums.Any(a => a.Selected && a.Status == null)));
        }).Where(j => !j.Device.Revoked && j.Device.Albums.Any(a => a.Selected)).ToArray();

    public void Enqueue(Phone phone)
    {
        Write("INSERT OR IGNORE INTO phone_queue SELECT id FROM phones WHERE id=$0 AND token IS NOT NULL AND json_extract(config,'$.Revision')=$1", phone.Id, phone.Revision);
        QueueChanged?.Invoke();
    }
    // Keep both transport IDs for Compare, but count a verified file only once.
    const string UniqueSources = """
        (SELECT * FROM phone_sources u WHERE u.source NOT LIKE 'usb:%' OR NOT EXISTS (
            SELECT 1 FROM phone_sources l WHERE l.device=u.device AND l.album=u.album
            AND l.name=u.name AND l.hash=u.hash AND l.source NOT LIKE 'usb:%'))
        """;

    public List<Summary> List() => Query($"""
        SELECT config,count(s.hash),coalesce(sum(s.size),0),max(s.saved),
          (SELECT time||'  '||message FROM phone_events WHERE device=p.id AND error=1 ORDER BY rowid DESC LIMIT 1)
        FROM phones p LEFT JOIN {UniqueSources} s ON p.id=s.device GROUP BY p.id
        """).Select(r => new Summary(JsonSerializer.Deserialize<Phone>(r[0])!, long.Parse(r[1]), long.Parse(r[2]), r[3], r[4])).ToList();
    const int MaxStatusEventsPerDevice = 500;
    const string LifecycleEventMessagesSql = "'USB đã kết nối','USB linked','USB binding restored','Ghép nối mới','Khôi phục thiết bị','Đã quên thiết bị USB'";
    int logPruneCounter;

    public record ActivityEntry(long Id,string Time,string Message,bool Error);
    public ActivityEntry[] Events(string id) => Query("SELECT rowid,time,message,error FROM phone_events WHERE device=$0 ORDER BY rowid DESC",id)
        .Select(r=>new ActivityEntry(long.Parse(r[0]),r[1],r[2],r[3]=="1")).ToArray();
    public void ClearEvents(string id,long through) => Write("DELETE FROM phone_events WHERE device=$0 AND rowid<=$1",id,through);
    public string History(string id) => string.Join("\n", Query("SELECT time,message FROM phone_events WHERE device=$0 ORDER BY rowid DESC LIMIT 30", id)
        .Select(r => r[0] + "  " + r[1]));
    public void Log(string id, string message, bool error = false)
    {
        bool shouldPrune = (Interlocked.Increment(ref logPruneCounter) & 31) == 0;
        if (shouldPrune)
        {
            Write($"""
                INSERT INTO phone_events VALUES($0,datetime('now','localtime'),$1,$2);
                DELETE FROM phone_events
                WHERE device=$0
                  AND message NOT IN ({LifecycleEventMessagesSql})
                  AND rowid <= COALESCE((
                      SELECT rowid FROM phone_events
                      WHERE device=$0 AND message NOT IN ({LifecycleEventMessagesSql})
                      ORDER BY rowid DESC LIMIT 1 OFFSET {MaxStatusEventsPerDevice}
                  ), 0);
                """, id, message, error);
        }
        else
        {
            Write("INSERT INTO phone_events VALUES($0,datetime('now','localtime'),$1,$2)", id, message, error);
        }
    }

    public Phone? FindDevice(string? key) => key == null ? null :
        Query("SELECT config FROM phones WHERE json_extract(config,'$.DeviceKey')=$0", key)
            .Select(r => JsonSerializer.Deserialize<Phone>(r[0])).SingleOrDefault();

    public Phone PairUsb(UsbLinkDescriptor descriptor, string? approvedExistingId = null)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!descriptor.IsValid || !descriptor.SignatureVerified) throw new InvalidDataException("USB descriptor signature is not verified.");
        var phone = FindDevice(descriptor.DeviceKey);
        if (phone is null)
        {
            if (approvedExistingId is not null) throw new InvalidOperationException("The approved profile no longer matches this phone.");
            return CreateUsbProfile(descriptor);
        }
        if (!string.Equals(phone.Id, approvedExistingId, StringComparison.Ordinal))
            throw new InvalidOperationException("This device key already has a profile. Restore it only after explicit user approval.");
        if (phone.Revoked) throw new UnauthorizedAccessException("This device profile has been revoked.");
        var updated = Configure(phone with { Name = descriptor.Name, Model = descriptor.Model },
            descriptor.Catalog, phone.Revision, null, false, null, false);
        return updated;
    }

    public long GetUsbControlSequence(string deviceId, string installation)
    {
        var row = Query("SELECT seq FROM phone_usb_control_state WHERE device=$0 AND installation=$1", deviceId, installation).SingleOrDefault();
        return row is null ? 0 : long.Parse(row[0]);
    }

    public void RecordUsbControlRequest(string deviceId, string installation, long sequence, string digest)
    {
        if (sequence <= 0 || digest.Length != 64 || !digest.All(char.IsAsciiHexDigitLower)) throw new InvalidDataException("USB request metadata is invalid.");
        Write("INSERT INTO phone_usb_requests(device,installation,seq,digest) VALUES($0,$1,$2,$3) ON CONFLICT(device) DO UPDATE SET installation=excluded.installation,seq=excluded.seq,digest=excluded.digest", deviceId, installation, sequence, digest);
    }

    public bool AcknowledgeUsbControl(string deviceId, string installation, long sequence)
    {
        return Query("SELECT 1 FROM phone_usb_control_state WHERE device=$0 AND installation=$1 AND seq=$2", deviceId, installation, sequence).Count != 0;
    }

    public Phone ApplyUsbControl(string deviceId, UsbLinkDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!descriptor.IsValid || !descriptor.SignatureVerified) throw new InvalidDataException("USB descriptor signature is not verified.");
        var phone = FindById(deviceId) ?? throw new UnauthorizedAccessException("Unknown LocalVault profile.");
        var binding = Query("SELECT installation,public_key_digest FROM phone_usb_bindings WHERE device=$0 AND enabled=1", deviceId).SingleOrDefault();
        if (phone.Revoked || phone.DeviceKey != descriptor.DeviceKey || binding is null || binding[0] != descriptor.Installation || binding[1] != descriptor.PublicKeyDigest)
            throw new UnauthorizedAccessException("USB identity is not bound to this profile.");
        if (descriptor.ControlSequence <= GetUsbControlSequence(deviceId, descriptor.Installation)) return phone;
        if (descriptor.BaseRevision.HasValue && !descriptor.CanApply(phone.Revision, GetUsbControlSequence(deviceId, descriptor.Installation)))
            throw new InvalidOperationException("Cấu hình trên PC đã thay đổi. Hãy đồng bộ lại.");
        if (descriptor.Selections?.Keys.Any(id => phone.Albums.All(a => a.Id != id)) == true)
            throw new InvalidOperationException("USB control references an unknown album.");
        vault.ConnectionFactory.ExecuteWriteTransaction((db, transaction) =>
        {
            using var select = Command(db, "SELECT config FROM phones WHERE id=$0", deviceId);
            select.Transaction = transaction;
            var current = JsonSerializer.Deserialize<Phone>((string?)select.ExecuteScalar() ?? throw new UnauthorizedAccessException())!;
            using var boundCmd = Command(db, "SELECT 1 FROM phone_usb_bindings WHERE device=$0 AND enabled=1", deviceId);
            boundCmd.Transaction = transaction;
            if (current.Revision != phone.Revision || current.Revoked || boundCmd.ExecuteScalar() is null)
                throw new InvalidOperationException("USB configuration changed during command processing.");
            var albums = current.Albums.Select(a => descriptor.Selections is not null && descriptor.Selections.TryGetValue(a.Id, out var selected) && selected != a.Selected
                ? a with { Selected = selected, Status = null } : a).ToArray();
            var changed = albums.Where((a, i) => a != current.Albums[i]).Any() || current.Paused != descriptor.Paused;
            var updated = changed || descriptor.ScanRequested
                ? current with { Albums = albums, Paused = descriptor.Paused, Scan = current.Scan + (descriptor.ScanRequested ? 1 : 0), Revision = current.Revision + 1 }
                : current;
            if (updated != current)
            {
                using var update = Command(db, "UPDATE phones SET config=$1 WHERE id=$0 AND json_extract(config,'$.Revision')=$2", deviceId, JsonSerializer.Serialize(updated), current.Revision);
                update.Transaction = transaction;
                if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("USB configuration changed during command processing.");
            }
            using var cmd = Command(db, "INSERT INTO phone_usb_control_state(device,installation,seq) VALUES($0,$1,$2) ON CONFLICT(device) DO UPDATE SET installation=excluded.installation,seq=excluded.seq", deviceId, descriptor.Installation, descriptor.ControlSequence);
            cmd.Transaction = transaction;
            cmd.ExecuteNonQuery();
            phone = updated;
        });
        QueueChanged?.Invoke();
        Changed?.Invoke();
        return phone;
    }

    /// <summary>Refresh only the catalog of a previously bound, non-revoked USB identity.</summary>
    public Phone UpdateUsbCatalog(string deviceId, UsbLinkDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!descriptor.IsValid || !descriptor.SignatureVerified) throw new InvalidDataException("USB descriptor signature is not verified.");
        var phone = FindById(deviceId) ?? throw new UnauthorizedAccessException("Unknown LocalVault profile.");
        var binding = Query("SELECT installation,public_key_digest FROM phone_usb_bindings WHERE device=$0 AND enabled=1", deviceId).SingleOrDefault();
        if (phone.Revoked || phone.DeviceKey != descriptor.DeviceKey || binding is null ||
            binding[0] != descriptor.Installation || binding[1] != descriptor.PublicKeyDigest)
            throw new UnauthorizedAccessException("USB identity is not bound to this profile.");
        var named = phone with { Name = descriptor.Name, Model = descriptor.Model };
        if (named != phone) phone = Save(named);
        return Configure(phone, descriptor.Catalog, phone.Revision, null, false, null, false);
    }

    public bool HasLanProfiles => Query("SELECT 1 FROM phones WHERE token IS NOT NULL LIMIT 1").Count != 0;

    public bool HasLanToken(string deviceId) =>
        Query("SELECT 1 FROM phones WHERE id=$0 AND token IS NOT NULL AND json_extract(config,'$.Revoked')=0", deviceId).Count != 0;

    public bool HasUsbInstallation(string deviceId, string installation) =>
        Query("SELECT 1 FROM phone_usb_bindings WHERE device=$0 AND installation=$1 AND enabled=1", deviceId, installation).Count != 0;

    public bool WasUsbForgotten(string deviceId) =>
        Query("SELECT message FROM phone_events WHERE device=$0 AND message IN ('USB đã kết nối','USB linked','USB binding restored','Ghép nối mới','Khôi phục thiết bị','Đã quên thiết bị USB') ORDER BY rowid DESC LIMIT 1", deviceId)
            .FirstOrDefault()?[0] == "Đã quên thiết bị USB";

    public bool CanAutoRestoreUsb(string deviceId, UsbLinkDescriptor descriptor) =>
        descriptor.SignatureVerified &&
        FindById(deviceId) is { Revoked: false } phone &&
        phone.DeviceKey == descriptor.DeviceKey &&
        !HasUsbInstallation(deviceId, descriptor.Installation) &&
        !WasUsbForgotten(deviceId);

    public void InvalidateLanTokens() => Write("UPDATE phones SET token=NULL WHERE token IS NOT NULL");

    public Phone CreateUsbProfile(UsbLinkDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!descriptor.IsValid || !descriptor.SignatureVerified) throw new InvalidDataException("USB descriptor signature is not verified.");
        if (FindDevice(descriptor.DeviceKey) is not null) throw new InvalidOperationException("This device already has a LocalVault profile.");
        var phone = new Phone(Guid.NewGuid().ToString("N"), descriptor.Name, 1, false, 0,
            descriptor.Catalog.Select(a => a with { Selected = false, Status = null }).ToArray(), false, descriptor.DeviceKey, descriptor.Model);
        vault.ConnectionFactory.ExecuteWrite(db =>
        {
            using var cmd = Command(db, "INSERT INTO phones(id,token,config) VALUES($0,NULL,$1)", phone.Id, JsonSerializer.Serialize(phone));
            cmd.ExecuteNonQuery();
        });
        Log(phone.Id, "USB profile created");
        QueueChanged?.Invoke();
        return phone;
    }

    public Phone BindUsb(string deviceId, string locator, UsbLinkDescriptor descriptor, string approvedFingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(locator);
        ArgumentNullException.ThrowIfNull(descriptor);
        if (!descriptor.IsValid || !descriptor.SignatureVerified || !string.Equals(descriptor.Fingerprint, approvedFingerprint, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("USB fingerprint was not confirmed.");
        var phone = Get(deviceId);
        if (phone.Revoked || phone.DeviceKey != descriptor.DeviceKey)
            throw new UnauthorizedAccessException("USB identity does not match this profile.");
        var locatorHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(locator)));
        var existing = Query("SELECT locator_hash,installation,public_key_digest FROM phone_usb_bindings WHERE device=$0", deviceId).SingleOrDefault();
        if (existing is null && Query("SELECT 1 FROM phone_usb_bindings WHERE locator_hash=$0", locatorHash).Count != 0)
            throw new UnauthorizedAccessException("USB device is already linked to a different profile.");
        if (existing is not null && (existing[0] != locatorHash || existing[1] != descriptor.Installation || existing[2] != descriptor.PublicKeyDigest))
            throw new UnauthorizedAccessException("USB binding changed. Confirm it again before relinking.");
        Write("INSERT INTO phone_usb_bindings(device,locator_hash,installation,public_key_digest,enabled) VALUES($0,$1,$2,$3,1) ON CONFLICT(device) DO UPDATE SET enabled=1",
            deviceId, locatorHash, descriptor.Installation, descriptor.PublicKeyDigest);
        Log(deviceId, "USB linked");
        Changed?.Invoke();
        return phone;
    }

    /// <summary>Replace a lost USB installation binding only after the PC user confirms the new phone fingerprint.</summary>
    public Phone ReplaceUsbBinding(string deviceId, string locator, UsbLinkDescriptor descriptor,
        string expectedOldKeyDigest, string confirmedNewFingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        ArgumentException.ThrowIfNullOrWhiteSpace(locator);
        ArgumentNullException.ThrowIfNull(descriptor);
        var phone = Get(deviceId);
        var current = Query("SELECT locator_hash,installation,public_key_digest FROM phone_usb_bindings WHERE device=$0 AND enabled=1", deviceId).SingleOrDefault()
            ?? throw new InvalidOperationException("There is no active USB binding to restore.");
        if (!descriptor.IsValid || !descriptor.SignatureVerified || phone.Revoked || phone.DeviceKey != descriptor.DeviceKey ||
            !string.Equals(descriptor.Fingerprint, confirmedNewFingerprint, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("USB identity or new fingerprint does not match the approved profile.");
        if (current[0] != Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(locator))))
            throw new UnauthorizedAccessException("USB locator changed. Rebinding to a different port requires a separate confirmation.");
        if (current[1] == descriptor.Installation && current[2] == descriptor.PublicKeyDigest)
            return phone;
        if (!string.Equals(expectedOldKeyDigest, current[2], StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Previous USB identity confirmation is stale.");
        Write("UPDATE phone_usb_bindings SET installation=$1,public_key_digest=$2 WHERE device=$0 AND enabled=1",
            deviceId, descriptor.Installation, descriptor.PublicKeyDigest);
        Log(deviceId, "USB binding restored");
        Changed?.Invoke();
        return phone;
    }

    public bool IsUsbBound(string deviceId) => Query("SELECT 1 FROM phone_usb_bindings u JOIN phones p ON p.id=u.device WHERE u.device=$0 AND u.enabled=1 AND json_extract(p.config,'$.Revoked')=0", deviceId).Count != 0;

    public bool KnowsUsbIdentity(string id,UsbLinkDescriptor d) =>
        d.SignatureVerified && Query("""
            SELECT 1 FROM phone_usb_bindings u JOIN phones p ON p.id=u.device
            WHERE u.device=$0 AND u.installation=$1 AND u.public_key_digest=$2 AND u.enabled=1
            AND json_extract(p.config,'$.Revoked')=0 AND json_extract(p.config,'$.DeviceKey')=$3
            """,id,d.Installation,d.PublicKeyDigest,d.DeviceKey).Count==1;

    public bool MatchesUsbBinding(string id, string locator, UsbLinkDescriptor descriptor) =>
        descriptor.SignatureVerified && Query("""
            SELECT 1 FROM phone_usb_bindings u JOIN phones p ON p.id=u.device
            WHERE u.device=$0 AND u.locator_hash=$1 AND u.installation=$2 AND u.public_key_digest=$3
            AND u.enabled=1 AND json_extract(p.config,'$.Revoked')=0 AND json_extract(p.config,'$.DeviceKey')=$4
            """, id, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(locator))),
            descriptor.Installation, descriptor.PublicKeyDigest, descriptor.DeviceKey).Count == 1;

    public string? ConnectedUsbProfile(string locator) => Query("""
        SELECT u.device FROM phone_usb_bindings u JOIN phones p ON p.id=u.device
        WHERE u.locator_hash=$0 AND u.enabled=1 AND json_extract(p.config,'$.Revoked')=0
        """, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(locator)))).SingleOrDefault()?[0];

    public bool IsUsbLocatorBound(string locator) => Query("SELECT 1 FROM phone_usb_bindings u JOIN phones p ON p.id=u.device WHERE u.locator_hash=$0 AND u.enabled=1 AND json_extract(p.config,'$.Revoked')=0",
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(locator)))).Count != 0;

    // Called only after a fresh signed response, including when a port or installation changed.
    public void RememberUsb(string id, string locator, UsbLinkDescriptor d)
    {
        if (!d.SignatureVerified || d.Phase is not ("ready" or "permission" or "charging") ||
            d.Session == null || d.TargetPc == null || Get(id) is not { Revoked:false } phone ||
            phone.DeviceKey != d.DeviceKey) throw new UnauthorizedAccessException();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(locator)));
        Write("""
            INSERT INTO phone_usb_bindings(device,locator_hash,installation,public_key_digest,enabled)
            VALUES($0,$1,$2,$3,1)
            ON CONFLICT(device) DO UPDATE SET locator_hash=excluded.locator_hash,installation=excluded.installation,
              public_key_digest=excluded.public_key_digest,enabled=1
            """, id,hash,d.Installation,d.PublicKeyDigest);
        Log(id,"USB đã kết nối");
        QueueChanged?.Invoke();
    }

    public void UnlinkUsb(string deviceId)
    {
        Write("DELETE FROM phone_usb_bindings WHERE device=$0", deviceId);
        Log(deviceId, "Đã quên thiết bị USB");
        QueueChanged?.Invoke();
        Changed?.Invoke();
    }

    public string UsbKeyDigest(string deviceId) => Query("SELECT public_key_digest FROM phone_usb_bindings WHERE device=$0 AND enabled=1", deviceId)
        .Select(r => r[0]).SingleOrDefault() ?? throw new InvalidOperationException("No active USB binding.");

    public Phone? FindById(string id) => Query("SELECT config FROM phones WHERE id=$0", id)
        .Select(r => JsonSerializer.Deserialize<Phone>(r[0])).FirstOrDefault();

    public bool HasUsbProfile(string deviceKey) => FindDevice(deviceKey) is not null;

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

    public Phone AllowReimport(string id)
    {
        var phone=Get(id);
        if(phone.Revoked)throw new UnauthorizedAccessException();
        if(!phone.Albums.Any(a=>a.Selected))
            throw new InvalidOperationException("Hãy chọn thư mục chứa tệp cần sao lưu lại.");
        var next=phone with
        {
            Scan=phone.Scan+1, Revision=phone.Revision+1,
            Albums=phone.Albums.Select(a=>a.Selected ? a with { Status=null } : a).ToArray()
        };
        // Publish the scan and lift the deletion block together. Keep trash protected,
        // including live-video companions and clips embedded in a trashed photo.
        vault.ConnectionFactory.ExecuteWriteTransaction((db, tx) =>
        {
            using var update=Command(db,"""
                UPDATE phones SET config=$1 WHERE id=$0 AND json_extract(config,'$.Revision')=$2
                """,id,JsonSerializer.Serialize(next),phone.Revision);
            update.Transaction=tx;
            if(update.ExecuteNonQuery()!=1)throw new InvalidOperationException("Cấu hình vừa thay đổi. Vui lòng thử lại.");
            using var allow=Command(db,"""
                DELETE FROM phone_deleted WHERE hash IN (
                    SELECT s.hash FROM phone_sources s JOIN phones p ON p.id=s.device
                    JOIN json_each(p.config,'$.Albums') a ON json_extract(a.value,'$.Id')=s.album
                    WHERE s.device=$0 AND json_extract(a.value,'$.Selected')=1
                ) AND NOT EXISTS (
                    SELECT 1 FROM media_items m WHERE m.trashed_at_utc IS NOT NULL
                    AND (m.sha256=phone_deleted.hash OR m.live_video_sha256=phone_deleted.hash
                        OR m.id IN (SELECT image FROM phone_embedded WHERE hash=phone_deleted.hash))
                )
                """,id);
            allow.Transaction=tx;
            allow.ExecuteNonQuery();
        });
        Interlocked.Increment(ref folderVersion);
        QueueChanged?.Invoke();
        return next;
    }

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
        // LV-010: Split 3-way OR LEFT JOIN into 3 indexed LEFT JOINs (sha256, live_video_sha256, embedded id)
        using var cmd = Command(db, """
            SELECT s.hash, s.stamp,
              COALESCE(m1.relative_path, m3.relative_path, m2.live_video_relative_path),
              COALESCE(m1.trashed_at_utc, m3.trashed_at_utc, m2.trashed_at_utc),
              d.hash, e.image
            FROM phone_sources s
            LEFT JOIN phone_embedded e ON e.hash=s.hash
            LEFT JOIN media_items m1 ON m1.sha256=s.hash
            LEFT JOIN media_items m2 ON m1.id IS NULL AND m2.live_video_sha256=s.hash
            LEFT JOIN media_items m3 ON m1.id IS NULL AND m2.id IS NULL AND m3.id=e.image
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
        var rows = files.Select((f,i) => new { f.Album, f.Id, pending = (states[i] == "saved" || states[i] == "deleted") ? 0 : 1 });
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
        var known = Query($"""
            SELECT album,count(*) FROM {UniqueSources} s WHERE device=$0 GROUP BY album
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

    void MarkInventoryDone(Phone p, Source f)
    {
        Write("UPDATE phone_inventory SET pending=0 WHERE device=$0 AND album=$1 AND source=$2", p.Id, f.Album, f.Id);
        Interlocked.Increment(ref folderVersion);
    }

    public async Task<Plan> Begin(Phone p, Source f, CancellationToken ct = default, bool skipDiskSpaceCheck = false)
    {
        Check(p, f);
        if (f.Hash == null) throw new InvalidDataException();
        if (Query("SELECT 1 FROM phone_deleted WHERE hash=$0", f.Hash).Count > 0) { MarkInventoryDone(p, f); return new("deleted"); }
        var embedded = Query("SELECT relative_path,sha256 FROM phone_embedded e JOIN media_items m ON m.id=e.image WHERE e.hash=$0 AND trashed_at_utc IS NULL", f.Hash).FirstOrDefault();
        if (embedded != null)
        {
            string image = vault.Paths.ToFullPath(embedded[0]);
            if (File.Exists(image) && await Sha256Hasher.ComputeFileHashAsync(image, ct) == embedded[1] &&
                MotionPhotoExtractor.ComputeEmbeddedMp4Sha256(image) == f.Hash)
            {
                Record(p, f, image);
                return new("saved") { AlreadyStored=true };
            }
            Write("DELETE FROM phone_embedded WHERE hash=$0", f.Hash);
        }
        var old = Existing(f.Hash);
        if (old != null)
        {
            if (old[1] != "") { MarkInventoryDone(p, f); return new("deleted"); }
            var path = vault.Paths.ToFullPath(old[0]);
            var info = new FileInfo(path);
            if (info.Exists && info.Length == f.Size)
            {
                // Fast-path: media/ files are immutable ReadOnly SHA-256-verified copies; avoid re-reading GBs on HDD
                // if the file is still ReadOnly or its LastWriteTimeUtc matches a previously verified phone_sources stamp.
                bool fastVerified = (info.Attributes & FileAttributes.ReadOnly) != 0
                    || Query("SELECT 1 FROM phone_sources WHERE hash=$0 AND stamp=$1 LIMIT 1", f.Hash, info.LastWriteTimeUtc.Ticks).Count > 0;
                if (fastVerified || await Sha256Hasher.ComputeFileHashAsync(path, ct) == f.Hash)
                {
                    Record(p, f, path);
                    return new("saved") { AlreadyStored=true };
                }
            }
        }
        var part = new FileInfo(Part(p, f));
        long offset = part.Exists ? part.Length : 0;
        if (offset > f.Size) throw new InvalidDataException();
        if (!skipDiskSpaceCheck && !vault.ImportService.CheckAvailableDiskSpace(f.Size - offset).HasEnoughSpace) throw new IOException("Không đủ dung lượng");
        if (offset == f.Size) return await Commit(p, f, ct);
        return new("send", offset);
    }

    /// <summary>Imports a read-only USB stream through the same verified staging and deduplication path as LAN uploads.</summary>
    public async Task<Plan> ImportUsbStream(Phone p, Source metadata, Stream source, CancellationToken ct = default,
        Action<long>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (!source.CanRead || metadata.Size is <= 0 or > 1L << 40) throw new InvalidDataException("USB source is not readable or has an invalid size.");
        Check(p, metadata with { Hash = new string('0', 64) });
        var spoolDirectory = Path.Combine(staging, "usb-read");
        Directory.CreateDirectory(spoolDirectory);
        var spool = Path.Combine(spoolDirectory, Guid.NewGuid().ToString("N") + ".part");
        try
        {
            if (!vault.ImportService.CheckAvailableDiskSpace(metadata.Size).HasEnoughSpace) throw new IOException("Không đủ dung lượng");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var output = new FileStream(spool, FileMode.CreateNew, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var buffer = new byte[256 * 1024];
                long total = 0;
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int read = await source.ReadAsync(buffer, ct);
                    if (read == 0) break;
                    total = checked(total + read);
                    if (total > metadata.Size) throw new IOException("USB source exceeded its declared size.");
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read), ct);
                    progress?.Invoke(total);
                }
                if (total != metadata.Size) throw new EndOfStreamException("USB source ended before the declared size.");
                await output.FlushAsync(ct);
                output.Flush(true);
            }
            var verified = metadata with { Hash = Convert.ToHexStringLower(hash.GetHashAndReset()) };
            var plan = await Begin(p, verified, ct, skipDiskSpaceCheck: true);
            if (plan.State != "send") return plan;
            // LV-018: spool is already completely written, SHA-256 verified and fsynced on the same volume as staging/phone.
            // Move atomically instead of re-copying in 1 MB chunks with per-chunk Flush(true).
            File.Move(spool, Part(p, verified), overwrite: true);
            return await Commit(p, verified, ct);
        }
        finally
        {
            try { if (File.Exists(spool)) File.Delete(spool); } catch (IOException) { }
        }
    }

    public async Task<Plan> ImportUsbFile(Phone p, string album, string name, long size, long modified,
        Stream source, CancellationToken ct = default, Action<long>? progress = null) =>
        await ImportUsbStream(p, new Source("usb-demo:" + Guid.NewGuid().ToString("N"), album, name, size, modified), source, ct, progress);

    string[]? Existing(string hash) => Query("""
        SELECT CASE WHEN sha256=$0 THEN relative_path ELSE live_video_relative_path END,trashed_at_utc
        FROM media_items WHERE sha256=$0 OR live_video_sha256=$0 ORDER BY trashed_at_utc IS NULL DESC LIMIT 1
        """, hash).FirstOrDefault();

    long lastSpaceCheckTick;
    long lastFreeSpaceBytes;
    bool HasEnoughDiskSpaceCached(long needed)
    {
        long now = Environment.TickCount64;
        if (now - Volatile.Read(ref lastSpaceCheckTick) < 2000 && Volatile.Read(ref lastFreeSpaceBytes) >= needed + 50L * 1024 * 1024)
            return true;
        var res = vault.ImportService.CheckAvailableDiskSpace(needed);
        if (res.HasEnoughSpace)
        {
            Volatile.Write(ref lastFreeSpaceBytes, res.FreeBytes);
            Volatile.Write(ref lastSpaceCheckTick, now);
        }
        return res.HasEnoughSpace;
    }

    public async Task<Plan> Append(Phone p, Source f, long offset, ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        Check(p, f);
        if (f.Hash == null || data.Length is 0 or > 8388608 || offset < 0 || offset > f.Size - data.Length) throw new InvalidDataException();
        if (!HasEnoughDiskSpaceCached(f.Size - offset)) throw new IOException("Không đủ dung lượng");
        bool isFinal = offset + data.Length == f.Size;
        using (var file = new FileStream(Part(p, f), FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (file.Length != offset) throw new InvalidDataException();
            file.Position = offset;
            await file.WriteAsync(data, ct);
            if (isFinal) file.Flush(true);
        }
        return isFinal ? await Commit(p, f, ct) : new("send", offset + data.Length);
    }

    public async Task<Plan> UploadSingleShot(Phone p, Source f, ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        Check(p, f);
        if (f.Hash == null || data.Length != f.Size || f.Size is <= 0 or > 4194304) throw new InvalidDataException();
        var plan = await Begin(p, f, ct);
        if (plan.State != "send") return plan;
        var temp = Part(p, f);
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 256 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            await file.WriteAsync(data, ct);
            file.Flush(true);
        }
        return await Commit(p, f, ct);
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
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { }
            MarkInventoryDone(p, f);
            return new("deleted");
        }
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
