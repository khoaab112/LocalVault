using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace LocalVault.Core.Sync;

public static class UsbInventory
{
    // The encrypted Android catalog commits to the names and sizes, not the enumeration order.
    public static string Digest(IEnumerable<(string Name,long Size)> entries)
    {
        using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var entry in entries.Select(e=>Convert.ToBase64String(Encoding.UTF8.GetBytes(e.Name))+
            ":"+e.Size.ToString(CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal))
            hash.AppendData(Encoding.UTF8.GetBytes(entry+"\n"));
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    public static bool Covers(Album album,string? digest,(string Name,long Size)[] files)
    {
        if(files.Length<album.Count) return false;
        if(digest==null) return files.Length==album.Count;
        if(files.Length==album.Count) return Digest(files)==digest;
        // A sidecar or an unindexed file can be visible only over MTP. Verify the exact
        // Android subset before treating an extra item as harmless. Bound ambiguous work.
        if(files.Length!=album.Count+1)return false;
        long extra=files.Sum(f=>f.Size)-album.Bytes;
        return files.Where(f=>f.Size==extra).Take(8)
            .Any(candidate=>Digest(files.Where(f=>f!=candidate))==digest);
    }
}
