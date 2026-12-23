using System.Net;
using LocalVault.Core.Media;

namespace LocalVault.Core.Tests;

public class MapTileCacheTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lv-tiles-").FullName;
    private readonly Uri _a = new("https://tile.openstreetmap.org/3/2/1.png");
    private readonly Uri _b = new("https://tiles.openfreemap.org/planet/v1/2/1/2.pbf");
    private readonly Uri _c = new("https://tiles.openfreemap.org/planet/v2/2/1/2.pbf");

    private sealed class Handler : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[5]) });
        }
    }

    [Fact]
    public async Task EvictsColdTilesAcrossProvidersAndPreservesOtherFiles()
    {
        var handler = new Handler();
        using var client = new HttpClient(handler);
        var cache = new MapTileCache(_root, 10);
        foreach (var uri in new[] { _a, _b, _a, _c, _a })
            Assert.Equal(5, (await cache.GetAsync(uri, client, default))!.Length);
        Assert.Equal(3, handler.Requests);
        Assert.Equal(10, cache.Usage());
        var other = Path.Combine(_root, "cache", "map_tiles", "osm", "notes.txt");
        File.WriteAllText(other, "keep");
        var reopened = new MapTileCache(_root, 10);
        Assert.Equal(10, reopened.Usage());
        Assert.Equal(0, reopened.Usage(clear: true));
        Assert.True(File.Exists(other));
    }

    [Fact]
    public async Task ImageryAndElevationUseSeparateEntriesWithinSharedLimit()
    {
        var handler = new Handler();
        using var client = new HttpClient(handler);
        var cache = new MapTileCache(_root, 10);
        var imagery = new Uri("https://tiles.mapterhorn.com/imagery/2/1/2.webp");
        var elevation = new Uri("https://tiles.mapterhorn.com/2/1/2.webp");
        foreach (var uri in new[] { imagery, elevation, imagery, elevation })
            await cache.GetAsync(uri, client, default);
        Assert.Equal(2, handler.Requests);
        Assert.Equal(10, cache.Usage());
        await cache.GetAsync(_b, client, default);
        Assert.Equal(10, cache.Usage());
    }

    [Fact]
    public async Task OversizedTileIsDisplayedWithoutExceedingQuota()
    {
        using var client = new HttpClient(new Handler());
        var cache = new MapTileCache(_root, 4);
        Assert.Equal(5, (await cache.GetAsync(_b, client, default))!.Length);
        Assert.Equal(0, cache.Usage());
    }

    public void Dispose() => Directory.Delete(_root, true);
}
