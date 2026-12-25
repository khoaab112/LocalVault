using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace LocalVault.Core.Media;

/// <summary>Per-vault tile storage. Never enumerate the WebView profile or media library.</summary>
public sealed class MapTileCache
{
    public const long DefaultLimit = 500_000_000;
    private readonly string _root;
    private readonly long _limit;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private bool _loaded;
    private long _bytes;
    private int _generation;
    private sealed record Entry(long Size, DateTime Used);

    public MapTileCache(string vaultRoot, long limit = DefaultLimit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        _root = Path.Combine(vaultRoot, "cache", "map_tiles");
        _limit = limit;
    }

    private void Load()
    {
        if (_loaded) return;
        if (IsLinked(new DirectoryInfo(_root))) throw new IOException("Linked tile directory.");
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var (folder, pattern) in new[] { ("osm", "*.png"), ("ofm", "*.tile") })
        {
            var dir = new DirectoryInfo(Path.Combine(_root, folder));
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
            foreach (var file in dir.EnumerateFiles(pattern, options))
            {
                var relative = Path.GetRelativePath(dir.FullName, file.FullName).Replace('\\', '/');
                if (!Regex.IsMatch(relative, folder == "osm" ? @"^[0-9]+/[0-9]+/[0-9]+\.png$" : @"^[0-9A-F]{64}\.tile$"))
                    continue;
                if (_entries.TryAdd(file.FullName, new Entry(file.Length, file.LastAccessTimeUtc)))
                    _bytes += file.Length;
            }
        }
        _loaded = true;
        Trim(_limit);
    }

    private bool IsLinked(DirectoryInfo? dir)
    {
        while (dir != null && !dir.FullName.Equals(Path.GetDirectoryName(_root)!, StringComparison.OrdinalIgnoreCase))
        {
            if (dir.Exists && dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) return true;
            dir = dir.Parent;
        }
        return false;
    }

    private void Trim(long target)
    {
        if (_bytes <= target) return;
        foreach (var (path, entry) in _entries.OrderBy(pair => pair.Value.Used).ToArray())
        {
            try
            {
                if (IsLinked(new FileInfo(path).Directory)) continue;
                File.Delete(path);
                _entries.Remove(path);
                _bytes -= entry.Size;
                if (_bytes <= target) break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public long Usage(bool clear = false)
    {
        lock (_gate)
        {
            Load();
            if (clear)
            {
                _generation++; // Ignore downloads already in flight.
                Trim(0);
            }
            return _bytes;
        }
    }

    public async Task<byte[]?> GetAsync(Uri uri, HttpClient client, CancellationToken ct)
    {
        var osm = uri.Host == "tile.openstreetmap.org";
        var path = osm
            ? Path.Combine(_root, "osm", uri.AbsolutePath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar))
            : Path.Combine(_root, "ofm", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri.AbsoluteUri))) + ".tile");
        if (osm && !Regex.IsMatch(uri.AbsolutePath, @"^/[0-9]+/[0-9]+/[0-9]+\.png$"))
            throw new ArgumentException("Invalid tile path", nameof(uri));

        byte[]? stale = null;
        int generation;
        bool hasEntry;
        lock (_gate)
        {
            Load();
            generation = _generation;
            hasEntry = _entries.TryGetValue(path, out var entry);
            if (hasEntry && entry is not null)
            {
                _entries[path] = entry with { Used = DateTime.UtcNow };
            }
        }

        if (hasEntry)
        {
            try
            {
                var data = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
                if (data.Length > 0)
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < TimeSpan.FromDays(osm ? 7 : 30))
                        return data;
                    stale = data;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        byte[] bytes;
        try
        {
            using var response = await client.GetAsync(uri, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return stale;
            bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (response.Headers.CacheControl?.NoStore == true || bytes.Length == 0 || bytes.Length > _limit)
                return bytes;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return stale; }

        var tmp = path + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (IsLinked(new FileInfo(path).Directory)) return bytes;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);

            lock (_gate)
            {
                if (_generation != generation || IsLinked(new FileInfo(path).Directory))
                {
                    try { File.Delete(tmp); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
                    return bytes;
                }
                if (_bytes + bytes.Length > _limit)
                    Trim(Math.Min(_limit - bytes.Length, _limit * 95 / 100));
                if (_bytes + bytes.Length > _limit)
                {
                    try { File.Delete(tmp); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
                    return bytes;
                }
                File.Move(tmp, path, true);
                if (_entries.Remove(path, out var old)) _bytes -= old.Size;
                _entries[path] = new Entry(bytes.Length, DateTime.UtcNow);
                _bytes += bytes.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(tmp); } catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException) { }
        }
        return bytes;
    }
}
