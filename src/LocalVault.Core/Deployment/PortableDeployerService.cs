using System.Diagnostics;
using System.Text.Json;
using LocalVault.Core.Configuration;
using LocalVault.Core.Data;

namespace LocalVault.Core.Deployment;

public enum DeployPlanKind
{
    FreshInstall = 0,
    UpgradeAvailable = 1,
    UpToDate = 2,
    DowngradeBlocked = 3,
    RepairRequired = 4
}

public sealed class DeployPlanInfo
{
    public DeployPlanKind Kind { get; init; }
    public Version PayloadVersion { get; init; } = new(0, 1, 0);
    public Version? InstalledVersion { get; init; }
    public bool CanExecuteDeploy => Kind is DeployPlanKind.FreshInstall or DeployPlanKind.UpgradeAvailable or DeployPlanKind.RepairRequired;
    public bool CanLaunchExisting => Kind is DeployPlanKind.UpgradeAvailable or DeployPlanKind.UpToDate or DeployPlanKind.DowngradeBlocked;
}

public sealed class DriveCandidateInfo
{
    public string RootPath { get; set; } = string.Empty;
    public string VolumeLabel { get; set; } = string.Empty;
    public string DriveFormat { get; set; } = string.Empty;
    public string DriveTypeText { get; set; } = string.Empty;
    public long TotalBytes { get; set; }
    public long FreeBytes { get; set; }

    public string DriveTitleText =>
        $"{RootPath} {(string.IsNullOrWhiteSpace(VolumeLabel) ? "(Không tên)" : VolumeLabel)}";

    public string DriveMetaText => $"{DriveFormat} • {DriveTypeText}";

    public string CapacityText =>
        $"Trống {FreeBytes / (1024.0 * 1024.0 * 1024.0):F1} GB / {TotalBytes / (1024.0 * 1024.0 * 1024.0):F1} GB";

    public double UsedPercent =>
        TotalBytes > 0 ? Math.Clamp((double)(TotalBytes - FreeBytes) / TotalBytes * 100.0, 0.0, 100.0) : 0.0;

    public double FreePercent =>
        TotalBytes > 0 ? Math.Clamp((double)FreeBytes / TotalBytes * 100.0, 0.0, 100.0) : 0.0;

    public string DisplayText => $"{DriveTitleText} [{DriveMetaText}] — {CapacityText}";
}

public sealed class DeployResult
{
    public bool IsUpgrade { get; set; }
    public string TargetVaultRoot { get; set; } = string.Empty;
    public string? BackupDatabasePath { get; set; }
    public int FilesCopied { get; set; }
}

