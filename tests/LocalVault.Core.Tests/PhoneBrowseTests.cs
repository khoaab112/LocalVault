using System.Security.Cryptography;
using LocalVault.Core.Models;
using LocalVault.Core.Sync;

namespace LocalVault.Core.Tests;

public sealed class PhoneBrowseTests : IDisposable
{
    readonly string path = Path.Combine(
        Environment.GetEnvironmentVariable("LOCALVAULT_TEST_ROOT") ?? Path.GetTempPath(),
        "vault-phone-browse-" + Guid.NewGuid());
    readonly VaultSession vault;
    readonly PhoneStore store;

    public PhoneBrowseTests()
    {
        vault = VaultSession.Open(path);
        store = new PhoneStore(vault);
    }

    public void Dispose()
    {
        vault.Dispose();
        if (Directory.Exists(path))
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(path, true);
        }
    }

    Phone PairPhone(string name, string deviceKey)
    {
        string token = store.Pair(name, null, deviceKey, "TestModel");
        return store.Authenticate(token)!;
    }

    MediaItem AddMedia(
        string fileName,
        byte[] bytes,
        DateTime dateTakenUtc,
        MediaKind kind = MediaKind.Image,
        bool favorite = false,
        bool locked = false,
        bool trashed = false,
        string? takeoutJson = null)
    {
        string sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string rel = $"2026/Q4/{sha[..10]}_{fileName}";
        string full = vault.Paths.ToFullPath(rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);

        var item = new MediaItem
        {
            Sha256 = sha,
            RelativePath = rel,
            OriginalFileName = fileName,
            Extension = Path.GetExtension(fileName).ToLowerInvariant(),
            FileSize = bytes.Length,
            MediaType = kind,
            DurationMs = kind == MediaKind.Video ? 12500 : null,
            DateTakenUtc = dateTakenUtc,
            ImportedAtUtc = dateTakenUtc,
            IsFavorite = favorite,
            IsLocked = locked,
            TrashedAtUtc = trashed ? DateTime.UtcNow : null,
            RawTakeoutJson = takeoutJson
        };
        item.Id = vault.Repository.InsertMedia(item);
        return item;
    }

    long CreateAlbum(string name, bool locked = false)
    {
        return vault.ConnectionFactory.ExecuteWrite(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT INTO albums(name, created_at_utc, is_locked) VALUES($n, datetime('now'), $l); SELECT last_insert_rowid();";
            cmd.Parameters.AddWithValue("$n", name);
            cmd.Parameters.AddWithValue("$l", locked ? 1 : 0);
            return Convert.ToInt64(cmd.ExecuteScalar());
        });
    }

    void AddToAlbum(long albumId, long mediaId)
    {
        vault.ConnectionFactory.ExecuteWrite(db =>
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO album_media(album_id, media_id, added_at_utc) VALUES($a, $m, datetime('now'));";
            cmd.Parameters.AddWithValue("$a", albumId);
            cmd.Parameters.AddWithValue("$m", mediaId);
            cmd.ExecuteNonQuery();
        });
    }

    [Fact]
    public void BrowsePermission_DefaultsToNone_AndAllModeBlocksLockedAndTrashed()
    {
        var phone = PairPhone("Xiaomi 14", new string('a', 64));
        var img = AddMedia("hello.jpg", [1, 2, 3, 4], DateTime.UtcNow);
        var lockedImg = AddMedia("secret.jpg", [5, 6, 7, 8], DateTime.UtcNow, locked: true);
        var trashedImg = AddMedia("trash.jpg", [9, 10, 11, 12], DateTime.UtcNow, trashed: true);

        // LV-005: Default is fail-closed ("none")
        var perm = store.GetBrowsePermission(phone.Id);
        Assert.False(perm.Enabled);
        Assert.Equal("none", perm.Mode);
        Assert.Throws<UnauthorizedAccessException>(() => store.BrowseAlbums(phone));
        Assert.Throws<UnauthorizedAccessException>(() => store.BrowseExplore(phone));
        Assert.Throws<UnauthorizedAccessException>(() => store.BrowseMedia(phone, new BrowseMediaQuery()));
        Assert.Throws<UnauthorizedAccessException>(() => store.AuthorizeBrowseMedia(phone, img.Id));
        Assert.Throws<UnauthorizedAccessException>(() => store.CreateOrMergeBrowseDownloadJob(phone, [img.Id]));

        // Enabling "all" allows normal media, but MUST still block Locked & Trashed items
        store.SetBrowsePermission(phone.Id, "all");
        Assert.Equal(1, store.BrowseMedia(phone, new BrowseMediaQuery()).TotalCount);
        Assert.NotNull(store.AuthorizeBrowseMedia(phone, img.Id));
        Assert.False(store.IsMediaAuthorizedForBrowse(phone, lockedImg.Id));
        Assert.False(store.IsMediaAuthorizedForBrowse(phone, trashedImg.Id));
        Assert.Throws<UnauthorizedAccessException>(() => store.AuthorizeBrowseMedia(phone, lockedImg.Id));
        Assert.Throws<UnauthorizedAccessException>(() => store.AuthorizeBrowseMedia(phone, trashedImg.Id));

        store.SetBrowsePermission(phone.Id, "none");
        var disabled = store.GetBrowsePermission(phone.Id);
        Assert.False(disabled.Enabled);
        Assert.Equal("none", disabled.Mode);
    }

    [Fact]
    public void LargeVault_PaginationSearchFilters_IncludeTakeout_ExcludeLockedAndTrash()
    {
        var phone = PairPhone("Pixel 9", new string('b', 64));
        long albTravel = CreateAlbum("Da Nang 2026");
        long albFamily = CreateAlbum("Family Takeout");
        long albLocked = CreateAlbum("Private Vault", locked: true);

        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var expectedNormalIds = new List<long>();

        // 240 normal items: mix of Takeout, videos, favorites, multiple albums
        for (int i = 0; i < 240; i++)
        {
            bool isVid = i % 6 == 0;
            bool isFav = i % 10 == 0;
            bool isTakeout = i % 3 == 0;
            var dt = baseTime.AddMinutes(i);
            byte[] data = BitConverter.GetBytes(i + 10000).Concat([(byte)(i & 0xFF)]).ToArray();
            string fname = isVid ? $"VID_{i:D4}.mp4" : (isTakeout ? $"TAKEOUT_{i:D4}.jpg" : $"IMG_{i:D4}.jpg");
            var m = AddMedia(fname, data, dt,
                kind: isVid ? MediaKind.Video : MediaKind.Image,
                favorite: isFav,
                takeoutJson: isTakeout ? "{\"title\":\"" + fname + "\"}" : null);
            expectedNormalIds.Add(m.Id);
            if (i % 2 == 0) AddToAlbum(albTravel, m.Id);
            if (isTakeout) AddToAlbum(albFamily, m.Id);
        }

        // Hidden items: locked, trashed, locked album
        var lockedItem = AddMedia("secret_999.jpg", [99, 98, 97], baseTime.AddDays(5), locked: true);
        AddToAlbum(albLocked, lockedItem.Id);
        AddToAlbum(albTravel, lockedItem.Id); // Even if linked to a normal album, must never leak!
        var trashedItem = AddMedia("trashed_999.jpg", [88, 87, 86], baseTime.AddDays(6), trashed: true);
        AddToAlbum(albTravel, trashedItem.Id);

        store.SetBrowsePermission(phone.Id, "all");

        // Verify albums exclude locked album and exclude locked/trashed counts
        var (_, albums) = store.BrowseAlbums(phone);
        Assert.Equal(2, albums.Length);
        Assert.DoesNotContain(albums, a => a.Id == albLocked);
        var travelAlb = Assert.Single(albums, a => a.Id == albTravel);
        Assert.Equal(120, travelAlb.Count);
        Assert.NotEqual(lockedItem.Id, travelAlb.CoverMediaId);
        Assert.NotEqual(trashedItem.Id, travelAlb.CoverMediaId);

        // Verify full keyset pagination across all 240 items, newest first, no duplicates
        var collected = new List<BrowseMediaItem>();
        string? cDate = null;
        long? cId = null;
        int pages = 0;
        while (true)
        {
            var page = store.BrowseMedia(phone, new BrowseMediaQuery("all", null, null, cDate, cId, 50));
            pages++;
            Assert.Equal(240, page.TotalCount);
            collected.AddRange(page.Items);
            if (!page.HasMore) break;
            cDate = page.NextCursorDate;
            cId = page.NextCursorId;
        }
        Assert.Equal(5, pages);
        Assert.Equal(240, collected.Count);
        Assert.Equal(240, collected.Select(x => x.Id).Distinct().Count());
        Assert.DoesNotContain(collected, x => x.Id == lockedItem.Id || x.Id == trashedItem.Id);
        // Newest first
        Assert.Equal(expectedNormalIds[^1], collected[0].Id);
        Assert.Equal(expectedNormalIds[0], collected[^1].Id);

        // Verify Video filter (40 videos)
        var vidPage = store.BrowseMedia(phone, new BrowseMediaQuery("videos", null, null, null, null, 100));
        Assert.Equal(40, vidPage.TotalCount);
        Assert.All(vidPage.Items, x => Assert.Equal(MediaKind.Video, x.MediaType));

        // Verify Favorite filter (24 favorites)
        var favPage = store.BrowseMedia(phone, new BrowseMediaQuery("favorites", null, null, null, null, 100));
        Assert.Equal(24, favPage.TotalCount);
        Assert.All(favPage.Items, x => Assert.True(x.IsFavorite));

        // Verify Search by filename (Takeout item) and by album name
        var searchFile = store.BrowseMedia(phone, new BrowseMediaQuery("all", null, "TAKEOUT_0009", null, null, 50));
        Assert.Equal(1, searchFile.TotalCount);
        Assert.Equal("TAKEOUT_0009.jpg", searchFile.Items[0].Name);

        var searchAlbum = store.BrowseMedia(phone, new BrowseMediaQuery("all", null, "Family Takeout", null, null, 100));
        Assert.Equal(80, searchAlbum.TotalCount);
    }

    [Fact]
    public void TwoDevices_DifferentPermissions_AndLiveNarrowingBlocksOldMediaIds()
    {
        var phoneA = PairPhone("Device A", new string('c', 64));
        var phoneB = PairPhone("Device B", new string('d', 64));

        long alb1 = CreateAlbum("Allowed Album");
        long alb2 = CreateAlbum("Restricted Album");

        var m1 = AddMedia("a1.jpg", [11, 22, 33], DateTime.UtcNow.AddMinutes(-2));
        var m2 = AddMedia("a2.jpg", [44, 55, 66], DateTime.UtcNow.AddMinutes(-1));
        AddToAlbum(alb1, m1.Id);
        AddToAlbum(alb2, m2.Id);

        // Device A gets full library; Device B gets both albums initially
        store.SetBrowsePermission(phoneA.Id, "all");
        var resB1 = store.SetBrowsePermission(phoneB.Id, "albums", [alb1, alb2]);
        Assert.Equal(1, resB1.Permission.Version);

        // Device B starts a browse download containing m1 and m2
        var jobB = store.CreateOrMergeBrowseDownloadJob(phoneB, [m1.Id, m2.Id]);
        Assert.Equal(2, jobB.PendingItems);
        Assert.Equal("browse", jobB.Source);

        // Narrow Device B to ONLY alb1 while job is active!
        var resB2 = store.SetBrowsePermission(phoneB.Id, "albums", [alb1]);
        Assert.Equal(2, resB2.Permission.Version);
        Assert.Contains(jobB.Id, resB2.AffectedDownloadJobIds);

        // m2 is immediately blocked for Device B (by old mediaId, album filter, search, and download)
        Assert.Throws<UnauthorizedAccessException>(() => store.AuthorizeBrowseMedia(phoneB, m2.Id));
        Assert.Throws<UnauthorizedAccessException>(() => store.BrowseMedia(phoneB, new BrowseMediaQuery("album", alb2)));
        var searchB = store.BrowseMedia(phoneB, new BrowseMediaQuery("all", null, "Restricted Album"));
        Assert.Equal(0, searchB.TotalCount);

        var itemsB = store.GetDownloadJobItems(jobB.Id);
        var itemM1 = Assert.Single(itemsB, i => i.MediaId == m1.Id);
        var itemM2 = Assert.Single(itemsB, i => i.MediaId == m2.Id);
        Assert.Equal("pending", itemM1.State);
        Assert.Equal("cancelled", itemM2.State);
        Assert.Throws<InvalidOperationException>(() => store.AuthorizeDownloadFile(phoneB, jobB.Id, itemM2.Seq));

        // Device A still has full access to m2!
        var authA = store.AuthorizeBrowseMedia(phoneA, m2.Id);
        Assert.Equal(m2.Id, authA.Item.Id);

        // Turning off browse permission on Device B does NOT break PC-initiated v2.1 download!
        store.SetBrowsePermission(phoneB.Id, "none");
        var pcJobForB = store.CreateDownloadJob(phoneB.Id, [m2.Id]);
        Assert.Equal("pc", pcJobForB.Source);
        var authPcDl = store.AuthorizeDownloadFile(phoneB, pcJobForB.Id, 1);
        Assert.Equal(m2.Id, authPcDl.Item.MediaId);
    }

    [Fact]
    public void SharedDownloadQueue_MergesPcAndAndroidRequests_NoDuplicates_NoBackupLoop()
    {
        var phone = PairPhone("Xiaomi 15", new string('e', 64));
        var m1 = AddMedia("shared1.jpg", [1, 3, 5, 7, 9], DateTime.UtcNow.AddMinutes(-3));
        var m2 = AddMedia("shared2.jpg", [2, 4, 6, 8, 10], DateTime.UtcNow.AddMinutes(-2));

        store.SetBrowsePermission(phone.Id, "all");

        // PC initiates download for m1
        var pcJob = store.CreateDownloadJob(phone.Id, [m1.Id]);
        Assert.Equal(1, pcJob.TotalItems);

        // Android Browse requests m1 (same file!) + m2 -> must share the exact same job without duplicating m1
        var mergedJob = store.CreateOrMergeBrowseDownloadJob(phone, [m1.Id, m2.Id]);
        Assert.Equal(pcJob.Id, mergedJob.Id);
        Assert.Equal("shared", mergedJob.Source);
        Assert.Equal(2, mergedJob.TotalItems);
        Assert.Equal(2, mergedJob.PendingItems);

        var items = store.GetDownloadJobItems(mergedJob.Id);
        Assert.Equal(2, items.Length);
        Assert.Equal(2, items.Select(i => i.Sha256).Distinct().Count());

        // Complete both items with Android MediaStore URI in Pictures/LocalVault/
        foreach (var it in items)
        {
            store.RecordDownloadAck(phone, mergedJob.Id, it.Seq, "completed",
                $"content://media/external_primary/images/media/{it.Seq + 100}",
                $"external_primary/{it.Seq + 100}",
                "Pictures/LocalVault/", it.Name, it.Size, 1700000000);
        }

        var done = store.GetDownloadJob(mergedJob.Id)!;
        Assert.Equal("completed", done.Status);
        Assert.Equal(2, done.CompletedItems);

        // Backup Compare() must skip both files even if user enables Pictures/LocalVault/ for backup -> no loopback duplicate!
        var configuredPhone = store.Configure(
            phone,
            [new LocalVault.Core.Sync.Album("external_primary/Pictures/LocalVault/", "Pictures/LocalVault", 2, items.Sum(i => i.Size))],
            phone.Revision,
            "external_primary/Pictures/LocalVault/",
            true,
            null,
            false);
        var compareStates = store.Compare(configuredPhone,
            items.Select(it => new Source($"external_primary/{it.Seq + 100}", "external_primary/Pictures/LocalVault/", it.Name, it.Size, 1700000000, it.Sha256)).ToArray(),
            verify: false);
        Assert.All(compareStates, s => Assert.Equal("saved", s));

        // If user deletes m1 on phone, next browse download request (without m1 in alreadyOnPhoneHashes) allows redownloading m1
        var redownloadJob = store.CreateOrMergeBrowseDownloadJob(phone, [m1.Id], alreadyOnPhoneHashes: new HashSet<string>());
        Assert.NotEqual(mergedJob.Id, redownloadJob.Id);
        Assert.Equal(1, redownloadJob.PendingItems);
    }
}
