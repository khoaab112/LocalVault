using LocalVault.Core.Sync;
using System.Security.Cryptography;

namespace LocalVault.Core.Tests;

public sealed class PhoneSyncTests : IDisposable
{
    readonly string path = Path.Combine(Environment.GetEnvironmentVariable("LOCALVAULT_TEST_ROOT") ?? Path.GetTempPath(), "vault-phone-" + Guid.NewGuid());
    VaultSession vault;
    PhoneStore store;
    readonly byte[] data = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVQIHWP4z8DwHwAFgAI/ScLttAAAAABJRU5ErkJggg==");
    Source FileInfo(byte[] bytes) => new("1", "dcim", "image.png", bytes.Length, 1700000000, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    static UsbLinkDescriptor Signed(UsbLinkDescriptor descriptor, ECDsa key) => UsbLinkDescriptor.Verify(UsbLinkDescriptor.Sign(descriptor, key));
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

    [Fact]
    public void UsbProfileIsIndependentFromLanAndUsesOneSharedProfile()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var descriptor = Signed(new UsbLinkDescriptor(1, Guid.NewGuid().ToString("N"), new string('a', 64),
            "Xiaomi 14 Pro", "Xiaomi 14 Pro", Convert.ToBase64String(signingKey.ExportSubjectPublicKeyInfo()),
            [new Album("external_primary/DCIM/Camera", "DCIM/Camera", 1, 512)]), signingKey);

        var usbPhone = store.CreateUsbProfile(descriptor);
        Assert.Single(usbPhone.Albums);
        Assert.False(store.IsUsbBound(usbPhone.Id));
        var linked = store.BindUsb(usbPhone.Id, "usb#vid_1234&pid_5678", descriptor, descriptor.Fingerprint);
        Assert.Equal(usbPhone.Id, linked.Id);
        Assert.True(store.IsUsbBound(usbPhone.Id));
        Assert.True(store.IsUsbLocatorBound("usb#vid_1234&pid_5678"));

        var wifiToken = store.Pair("Xiaomi 14 Pro", usbPhone.Id, descriptor.DeviceKey, descriptor.Model);
        Assert.Equal(usbPhone.Id, store.Authenticate(wifiToken)!.Id);
        Assert.Single(store.List());
        Assert.True(store.IsUsbBound(usbPhone.Id));
    }