/// <summary>
/// Dịch vụ triển khai mới & nâng cấp an toàn LocalVault lên ổ cứng đích (dùng bởi LocalVault.Setup.exe).
/// Khi nâng cấp trên thư mục đã có vault.db: tự động sao lưu DB trước và CHỈ thay mới app/ + LocalVault.exe.
/// </summary>
public sealed class PortableDeployerService
{
    public static Version? ReadAppVersion(string appDirectory)
    {
        if (string.IsNullOrWhiteSpace(appDirectory) || !Directory.Exists(appDirectory))
            return null;

        // 1. Ưu tiên đọc từ app/version.json
        string versionJsonPath = Path.Combine(appDirectory, "version.json");
        if (File.Exists(versionJsonPath))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(versionJsonPath));
                if (doc.RootElement.TryGetProperty("version", out var vProp) &&
                    TryParseSemanticVersion(vProp.GetString(), out var parsed))
                {
                    return parsed;
                }
            }
            catch { }
        }

        // 2. Fallback sang FileVersion của LocalVault.App.exe hoặc LocalVault.App.dll
        foreach (string binary in new[] { "LocalVault.App.exe", "LocalVault.App.dll" })
        {
            string binPath = Path.Combine(appDirectory, binary);
            if (File.Exists(binPath))
            {
                try
                {
                    var fvi = FileVersionInfo.GetVersionInfo(binPath);
                    if (TryParseSemanticVersion(fvi.ProductVersion ?? fvi.FileVersion, out var parsed))
                        return parsed;
                }
                catch { }
            }
        }

        return null;
    }

    public static DeployPlanInfo InspectDeploymentPlan(string payloadAppDirectory, string targetVaultRoot)
    {
        var payloadVersion = ReadAppVersion(payloadAppDirectory) ?? new Version(0, 1, 0);
        var targetPaths = new VaultPaths(targetVaultRoot);

        bool hasDb = File.Exists(targetPaths.DatabasePath);
        string installedAppExe = Path.Combine(targetPaths.AppDirectory, "LocalVault.App.exe");
        bool hasAppExe = File.Exists(installedAppExe);
        var installedVersion = ReadAppVersion(targetPaths.AppDirectory);

        if (!hasDb && !hasAppExe && installedVersion is null)
        {
            return new DeployPlanInfo
            {
                Kind = DeployPlanKind.FreshInstall,
                PayloadVersion = payloadVersion,
                InstalledVersion = null
            };
        }

        if (hasDb && !hasAppExe)
        {
            return new DeployPlanInfo
            {
                Kind = DeployPlanKind.RepairRequired,
                PayloadVersion = payloadVersion,
                InstalledVersion = installedVersion
            };
        }

        if (installedVersion is null)
        {
            // Có bản cài cũ chưa có thông tin version -> cho phép nâng cấp lên bản có version
            return new DeployPlanInfo
            {
                Kind = DeployPlanKind.UpgradeAvailable,
                PayloadVersion = payloadVersion,
                InstalledVersion = new Version(0, 0, 0)
            };
        }

        int cmp = CompareThreePartVersion(payloadVersion, installedVersion);
        DeployPlanKind kind = cmp > 0
            ? DeployPlanKind.UpgradeAvailable
            : cmp == 0
                ? DeployPlanKind.UpToDate
                : DeployPlanKind.DowngradeBlocked;

        return new DeployPlanInfo
        {
            Kind = kind,
            PayloadVersion = payloadVersion,
            InstalledVersion = installedVersion
        };
    }

    private static bool TryParseSemanticVersion(string? raw, out Version version)
    {
        version = new Version(0, 1, 0);
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        // Cắt hậu tố metadata như "0.1.0+abc123" hoặc "-beta"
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

    private static int CompareThreePartVersion(Version a, Version b)
    {
        int c = a.Major.CompareTo(b.Major);
        if (c != 0) return c;
        c = a.Minor.CompareTo(b.Minor);
        if (c != 0) return c;
        return Math.Max(0, a.Build).CompareTo(Math.Max(0, b.Build));
    }

    public static List<DriveCandidateInfo> ListAvailableDrives()
    {
        var list = new List<DriveCandidateInfo>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady)
                continue;
            if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                continue;

            list.Add(new DriveCandidateInfo
            {
                RootPath = drive.Name,
                VolumeLabel = drive.VolumeLabel,
                DriveFormat = drive.DriveFormat,
                DriveTypeText = drive.DriveType == DriveType.Removable ? "Ổ rời" : "Ổ cứng",
                TotalBytes = drive.TotalSize,
                FreeBytes = drive.AvailableFreeSpace
            });
        }
        return list;
    }

    public async Task<DeployResult> DeployOrUpgradeAsync(
        string payloadAppDirectory,
        string? launcherExePath,
        string targetVaultRoot,
        IProgress<(int Done, int Total, string Message)>? progress = null,
        CancellationToken ct = default)
    {
        if (!Directory.Exists(payloadAppDirectory))
            throw new DirectoryNotFoundException($"Không tìm thấy thư mục nguồn ứng dụng: {payloadAppDirectory}");

        var targetPaths = new VaultPaths(targetVaultRoot);
        bool isUpgrade = File.Exists(targetPaths.DatabasePath);
        string? backupPath = null;

        // An toàn triển khai (DATA-002): Kiểm tra TRƯỚC khi tạo thư mục hay chép tệp —
        // KHÔNG nhận diện nhầm bằng mỗi version.json chung chung; chỉ coi là bản LocalVault nếu có LocalVault.App.exe hoặc DB kho.
        if (Directory.Exists(targetPaths.AppDirectory))
        {
            bool hasAnyEntries = Directory.EnumerateFileSystemEntries(targetPaths.AppDirectory).Any();
            bool looksLikeLocalVault = File.Exists(Path.Combine(targetPaths.AppDirectory, "LocalVault.App.exe"))
                || isUpgrade;

            if (hasAnyEntries && !looksLikeLocalVault)
            {
                throw new InvalidOperationException(
                    $"Thư mục '{targetPaths.AppDirectory}' đang chứa dữ liệu không thuộc LocalVault. Vui lòng chọn một thư mục trống hoặc thư mục con mới để tránh mất dữ liệu.");
            }
        }

        // 1. Đảm bảo toàn bộ cấu trúc thư mục kho tồn tại (không bao giờ xóa media/, data/, thumbnails/...)
        targetPaths.EnsureDirectoriesExist();

        // 2. Nếu là nâng cấp trên kho đã có dữ liệu -> tự động sao lưu vault.db trước trên luồng nền (tránh đơ UI Setup với DB lớn)
        if (isUpgrade)
        {
            progress?.Report((0, 100, "Đang sao lưu cơ sở dữ liệu trước khi nâng cấp..."));
            backupPath = await Task.Run(() =>
            {
                var factory = new SqliteConnectionFactory(targetPaths.DatabasePath);
                var repo = new VaultRepository(factory);
                string bp = repo.BackupBeforeUpgrade(targetPaths.BackupsDirectory);
                SqliteConnectionFactory.ClearAllPools();
                return bp;
            }, ct);
        }

        // 3. Sao chép mới thư mục app/ một cách an toàn (dùng thư mục tạm app_updating rồi swap để giảm rủi ro nửa chừng)
        var sourceFiles = await Task.Run(() => Directory.GetFiles(payloadAppDirectory, "*", SearchOption.AllDirectories), ct);

        // Kiểm tra thêm thư mục payload/models/ (AI Local People/Pets + GeoNames v2 Địa điểm offline)
        string? payloadRoot = Directory.GetParent(payloadAppDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))?.FullName;
        string? payloadModelsDir = !string.IsNullOrEmpty(payloadRoot) ? Path.Combine(payloadRoot, "models") : null;
        string[] modelFiles = (!string.IsNullOrEmpty(payloadModelsDir) && Directory.Exists(payloadModelsDir))
            ? Directory.GetFiles(payloadModelsDir, "*", SearchOption.AllDirectories)
            : Array.Empty<string>();

        int totalSteps = sourceFiles.Length + modelFiles.Length + (File.Exists(launcherExePath) ? 1 : 0);
        int done = 0;

        string runSuffix = Guid.NewGuid().ToString("N")[..8];
        string stagingAppDir = Path.Combine(targetPaths.VaultRoot, $"app_updating_{runSuffix}");
        Directory.CreateDirectory(stagingAppDir);

        foreach (string srcFile in sourceFiles)
        {
            ct.ThrowIfCancellationRequested();
            string rel = Path.GetRelativePath(payloadAppDirectory, srcFile);
            string dstFile = Path.Combine(stagingAppDir, rel);
            string? dstDir = Path.GetDirectoryName(dstFile);
            if (!string.IsNullOrEmpty(dstDir))
                Directory.CreateDirectory(dstDir);

            await CopyFileAsync(srcFile, dstFile, ct).ConfigureAwait(false);
            done++;
            progress?.Report((done, totalSteps, $"Đang chép: app/{rel}"));
        }

        // Thay thế thư mục app/ bằng bản staging của đúng phiên cài này (giữ oldAppBackup tới khi toàn bộ models & launcher chép xong để rollback nếu lỗi — REL-001 / LV-009)
        string oldAppBackup = Path.Combine(targetPaths.VaultRoot, $"app_old_tmp_{runSuffix}");
        bool movedOldApp = false;
        try
        {
            if (Directory.Exists(targetPaths.AppDirectory))
            {
                Directory.Move(targetPaths.AppDirectory, oldAppBackup);
                movedOldApp = true;
            }

            Directory.Move(stagingAppDir, targetPaths.AppDirectory);
            targetPaths.EnsureNoMediaMarkers();

            // 4. Đồng bộ mô hình AI Local & cơ sở dữ liệu địa danh offline (payload/models -> <VaultRoot>/models)
            // Không bao giờ xóa model tùy chỉnh người dùng tự thêm vào.
            if (!string.IsNullOrEmpty(payloadModelsDir) && modelFiles.Length > 0)
            {
                foreach (string srcModel in modelFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    string rel = Path.GetRelativePath(payloadModelsDir, srcModel);
                    string dstModel = Path.Combine(targetPaths.ModelsDirectory, rel);
                    string? dstDir = Path.GetDirectoryName(dstModel);
                    if (!string.IsNullOrEmpty(dstDir))
                        Directory.CreateDirectory(dstDir);

                    bool needCopy = !File.Exists(dstModel)
                                    || new FileInfo(dstModel).Length != new FileInfo(srcModel).Length
                                    || File.GetLastWriteTimeUtc(srcModel) > File.GetLastWriteTimeUtc(dstModel).AddSeconds(2);

                    if (needCopy)
                    {
                        await CopyFileAsync(srcModel, dstModel, ct).ConfigureAwait(false);
                    }

                    done++;
                    progress?.Report((done, totalSteps, $"Đang đồng bộ: models/{rel}"));
                }
            }

            // 5. Chép launcher LocalVault.exe ra thư mục gốc kho
            if (!string.IsNullOrWhiteSpace(launcherExePath) && File.Exists(launcherExePath))
            {
                string dstLauncher = Path.Combine(targetPaths.VaultRoot, "LocalVault.exe");
                await CopyFileAsync(launcherExePath, dstLauncher, ct).ConfigureAwait(false);
                done++;
                progress?.Report((done, totalSteps, "Đang chép: LocalVault.exe"));
            }
        }
        catch
        {
            // LV-009: Luôn khôi phục app_old_tmp về app/ nếu đã di chuyển app cũ (kể cả khi bước Move stagingApp -> app/ lỗi)
            if (movedOldApp && Directory.Exists(oldAppBackup))
            {
                try
                {
                    if (Directory.Exists(targetPaths.AppDirectory))
                        Directory.Delete(targetPaths.AppDirectory, recursive: true);
                    Directory.Move(oldAppBackup, targetPaths.AppDirectory);
                }
                catch { }
            }
            if (Directory.Exists(stagingAppDir))
            {
                try { Directory.Delete(stagingAppDir, recursive: true); } catch { }
            }
            throw;
        }

        if (Directory.Exists(oldAppBackup))
        {
            try { Directory.Delete(oldAppBackup, recursive: true); } catch { }
        }

        // 6. Khởi tạo schema & config mặc định nếu là triển khai mới
        if (!isUpgrade)
        {
            var factory = new SqliteConnectionFactory(targetPaths.DatabasePath);
            SchemaMigrator.EnsureSchema(factory);
            VaultConfig.Load(targetPaths.ConfigPath);
            factory.CheckpointAndFlush();
            SqliteConnectionFactory.ClearAllPools();
        }

        return new DeployResult
        {
            IsUpgrade = isUpgrade,
            TargetVaultRoot = targetPaths.VaultRoot,
            BackupDatabasePath = backupPath,
            FilesCopied = done
        };
    }

    private static async Task CopyFileAsync(string src, string dst, CancellationToken ct)
    {
        await using var input = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 64, true);
        await using var output = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 64, true);
        await input.CopyToAsync(output, ct).ConfigureAwait(false);
    }
}
