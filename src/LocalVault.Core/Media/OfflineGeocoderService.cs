using System.Globalization;
using System.IO.Compression;
using LocalVault.Core.Data;

namespace LocalVault.Core.Media;

public readonly record struct GeoLookupResult(string PlaceName, string CountryName, string CountryCode, double DistanceKm, string? Region = null);

/// <summary>
/// Bộ phân giải tọa độ GPS -> Tên địa danh 100% Offline (GeoNames v2: ~3.1 MB, 183.000+ đơn vị hành chính & thành phố):
/// - Việt Nam: dùng trực tiếp hệ thống Quận/Huyện/Thành phố chính thức (ADM2 / ADM3 ánh xạ về huyện cha + 34 tỉnh/TP sau sáp nhập 2025)
///   → Không còn bị gán nhầm vào tên thôn/xóm nhỏ (như Phú Cu, Xuân Trùng, Đồng Chùa, Văn Trì...)
/// - Thế giới: dùng cities1000 kèm tên tỉnh/bang và quốc gia
/// - Nạp lười (lazy load) 1 lần vào lưới không gian 1°x1° trong RAM (~80ms), tra cứu < 0.01ms mỗi ảnh.
/// </summary>
public sealed class OfflineGeocoderService
{
    private readonly record struct GeoPoint(float Lat, float Lon, string Name, string CountryCode, string Region, int Population, byte Tier);

    private static readonly Dictionary<string, string> CountryNamesVi = new(StringComparer.OrdinalIgnoreCase)
    {
        ["VN"] = "Việt Nam",
        ["JP"] = "Nhật Bản",
        ["KR"] = "Hàn Quốc",
        ["CN"] = "Trung Quốc",
        ["TW"] = "Đài Loan",
        ["TH"] = "Thái Lan",
        ["SG"] = "Singapore",
        ["MY"] = "Malaysia",
        ["ID"] = "Indonesia",
        ["PH"] = "Philippines",
        ["LA"] = "Lào",
        ["KH"] = "Campuchia",
        ["US"] = "Hoa Kỳ",
        ["GB"] = "Anh",
        ["FR"] = "Pháp",
        ["DE"] = "Đức",
        ["IT"] = "Ý",
        ["ES"] = "Tây Ban Nha",
        ["CH"] = "Thụy Sĩ",
        ["AU"] = "Úc",
        ["CA"] = "Canada",
        ["NZ"] = "New Zealand",
        ["RU"] = "Nga",
        ["IN"] = "Ấn Độ"
    };

    private readonly string _databaseGzPath;
    private readonly object _loadLock = new();
    private readonly object _refreshLock = new();
    private volatile Dictionary<int, List<GeoPoint>>? _grid;
    private volatile bool _loadAttempted;

    public bool IsDatabaseAvailable => File.Exists(_databaseGzPath);

    public OfflineGeocoderService(string databaseGzPath)
    {
        _databaseGzPath = databaseGzPath;
    }

