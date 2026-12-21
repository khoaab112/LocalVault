using LocalVault.Core.Configuration;

namespace LocalVault.Core.Media;

/// <summary>
/// Ưu tiên tìm ffmpeg.exe / ffprobe.exe được nhúng Portable trong app/tools/ffmpeg/,
/// fallback sang PATH hệ thống khi chạy trong môi trường phát triển.
/// </summary>
public sealed class FfmpegLocator
{
    private readonly VaultPaths _paths;

    public FfmpegLocator(VaultPaths paths)
    {
        _paths = paths;
    }

    public string? FindFfmpegPath() => FindTool("ffmpeg.exe");
    public string? FindFfprobePath() => FindTool("ffprobe.exe");

    private string? FindTool(string exeName)
    {
        string[] candidates =
        {
            Path.Combine(_paths.AppDirectory, "tools", "ffmpeg", exeName),
            Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg", exeName),
            Path.Combine(_paths.VaultRoot, "tools", "ffmpeg", exeName)
        };

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string full = Path.Combine(dir.Trim(), exeName);
                    if (File.Exists(full))
                        return full;
                }
                catch
                {
                    // Bỏ qua đường dẫn PATH không hợp lệ
                }
            }
        }

        return null;
    }
}
