using System.Security.Cryptography;
using LocalVault.Core.Models;
using LocalVault.Core.Sync;

namespace LocalVault.Core.Tests;

public sealed class PhoneDownloadTests : IDisposable
{
    readonly string path = Path.Combine(
        Environment.GetEnvironmentVariable("LOCALVAULT_TEST_ROOT") ?? Path.GetTempPath(),
        "vault-phone-dl-" + Guid.NewGuid());
    VaultSession vault;
    PhoneStore store;

    public PhoneDownloadTests()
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

    MediaItem AddMedia(string fileName, byte[] bytes, bool locked = false, bool trashed = false, MediaKind kind = MediaKind.Image, string? customRelPath = null)
    {
        string sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string rel = customRelPath ?? ("2026/Q4/" + sha[..12] + "_" + fileName);
        if (customRelPath == null)
        {
            string full = vault.Paths.ToFullPath(rel);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllBytes(full, bytes);
        }
        var item = new MediaItem
        {
            Sha256 = sha,
            RelativePath = rel,
            OriginalFileName = fileName,
            Extension = Path.GetExtension(fileName).ToLowerInvariant(),
            FileSize = bytes.Length,
            MediaType = kind,
            DateTakenUtc = new DateTime(2026, 12, 25, 8, 0, 0, DateTimeKind.Utc),
            ImportedAtUtc = DateTime.UtcNow,
            IsLocked = locked,
            TrashedAtUtc = trashed ? DateTime.UtcNow : null
        };
        item.Id = vault.Repository.InsertMedia(item);
        return item;
    }

    Phone PairPhone(string name, string deviceKey)
    {
        string token = store.Pair(name, null, deviceKey, "TestModel");
        return store.Authenticate(token)!;
    }

    [Fact]
    public void CreateDownloadJob_ExcludesLockedTrashedAndOutOfVaultItems()
    {
        var phone = PairPhone("Xiaomi 14", new string('1', 64));
        var okItem = AddMedia("photo.jpg", [1, 2, 3, 4, 5]);
        var lockedItem = AddMedia("secret.jpg", [6, 7, 8, 9], locked: true);
        var trashedItem = AddMedia("deleted.jpg", [10, 11, 12], trashed: true);
        var outsideFile = Path.Combine(Path.GetTempPath(), "outside-" + Guid.NewGuid() + ".jpg");
        File.WriteAllBytes(outsideFile, [13, 14, 15]);
        try
        {
            var escapeItem = AddMedia("escape.jpg", [13, 14, 15], customRelPath: Path.GetRelativePath(vault.Paths.VaultRoot, outsideFile));

            var job = store.CreateDownloadJob(phone.Id, [okItem.Id, lockedItem.Id, trashedItem.Id, escapeItem.Id]);
            Assert.Equal(1, job.TotalItems);
            Assert.Equal(1, job.PendingItems);
            var items = store.GetDownloadJobItems(job.Id);
            Assert.Single(items);
            Assert.Equal(okItem.Id, items[0].MediaId);
        }
        finally
        {
            if (File.Exists(outsideFile)) File.Delete(outsideFile);
        }
    }

    [Fact]
    public void AuthorizeDownloadFile_BlocksItemMovedToLockedOrTrashAfterJobCreation()
    {
        var phone = PairPhone("Xiaomi 14", new string('2', 64));
        var a = AddMedia("a.jpg", [21, 22, 23]);
        var b = AddMedia("b.jpg", [24, 25, 26]);
        var job = store.CreateDownloadJob(phone.Id, [a.Id, b.Id]);

        vault.Repository.SetLocked(a.Id, true);
        vault.Repository.MoveToTrash(b.Id);

        Assert.Throws<UnauthorizedAccessException>(() => store.AuthorizeDownloadFile(phone, job.Id, 1));
        Assert.Throws<UnauthorizedAccessException>(() => store.AuthorizeDownloadFile(phone, job.Id, 2));

        var updated = store.GetDownloadJob(job.Id)!;
        Assert.Equal("completed_with_errors", updated.Status);
        Assert.Equal(2, updated.FailedItems);
        Assert.Contains("Thư mục khóa", store.GetDownloadJobItems(job.Id)[0].Error!);
        Assert.Contains("Thùng rác", store.GetDownloadJobItems(job.Id)[1].Error!);
    }

    [Fact]
    public void RevokeDevice_InvalidatesActiveAndPausedDownloadJobs()
    {
        var phone = PairPhone("Xiaomi 14", new string('3', 64));
        var item = AddMedia("clip.mp4", [31, 32, 33, 34], kind: MediaKind.Video);
        var job = store.CreateDownloadJob(phone.Id, [item.Id]);

        var revoked = store.Save(phone with { Revoked = true });
        var after = store.GetDownloadJob(job.Id)!;
        Assert.Equal("revoked", after.Status);
        Assert.Equal(0, after.PendingItems);
        Assert.Throws<UnauthorizedAccessException>(() => store.AuthorizeDownloadFile(revoked, job.Id, 1));
    }