    public GeoLookupResult? Lookup(double latitude, double longitude, double maxRadiusKm = 60.0)
    {
        if (double.IsNaN(latitude) || double.IsNaN(longitude) || (Math.Abs(latitude) < 1e-6 && Math.Abs(longitude) < 1e-6))
            return null;

        EnsureLoaded();
        if (_grid is null || _grid.Count == 0)
            return null;

        int latCell = (int)Math.Floor(latitude);
        int lonCell = (int)Math.Floor(longitude);

        GeoPoint? best = null;
        double bestDistKm = double.MaxValue;

        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                int key = CellKey(latCell + dy, lonCell + dx);
                if (!_grid.TryGetValue(key, out var bucket))
                    continue;

                foreach (var pt in bucket)
                {
                    double distKm = HaversineKm(latitude, longitude, pt.Lat, pt.Lon);
                    if (distKm > maxRadiusKm)
                        continue;

                    if (distKm < bestDistKm)
                    {
                        bestDistKm = distKm;
                        best = pt;
                    }
                }
            }
        }

        if (best is null)
            return null;

        string countryBase = ResolveCountryName(best.Value.CountryCode);
        string region = best.Value.Region;
        string displayCountry = !string.IsNullOrWhiteSpace(region) && !string.Equals(region, best.Value.Name, StringComparison.OrdinalIgnoreCase)
            ? $"{region}, {countryBase}"
            : countryBase;

        return new GeoLookupResult(best.Value.Name, displayCountry, best.Value.CountryCode, bestDistKm, region);
    }

    /// <summary>
    /// Tự động điền tên địa danh offline cho mọi ảnh/video đã có tọa độ GPS nhưng chưa có place_city trong DB.
    /// </summary>
    public int BackfillMissingPlaces(VaultRepository repo)
    {
        if (!IsDatabaseAvailable)
            return 0;

        var items = repo.GetMediaWithMissingPlaceNames(limit: 10000);
        if (items.Count == 0)
            return 0;

        int updated = 0;
        foreach (var (mediaId, lat, lon) in items)
        {
            var res = Lookup(lat, lon);
            if (res.HasValue)
            {
                repo.UpdateMediaPlace(mediaId, res.Value.PlaceName, res.Value.CountryName);
                updated++;
            }
        }
        return updated;
    }

    /// <summary>
    /// Tính lại toàn bộ tên địa danh khi nâng cấp cơ sở dữ liệu GeoNames mới (v1 -> v2).
    /// </summary>
    public int RefreshAllPlaces(VaultRepository repo)
    {
        if (!IsDatabaseAvailable)
            return 0;

        var items = repo.GetAllMediaWithGps(limit: 50000);
        if (items.Count == 0)
            return 0;

        int updated = 0;
        foreach (var (mediaId, lat, lon) in items)
        {
            var res = Lookup(lat, lon);
            if (res.HasValue)
            {
                repo.UpdateMediaPlace(mediaId, res.Value.PlaceName, res.Value.CountryName);
                updated++;
            }
        }
        return updated;
    }

    /// <summary>
    /// Đảm bảo DB địa danh đã được nâng cấp lên chuẩn GeoNames v2 (tự chạy lại đúng 1 lần, an toàn đa luồng).
    /// </summary>
    public int EnsureUpToDate(VaultRepository repo, string markerPath)
    {
        if (!IsDatabaseAvailable)
            return 0;

        lock (_refreshLock)
        {
            if (!File.Exists(markerPath))
            {
                int count = RefreshAllPlaces(repo);
                string? dir = Path.GetDirectoryName(markerPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(markerPath, DateTime.UtcNow.ToString("O"));
                return count;
            }
            return BackfillMissingPlaces(repo);
        }
    }

    private void EnsureLoaded()
    {
        if (_loadAttempted)
            return;

        lock (_loadLock)
        {
            if (_loadAttempted)
                return;

            try
            {
                if (!File.Exists(_databaseGzPath))
                    return;

                var grid = new Dictionary<int, List<GeoPoint>>(16384);
                using var fs = new FileStream(_databaseGzPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 64);
                using var gz = new GZipStream(fs, CompressionMode.Decompress);
                using var sr = new StreamReader(gz);

                string? line;
                while ((line = sr.ReadLine()) is not null)
                {
                    if (string.IsNullOrWhiteSpace(line))
                        continue;

                    var parts = line.Split('\t');
                    if (parts.Length < 4)
                        continue;

                    if (!float.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out float lat) ||
                        !float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out float lon))
                        continue;

                    string name = parts[2].Trim();
                    string cc = parts[3].Trim();
                    string region = string.Empty;
                    int pop = 0;
                    byte tier = 2;

                    if (parts.Length >= 7)
                    {
                        // Định dạng v2: lat \t lon \t name \t cc \t region \t pop \t tier
                        region = parts[4].Trim();
                        int.TryParse(parts[5], out pop);
                        byte.TryParse(parts[6], out tier);
                    }
                    else if (parts.Length >= 5)
                    {
                        // Tương thích ngược v1
                        int.TryParse(parts[4], out pop);
                    }

                    if (string.IsNullOrEmpty(name))
                        continue;

                    int key = CellKey((int)Math.Floor(lat), (int)Math.Floor(lon));
                    if (!grid.TryGetValue(key, out var list))
                    {
                        list = new List<GeoPoint>(8);
                        grid[key] = list;
                    }
                    list.Add(new GeoPoint(lat, lon, name, cc, region, pop, tier));
                }

                _grid = grid;
            }
            catch
            {
                _grid = null;
            }
            finally
            {
                // LV-026: Publish _loadAttempted ONLY after _grid is assigned so concurrent Lookup() callers wait for load completion.
                _loadAttempted = true;
            }
        }
    }

    private static int CellKey(int latFloor, int lonFloor) => (latFloor + 90) * 1000 + (lonFloor + 180);

    private static string ResolveCountryName(string countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
            return string.Empty;
        if (CountryNamesVi.TryGetValue(countryCode, out string? vi))
            return vi;
        try
        {
            return new RegionInfo(countryCode).DisplayName;
        }
        catch
        {
            return countryCode;
        }
    }

    private static double HaversineKm(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371.0;
        double dLat = (lat2 - lat1) * (Math.PI / 180.0);
        double dLon = (lon2 - lon1) * (Math.PI / 180.0);
        double a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
                   + Math.Cos(lat1 * (Math.PI / 180.0)) * Math.Cos(lat2 * (Math.PI / 180.0))
                   * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * R * Math.Asin(Math.Min(1.0, Math.Sqrt(a)));
    }
}
