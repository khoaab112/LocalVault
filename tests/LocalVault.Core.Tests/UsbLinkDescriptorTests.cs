using LocalVault.Core.Sync;
using System.Security.Cryptography;
using System.Text.Json;

namespace LocalVault.Core.Tests;

public sealed class UsbLinkDescriptorTests
{
    static UsbLinkDescriptor Descriptor(ECDsa key, Album[]? albums = null) => new(
        1, Guid.NewGuid().ToString("N"), new string('a', 64), "Xiaomi 14 Pro", "Xiaomi 14 Pro",
        Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), albums ?? [new("external_primary/DCIM/Camera", "DCIM/Camera", 2, 1024)]);

    [Theory]
    [InlineData("external_primary/DCIM/Camera/")]
    [InlineData("external_primary/DCIM/Camera")]
    public void MediaStoreAlbumResolvesWithoutChangingIdentity(string id)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var descriptor = Descriptor(key, [new(id, "Camera", 1, 1)]);
        Assert.Equal("Internal shared storage/DCIM/Camera", descriptor.GetAlbumPath(id));
        Assert.Equal(id, descriptor.Catalog.Single().Id);
    }

    [Theory]
    [InlineData("external_primary/DCIM/../Camera/")]
    [InlineData("external_primary/DCIM//Camera/")]
    [InlineData("external_primary/DCIM/Camera//")]
    [InlineData("external_primary/")]
    public void InvalidAlbumPathIsRejected(string id)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var descriptor = Descriptor(key, [new(id, "Camera", 1, 1)]);
        Assert.Throws<InvalidDataException>(() => descriptor.GetAlbumPath(id));
    }

    [Fact]
    public void MediaStoreRootMapsOnlyToInternalStorage()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        const string id = "external_primary//";
        Assert.Equal("Internal shared storage",Descriptor(key,[new(id,"/",1,1)]).GetAlbumPath(id));
    }

    [Fact]
    public void SignedDescriptorRoundTripsAndFingerprintIsStable()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var descriptor = Descriptor(key);
        var bytes = UsbLinkDescriptor.Sign(descriptor, key);
        var verified = UsbLinkDescriptor.Verify(bytes);
        Assert.Equal(descriptor.Version, verified.Version);
        Assert.Equal(descriptor.Installation, verified.Installation);
        Assert.Equal(descriptor.DeviceKey, verified.DeviceKey);
        Assert.Equal(descriptor.Catalog, verified.Catalog);
        Assert.Equal(descriptor.Fingerprint, verified.Fingerprint);
        Assert.Equal(16, verified.Fingerprint.Length);
    }

    [Fact]
    public void TamperedPayloadAndSignatureAreRejected()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var bytes = UsbLinkDescriptor.Sign(Descriptor(key), key);
        using var doc = JsonDocument.Parse(bytes);
        var envelope = doc.RootElement;
        var payload = envelope.GetProperty("payload").GetBytesFromBase64();
        payload[12] ^= 1;
        var modifiedPayload = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, payload, signature = envelope.GetProperty("signature").GetBytesFromBase64() });
        Assert.Throws<InvalidDataException>(() => UsbLinkDescriptor.Verify(modifiedPayload));
        var sig = envelope.GetProperty("signature").GetBytesFromBase64();
        sig[0] ^= 1;
        var modifiedSignature = JsonSerializer.SerializeToUtf8Bytes(new { version = 1, payload = envelope.GetProperty("payload").GetBytesFromBase64(), signature = sig });
        Assert.Throws<InvalidDataException>(() => UsbLinkDescriptor.Verify(modifiedSignature));
    }

    [Fact]
    public void OversizedCatalogAndDuplicateAlbumIdsAreRejected()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.False(Descriptor(key, Enumerable.Range(0, UsbLinkDescriptor.MaximumAlbums + 1)
            .Select(i => new Album("a" + i, "Pictures", 0, 0)).ToArray()).IsValid);
        Assert.False(Descriptor(key, [new("same", "Pictures", 0, 0), new("same", "Videos", 0, 0)]).IsValid);
    }

    [Fact]
    public void WrongVersionMalformedKeyAndInvalidIdentityAreRejected()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.False((Descriptor(key) with { Version = 2 }).IsValid);
        Assert.False((Descriptor(key) with { DeviceKey = "not-a-key" }).IsValid);
        Assert.False((Descriptor(key) with { Installation = "unknown" }).IsValid);
        Assert.False((Descriptor(key) with { PublicKey = "%%%" }).IsValid);
        Assert.Throws<InvalidDataException>(() => UsbLinkDescriptor.Verify(new byte[UsbLinkDescriptor.MaximumEnvelopeBytes + 1]));
    }

    [Fact]
    public void HandshakeRejectsWrongPeerLateReplyReplayAndDisconnect()
    {
        using var phone=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        UsbLinkDescriptor Signed(UsbLinkDescriptor d) => UsbLinkDescriptor.Verify(UsbLinkDescriptor.Sign(d,phone));
        string pc=new('b',64);
        var hello=Signed(Descriptor(phone,[]) with {Challenge=Guid.NewGuid().ToString("N"),ProgressMailbox=true});
        using var link=new UsbHandshake(hello,pc,0);
        var accepted=Signed(hello with {TargetPc=pc,Session=link.Session,Phase="accepted"});
        var ready=Signed(accepted with {Phase="permission"});
        Assert.False(link.Advance(ready,1));
        Assert.False(link.Advance(Signed(accepted with {TargetPc=new string('c',64)}),1));
        Assert.False(link.Advance(Signed(accepted with {Session=Guid.NewGuid().ToString("N")}),1));
        Assert.False(link.Advance(Signed(accepted with {Challenge=Guid.NewGuid().ToString("N")}),1));
        Assert.False(link.Advance(Signed(accepted with {Phase="denied"}),1));
        var wrong=accepted with {PublicKey=Convert.ToBase64String(other.ExportSubjectPublicKeyInfo())};
        Assert.False(link.Advance(UsbLinkDescriptor.Verify(UsbLinkDescriptor.Sign(wrong,other)),1));
        Assert.True(link.Advance(accepted,2));
        Assert.False(link.Advance(accepted,3));
        Assert.False(link.Advance(ready,link.Expires));
        link.Dispose();
        Assert.False(link.Advance(ready,4));
        using var next=new UsbHandshake(hello,pc,5);
        Assert.False(next.Advance(accepted,6));
    }

    [Fact]
    public void CatalogRequiresBothSignedStepsAndSessionKey()
    {
        using var phone=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var pc=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        UsbLinkDescriptor Signed(UsbLinkDescriptor d) => UsbLinkDescriptor.Verify(UsbLinkDescriptor.Sign(d,phone));
        var hello=Signed(Descriptor(phone,[]) with {Challenge=Guid.NewGuid().ToString("N"),ProgressMailbox=true});
        string digest=Convert.ToHexStringLower(SHA256.HashData(pc.ExportSubjectPublicKeyInfo()));
        using var link=new UsbHandshake(hello,digest,0);
        using var envelope=JsonDocument.Parse(link.Message(pc,"pair","request.json"));
        var payload=envelope.RootElement.GetProperty("payload").GetBytesFromBase64();
        Assert.True(pc.VerifyData(payload,envelope.RootElement.GetProperty("signature").GetBytesFromBase64(),
            HashAlgorithmName.SHA256,DSASignatureFormat.Rfc3279DerSequence));
        using var request=JsonDocument.Parse(payload);
        using var rsa=RSA.Create();
        rsa.ImportSubjectPublicKeyInfo(request.RootElement.GetProperty("encryptionKey").GetBytesFromBase64(),out _);
        var accepted=Signed(hello with {TargetPc=digest,Session=link.Session,Phase="accepted"});
        var inner=accepted with {Phase="ready",CatalogId=Guid.NewGuid().ToString("N"),Catalog=Descriptor(phone).Catalog};
        var plain=UsbLinkDescriptor.Sign(inner,phone);
        byte[] key=RandomNumberGenerator.GetBytes(32),nonce=RandomNumberGenerator.GetBytes(12);
        byte[] encrypted=new byte[plain.Length],tag=new byte[16];
        using var aes=new AesGcm(key,16);
        aes.Encrypt(nonce,plain,encrypted,tag);
        var ready=Signed(accepted with {Phase="ready",WrappedKey=rsa.Encrypt(key,RSAEncryptionPadding.OaepSHA256),
            Ciphertext=[..nonce,..encrypted,..tag]});
        Assert.Empty(ready.Catalog);
        Assert.Throws<UnauthorizedAccessException>(()=>link.Open(ready));
        Assert.True(link.Advance(accepted,1));
        Assert.Throws<UnauthorizedAccessException>(()=>link.Open(ready));
        Assert.True(link.Advance(ready,2));
        Assert.False(link.Advance(ready,3));
        Assert.Equal(inner.Catalog,link.Open(ready).Catalog);
        link.Dispose();
        Assert.Throws<UnauthorizedAccessException>(()=>link.Open(ready));
    }
}
