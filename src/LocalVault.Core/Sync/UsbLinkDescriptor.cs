using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalVault.Core.Sync;

/// <summary>Signed identity and bounded public media catalog carried as a read-only MTP file.</summary>
public sealed record UsbLinkDescriptor(
    int Version, string Installation, string DeviceKey, string Name, string? Model,
    string PublicKey, Album[] Catalog)
{
    public const int MaximumEnvelopeBytes = 1_048_576;
    public const int MaximumAlbums = 5_000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public string PublicKeyDigest => Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(PublicKey)));
    public string Fingerprint => Convert.ToHexString(SHA256.HashData(Convert.FromBase64String(PublicKey)))[..16];
    public string GetAlbumPath(string albumId)
    {
        var album = Catalog.SingleOrDefault(x => x.Id == albumId) ?? throw new InvalidDataException("Unknown USB album.");
        const string prefix = "external_primary/";
        if (!album.Id.StartsWith(prefix, StringComparison.Ordinal)) throw new NotSupportedException("Only internal shared storage is supported in this demo.");
        var path = album.Id[prefix.Length..];
        // MediaStore RELATIVE_PATH includes one trailing slash. Keep the signed ID intact.
        if (path == "/") return "Internal shared storage";
        if (path.EndsWith('/')) path = path[..^1];
        var parts = path.Split('/');
        if (parts.Length is < 1 or > 24 || parts.Any(p => string.IsNullOrWhiteSpace(p) || p is "." or ".." || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new InvalidDataException("USB album path is invalid.");
        return "Internal shared storage/" + path;
    }
    public int ReceivedRevision { get; init; }
    public long PublishedAt { get; init; }
    public Dictionary<string,string>? Inventory { get; init; }
    public string? TrustedPc { get; init; }
    public string? Challenge { get; init; }
    public string? Session { get; init; }
    public string? Phase { get; init; }
    public byte[]? WrappedKey { get; init; }
    public byte[]? Ciphertext { get; init; }
    public string? CatalogId { get; init; }
    public string? TargetPc { get; init; }
    public int? BaseRevision { get; init; }
    public bool ProgressMailbox { get; init; }
    public long ControlSequence { get; init; }
    public long CancelSequence { get; init; }
    public bool CanApply(int revision,long ack) => BaseRevision == revision ||
        (CancelSequence > 0 && CancelSequence == ack && ControlSequence == ack + 1 &&
         Paused && BaseRevision == revision - 1 && Selections is not { Count: > 0 } && !ScanRequested);
    public bool Paused { get; init; }
    public bool ScanRequested { get; init; }
    public Dictionary<string, bool>? Selections { get; init; }
    [JsonIgnore]
    internal bool SignatureVerified { get; init; }

    public bool IsValid => Version == 1 && ControlSequence >= 0 && PublishedAt >= 0
        && (TrustedPc == null || IsHex(TrustedPc,64))
        && (Challenge == null || IsHex(Challenge,32))
        && (Session == null || IsHex(Session,32))
        && (CatalogId == null || Guid.TryParseExact(CatalogId,"N",out _))
        && (TargetPc == null || IsHex(TargetPc,64))
        && (BaseRevision == null || BaseRevision > 0)
        && Guid.TryParseExact(Installation, "N", out _)
        && IsHex(DeviceKey, 64)
        && ValidText(Name, 100)
        && (Model is null || ValidText(Model, 100))
        && ValidPublicKey(PublicKey)
        && Catalog is { Length: <= MaximumAlbums }
        && Catalog.All(ValidAlbum)
        && Catalog.Select(a => a.Id).Distinct(StringComparer.Ordinal).Count() == Catalog.Length
        && (Selections is null || Selections.Count <= MaximumAlbums && Selections.All(kv => kv.Key.Length is > 0 and <= 512 && !kv.Key.Any(char.IsControl)));

    public static UsbLinkDescriptor Verify(ReadOnlySpan<byte> envelopeBytes)
    {
        if (envelopeBytes.Length is < 16 or > MaximumEnvelopeBytes) throw new InvalidDataException("USB descriptor size is invalid.");
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(envelopeBytes, JsonOptions)
                ?? throw new InvalidDataException("USB descriptor is empty.");
            if (envelope.Version != 1 || envelope.Payload.Length is < 2 or > MaximumEnvelopeBytes || envelope.Signature.Length is < 32 or > 256)
                throw new InvalidDataException("USB descriptor envelope is invalid.");
            var descriptor = JsonSerializer.Deserialize<UsbLinkDescriptor>(envelope.Payload, JsonOptions)
                ?? throw new InvalidDataException("USB descriptor payload is invalid.");
            if (!descriptor.IsValid) throw new InvalidDataException("USB descriptor fields are invalid.");
            using var key = ECDsa.Create();
            var publicKey = Convert.FromBase64String(descriptor.PublicKey);
            key.ImportSubjectPublicKeyInfo(publicKey, out var consumed);
            if (consumed != publicKey.Length || !key.VerifyData(envelope.Payload, envelope.Signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                throw new InvalidDataException("USB descriptor signature is invalid.");
            return descriptor with { SignatureVerified = true };
        }
        catch (JsonException ex) { throw new InvalidDataException("USB descriptor JSON is invalid.", ex); }
        catch (FormatException ex) { throw new InvalidDataException("USB descriptor encoding is invalid.", ex); }
        catch (CryptographicException ex) { throw new InvalidDataException("USB descriptor key or signature is invalid.", ex); }
    }

    public static byte[] Sign(UsbLinkDescriptor descriptor, ECDsa privateKey)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        ArgumentNullException.ThrowIfNull(privateKey);
        if (!descriptor.IsValid) throw new InvalidDataException("USB descriptor fields are invalid.");
        var payload = JsonSerializer.SerializeToUtf8Bytes(descriptor, JsonOptions);
        var envelope = new Envelope(1, payload, privateKey.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(envelope, JsonOptions);
        if (bytes.Length > MaximumEnvelopeBytes) throw new InvalidDataException("USB descriptor exceeds its size limit.");
        return bytes;
    }

    private static bool ValidPublicKey(string value)
    {
        try { using var key = ECDsa.Create(); var bytes = Convert.FromBase64String(value); key.ImportSubjectPublicKeyInfo(bytes, out var consumed); return consumed == bytes.Length && key.KeySize == 256; }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return false; }
    }
    private static bool ValidAlbum(Album album) => !string.IsNullOrWhiteSpace(album.Id) && album.Id.Length <= 512 && !album.Id.Any(char.IsControl)
        && !string.IsNullOrWhiteSpace(album.Name) && album.Name.Length <= 512 && !album.Name.Any(char.IsControl) && album.Count >= 0 && album.Bytes >= 0;
    private static bool ValidText(string value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl);
    private static bool IsHex(string value, int length) => value.Length == length && value.All(char.IsAsciiHexDigitLower);
    private sealed record Envelope(int Version, byte[] Payload, byte[] Signature);
}
