using System.IO;
using System.Text.Json;

namespace LocalVault.Core.Configuration;

public sealed class VaultConfig
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public string Language { get; set; } = "vi";
    public bool PhoneSyncTray { get; set; }
    public string Theme { get; set; } = "Dark";
    public string GridDensityMode { get; set; } = "medium"; // "large", "medium", "compact"
    public bool RoundThumbnailCorners { get; set; } = false;
    public bool LanShareWithoutPin { get; set; } = false; // Chia sẻ LAN mặc định không yêu cầu mã PIN 6 số
    public bool IsExploreExpanded { get; set; } = true;
    public bool AutoEmptyTrashAfter30Days { get; set; } = false; // Không tự xóa rác; chỉ nhắc khi mở app nếu người dùng bật
    public bool ProtectOriginalMediaReadOnly { get; set; } = true; // Khóa chỉ đọc (Read-Only) cho tệp gốc trong media/
    public bool AutoScanAiAfterImport { get; set; } = true; // Chủ động tự quét AI cục bộ (People & Pets) cho ảnh mới khi hàng đợi rảnh
    public int TrashRetentionDays { get; set; } = 30;
    public bool AutoDeleteVerifiedTakeoutZip { get; set; } = false;
    public bool EnableMemoriesReminder { get; set; } = true; // Hiện chấm số & hiệu ứng sáng nút Kỷ niệm khi có ảnh ngày này năm xưa
    public bool AutoCheckUpdatesOnStartup { get; set; } = true; // Tự kiểm tra bản mới qua GitHub Releases khi có mạng (offline tự bỏ qua)
    public string UpdateRepository { get; set; } = "khoaab112/LocalVault";
    public long MinimumFreeSpaceReserveBytes { get; set; } = 2L * 1024 * 1024 * 1024; // 2 GB mặc định an toàn tối thiểu

    public static VaultConfig Load(string configPath)
    {
        if (!File.Exists(configPath))
        {
            var defaultConfig = new VaultConfig();
            defaultConfig.Save(configPath);
            return defaultConfig;
        }

        try
        {
            string json = File.ReadAllText(configPath);
            return JsonSerializer.Deserialize<VaultConfig>(json, JsonOptions) ?? new VaultConfig();
        }
        catch
        {
            return new VaultConfig();
        }
    }

    public void Save(string configPath)
    {
        string? dir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tempPath = configPath + ".tmp";
        string json = JsonSerializer.Serialize(this, JsonOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, configPath, overwrite: true);
    }
}
