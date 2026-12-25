using System.Security.Cryptography;
using System.Text.Json;

namespace LocalVault.Core.Sync;

/// <summary>One cable challenge. The private catalog key never leaves this process.</summary>
public sealed class UsbHandshake : IDisposable
{
    readonly RSA catalogKey = RSA.Create(2048);
    readonly string pc;
    public UsbLinkDescriptor Hello { get; }
    public string Session { get; } = Guid.NewGuid().ToString("N");
    public long Expires { get; }
    public bool Confirmed { get; private set; }
    public bool Connected { get; private set; }
    bool closed;

    public UsbHandshake(UsbLinkDescriptor hello, string pcDigest, long now)
    {
        if (!hello.SignatureVerified || hello.Challenge == null || !hello.ProgressMailbox)
            throw new InvalidDataException();
        Hello = hello;
        pc = pcDigest;
        Expires = now + 90000;
    }

    public byte[] Message(ECDsa key, string kind, string name)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new {
            name, kind, session=Session, challenge=Hello.Challenge, installation=Hello.Installation,
            phone=Hello.PublicKeyDigest, expires=Expires, computer=Environment.MachineName,
            encryptionKey=kind=="cancel" ? null : catalogKey.ExportSubjectPublicKeyInfo()
        });
        return JsonSerializer.SerializeToUtf8Bytes(new {
            payload, publicKey=key.ExportSubjectPublicKeyInfo(),
            signature=key.SignData(payload,HashAlgorithmName.SHA256,DSASignatureFormat.Rfc3279DerSequence)
        });
    }

    public bool Matches(UsbLinkDescriptor d) => !closed && d.SignatureVerified &&
        d.DeviceKey == Hello.DeviceKey && d.Installation == Hello.Installation &&
        d.PublicKeyDigest == Hello.PublicKeyDigest && d.Challenge == Hello.Challenge &&
        d.Session == Session && d.TargetPc == pc;

    public bool Advance(UsbLinkDescriptor d, long now)
    {
        if (!Matches(d) || now >= Expires || Connected) return false;
        if (!Confirmed && d.Phase == "accepted") return Confirmed = true;
        if (Confirmed && d.Phase is "ready" or "permission" or "charging") return Connected = true;
        return false;
    }

    public UsbLinkDescriptor Open(UsbLinkDescriptor marker)
    {
        lock (catalogKey)
        {
            if (!Connected || !Matches(marker) || marker.Phase != "ready" ||
                marker.Ciphertext is not {Length: >28} data || marker.WrappedKey == null)
                throw new UnauthorizedAccessException();
            var key = catalogKey.Decrypt(marker.WrappedKey,RSAEncryptionPadding.OaepSHA256);
            using var aes = new AesGcm(key,16);
            var plain = new byte[data.Length-28];
            aes.Decrypt(data.AsSpan(0,12),data.AsSpan(12,plain.Length),data.AsSpan(data.Length-16),plain);
            var d = UsbLinkDescriptor.Verify(plain);
            if (!Matches(d) || d.Phase != "ready" || d.CatalogId == null) throw new InvalidDataException();
            return d;
        }
    }

    public void Dispose()
    {
        lock (catalogKey) { closed=true; catalogKey.Dispose(); }
    }
}
