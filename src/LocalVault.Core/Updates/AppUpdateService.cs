using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LocalVault.Core.Configuration;
using LocalVault.Core.Deployment;

namespace LocalVault.Core.Updates;

public sealed record AppUpdateInfo(
    Version CurrentVersion,
    Version LatestVersion,
    string TagName,
    string ReleaseTitle,
    string ReleaseNotes,
    string ReleasePageUrl,
    string? DownloadAssetName,
    string? DownloadUrl,
    long DownloadSizeBytes,
    string? ExpectedSha256,
    DateTimeOffset? PublishedAtUtc);

public sealed record AppUpdateCheckResult(
    bool Succeeded,
    bool HasUpdate,
    Version CurrentVersion,
    AppUpdateInfo? Update,
    string? ErrorMessage = null);

public sealed record AppUpdateProgress(
    string StageText,
    long BytesReceived,
    long TotalBytes)
{
    public double Percent => TotalBytes > 0
        ? Math.Clamp((double)BytesReceived / TotalBytes * 100.0, 0.0, 100.0)
        : 0.0;
}

/// <summary>
/// Kiểm tra, tải về (có xác minh SHA-256 nếu có digest), giải nén và chuẩn bị script cập nhật an toàn
/// từ GitHub Releases. Tự bỏ qua im lặng khi không có mạng để không ảnh hưởng trải nghiệm offline.
/// </summary>
public sealed class AppUpdateService
{
    private static readonly HttpClient Http = CreateClient();

    private readonly VaultPaths _paths;
    private readonly VaultConfig _config;

    public AppUpdateService(VaultPaths paths, VaultConfig config)
    {
        _paths = paths;
        _config = config;
    }

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("LocalVault-Updater/1.0");
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    public Version GetCurrentVersion()
    {
        var appVer = PortableDeployerService.ReadAppVersion(_paths.AppDirectory)
            ?? PortableDeployerService.ReadAppVersion(AppContext.BaseDirectory);
        if (appVer is not null)
            return appVer;

        var asmVer = typeof(AppUpdateService).Assembly.GetName().Version;
        return asmVer is not null
            ? new Version(asmVer.Major, asmVer.Minor, Math.Max(0, asmVer.Build))
            : new Version(0, 5, 0);
    }

    public async Task<AppUpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
    {
        var current = GetCurrentVersion();
        string repo = string.IsNullOrWhiteSpace(_config.UpdateRepository)
            ? "khoaab112/LocalVault"
            : _config.UpdateRepository.Trim().Trim('/');

        string url = $"https://api.github.com/repos/{repo}/releases/latest";

        try
        {
            using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new AppUpdateCheckResult(
                    Succeeded: false,
                    HasUpdate: false,
                    CurrentVersion: current,
                    Update: null,
                    ErrorMessage: $"Chưa tìm thấy bản phát hành mới ({(int)resp.StatusCode}).");
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var update = ParseReleaseJson(json, current);
            if (update is null)
            {
                return new AppUpdateCheckResult(true, false, current, null);
            }

            bool hasNewer = CompareThreePart(update.LatestVersion, current) > 0;
            return new AppUpdateCheckResult(true, hasNewer, current, hasNewer ? update : null);
        }
        catch (OperationCanceledException)
        {
            return new AppUpdateCheckResult(false, false, current, null, "Đã hủy kiểm tra cập nhật.");
        }
        catch (Exception ex)
        {
            return new AppUpdateCheckResult(false, false, current, null, ex.Message);
        }
    }

