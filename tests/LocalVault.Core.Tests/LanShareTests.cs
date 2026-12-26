using System.Security.Cryptography;
using LocalVault.Core.Models;
using LocalVault.Core.Sync;

namespace LocalVault.Core.Tests;

public sealed class LanShareTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Environment.GetEnvironmentVariable("LOCALVAULT_TEST_ROOT") ?? Path.GetTempPath(),
        "vault-lan-share-" + Guid.NewGuid().ToString("N"));
    private readonly VaultSession _vault;

    public LanShareTests()
    {
        _vault = VaultSession.Open(_root);
    }

    public void Dispose()
    {
        _vault.Dispose();
        if (Directory.Exists(_root))
        {
            foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
    }

    private MediaItem AddMedia(string name, byte[] bytes, bool locked = false, bool trashed = false)
    {
        string sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string rel = $"media/2026/Q4/{sha[..10]}_{name}";
        string full = _vault.Paths.ToFullPath(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);

        var item = new MediaItem
        {
            Sha256 = sha,
            RelativePath = rel,
            OriginalFileName = name,
            Extension = Path.GetExtension(name).ToLowerInvariant(),
            FileSize = bytes.Length,
            MediaType = MediaKind.Image,
            DateTakenUtc = DateTime.UtcNow,
            ImportedAtUtc = DateTime.UtcNow,
            IsLocked = locked,
            TrashedAtUtc = trashed ? DateTime.UtcNow : null
        };
        item.Id = _vault.Repository.InsertMedia(item);
        return item;
    }

    private long CreateAlbum(string name, bool locked = false)
    {
        return _vault.ConnectionFactory.ExecuteWrite(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO albums(name, created_at_utc, is_locked) VALUES($n, datetime('now'), $l); SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$l", locked ? 1 : 0);
            return Convert.ToInt64(cmd.ExecuteScalar());
        });
    }

    private void AddToAlbum(long albumId, long mediaId)
    {
        _vault.ConnectionFactory.ExecuteWrite(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO album_media(album_id, media_id, added_at_utc) VALUES($a, $m, datetime('now'));";
            cmd.Parameters.AddWithValue("$a", albumId);
            cmd.Parameters.AddWithValue("$m", mediaId);
            cmd.ExecuteNonQuery();
        });
    }

    [Fact]
    public void LV001_SqliteConnection_UsesFullSyncAndZeroMmapForUsbSafety()
    {
        using var conn = _vault.ConnectionFactory.OpenConnection();
        using var syncCmd = conn.CreateCommand();
        syncCmd.CommandText = "PRAGMA synchronous;";
        long syncVal = Convert.ToInt64(syncCmd.ExecuteScalar());
        Assert.Equal(2L, syncVal); // 2 = FULL

        using var mmapCmd = conn.CreateCommand();
        mmapCmd.CommandText = "PRAGMA mmap_size;";
        long mmapVal = Convert.ToInt64(mmapCmd.ExecuteScalar());
        Assert.Equal(0L, mmapVal);
    }

    [Fact]
    public void CreateShare_BlocksLockedAlbum_AndStrictlyScopesNormalAlbumMedia()
    {
        long normalAlbum = CreateAlbum("Da Lat Trip");
        long otherAlbum = CreateAlbum("Other Album");
        long lockedAlbum = CreateAlbum("Secret Album", locked: true);

        var okImg = AddMedia("ok.jpg", [1, 2, 3, 4]);
        var otherImg = AddMedia("other.jpg", [5, 6, 7, 8]);
        var lockedImg = AddMedia("locked.jpg", [9, 10, 11, 12], locked: true);
        var trashedImg = AddMedia("trashed.jpg", [13, 14, 15, 16], trashed: true);

        AddToAlbum(normalAlbum, okImg.Id);
        AddToAlbum(normalAlbum, lockedImg.Id); // Even if linked, must never leak!
        AddToAlbum(normalAlbum, trashedImg.Id);
        AddToAlbum(otherAlbum, otherImg.Id);

        var svc = new LanShareService(_vault);

        Assert.Throws<UnauthorizedAccessException>(() => svc.CreateOrGetShare(lockedAlbum, TimeSpan.FromMinutes(15)));

        var session = svc.CreateOrGetShare(normalAlbum, TimeSpan.FromMinutes(30));
        Assert.Equal(6, session.Pin.Length);
        Assert.All(session.Pin, c => Assert.True(char.IsAsciiDigit(c)));
        Assert.Equal(1, session.MediaCount);

        var items = svc.GetAlbumItems(session.Token);
        var single = Assert.Single(items);
        Assert.Equal(okImg.Id, single.Id);

        Assert.NotNull(svc.AuthorizeMedia(session.Token, okImg.Id));
        Assert.Null(svc.AuthorizeMedia(session.Token, otherImg.Id));
        Assert.Null(svc.AuthorizeMedia(session.Token, lockedImg.Id));
        Assert.Null(svc.AuthorizeMedia(session.Token, trashedImg.Id));
    }

    [Fact]
    public void PinVerification_EnforcesRateLimit_AndExpiryAndRevokeInvalidateAccess()
    {
        long album = CreateAlbum("Family 2026");
        var img = AddMedia("fam.jpg", [21, 22, 23, 24]);
        AddToAlbum(album, img.Id);

        DateTime clock = new(2026, 12, 26, 8, 0, 0, DateTimeKind.Utc);
        var svc = new LanShareService(_vault, () => clock);

        var session = svc.CreateOrGetShare(album, TimeSpan.FromMinutes(15));
        string wrongPin = session.Pin == "000000" ? "111111" : "000000";

        // 4 wrong attempts -> not yet locked out
        for (int i = 1; i < LanShareService.MaxPinAttempts; i++)
        {
            var r = svc.VerifyPin(session.Token, wrongPin, "192.168.1.50");
            Assert.False(r.Success);
            Assert.False(r.RateLimited);
            Assert.Equal(LanShareService.MaxPinAttempts - i, r.RemainingAttempts);
        }

        // 5th wrong attempt -> triggers lockout
        var lockedOut = svc.VerifyPin(session.Token, wrongPin, "192.168.1.50");
        Assert.False(lockedOut.Success);
        Assert.True(lockedOut.RateLimited);

        // Even correct PIN from locked-out IP is rejected during lockout window
        var blockedGood = svc.VerifyPin(session.Token, session.Pin, "192.168.1.50");
        Assert.False(blockedGood.Success);
        Assert.True(blockedGood.RateLimited);

        // Different IP succeeds immediately and records device/browser info
        var ok = svc.VerifyPin(session.Token, session.Pin, "::ffff:192.168.1.60",
            "Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.0 Mobile/15E148 Safari/604.1");
        Assert.True(ok.Success);
        Assert.NotNull(ok.CookieValue);
        Assert.True(svc.ValidateCookie(session.Token, ok.CookieValue));

        var infoWithClient = svc.GetActiveShare(session.Token)!;
        var client = Assert.Single(infoWithClient.Clients);
        Assert.Equal("192.168.1.60", client.Ip);
        Assert.Equal("iPhone", client.DeviceLabel);
        Assert.Equal("Safari", client.BrowserLabel);

        // Extend by +15 min, then advance past expiry
        var extended = svc.ExtendShare(session.Token, TimeSpan.FromMinutes(15));
        Assert.NotNull(extended);
        clock = clock.AddMinutes(31);
        Assert.Null(svc.GetActiveShare(session.Token));
        Assert.False(svc.ValidateCookie(session.Token, ok.CookieValue));
        Assert.Throws<UnauthorizedAccessException>(() => svc.GetAlbumItems(session.Token));

        // Create a fresh share and revoke immediately
        var session2 = svc.CreateOrGetShare(album, TimeSpan.FromMinutes(15));
        var ok2 = svc.VerifyPin(session2.Token, session2.Pin, "192.168.1.60");
        Assert.True(svc.ValidateCookie(session2.Token, ok2.CookieValue));
        Assert.True(svc.Revoke(session2.Token));
        Assert.False(svc.ValidateCookie(session2.Token, ok2.CookieValue));
        Assert.False(svc.HasActiveShares);
    }

    [Fact]
    public void CustomShare_AndAddMediaToExistingShare_BlockLockedAndTrashed()
    {
        var m1 = AddMedia("p1.jpg", [31, 32, 33]);
        var m2 = AddMedia("p2.jpg", [34, 35, 36]);
        var locked = AddMedia("sec.jpg", [37, 38, 39], locked: true);
        var trashed = AddMedia("del.jpg", [40, 41, 42], trashed: true);

        var svc = new LanShareService(_vault);
        var custom = svc.CreateCustomShare("Quick 1", [m1.Id, locked.Id, trashed.Id], TimeSpan.FromMinutes(20));
        Assert.Equal(1, custom.MediaCount);
        Assert.NotNull(svc.AuthorizeMedia(custom.Token, m1.Id));
        Assert.Null(svc.AuthorizeMedia(custom.Token, locked.Id));
        Assert.Null(svc.AuthorizeMedia(custom.Token, trashed.Id));

        int added = svc.AddMediaToShare(custom.Token, [m1.Id, m2.Id, locked.Id]);
        Assert.Equal(1, added);
        Assert.Equal(2, svc.GetAlbumItems(custom.Token).Length);
        Assert.NotNull(svc.AuthorizeMedia(custom.Token, m2.Id));
    }
}
