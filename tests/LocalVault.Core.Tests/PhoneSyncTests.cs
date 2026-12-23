using LocalVault.Core.Sync;
using System.Security.Cryptography;

namespace LocalVault.Core.Tests;

public sealed class PhoneSyncTests : IDisposable
{
    readonly string path = Path.Combine(Path.GetTempPath(), "vault-phone-" + Guid.NewGuid());
    VaultSession vault;
    PhoneStore store;
    readonly byte[] data = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLttAAAAABJRU5ErkJggg==");
    Source FileInfo(byte[] bytes) => new("1", "dcim", "image.png", bytes.Length, 1700000000, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    public PhoneSyncTests()
    {
        vault = VaultSession.Open(path);
        store = new(vault);
    }
    public void Dispose()
    {
        vault.Dispose();
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(path, true);
    }
    Phone Device(out string token)
    {
        token = store.Pair("Android");
        var p = store.Authenticate(token)!;
        return store.Configure(p, [new Album("dcim", "Camera", 1, 100)], p.Revision, "dcim", true, null, false);
    }

    [Fact]
    public async Task FolderCountTracksUnfinishedAndReplacedSources()
    {
        var p = Device(out _);
        var f = FileInfo(data);
        Assert.True(store.Remaining(p)["dcim"].Estimated);
        store.StartInventory(p);
        store.TrackInventory(p,[f],store.Compare(p,[f],false));
        await store.Begin(p,f);
        await store.Append(p,f,0,data.AsMemory(0,15));
        Assert.Equal(new PhoneStore.FolderRemaining(1,false),store.Remaining(p)["dcim"]);
        await store.Append(p,f,15,data.AsMemory(15));
        Assert.Equal(new PhoneStore.FolderRemaining(0,false),new PhoneStore(vault).Remaining(p)["dcim"]);
        var replacement=f with {Id="2"};
        store.StartInventory(p);
        store.TrackInventory(p,[replacement],store.Compare(p,[replacement],false));
        Assert.Equal(1,store.Remaining(p)["dcim"].Count);
        Assert.Equal("saved",(await store.Begin(p,replacement)).State);
        Assert.Equal(0,store.Remaining(p)["dcim"].Count);
    }

    [Fact]
    public void RevocationHistorySurvivesPairingAndClearsIndependently()
    {
        var p = Device(out var token);
        store.Save(p with { Revoked = true });
        var first = Assert.Single(store.Revocations());
        Assert.Null(store.Authenticate(token));
        var restored = store.Authenticate(store.Pair(p.Name,p.Id))!;
        Assert.Single(store.Revocations());
        store.Save(restored with { Revoked = true });
        Assert.Equal(2,store.Revocations().Length);
        store.DeleteRevocation(first.Id);
        store.ClearRevocations(Assert.Single(store.Revocations()).Id);
        store = new PhoneStore(vault);
        Assert.Empty(store.Revocations());
        Assert.True(store.Get(p.Id).Revoked);
        Assert.True(Assert.Single(store.Get(p.Id).Albums).Selected);
    }

    [Fact]
    public void BackupQueueSurvivesReopenAndIgnoresStaleCompletion()
    {
        var p = Device(out _);
        var other = Device(out _);
        Assert.Equal(2, store.Jobs().Count(j => j.Pending));
        var results = new Dictionary<string,string> { ["dcim"] = "OK" };
        p = store.AlbumResults(p, p.Revision, results);
        Assert.Equal(other.Id, Assert.Single(store.Jobs(), j => j.Pending).Device.Id);
        store.Enqueue(p);
        var paused = store.Save(p with { Paused = true });
        store.AlbumResults(paused, p.Revision, results);
        vault.Dispose();
        vault = VaultSession.Open(path);
        store = new(vault);
        Assert.True(Assert.Single(store.Jobs(), j => j.Device.Paused).Pending);
        var resumed = store.Save(paused with { Paused = false });
        store.AlbumResults(resumed, resumed.Revision, results);
        Assert.False(Assert.Single(store.Jobs(), j => j.Device.Id == p.Id).Pending);
        store.Save(resumed with { Scan = resumed.Scan + 1 });
        Assert.Equal(2, store.Jobs().Count(j => j.Pending));
        store.Save(other with { Revoked = true });
        Assert.Equal(p.Id, Assert.Single(store.Jobs()).Device.Id);
    }

    [Fact]
    public void FolderBatchIsAtomicAndRespectsNewerPcChoices()
    {
        var p = Device(out _);
        p = store.Configure(p, [new Album("a","Pictures/Camera",4,500), new Album("b","SD/Camera",3,600)],
            p.Revision, null, false, null, false);
        var changes = new Dictionary<string,bool> { ["dcim"]=false, ["a"]=true, ["unknown"]=true };
        var saved = store.Configure(p,null,p.Revision,null,false,null,false,changes);
        Assert.Equal(p.Revision+1,saved.Revision);
        Assert.Equal("a",Assert.Single(saved.Albums, a=>a.Selected).Id);
        var stale = store.Configure(saved,null,p.Revision,null,false,null,false,
            new Dictionary<string,bool> { ["a"]=false, ["b"]=true });
        Assert.Equal(saved,stale);
    }

    [Fact]
    public void IdenticalNamesAndShortCodesNeverShareHistoryOrCredentials()
    {
        var first = new string('a', 64);
        var second = first[..8] + new string('b', 56);
        Assert.Equal(PhoneIdentity.Code(first), PhoneIdentity.Code(second));
        var a = store.Pair("Xiaomi", deviceKey: first);
        var b = store.Pair("Xiaomi", deviceKey: second);
        var phone = store.Authenticate(a)!;
        Assert.NotEqual(phone.Id, store.Authenticate(b)!.Id);
        Assert.Throws<InvalidOperationException>(() => store.Pair("Xiaomi", deviceKey: first));
        Assert.Throws<InvalidOperationException>(() => store.Pair("Xiaomi", phone.Id, second));
        Assert.Throws<InvalidOperationException>(() => store.Pair("Xiaomi", phone.Id, new string('c',64)));
        Assert.Throws<UnauthorizedAccessException>(() => store.Identify(phone, new("Xiaomi",second,null)));
        Assert.Equal(phone.Id,store.Authenticate(a)!.Id);
        Assert.Equal(store.FindDevice(second)!.Id,store.Authenticate(b)!.Id);
        Assert.Equal(2,store.List().Count);
    }

    [Fact]
    public async Task LegacyUpgradeRenameAndRePairKeepAlbumAndSource()
    {
        var p=Device(out var old);
        var f=FileInfo(data);
        await store.Append(p,f,0,data);
        var key=new string('f',64);
        var identity=new PhoneIdentity("Điện thoại của Khoa",key,"Xiaomi 14 Pro");
        var upgraded=store.Identify(p,identity);
        Assert.Equal(upgraded.Revision,store.Identify(upgraded,identity).Revision);
        var renamed=store.Identify(upgraded,identity with { Name="Máy chính" });
        Assert.Equal("Máy chính",store.Authenticate(old)!.Name);
        store.Save(renamed with { Revoked=true });
        Assert.Null(store.Authenticate(old));
        Assert.Equal(p.Id, store.FindDevice(key)!.Id);
        var token=store.Pair("Máy chính",p.Id,key,identity.Model);
        var restored=store.Authenticate(token)!;
        Assert.Null(store.Authenticate(old));
        Assert.Equal(p.Id,restored.Id);
        Assert.Single(store.List());
        Assert.True(restored.Albums.Single().Selected);
        Assert.Equal("saved",store.Compare(restored,[f],false).Single());
    }

    [Fact]
    public async Task EmbeddedClipAcrossSessionsKeepsSingleVerifiedOriginal()
    {
        var p = Device(out var token);
        byte[] video = [0, 0, 0, 24, .. "ftypisom"u8.ToArray(), .. new byte[2048]];
        byte[] photo = [0xff, 0xd8, .. new byte[4096], 0xff, 0xd9, .. video];
        var jpg = FileInfo(photo) with { Name = "MVIMG_1.jpg" };
        var mp4 = FileInfo(video) with { Id = "2", Name = "MVIMG_1.mp4" };
        await store.Append(p, mp4, 0, video);
        vault.Dispose();
        vault = VaultSession.Open(path);
        store = new(vault);
        p = store.Authenticate(token)!;
        await store.Append(p, jpg, 0, photo);
        var item = Assert.Single(vault.Repository.GetAllMediaForBackup());
        Assert.Equal(photo, File.ReadAllBytes(vault.Paths.ToFullPath(item.RelativePath)));
        Assert.Equal("saved", (await store.Begin(p, mp4)).State);
        Assert.All(store.Compare(p, [jpg, mp4], false), s => Assert.Equal("saved", s));
        Assert.Single(Directory.GetFiles(vault.Paths.MediaDirectory, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ResumeAcrossRestartAndRecoverLostReply()
    {
        var p = Device(out var token);
        var f = FileInfo(data);
        Assert.Equal("send", (await store.Begin(p, f)).State);
        await store.Append(p, f, 0, data.AsMemory(0, 15));
        vault.Dispose();
        vault = VaultSession.Open(path);
        store = new(vault);
        p = store.Authenticate(token)!;
        Assert.Equal(15, (await store.Begin(p, f)).Offset);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.Append(p, f, 0, data));
        Assert.Equal("saved", (await store.Append(p, f, 15, data.AsMemory(15))).State);
        Assert.Equal("saved", (await store.Begin(p, f)).State);
        Assert.Equal("saved", store.Compare(p, [f], false).Single());
        var second = Device(out _);
        Assert.Equal("saved", (await store.Begin(second, f with { Name = "rename.png" })).State);
        Assert.All(store.List(), d => Assert.Equal(1, d.Count));
        var item = Assert.Single(vault.Repository.GetAllMediaForBackup());
        Assert.Equal(data, File.ReadAllBytes(vault.Paths.ToFullPath(item.RelativePath)));
    }

    [Fact]
    public async Task RepairMissingAndCorruptButRespectTrash()
    {
        var p = Device(out _);
        var f = FileInfo(data);
        await store.Append(p, f, 0, data);
        var item = Assert.Single(vault.Repository.GetAllMediaForBackup());
        var target = vault.Paths.ToFullPath(item.RelativePath);
        foreach (bool missing in new[] { true, false })
        {
            File.SetAttributes(target, FileAttributes.Normal);
            if (missing) File.Delete(target); else File.WriteAllBytes(target, new byte[data.Length]);
            Assert.Equal("send", (await store.Begin(p, f)).State);
            await store.Append(p, f, 0, data);
            Assert.Equal(data, File.ReadAllBytes(target));
        }
        vault.Repository.MoveToTrash(item.Id);
        Assert.Equal("deleted", (await store.Begin(p, f)).State);
        vault.Repository.DeleteMediaRecordPermanently(item.Id);
        File.SetAttributes(target, FileAttributes.Normal);
        File.Delete(target);
        Assert.Equal("deleted", (await store.Begin(p, f)).State);
        store.AllowReimport(p.Id);
        Assert.Equal("send", (await store.Begin(p, f)).State);
    }

    [Fact]
    public async Task EnforceAccessHashSpaceAndRevision()
    {
        var p = Device(out var token);
        var f = FileInfo(data);
        await Assert.ThrowsAsync<InvalidDataException>(() => store.Begin(p, f with { Name = "../bad.png" }));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.Append(p, f, 0, new byte[data.Length]));
        Assert.Empty(vault.Repository.GetAllMediaForBackup());
        vault.Config.MinimumFreeSpaceReserveBytes = long.MaxValue - 1024;
        await Assert.ThrowsAsync<IOException>(() => store.Begin(p, f));
        var newer = store.Configure(p, null, p.Revision, "dcim", false, null, false);
        var conflict = store.Configure(newer, [], p.Revision, "dcim", true, null, false);
        Assert.False(conflict.Albums.Single().Selected);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => store.Begin(conflict, f));
        var fresh = store.Pair("Android", p.Id);
        Assert.Null(store.Authenticate(token));
        var restored = store.Authenticate(fresh)!;
        Assert.Equal(conflict.Albums, restored.Albums);
        store.Save(restored with { Revoked = true });
        Assert.Null(store.Authenticate(fresh));
    }
}