    public static AppUpdateInfo? ParseReleaseJson(string json, Version currentVersion)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var tagEl) ? (tagEl.GetString() ?? string.Empty) : string.Empty;
            if (!TryParseVersion(tag, out var latest))
                return null;

            string title = root.TryGetProperty("name", out var nameEl) ? (nameEl.GetString() ?? tag) : tag;
            string body = root.TryGetProperty("body", out var bodyEl) ? (bodyEl.GetString() ?? string.Empty) : string.Empty;
            string htmlUrl = root.TryGetProperty("html_url", out var htmlEl) ? (htmlEl.GetString() ?? string.Empty) : string.Empty;
            DateTimeOffset? published = null;
            if (root.TryGetProperty("published_at", out var pubEl) &&
                DateTimeOffset.TryParse(pubEl.GetString(), out var dto))
            {
                published = dto;
            }

            string? assetName = null;
            string? downloadUrl = null;
            long assetSize = 0;
            string? sha256 = null;

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                // Ưu tiên gói update nhẹ (chứa "update" và .zip), sau đó tới bất kỳ gói .zip nào
                JsonElement? bestZip = null;
                foreach (var a in assets.EnumerateArray())
                {
                    string aName = a.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? string.Empty) : string.Empty;
                    if (!aName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (aName.Contains("update", StringComparison.OrdinalIgnoreCase))
                    {
                        bestZip = a;
                        break;
                    }
                    bestZip ??= a;
                }

                if (bestZip is { } chosen)
                {
                    assetName = chosen.TryGetProperty("name", out var cn) ? cn.GetString() : null;
                    downloadUrl = chosen.TryGetProperty("browser_download_url", out var cu) ? cu.GetString() : null;
                    if (chosen.TryGetProperty("size", out var cs) && cs.TryGetInt64(out long sz))
                        assetSize = sz;

                    if (chosen.TryGetProperty("digest", out var cd))
                    {
                        string? rawDigest = cd.GetString();
                        if (!string.IsNullOrWhiteSpace(rawDigest) &&
                            rawDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        {
                            sha256 = rawDigest["sha256:".Length..].Trim();
                        }
                    }
                }
            }

            return new AppUpdateInfo(
                CurrentVersion: currentVersion,
                LatestVersion: latest,
                TagName: tag,
                ReleaseTitle: string.IsNullOrWhiteSpace(title) ? tag : title,
                ReleaseNotes: body.Trim(),
                ReleasePageUrl: htmlUrl,
                DownloadAssetName: assetName,
                DownloadUrl: downloadUrl,
                DownloadSizeBytes: assetSize,
                ExpectedSha256: sha256,
                PublishedAtUtc: published);
        }
        catch
        {
            return null;
        }
    }

    public async Task<string> DownloadAndStageUpdateAsync(
        AppUpdateInfo update,
        IProgress<AppUpdateProgress>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.DownloadUrl))
            throw new InvalidOperationException("Bản phát hành này chưa đính kèm tệp cập nhật (.zip).");

        // Bắt buộc có mã băm SHA-256 hợp lệ (64 ký tự hex) trước khi tự động tải, giải nén & thay thế thư mục app/
        if (string.IsNullOrWhiteSpace(update.ExpectedSha256) ||
            update.ExpectedSha256.Length != 64 ||
            !update.ExpectedSha256.All(char.IsAsciiHexDigit))
        {
            throw new InvalidOperationException(
                "Bản phát hành chưa có mã xác minh SHA-256 (digest). Đã chặn tự động cập nhật để bảo vệ ứng dụng; vui lòng mở trang Release để kiểm tra và tải thủ công.");
        }

        string updatesDir = Path.Combine(_paths.StagingDirectory, "updates");
        Directory.CreateDirectory(updatesDir);

        string safeName = string.IsNullOrWhiteSpace(update.DownloadAssetName)
            ? $"LocalVault_v{update.LatestVersion.ToString(3)}.zip"
            : Path.GetFileName(update.DownloadAssetName);
        string zipPath = Path.Combine(updatesDir, safeName);
        string tmpZip = zipPath + ".part";

        using (var downloadClient = new HttpClient { Timeout = TimeSpan.FromMinutes(20) })
        {
            downloadClient.DefaultRequestHeaders.UserAgent.ParseAdd("LocalVault-Updater/1.0");
            using var resp = await downloadClient.GetAsync(update.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            long totalBytes = resp.Content.Headers.ContentLength ?? update.DownloadSizeBytes;
            long received = 0;

            await using (var remote = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var local = new FileStream(tmpZip, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 64, true))
            {
                byte[] buffer = new byte[1024 * 64];
                int read;
                while ((read = await remote.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await local.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    received += read;
                    progress?.Report(new AppUpdateProgress("Đang tải bản cập nhật...", received, totalBytes));
                }
            }
        }

        // Bắt buộc xác minh SHA-256 cho tệp cập nhật tải về trước khi giải nén & chạy script thay thế app/
        progress?.Report(new AppUpdateProgress("Đang xác minh tính toàn vẹn tệp tải về (SHA-256)...", 100, 100));
        string actualSha = await ComputeSha256HexAsync(tmpZip, ct).ConfigureAwait(false);
        if (!string.Equals(actualSha, update.ExpectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(tmpZip); } catch { }
            throw new IOException("Tệp cập nhật tải về không khớp mã SHA-256. Đã hủy để bảo vệ ứng dụng.");
        }

        if (File.Exists(zipPath))
            File.Delete(zipPath);
        File.Move(tmpZip, zipPath, overwrite: true);

        progress?.Report(new AppUpdateProgress("Đang giải nén gói cập nhật...", 100, 100));
        string extractDir = Path.Combine(updatesDir, $"extract_{update.LatestVersion.ToString(3)}");
        if (Directory.Exists(extractDir))
            Directory.Delete(extractDir, recursive: true);
        Directory.CreateDirectory(extractDir);

        await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true), ct).ConfigureAwait(false);
        return extractDir;
    }

    /// <summary>
    /// Khởi chạy script PowerShell tách rời để chờ app hiện tại thoát hẳn, tự sao lưu DB,
    /// thay thế thư mục app/ an toàn (có rollback nếu lỗi) rồi mở lại LocalVault.exe.
    /// </summary>
    public void LaunchDetachedUpdater(string extractedDir, int currentProcessId)
    {
        string sourceAppDir = ResolveSourceAppDirectory(extractedDir)
            ?? throw new InvalidDataException("Gói cập nhật không chứa thư mục ứng dụng hợp lệ (thiếu LocalVault.App.exe).");

        string? sourceLauncher = FindOptionalFile(extractedDir, "LocalVault.exe");
        string? sourceModelsDir = FindOptionalDirectory(extractedDir, "models");

        string updatesDir = Path.Combine(_paths.StagingDirectory, "updates");
        Directory.CreateDirectory(updatesDir);
        string scriptPath = Path.Combine(updatesDir, "apply_update.ps1");

        string vaultRootEsc = EscapePs(VaultPaths.NormalizeRootPath(_paths.VaultRoot));
        string srcAppEsc = EscapePs(Path.GetFullPath(sourceAppDir));
        string srcLauncherEsc = sourceLauncher is not null ? EscapePs(Path.GetFullPath(sourceLauncher)) : string.Empty;
        string srcModelsEsc = sourceModelsDir is not null ? EscapePs(Path.GetFullPath(sourceModelsDir)) : string.Empty;
        string updatesDirEsc = EscapePs(Path.GetFullPath(updatesDir));
        string errorLogEsc = EscapePs(Path.Combine(_paths.LogsDirectory, "update_error.log"));

        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine("Set-Location $env:TEMP");
        sb.AppendLine($"$vaultRoot = '{vaultRootEsc}'");
        sb.AppendLine($"$srcApp = '{srcAppEsc}'");
        sb.AppendLine($"$srcLauncher = '{srcLauncherEsc}'");
        sb.AppendLine($"$srcModels = '{srcModelsEsc}'");
        sb.AppendLine($"$updatesDir = '{updatesDirEsc}'");
        sb.AppendLine($"$errorLog = '{errorLogEsc}'");
        sb.AppendLine($"$targetPid = {currentProcessId}");
        sb.AppendLine("""
            for ($i = 0; $i -lt 60; $i++) {
                if (-not (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)) { break }
                Start-Sleep -Milliseconds 300
            }
            Start-Sleep -Milliseconds 600

            $appDir = Join-Path $vaultRoot 'app'
            $oldApp = Join-Path $vaultRoot ('app_old_tmp_' + [guid]::NewGuid().ToString('N').Substring(0, 8))
            $stagingApp = Join-Path $vaultRoot ('app_updating_' + [guid]::NewGuid().ToString('N').Substring(0, 8))

            $swapped = $false
            try {
                New-Item -ItemType Directory -Path $stagingApp -Force | Out-Null
                Copy-Item (Join-Path $srcApp '*') $stagingApp -Recurse -Force

                if (Test-Path $appDir) {
                    $movedOld = $false
                    for ($retry = 0; $retry -lt 8; $retry++) {
                        try {
                            Move-Item $appDir $oldApp -Force
                            $movedOld = $true
                            break
                        } catch {
                            Start-Sleep -Milliseconds 500
                        }
                    }
                    if (-not $movedOld) { throw "Không thể di chuyển thư mục app cũ (đang bị khóa bởi tiến trình khác)." }
                }
                Move-Item $stagingApp $appDir -Force
                $swapped = $true

                if ($srcModels -and (Test-Path $srcModels)) {
                    $dstModels = Join-Path $vaultRoot 'models'
                    New-Item -ItemType Directory -Path $dstModels -Force | Out-Null
                    Copy-Item (Join-Path $srcModels '*') $dstModels -Recurse -Force
                }

                if ($srcLauncher -and (Test-Path $srcLauncher)) {
                    Copy-Item $srcLauncher (Join-Path $vaultRoot 'LocalVault.exe') -Force
                }

                if (Test-Path $oldApp) {
                    Remove-Item $oldApp -Recurse -Force -ErrorAction SilentlyContinue
                }
            } catch {
                try {
                    $logDir = Split-Path -Parent $errorLog
                    if ($logDir) { New-Item -ItemType Directory -Path $logDir -Force | Out-Null }
                    Add-Content -Path $errorLog -Value ("[" + (Get-Date -Format 'o') + "] Update failed: " + $_.Exception.Message)
                } catch {}
                if ($swapped -and (Test-Path $oldApp)) {
                    if (Test-Path $appDir) { Remove-Item $appDir -Recurse -Force -ErrorAction SilentlyContinue }
                    Move-Item $oldApp $appDir -Force -ErrorAction SilentlyContinue
                }
                if (Test-Path $stagingApp) { Remove-Item $stagingApp -Recurse -Force -ErrorAction SilentlyContinue }
            }

            $launcher = Join-Path $vaultRoot 'LocalVault.exe'
            if (Test-Path $launcher) {
                Start-Process -FilePath $launcher -WorkingDirectory $vaultRoot
            } else {
                Start-Process -FilePath (Join-Path $appDir 'LocalVault.App.exe') -WorkingDirectory $appDir
            }

            Start-Sleep -Seconds 2
            Remove-Item $updatesDir -Recurse -Force -ErrorAction SilentlyContinue
            """);

        File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        // QUAN TRỌNG: Đặt WorkingDirectory = TEMP để powershell.exe KHÔNG giữ handle khóa lên thư mục app\ cần thay thế!
        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\"",
            WorkingDirectory = Path.GetTempPath(),
            UseShellExecute = false,
            CreateNoWindow = true
        });
    }

    /// <summary>
    /// Đọc và lưu trữ (archive) nhật ký lỗi của lần cập nhật trước (nếu script apply_update.ps1 gặp sự cố và rollback)
    /// để hiển thị cảnh báo rõ ràng cho người dùng khi ứng dụng mở lại.
    /// </summary>
    public string? ConsumeLastUpdateError()
    {
        string errorLog = Path.Combine(_paths.LogsDirectory, "update_error.log");
        if (!File.Exists(errorLog))
            return null;

        try
        {
            string content = File.ReadAllText(errorLog).Trim();
            string archived = Path.Combine(
                _paths.LogsDirectory,
                $"update_error_{DateTime.UtcNow:yyyyMMdd_HHmmss}.archived.log");
            File.Move(errorLog, archived, overwrite: true);
            return string.IsNullOrWhiteSpace(content) ? null : content;
        }
        catch
        {
            return null;
        }
    }

    private static string? ResolveSourceAppDirectory(string extractedDir)
    {
        foreach (string candidate in new[]
        {
            Path.Combine(extractedDir, "payload", "app"),
            Path.Combine(extractedDir, "app"),
            extractedDir
        })
        {
            if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "LocalVault.App.exe")))
                return candidate;
        }
        return null;
    }

    private static string? FindOptionalFile(string extractedDir, string fileName)
    {
        foreach (string candidate in new[]
        {
            Path.Combine(extractedDir, "payload", fileName),
            Path.Combine(extractedDir, fileName)
        })
        {
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static string? FindOptionalDirectory(string extractedDir, string dirName)
    {
        foreach (string candidate in new[]
        {
            Path.Combine(extractedDir, "payload", dirName),
            Path.Combine(extractedDir, dirName)
        })
        {
            if (Directory.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static string EscapePs(string s) => s.Replace("'", "''");

    private static async Task<string> ComputeSha256HexAsync(string filePath, CancellationToken ct)
    {
        using var sha = SHA256.Create();
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 64, true);
        byte[] hash = await sha.ComputeHashAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool TryParseVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string clean = raw.Trim().TrimStart('v', 'V');
        int sep = clean.IndexOfAny(new[] { '+', '-' });
        if (sep > 0)
            clean = clean[..sep];

        if (Version.TryParse(clean, out var v))
        {
            version = new Version(v.Major, v.Minor, Math.Max(0, v.Build));
            return true;
        }
        return false;
    }

    public static int CompareThreePart(Version a, Version b)
    {
        int c = a.Major.CompareTo(b.Major);
        if (c != 0) return c;
        c = a.Minor.CompareTo(b.Minor);
        if (c != 0) return c;
        return Math.Max(0, a.Build).CompareTo(Math.Max(0, b.Build));
    }
}
