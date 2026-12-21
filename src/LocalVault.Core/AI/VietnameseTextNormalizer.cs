using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace LocalVault.Core.AI;

/// <summary>
/// Chuẩn hóa văn bản tiếng Việt & Anh để tìm kiếm không phân biệt dấu (ví dụ: "hoa don" khớp "Hóa đơn").
/// </summary>
public static partial class VietnameseTextNormalizer
{
    [GeneratedRegex(@"\s+")]
    private static partial Regex MultiWhitespaceRegex();

    public static string NormalizeForSearch(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
            return string.Empty;

        string formD = input.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);

        foreach (char ch in formD)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.NonSpacingMark)
                continue;

            sb.Append(ch switch
            {
                'đ' or 'Đ' => 'd',
                _ => char.ToLowerInvariant(ch)
            });
        }

        string collapsed = MultiWhitespaceRegex().Replace(sb.ToString(), " ").Trim();
        return collapsed;
    }

    public static string CleanOcrDisplayText(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var lines = raw
            .Replace("\r\n", "\n")
            .Replace('\r', '\n')
            .Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0);

        return string.Join("\n", lines);
    }
}
