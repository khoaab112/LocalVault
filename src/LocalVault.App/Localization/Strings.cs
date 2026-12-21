namespace LocalVault.App.Localization;

public static class Strings
{
    public static string CurrentLanguage { get; set; } = "vi";

    public static bool IsVietnamese => !string.Equals(CurrentLanguage, "en", StringComparison.OrdinalIgnoreCase);

    public static string T(string vi, string en) => IsVietnamese ? vi : en;
}
