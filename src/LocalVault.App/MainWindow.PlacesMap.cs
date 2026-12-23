using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LocalVault.App.Localization;
using LocalVault.Core.Models;
using LocalVault.Core.Media;
using Microsoft.Web.WebView2.Core;
using Wpf.Ui.Controls;

namespace LocalVault.App;

public partial class MainWindow
{
    private static readonly HttpClient MapTileHttpClient = CreateMapTileHttpClient();
    private MapTileCache? _mapTileCache;
    private MapTileCache TileCache => _mapTileCache ??= new MapTileCache(_session.Paths.VaultRoot);
    private string _placesViewMode = "map"; // "map" | "list"
    private bool _placesMapInitializing;
    private bool _placesMapInitialized;
    private bool _placesMapReady;
    private bool _mapOnly;
    private List<MediaItem> _cachedGpsMapItems = new();
    private bool _mapHasCurrentItems;
    private HashSet<long>? _selectedMapMediaIds;
    private string? _selectedMapAreaLabel;
    private MediaItem? _pendingMapFocus;
    private int _miniMapVersion;
    private CancellationTokenSource? _miniMapCts;

    private static HttpClient CreateMapTileHttpClient()
    {
        var client = new HttpClient(new HttpClientHandler { AutomaticDecompression = System.Net.DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LocalVault/1.5 (+https://github.com/khoaab112/LocalVault)");
        return client;
    }

    private void OnPlacesViewModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag is not string mode)
            return;

        if (string.Equals(_placesViewMode, mode, StringComparison.OrdinalIgnoreCase))
            return;

        _placesViewMode = mode;
        _selectedMapMediaIds = null;
        _selectedMapAreaLabel = null;
        UpdatePlacesViewModeToggleUi();
        RefreshCurrentView();
    }

    private void UpdatePlacesViewModeToggleUi()
    {
        bool isMap = string.Equals(_placesViewMode, "map", StringComparison.OrdinalIgnoreCase);
        BtnPlacesMapView.Appearance = isMap ? ControlAppearance.Primary : ControlAppearance.Transparent;
        BtnPlacesListView.Appearance = isMap ? ControlAppearance.Transparent : ControlAppearance.Primary;
        BtnPlacesMapView.Content = Strings.T("Bản đồ", "Map");
        BtnPlacesListView.Content = Strings.T("Danh sách", "List");
        UpdateMapOnlyButton();
    }

    private void UpdateMapOnlyButton()
    {
        string label = _mapOnly
            ? Strings.T("Hiện hai thanh công cụ bản đồ", "Show map toolbars")
            : Strings.T("Ẩn hai thanh công cụ bản đồ", "Hide map toolbars");
        BtnMapOnly.ToolTip = label;
        System.Windows.Automation.AutomationProperties.SetName(BtnMapOnly, label);
        BtnMapOnly.Icon = new SymbolIcon(_mapOnly ? SymbolRegular.Eye20 : SymbolRegular.EyeOff20);
        BtnMapOnly.Appearance = _mapOnly ? ControlAppearance.Primary : ControlAppearance.Secondary;
    }

    private void OnMapOnlyClick(object sender, RoutedEventArgs e)
    {
        _mapOnly = !_mapOnly;
        UpdateMapOnlyButton();
        if (_placesMapReady)
            PlacesMapWebView.CoreWebView2?.PostWebMessageAsJson(
                JsonSerializer.Serialize(new { type = "mapOnly", enabled = _mapOnly }));
    }

    private void SetPlacesMapAirspaceHidden(bool hide)
    {
        if (PlacesMapPanel.Visibility != Visibility.Visible)
            return;

        PlacesMapWebView.Visibility = hide ? Visibility.Hidden : Visibility.Visible;
    }

    private long _placesMapCacheWriteVersion = -1;

    private async void ShowPlacesMapAsync(int navVer, bool forceReload = false)
    {
        PlacesMapPanel.Visibility = Visibility.Visible;
        PlacesMapWebView.Visibility = Visibility.Visible;
        PlacesMapFallback.Visibility = Visibility.Collapsed;

        long curWriteVer = _session.ConnectionFactory.WriteVersion;
        if (!forceReload && _placesMapReady && _placesMapCacheWriteVersion == curWriteVer && _cachedGpsMapItems.Count > 0)
        {
            SectionCountLabel.Text = Strings.T(
                $"{_cachedGpsMapItems.Count:N0} mục có GPS • {_placeGroups.Count} địa điểm",
                $"{_cachedGpsMapItems.Count:N0} geotagged • {_placeGroups.Count} places");
            if (_pendingMapFocus is not null)
                await PushPlacesMapDataAsync(fitBounds: false);
            return;
        }

        // v1.0.0: Dùng lightweightForGrid để không kéo theo raw_takeout_json & ocr_text khổng lồ khi mở bản đồ!
        var gpsItems = await Task.Run(() =>
            _session.Repository.QueryMedia(onlyWithGps: true, limit: 100_000, lightweightForGrid: true)
                .Where(m => m.Latitude.HasValue && m.Longitude.HasValue)
                .ToList());

        if (navVer != _navVersion || _currentSection != "places" || _placesViewMode != "map")
            return;

        _cachedGpsMapItems = gpsItems;
        _mapHasCurrentItems = false;
        _placesMapCacheWriteVersion = curWriteVer;
        SectionCountLabel.Text = Strings.T(
            $"{gpsItems.Count:N0} mục có GPS • {_placeGroups.Count} địa điểm",
            $"{gpsItems.Count:N0} geotagged • {_placeGroups.Count} places");

        bool ok = await EnsurePlacesMapInitializedAsync();
        if (!ok)
        {
            PlacesMapWebView.Visibility = Visibility.Collapsed;
            PlacesMapFallback.Visibility = Visibility.Visible;
            return;
        }

        if (_placesMapReady)
            await PushPlacesMapDataAsync(fitBounds: true);
    }

    private async Task<bool> EnsurePlacesMapInitializedAsync()
    {
        if (_placesMapInitialized)
            return true;
        if (_placesMapInitializing)
            return true;

        _placesMapInitializing = true;
        try
        {
            string userDataDir = Path.Combine(_session.Paths.VaultRoot, "cache", "webview2");
            Directory.CreateDirectory(userDataDir);

            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
            await PlacesMapWebView.EnsureCoreWebView2Async(env);

            var core = PlacesMapWebView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;

            string mapAssetsDir = Path.Combine(AppContext.BaseDirectory, "wwwroot", "map");
            core.SetVirtualHostNameToFolderMapping(
                "localvault.map",
                mapAssetsDir,
                CoreWebView2HostResourceAccessKind.Allow);

            Directory.CreateDirectory(_session.Paths.ThumbnailsDirectory);
            core.SetVirtualHostNameToFolderMapping(
                "localvault.thumbs",
                _session.Paths.ThumbnailsDirectory,
                CoreWebView2HostResourceAccessKind.Allow);

            core.AddWebResourceRequestedFilter("https://localvault.tiles/*", CoreWebView2WebResourceContext.All);
            core.AddWebResourceRequestedFilter("https://tiles.mapterhorn.com/*.webp",
                CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            foreach (var path in new[] { "planet/*", "natural_earth/*" })
                core.AddWebResourceRequestedFilter("https://tiles.openfreemap.org/" + path,
                    CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += OnMapTileResourceRequested;
            core.WebMessageReceived += OnMapWebMessageReceived;
            PlacesMapWebView.IsVisibleChanged += (_, _) =>
            {
                if (!PlacesMapWebView.IsVisible && _placesMapReady)
                    PlacesMapWebView.CoreWebView2?.PostWebMessageAsJson("""{"type":"pauseJourney"}""");
            };

            _placesMapInitialized = true;
            core.Navigate("https://localvault.map/index.html");
            return true;
        }
        catch
        {
            _placesMapInitialized = false;
            return false;
        }
        finally
        {
            _placesMapInitializing = false;
        }
    }

    private async void OnMapTileResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            var uri = new Uri(e.Request.Uri);
            if (e.Request.Method != "GET") return;
            byte[]? bytes;
            if (uri.Host is "tiles.openfreemap.org" or "tiles.mapterhorn.com")
            {
                if (Path.GetExtension(uri.AbsolutePath) is not (".pbf" or ".png" or ".webp")) return;
                var cache = TileCache;
                bytes = await Task.Run(() => cache.GetAsync(uri, MapTileHttpClient, CancellationToken.None));
            }
            else
            {
                var segs = uri.AbsolutePath.Trim('/').Split('/');
                if (segs.Length != 3 || !int.TryParse(segs[0], out int z) || z is < 0 or > 18
                    || !int.TryParse(segs[1], out int x) || !segs[2].EndsWith(".png")
                    || !int.TryParse(segs[2][..^4], out int y)) return;
                bytes = await GetOrFetchOsmTileBytesAsync(z, x, y, CancellationToken.None);
            }

            const string headers = "Cache-Control: no-store\r\nAccess-Control-Allow-Origin: https://localvault.map";
            var mime = Path.GetExtension(uri.AbsolutePath) switch
            {
                ".pbf" => "application/vnd.mapbox-vector-tile",
                ".webp" => "image/webp",
                _ => "image/png"
            };
            if (bytes is { Length: > 0 })
            {
                var ms = new MemoryStream(bytes);
                e.Response = PlacesMapWebView.CoreWebView2.Environment.CreateWebResourceResponse(
                    ms, 200, "OK", $"Content-Type: {mime}\r\n{headers}");
            }
            else
            {
                e.Response = PlacesMapWebView.CoreWebView2.Environment.CreateWebResourceResponse(
                    null, 404, "Not Found", headers);
            }
        }
        catch
        {
            try
            {
                e.Response = PlacesMapWebView.CoreWebView2.Environment.CreateWebResourceResponse(
                    null, 500, "Error", "");
            }
            catch { }
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async void OnMapWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            if (e.Source != "https://localvault.map/index.html") return;
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            string? type = root.TryGetProperty("type", out var tProp) ? tProp.GetString() : null;

            if (type is "cacheInfo" or "clearTiles")
            {
                var cache = TileCache;
                var bytes = await Task.Run(() => cache.Usage(type == "clearTiles"));
                PlacesMapWebView.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
                {
                    type = "cacheInfo", bytes, limit = MapTileCache.DefaultLimit
                }));
            }
            else if (type == "ready")
            {
                _mapHasCurrentItems = false;
                _placesMapReady = true;
                await PushPlacesMapDataAsync(fitBounds: true);
            }
            else if ((type is "openMedia" or "openGoogleMaps") && root.TryGetProperty("id", out var idProp) && idProp.TryGetInt64(out long mediaId))
            {
                var item = _cachedGpsMapItems.FirstOrDefault(m => m.Id == mediaId)
                    ?? _session.Repository.GetMediaById(mediaId);
                if (item is not null)
                {
                    if (type == "openGoogleMaps")
                    {
                        if (!item.IsLocked) OpenGoogleMaps(item);
                        return;
                    }
                    _currentMediaItems = _cachedGpsMapItems;
                    if (root.TryGetProperty("tripIds", out var tripIds) && tripIds.ValueKind == JsonValueKind.Array)
                    {
                        var byId = _cachedGpsMapItems.ToDictionary(m => m.Id);
                        var trip = new List<MediaItem>();
                        foreach (var id in tripIds.EnumerateArray())
                            if (id.TryGetInt64(out long key) && byId.TryGetValue(key, out var member))
                                trip.Add(member);
                        if (trip.Contains(item)) _currentMediaItems = trip;
                    }
                    else if (root.TryGetProperty("from", out var from) && root.TryGetProperty("to", out var to))
                    {
                        string? start = from.GetString(), end = to.GetString();
                        _currentMediaItems = _cachedGpsMapItems.Where(m =>
                        {
                            var day = MapDay(m);
                            return (string.IsNullOrEmpty(start) || string.CompareOrdinal(day, start) >= 0)
                                && (string.IsNullOrEmpty(end) || string.CompareOrdinal(day, end) <= 0);
                        }).ToList();
                    }
                    _ = OpenViewerAsync(item);
                }
            }
            else if (type == "openCluster" && root.TryGetProperty("ids", out var idsProp) && idsProp.ValueKind == JsonValueKind.Array)
            {
                var idSet = new HashSet<long>();
                foreach (var el in idsProp.EnumerateArray())
                {
                    if (el.TryGetInt64(out long id))
                        idSet.Add(id);
                }

                if (idSet.Count > 0)
                {
                    string? label = root.TryGetProperty("label", out var lProp) ? lProp.GetString() : null;
                    _selectedMapMediaIds = idSet;
                    _selectedMapAreaLabel = string.IsNullOrWhiteSpace(label)
                        ? Strings.T("Khu vực trên bản đồ", "Map area")
                        : label;
                    RefreshCurrentView();
                }
            }
        }
        catch { }
    }

    private static string MapDay(MediaItem m) => (m.DateTakenUtc ?? m.ImportedAtUtc).ToLocalTime()
        .ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private async Task PushPlacesMapDataAsync(bool fitBounds)
    {
        if (!_placesMapInitialized || !_placesMapReady || PlacesMapWebView.CoreWebView2 is null)
            return;

        bool isLight = string.Equals(_session.Config.Theme, "Light", StringComparison.OrdinalIgnoreCase);
        string lang = string.Equals(_session.Config.Language, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "vi";

        static object MapItem(MediaItem m)
        {
            string thumbRel = string.Empty;
            if (!string.IsNullOrWhiteSpace(m.ThumbnailRelativePath))
            {
                thumbRel = m.ThumbnailRelativePath.Replace('\\', '/');
                if (thumbRel.StartsWith("thumbnails/", StringComparison.OrdinalIgnoreCase))
                    thumbRel = thumbRel["thumbnails/".Length..];
            }

            string placeLabel = string.IsNullOrWhiteSpace(m.PlaceCity)
                ? (m.PlaceCountry ?? string.Empty)
                : (string.IsNullOrWhiteSpace(m.PlaceCountry) ? m.PlaceCity : $"{m.PlaceCity}, {m.PlaceCountry}");

            return new
            {
                id = m.Id,
                day = MapDay(m),
                taken = m.DateTakenUtc?.Ticks / TimeSpan.TicksPerMillisecond,
                city = m.PlaceCity,
                country = m.PlaceCountry,
                lat = m.Latitude!.Value,
                lng = m.Longitude!.Value,
                thumb = thumbRel,
                isVideo = m.MediaType == MediaKind.Video,
                name = m.OriginalFileName,
                place = placeLabel
            };
        }

        var focus = _pendingMapFocus;
        _pendingMapFocus = null;
        var snapshot = _cachedGpsMapItems;
        bool reuseItems = focus is not null && _mapHasCurrentItems;

        string json = JsonSerializer.Serialize(new
        {
            theme = isLight ? "light" : "dark",
            lang,
            mapOnly = _mapOnly,
            fitBounds = fitBounds && focus is null,
            // Never expose a locked thumbnail or a viewer link in the public Places view.
            focus = focus is null ? null : focus.IsLocked
                ? (object)new { lat = focus.Latitude, lng = focus.Longitude }
                : MapItem(focus),
            focusZoom = 15,
            reuseItems,
            items = reuseItems ? null : snapshot.Select(MapItem)
        });

        try
        {
            var result = await PlacesMapWebView.CoreWebView2.ExecuteScriptAsync($"window.lvSetState({json}); true;");
            if (!reuseItems && ReferenceEquals(snapshot, _cachedGpsMapItems))
                _mapHasCurrentItems = result == "true";
        }
        catch { _mapHasCurrentItems = false; }
    }

    private async Task<byte[]?> GetOrFetchOsmTileBytesAsync(int z, int x, int y, CancellationToken ct)
    {
        int n = 1 << z;
        int wrappedX = ((x % n) + n) % n;
        if (y < 0 || y >= n)
            return null;

        var cache = TileCache;
        var uri = new Uri($"https://tile.openstreetmap.org/{z}/{wrappedX}/{y}.png");
        return await Task.Run(() => cache.GetAsync(uri, MapTileHttpClient, ct), ct);
    }

    private void CancelInfoMiniMapLoad()
    {
        Interlocked.Increment(ref _miniMapVersion);
        try { _miniMapCts?.Cancel(); } catch { }
        _miniMapCts?.Dispose();
        _miniMapCts = null;
    }

    private async void LoadInfoMiniMapAsync(double latitude, double longitude)
    {
        CancelInfoMiniMapLoad();
        int ver = Interlocked.Increment(ref _miniMapVersion);
        var cts = new CancellationTokenSource();
        _miniMapCts = cts;
        var ct = cts.Token;

        const int zoom = 14;
        const int width = 304;
        const int height = 186;
        const double tileSize = 256.0;

        int n = 1 << zoom;
        double exactX = (longitude + 180.0) / 360.0 * n;
        double latClamped = Math.Clamp(latitude, -85.0511, 85.0511);
        double latRad = latClamped * Math.PI / 180.0;
        double exactY = (1.0 - Math.Log(Math.Tan(latRad) + 1.0 / Math.Cos(latRad)) / Math.PI) / 2.0 * n;

        int centerTileX = (int)Math.Floor(exactX);
        int centerTileY = (int)Math.Floor(exactY);
        double offsetPxX = (exactX - centerTileX) * tileSize;
        double offsetPxY = (exactY - centerTileY) * tileSize;

        var neededTiles = new List<(int Tx, int Ty, double DrawX, double DrawY)>();
        for (int dx = -1; dx <= 1; dx++)
        {
            for (int dy = -1; dy <= 1; dy++)
            {
                double drawX = (width / 2.0) - offsetPxX + dx * tileSize;
                double drawY = (height / 2.0) - offsetPxY + dy * tileSize;
                if (drawX + tileSize > 0 && drawX < width && drawY + tileSize > 0 && drawY < height)
                    neededTiles.Add((centerTileX + dx, centerTileY + dy, drawX, drawY));
            }
        }

        try
        {
            var fetchTasks = neededTiles.Select(async t =>
            {
                var bytes = await GetOrFetchOsmTileBytesAsync(zoom, t.Tx, t.Ty, ct);
                BitmapImage? bmp = null;
                if (bytes is { Length: > 0 } && !ct.IsCancellationRequested)
                {
                    try { bmp = LoadBitmapFromBytes(bytes); } catch { }
                }
                return (t.DrawX, t.DrawY, Bitmap: bmp);
            }).ToArray();

            var results = await Task.WhenAll(fetchTasks);
            if (ct.IsCancellationRequested || ver != _miniMapVersion)
                return;

            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(232, 238, 245)), null, new Rect(0, 0, width, height));
                foreach (var r in results)
                {
                    if (r.Bitmap is not null)
                        dc.DrawImage(r.Bitmap, new Rect(r.DrawX, r.DrawY, tileSize, tileSize));
                }
            }

            var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();

            if (ver == _miniMapVersion && ViewerInfoPanel.Visibility == Visibility.Visible)
                InfoMiniMapImage.Source = rtb;
        }
        catch { }
    }

    private void OnInfoMiniMapClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewingMedia is not { Latitude: not null, Longitude: not null })
            return;

        _mapOnly = false;
        _pendingMapFocus = _viewingMedia;

        CloseViewer();
        ClearSelection();
        _currentSection = "places";
        _placesViewMode = "map";
        _selectedPlaceKey = null;
        _selectedMapMediaIds = null;
        _selectedMapAreaLabel = null;
        RefreshCurrentView();
    }

    private void OnOpenGoogleMapsClick(object sender, RoutedEventArgs e) => OpenGoogleMaps(_viewingMedia);

    private static void OpenGoogleMaps(MediaItem? item)
    {
        if (item is not { Latitude: not null, Longitude: not null })
            return;

        string lat = item.Latitude.Value.ToString("F6", System.Globalization.CultureInfo.InvariantCulture);
        string lng = item.Longitude.Value.ToString("F6", System.Globalization.CultureInfo.InvariantCulture);
        string url = $"https://www.google.com/maps/search/?api=1&query={lat},{lng}";

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch { }
    }
}