    [Fact]
    public void UsbLinkRequiresFingerprintAndDoesNotAllowLocatorReuseOrSilentIdentityChange()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var descriptor = new UsbLinkDescriptor(1, Guid.NewGuid().ToString("N"), new string('b', 64),
            "Android", null, Convert.ToBase64String(signingKey.ExportSubjectPublicKeyInfo()), []);
        descriptor = Signed(descriptor, signingKey);
        var phone = store.PairUsb(descriptor);
        Assert.Throws<UnauthorizedAccessException>(() => store.BindUsb(phone.Id, "usb#one", descriptor, "BADFINGERPRINT000"));
        store.BindUsb(phone.Id, "usb#one", descriptor, descriptor.Fingerprint);
        var other = store.Authenticate(store.Pair("Other", deviceKey: new string('c', 64)))!;
        using var otherKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var otherDescriptor = descriptor with { DeviceKey = new string('c', 64), PublicKey = Convert.ToBase64String(otherKey.ExportSubjectPublicKeyInfo()) };
        otherDescriptor = Signed(otherDescriptor, otherKey);
        Assert.Throws<UnauthorizedAccessException>(() => store.BindUsb(other.Id, "usb#one", otherDescriptor, otherDescriptor.Fingerprint));
        Assert.Throws<UnauthorizedAccessException>(() => store.BindUsb(phone.Id, "usb#two", descriptor, descriptor.Fingerprint));
        store.UnlinkUsb(phone.Id);
        Assert.False(store.IsUsbBound(phone.Id));
        Assert.False(store.IsUsbLocatorBound("usb#one"));
    }

    [Fact]
    public void UsbFirstCanCreateNewOrExplicitlyReuseAnExistingSharedProfile()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var descriptor = new UsbLinkDescriptor(1, Guid.NewGuid().ToString("N"), new string('e', 64),
            "Phone", null, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), []);
        descriptor = Signed(descriptor, key);
        var usb = store.CreateUsbProfile(descriptor);
        Assert.Null(store.Authenticate(""));
        Assert.Throws<InvalidOperationException>(() => store.CreateUsbProfile(descriptor));

        var wifi = store.Authenticate(store.Pair("Wi-Fi profile", deviceKey: new string('f', 64)))!;
        var matching = descriptor with { DeviceKey = wifi.DeviceKey! };
        var reused = store.PairUsb(matching, wifi.Id);
        Assert.Equal(wifi.Id, reused.Id);
        Assert.Throws<InvalidOperationException>(() => store.PairUsb(matching));
        Assert.Equal(2, store.List().Count);
        Assert.Empty(usb.Albums);
    }

    [Fact]
    public void UsbRebindRequiresPreviousKeyDigestSameDeviceAndNewFingerprintConfirmation()
    {
        using var firstKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var descriptor = new UsbLinkDescriptor(1, Guid.NewGuid().ToString("N"), new string('9', 64),
            "Phone", null, Convert.ToBase64String(firstKey.ExportSubjectPublicKeyInfo()), []);
        descriptor = Signed(descriptor, firstKey);
        var phone = store.CreateUsbProfile(descriptor);
        store.BindUsb(phone.Id, "usb#same", descriptor, descriptor.Fingerprint);
        string oldDigest = store.UsbKeyDigest(phone.Id);

        using var replacementKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var replacement = Signed(descriptor with
        {
            Installation = Guid.NewGuid().ToString("N"),
            PublicKey = Convert.ToBase64String(replacementKey.ExportSubjectPublicKeyInfo())
        }, replacementKey);
        Assert.Throws<UnauthorizedAccessException>(() => store.ReplaceUsbBinding(phone.Id, "usb#same", replacement, "wrong", replacement.Fingerprint));
        Assert.Throws<UnauthorizedAccessException>(() => store.ReplaceUsbBinding(phone.Id, "usb#same", replacement, oldDigest, "wrong"));
        Assert.Throws<UnauthorizedAccessException>(() => store.ReplaceUsbBinding(phone.Id, "usb#other", replacement, oldDigest, replacement.Fingerprint));
        store.ReplaceUsbBinding(phone.Id, "usb#same", replacement, oldDigest, replacement.Fingerprint);
        Assert.Equal(replacement.PublicKeyDigest, store.UsbKeyDigest(phone.Id));
        Assert.True(store.IsUsbBound(phone.Id));
    }

    [Fact]
    public void UsbControlsAreSignedMonotonicAndPreserveProfileWhilePausing()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var descriptor = new UsbLinkDescriptor(1, Guid.NewGuid().ToString("N"), new string('8', 64),
            "Phone", null, Convert.ToBase64String(signingKey.ExportSubjectPublicKeyInfo()),
            [new Album("external_primary/Pictures", "Pictures", 2, 4096)]);
        descriptor = Signed(descriptor, signingKey);
        var phone = store.CreateUsbProfile(descriptor);
        store.BindUsb(phone.Id, "usb#controls", descriptor, descriptor.Fingerprint);

        descriptor = descriptor with { ControlSequence = 1, Selections = new() { [descriptor.Catalog[0].Id] = true } };
        descriptor = Signed(descriptor, signingKey);
        phone = store.ApplyUsbControl(phone.Id, descriptor);
        Assert.True(Assert.Single(phone.Albums).Selected);
        Assert.False(phone.Paused);
        Assert.Equal(1, store.GetUsbControlSequence(phone.Id, descriptor.Installation));

        descriptor = descriptor with { ControlSequence = 2, Paused = true };
        descriptor = Signed(descriptor, signingKey);
        phone = store.ApplyUsbControl(phone.Id, descriptor);
        Assert.True(phone.Paused);
        var stale = descriptor with { ControlSequence = 1, Paused = false };
        stale = Signed(stale, signingKey);
        Assert.True(store.ApplyUsbControl(phone.Id, stale).Paused);
        Assert.True(store.Get(phone.Id).Paused);
    }

    [Fact]
    public void UsbControlRejectsWrongPinnedKeyAndUnknownAlbum()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var descriptor = new UsbLinkDescriptor(1, Guid.NewGuid().ToString("N"), new string('7', 64),
            "Phone", null, Convert.ToBase64String(signingKey.ExportSubjectPublicKeyInfo()), []);
        descriptor = Signed(descriptor, signingKey);
        var phone = store.CreateUsbProfile(descriptor);
        store.BindUsb(phone.Id, "usb#wrong-key", descriptor, descriptor.Fingerprint);
        using var attacker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var invalid = descriptor with { PublicKey = Convert.ToBase64String(attacker.ExportSubjectPublicKeyInfo()), ControlSequence = 1, Paused = true };
        invalid = Signed(invalid, attacker);
        Assert.Throws<UnauthorizedAccessException>(() => store.ApplyUsbControl(phone.Id, invalid));
        var unknown = descriptor with { ControlSequence = 1, Selections = new() { ["unknown"] = true } };
        unknown = Signed(unknown, signingKey);
        Assert.Throws<InvalidOperationException>(() => store.ApplyUsbControl(phone.Id, unknown));
    }

    [Fact]
    public void UsbCatalogRefreshPreservesSelectionAndRevocationDisablesLink()
    {
        using var signingKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var descriptor = new UsbLinkDescriptor(1, Guid.NewGuid().ToString("N"), new string('d', 64),
            "Phone", "Model", Convert.ToBase64String(signingKey.ExportSubjectPublicKeyInfo()),
            [new Album("external_primary/DCIM/Camera", "DCIM/Camera", 2, 4096)]);
        descriptor = Signed(descriptor, signingKey);
        var phone = store.PairUsb(descriptor);
        phone = store.Configure(phone, descriptor.Catalog, phone.Revision, descriptor.Catalog[0].Id, true, null, false);
        store.BindUsb(phone.Id, "usb#catalog", descriptor, descriptor.Fingerprint);
        descriptor = descriptor with { Catalog = [descriptor.Catalog[0] with { Count = 3, Bytes = 8192 }] };
        descriptor = Signed(descriptor, signingKey);
        var refreshed = store.UpdateUsbCatalog(phone.Id, descriptor);
        Assert.True(Assert.Single(refreshed.Albums).Selected);
        Assert.Equal(3, refreshed.Albums[0].Count);
        store.Save(refreshed with { Revoked = true });
        Assert.False(store.IsUsbBound(refreshed.Id));
        Assert.False(store.IsUsbLocatorBound("usb#catalog"));
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothTransportsKeepOneProfileAndCountOneVerifiedSource(bool usbFirst)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        const string album = "external_primary/DCIM/Camera/";
        var d = Signed(new UsbLinkDescriptor(1, Guid.NewGuid().ToString("N"), new string('a',64),
            "Phone", null, Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
            [new Album(album,"Camera",2,2048,true)]), key);
        string? token = null;
        if (!usbFirst) token = store.Pair("Phone",deviceKey:d.DeviceKey);
        var phone = usbFirst ? store.PairUsb(d) : store.Authenticate(token!)!;
        var id = phone.Id;
        if (usbFirst) Assert.False(phone.Albums.Single().Selected);
        phone = store.Configure(phone,d.Catalog,phone.Revision,album,true,true,false);
        store.Log(id,"history marker");
        store.BindUsb(id,"usb#shared",d,d.Fingerprint);
        Assert.Equal(id,store.ConnectedUsbProfile("usb#shared"));
        Assert.Null(store.ConnectedUsbProfile("usb#unknown"));
        Assert.Equal(id,Assert.Single(store.Jobs()).Device.Id);
        Assert.True(store.MatchesUsbBinding(id,"usb#shared",d));
        Assert.False(store.MatchesUsbBinding(id,"usb#other",d));
        if (usbFirst) token = store.Pair("Phone",id,d.DeviceKey);
        phone = store.UpdateUsbCatalog(id,d);
        Assert.Equal(id,store.Authenticate(token!)!.Id);
        Assert.True(phone.Paused);
        Assert.True(phone.Albums.Single().Selected);
        Assert.Contains("history marker",store.History(id));
        phone = store.Configure(phone,null,phone.Revision,null,false,false,false);
        var lan = FileInfo(data) with { Album=album, Id="external_primary/123" };
        var usb = lan with { Id="usb:"+lan.Name, Hash=null };
        if (!usbFirst) await store.Append(phone,lan,0,data);
        await store.ImportUsbStream(phone,usb,new MemoryStream(data));
        Assert.Equal("saved",(await store.Begin(phone,lan)).State);
        Assert.Equal("saved",store.Compare(phone,[usb],false).Single());
        Assert.Equal("hash",store.Compare(phone,[usb with { Modified=0 }],false).Single());
        Assert.Equal("hash",store.Compare(phone,[usb with { Modified=usb.Modified+1 }],false).Single());
        Assert.Equal(1,Assert.Single(store.List()).Count);
        Assert.Equal(1,store.Remaining(phone)[album].Count);
        Assert.Single(vault.Repository.GetAllMediaForBackup());
        store.InvalidateLanTokens();
        Assert.Null(store.Authenticate(token!));
        Assert.True(store.IsUsbBound(id));
        Assert.True(store.Get(id).Albums.Single().Selected);
    }

    [Fact]
    public void UsbAlbumChangesRespectPcRevisionAndPreservePause()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var d = Signed(new UsbLinkDescriptor(1,Guid.NewGuid().ToString("N"),new string('a',64),
            "Phone",null,Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
            [new Album("a","A",1,10),new Album("b","B",1,10)])
            { CatalogId=Guid.NewGuid().ToString("N"), TargetPc=new string('f',64), ProgressMailbox=true },key);
        var phone=store.PairUsb(d);
        store.BindUsb(phone.Id,"usb#test",d,d.Fingerprint);
        var old=phone.Revision;
        phone=store.Configure(phone,null,old,"a",true,true,false);
        var edit=Signed(d with { ControlSequence=1, BaseRevision=old, Paused=true,
            Selections=new(){["b"]=true} },key);
        Assert.Throws<InvalidOperationException>(()=>store.ApplyUsbControl(phone.Id,edit));
        Assert.Equal(0,store.GetUsbControlSequence(phone.Id,d.Installation));
        edit=Signed(edit with { BaseRevision=phone.Revision },key);
        phone=store.ApplyUsbControl(phone.Id,edit);
        Assert.True(phone.Paused);
        Assert.All(phone.Albums,a=>Assert.True(a.Selected));
        Assert.Equal(phone.Revision,store.ApplyUsbControl(phone.Id,edit).Revision);
        Assert.True(store.AcknowledgeUsbControl(phone.Id,d.Installation,1));
        var resume=Signed(d with { ControlSequence=2,BaseRevision=phone.Revision,Paused=false },key);
        var cancel=Signed(d with { ControlSequence=3,CancelSequence=2,BaseRevision=phone.Revision,Paused=true },key);
        Assert.False(store.ApplyUsbControl(phone.Id,resume).Paused);
        Assert.True(store.ApplyUsbControl(phone.Id,cancel).Paused);
        Assert.True(store.ApplyUsbControl(phone.Id,resume).Paused);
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
    public async Task UsbStreamUsesSharedVerifiedVaultAndDeduplicatesLaterLanSource()
    {
        var phone = Device(out _);
        var metadata = new Source("wpd-session-id", "dcim", "camera.jpg", data.Length, 1700000000);
        var plan = await store.ImportUsbStream(phone, metadata, new MemoryStream(data));
        Assert.False(plan.AlreadyStored);
        Assert.True((await store.ImportUsbStream(phone, metadata, new MemoryStream(data))).AlreadyStored);
        Assert.Equal("saved", plan.State);
        Assert.Equal("saved", store.Compare(phone, [metadata with { Hash = Convert.ToHexStringLower(SHA256.HashData(data)) }], false).Single());
        Assert.Single(vault.Repository.GetAllMediaForBackup());
        Assert.Equal("saved", (await store.Begin(phone, metadata with { Hash = Convert.ToHexStringLower(SHA256.HashData(data)) })).State);
    }

    [Fact]
    public async Task UsbStreamRejectsTruncatedAndOversizedInputsWithoutPublishingMedia()
    {
        var phone = Device(out _);
        var metadata = new Source("usb-source", "dcim", "camera.jpg", data.Length, 1700000000);
        await Assert.ThrowsAsync<EndOfStreamException>(() => store.ImportUsbStream(phone, metadata, new MemoryStream(data[..^1])));
        await Assert.ThrowsAsync<IOException>(() => store.ImportUsbStream(phone, metadata with { Size = data.Length - 1 }, new MemoryStream(data)));
        Assert.Empty(vault.Repository.GetAllMediaForBackup());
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReimportRestoresPurgedFilesAndRespectsTrashAndPause(bool usb)
    {
        var p=Device(out _);
        var file=FileInfo(data) with { Id=usb?"usb:image.png":"1" };
        async Task<string> Transfer(Phone phone)
        {
            if(usb)return (await store.ImportUsbStream(phone,file,new MemoryStream(data))).State;
            var plan=await store.Begin(phone,file);
            return plan.State=="send" ? (await store.Append(phone,file,plan.Offset,data)).State : plan.State;
        }
        Assert.Equal("saved",await Transfer(p));
        var item=Assert.Single(vault.Repository.GetAllMediaForBackup());
        var target=vault.Paths.ToFullPath(item.RelativePath);
        vault.Repository.MoveToTrash(item.Id);
        p=store.AllowReimport(p.Id);
        Assert.Equal("deleted",await Transfer(p));
        vault.Repository.DeleteMediaRecordPermanently(item.Id);
        File.SetAttributes(target,FileAttributes.Normal);
        File.Delete(target);
        Assert.Equal("deleted",await Transfer(p));
        p=store.Save(p with { Paused=true });
        var next=store.AllowReimport(p.Id);
        Assert.True(next.Paused);
        Assert.Equal(p.Scan+1,next.Scan);
        Assert.Equal(next.Scan,store.Get(p.Id).Scan);
        Assert.True(Assert.Single(store.Jobs()).Pending);
        next=store.Save(next with { Paused=false });
        Assert.Equal("hash",Assert.Single(store.Compare(next,[file],false)));
        Assert.Equal("saved",await Transfer(next));
        var restored=Assert.Single(vault.Repository.GetAllMediaForBackup());
        Assert.Equal(data,File.ReadAllBytes(vault.Paths.ToFullPath(restored.RelativePath)));
        Assert.Equal("saved",Assert.Single(store.Compare(next,[file],false)));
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

    [Fact]
    public void ForgetAndReconnectPreservesLanPauseAndSelection()
    {
        using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var d=Signed(new UsbLinkDescriptor(1,Guid.NewGuid().ToString("N"),new string('d',64),"Phone",null,
            Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),[new("external_primary/DCIM/","DCIM",3,300)])
            {Session=Guid.NewGuid().ToString("N"),TargetPc=new string('e',64),Phase="ready"},key);
        var phone=store.CreateUsbProfile(d);
        var token=store.Pair(phone.Name,phone.Id,d.DeviceKey);
        phone=store.Get(phone.Id);
        store.Configure(phone,null,phone.Revision,d.Catalog[0].Id,true,true,false);
        store.RememberUsb(phone.Id,"usb#one",d);
        Assert.True(store.KnowsUsbIdentity(phone.Id,d));
        Assert.False(store.KnowsUsbIdentity(phone.Id,Signed(d with {Installation=Guid.NewGuid().ToString("N")},key)));
        store.UnlinkUsb(phone.Id);
        Assert.False(store.IsUsbBound(phone.Id));
        Assert.Equal(phone.Id,store.Authenticate(token)!.Id);
        Assert.False(store.KnowsUsbIdentity(phone.Id,d));
        store.RememberUsb(phone.Id,"usb#two",d);
        Assert.False(store.MatchesUsbBinding(phone.Id,"usb#one",d));
        var restored=store.UpdateUsbCatalog(phone.Id,d);
        Assert.True(restored.Paused);
        Assert.True(Assert.Single(restored.Albums).Selected);
    }

    [Fact]
    public void ReinstalledAppAutoRestoresOnlyWhenKnownAndNotForgottenOrRevoked()
    {
        using var initialKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        string deviceKey = new('c', 64);
        var initial = Signed(new UsbLinkDescriptor(1, Guid.NewGuid().ToString("N"), deviceKey, "Xiaomi 14 Pro", "Xiaomi 14 Pro",
            Convert.ToBase64String(initialKey.ExportSubjectPublicKeyInfo()),
            [new Album("external_primary/DCIM/Camera/", "DCIM/Camera", 4, 4096)])
        {
            PublishedAt = 1_700_000_000_000L,
            Session = Guid.NewGuid().ToString("N"),
            TargetPc = new string('e', 64),
            Phase = "ready"
        }, initialKey);
        Assert.Equal(1_700_000_000_000L, initial.PublishedAt);

        var phone = store.CreateUsbProfile(initial);
        phone = store.Configure(phone, null, phone.Revision, initial.Catalog[0].Id, true, true, false);
        store.RememberUsb(phone.Id, "usb#port1", initial);

        // Same installation without TrustedPc means user tapped "Quên thiết bị USB" on phone (not reinstall) -> must NOT auto-restore.
        var forgottenOnPhone = Signed(initial with { TrustedPc = null, Phase = "hello", Session = null, TargetPc = null }, initialKey);
        Assert.False(store.CanAutoRestoreUsb(phone.Id, forgottenOnPhone));

        // Uninstalled & reinstalled app generates a new installation + new keypair while keeping DeviceKey -> CAN auto-restore.
        using var reinstalledKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var reinstalledHello = Signed(new UsbLinkDescriptor(1, Guid.NewGuid().ToString("N"), deviceKey, "Xiaomi 14 Pro", "Xiaomi 14 Pro",
            Convert.ToBase64String(reinstalledKey.ExportSubjectPublicKeyInfo()), [])
        {
            PublishedAt = 1_700_000_010_000L,
            Challenge = Guid.NewGuid().ToString("N"),
            Phase = "hello",
            ProgressMailbox = true
        }, reinstalledKey);
        Assert.True(store.CanAutoRestoreUsb(phone.Id, reinstalledHello));

        // Completing the restore handshake updates USB binding while preserving folder selection and pause state.
        var reinstalledReady = Signed(reinstalledHello with
        {
            Phase = "ready",
            Session = Guid.NewGuid().ToString("N"),
            TargetPc = new string('e', 64),
            Catalog = initial.Catalog
        }, reinstalledKey);
        store.RememberUsb(phone.Id, "usb#port1", reinstalledReady);
        var synced = store.UpdateUsbCatalog(phone.Id, reinstalledReady);
        Assert.True(synced.Paused);
        Assert.True(Assert.Single(synced.Albums).Selected);
        Assert.True(store.KnowsUsbIdentity(phone.Id, reinstalledReady));

        // Forgetting USB on PC blocks auto-restore even on another reinstall, until re-paired.
        store.UnlinkUsb(phone.Id);
        using var thirdKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var thirdInstall = Signed(reinstalledHello with
        {
            Installation = Guid.NewGuid().ToString("N"),
            PublicKey = Convert.ToBase64String(thirdKey.ExportSubjectPublicKeyInfo())
        }, thirdKey);
        Assert.False(store.CanAutoRestoreUsb(phone.Id, thirdInstall));

        // Pairing via Wi-Fi re-authorizes auto-restore if phone app is later reinstalled, unless revoked.
        store.Pair("Xiaomi 14 Pro", phone.Id, deviceKey, "Xiaomi 14 Pro");
        Assert.True(store.CanAutoRestoreUsb(phone.Id, thirdInstall));
        store.Save(store.Get(phone.Id) with { Revoked = true });
        Assert.False(store.CanAutoRestoreUsb(phone.Id, thirdInstall));
    }
}