    [Fact]
    public async Task DownloadAck_RecordsLinkAndPreventsLoopbackBackup()
    {
        var phone = PairPhone("Xiaomi 14", new string('4', 64));
        byte[] content = [41, 42, 43, 44, 45, 46];
        var item = AddMedia("IMG_001.jpg", content);
        var job = store.CreateDownloadJob(phone.Id, [item.Id]);

        var auth = store.AuthorizeDownloadFile(phone, job.Id, 1);
        Assert.Equal(item.Sha256, auth.Item.Sha256);

        var done = store.RecordDownloadAck(
            phone, job.Id, 1, "completed",
            androidUri: "content://media/external_primary/images/media/9001",
            androidMediaId: "external_primary/9001",
            relativePath: "Pictures/LocalVault/",
            fileName: "IMG_001.jpg",
            size: content.Length,
            modified: 1735113600);

        Assert.Equal("completed", done.Status);
        Assert.Equal(1, done.CompletedItems);

        var links = store.GetDownloadLinks(phone.Id, item.Sha256);
        Assert.Single(links);
        Assert.Equal("content://media/external_primary/images/media/9001", links[0].AndroidUri);

        // Even if the user explicitly selects Pictures/LocalVault/ for backup, no loopback re-upload happens!
        string albumId = "external_primary/Pictures/LocalVault/";
        var configured = store.Configure(
            phone,
            [new LocalVault.Core.Sync.Album(albumId, "Pictures/LocalVault/", 1, content.Length)],
            phone.Revision, albumId, true, false, false);

        var src = new Source("external_primary/9001", albumId, "IMG_001.jpg", content.Length, 1735113600, item.Sha256);
        var compareStates = store.Compare(configured, [src], verify: false);
        Assert.Equal(["saved"], compareStates);

        var beginPlan = await store.Begin(configured, src);
        Assert.Equal("saved", beginPlan.State);
        Assert.True(beginPlan.AlreadyStored);
    }

    [Fact]
    public void DuplicateContent_SkippedWhenAlreadyOnPhone_AndAllowedAfterDelete()
    {
        var phone = PairPhone("Xiaomi 14", new string('5', 64));
        var a = AddMedia("same_content.jpg", [51, 52, 53]);
        var b = AddMedia("new_photo.jpg", [54, 55, 56]);

        // All already on phone -> blocked with clear message
        Assert.Throws<InvalidOperationException>(() =>
            store.CreateDownloadJob(phone.Id, [a.Id], new HashSet<string>([a.Sha256])));

        // Partial already on phone -> skips existing, queues only missing
        var job = store.CreateDownloadJob(phone.Id, [a.Id, b.Id], new HashSet<string>([a.Sha256]));
        Assert.Equal(2, job.TotalItems);
        Assert.Equal(1, job.SkippedItems);
        Assert.Equal(1, job.PendingItems);

        // After deleting old copy from phone (empty existing set) -> allowed to download again
        var jobAgain = store.CreateDownloadJob(phone.Id, [a.Id], new HashSet<string>());
        Assert.Equal(1, jobAgain.PendingItems);
        Assert.False(jobAgain.ForceRedownload);

        // With forceRedownload=true -> still queues item even if already on phone
        var forced = store.CreateDownloadJob(phone.Id, [a.Id], new HashSet<string>([a.Sha256]), forceRedownload: true);
        Assert.Equal(1, forced.PendingItems);
        Assert.Equal(0, forced.SkippedItems);
        Assert.True(forced.ForceRedownload);
    }

    [Fact]
    public void PauseResumeRetryAndIdempotentAck_PersistAcrossRestart()
    {
        var phone = PairPhone("Xiaomi 14", new string('6', 64));
        var a = AddMedia("p1.jpg", [61, 62, 63]);
        var b = AddMedia("p2.jpg", [64, 65, 66]);
        var job = store.CreateDownloadJob(phone.Id, [a.Id, b.Id]);

        store.PauseDownloadJob(job.Id, phone.Id);
        Assert.Throws<InvalidOperationException>(() => store.AuthorizeDownloadFile(phone, job.Id, 1));

        // Simulate PC restart
        vault.Dispose();
        vault = VaultSession.Open(path);
        store = new PhoneStore(vault);
        phone = store.Get(phone.Id);

        var restored = store.GetDownloadJob(job.Id)!;
        Assert.Equal("paused", restored.Status);

        store.ResumeDownloadJob(job.Id, phone.Id);
        store.RecordDownloadAck(phone, job.Id, 1, "completed", androidUri: "content://media/1", size: 3);
        store.RecordDownloadAck(phone, job.Id, 2, "failed", error: "Mất kết nối Wi-Fi");

        var withErr = store.GetDownloadJob(job.Id)!;
        Assert.Equal("completed_with_errors", withErr.Status);
        Assert.Equal(1, withErr.FailedItems);

        // Idempotency: late failure for already completed item #1 does NOT regress it
        store.RecordDownloadAck(phone, job.Id, 1, "failed", error: "Late error");
        Assert.Equal("completed", store.GetDownloadJobItems(job.Id)[0].State);

        // Retry only failed item #2
        var retried = store.RetryFailedDownloadItems(job.Id, phone.Id)!;
        Assert.Equal("queued", retried.Status);
        Assert.Equal(1, retried.PendingItems);
        Assert.Equal(1, retried.CompletedItems);

        var finished = store.RecordDownloadAck(phone, job.Id, 2, "completed", androidUri: "content://media/2", size: 3);
        Assert.Equal("completed", finished.Status);
        Assert.Equal(2, finished.CompletedItems);
    }

    [Fact]
    public void MultipleDevices_IsolatesJobsAndBlocksCrossDeviceAccess()
    {
        var phoneA = PairPhone("Phone A", new string('a', 64));
        var phoneB = PairPhone("Phone B", new string('b', 64));
        var item = AddMedia("shared.jpg", [71, 72, 73]);
        var jobA = store.CreateDownloadJob(phoneA.Id, [item.Id]);

        Assert.Null(store.GetActiveDownloadJobForDevice(phoneB.Id));
        Assert.Throws<UnauthorizedAccessException>(() => store.AuthorizeDownloadFile(phoneB, jobA.Id, 1));
        Assert.Throws<UnauthorizedAccessException>(() => store.RecordDownloadAck(phoneB, jobA.Id, 1, "completed"));
        Assert.Null(store.PauseDownloadJob(jobA.Id, phoneB.Id));
    }
}
