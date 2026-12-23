using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;

namespace LocalVault.App.Controls;

/// <summary>
/// Chuyển đổi nội dung Markdown (như GitHub Release Notes) sang WPF FlowDocument
/// không cần thư viện ngoài, hỗ trợ Light/Dark theme và liên kết bấm mở trình duyệt.
/// </summary>
public static partial class MarkdownDocumentBuilder
{
    public static FlowDocument BuildFlowDocument(string? markdown, bool isLight)
    {
        var palette = CreatePalette(isLight);
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(2, 0, 4, 2),
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 12.5,
            Foreground = palette.Text,
            LineHeight = 19.5
        };

        string normalized = (markdown ?? string.Empty)
            .Replace("\r\n", "\n")
            .Replace('\r', '\n');

        string[] lines = normalized.Split('\n');
        int i = 0;

        while (i < lines.Length)
        {
            string rawLine = lines[i];
            string trimmed = rawLine.Trim();

            if (string.IsNullOrEmpty(trimmed))
            {
                i++;
                continue;
            }

            // Fenced code block: ```
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                var codeLines = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].Trim().StartsWith("```", StringComparison.Ordinal))
                {
                    codeLines.Add(lines[i]);
                    i++;
                }
                if (i < lines.Length)
                    i++; // skip closing ```

                var codePara = new Paragraph(new Run(string.Join("\n", codeLines)))
                {
                    FontFamily = new FontFamily("Consolas, Cascadia Mono, Courier New"),
                    FontSize = 11.5,
                    LineHeight = 17,
                    Background = palette.CodeBlockBg,
                    BorderBrush = palette.Divider,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 7, 10, 7),
                    Margin = new Thickness(0, 4, 0, 8),
                    Foreground = palette.CodeText
                };
                doc.Blocks.Add(codePara);
                continue;
            }

            // Horizontal rule: ---, ***, ___
            if (HorizontalRuleRegex().IsMatch(trimmed))
            {
                var hrPara = new Paragraph
                {
                    Margin = new Thickness(0, 6, 0, 8),
                    Padding = new Thickness(0),
                    FontSize = 1,
                    BorderBrush = palette.Divider,
                    BorderThickness = new Thickness(0, 1, 0, 0)
                };
                doc.Blocks.Add(hrPara);
                i++;
                continue;
            }

            // Heading: # .. ######
            var headingMatch = HeadingRegex().Match(trimmed);
            if (headingMatch.Success)
            {
                int level = headingMatch.Groups[1].Value.Length;
                string content = headingMatch.Groups[2].Value.Trim();

                var hPara = new Paragraph
                {
                    FontWeight = FontWeights.SemiBold,
                    Foreground = palette.Heading,
                    FontSize = level switch
                    {
                        1 => 16.5,
                        2 => 14.5,
                        3 => 13.2,
                        _ => 12.5
                    },
                    LineHeight = level switch
                    {
                        1 => 23,
                        2 => 21,
                        _ => 19.5
                    },
                    Margin = new Thickness(0, doc.Blocks.Count == 0 ? 0 : (level <= 2 ? 10 : 7), 0, 4)
                };

                if (level <= 2)
                {
                    hPara.BorderBrush = palette.Divider;
                    hPara.BorderThickness = new Thickness(0, 0, 0, 1);
                    hPara.Padding = new Thickness(0, 0, 0, 3);
                }

                AddInlines(hPara.Inlines, content, palette);
                doc.Blocks.Add(hPara);
                i++;
                continue;
            }

            // Blockquote: > ...
            if (trimmed.StartsWith('>'))
            {
                var quoteLines = new List<string>();
                while (i < lines.Length && lines[i].TrimStart().StartsWith('>'))
                {
                    string q = lines[i].TrimStart();
                    q = q.Length > 1 && q[1] == ' ' ? q[2..] : q[1..];
                    quoteLines.Add(q.Trim());
                    i++;
                }

                var qPara = new Paragraph
                {
                    Margin = new Thickness(2, 4, 0, 7),
                    Padding = new Thickness(10, 4, 6, 4),
                    BorderBrush = palette.Accent,
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Background = palette.QuoteBg,
                    Foreground = palette.MutedText
                };

                for (int qIdx = 0; qIdx < quoteLines.Count; qIdx++)
                {
                    if (qIdx > 0)
                        qPara.Inlines.Add(new LineBreak());
                    AddInlines(qPara.Inlines, quoteLines[qIdx], palette);
                }

                doc.Blocks.Add(qPara);
                continue;
            }

            // Unordered list: - item, * item, + item, • item
            var ulMatch = UnorderedListRegex().Match(rawLine);
            if (ulMatch.Success)
            {
                var list = new List
                {
                    MarkerStyle = TextMarkerStyle.Disc,
                    MarkerOffset = 6,
                    Margin = new Thickness(16, 2, 0, 6),
                    Padding = new Thickness(0)
                };

                while (i < lines.Length)
                {
                    var m = UnorderedListRegex().Match(lines[i]);
                    if (!m.Success)
                        break;

                    int indentSpaces = m.Groups[1].Value.Length;
                    string itemText = m.Groups[2].Value.Trim();

                    var itemPara = new Paragraph
                    {
                        Margin = new Thickness(indentSpaces >= 2 ? 14 : 0, 1.5, 0, 1.5),
                        LineHeight = 19
                    };
                    AddInlines(itemPara.Inlines, itemText, palette);

                    if (indentSpaces >= 2)
                    {
                        var nestedList = new List
                        {
                            MarkerStyle = TextMarkerStyle.Circle,
                            MarkerOffset = 5,
                            Margin = new Thickness(12, 0, 0, 1),
                            Padding = new Thickness(0)
                        };
                        itemPara.Margin = new Thickness(0, 1, 0, 1);
                        nestedList.ListItems.Add(new ListItem(itemPara));
                        if (list.ListItems.LastListItem is { } lastLi)
                            lastLi.Blocks.Add(nestedList);
                        else
                            list.ListItems.Add(new ListItem(itemPara));
                    }
                    else
                    {
                        list.ListItems.Add(new ListItem(itemPara));
                    }

                    i++;
                }

                doc.Blocks.Add(list);
                continue;
            }

            // Ordered list: 1. item
            var olMatch = OrderedListRegex().Match(rawLine);
            if (olMatch.Success)
            {
                var list = new List
                {
                    MarkerStyle = TextMarkerStyle.Decimal,
                    MarkerOffset = 6,
                    Margin = new Thickness(18, 2, 0, 6),
                    Padding = new Thickness(0)
                };

                while (i < lines.Length)
                {
                    var m = OrderedListRegex().Match(lines[i]);
                    if (!m.Success)
                        break;

                    var itemPara = new Paragraph
                    {
                        Margin = new Thickness(0, 1.5, 0, 1.5),
                        LineHeight = 19
                    };
                    AddInlines(itemPara.Inlines, m.Groups[2].Value.Trim(), palette);
                    list.ListItems.Add(new ListItem(itemPara));
                    i++;
                }

                doc.Blocks.Add(list);
                continue;
            }

            // Regular paragraph (group consecutive plain lines)
            var paraLines = new List<string> { trimmed };
            i++;
            while (i < lines.Length)
            {
                string nextRaw = lines[i];
                string nextTrim = nextRaw.Trim();
                if (string.IsNullOrEmpty(nextTrim)
                    || nextTrim.StartsWith("```", StringComparison.Ordinal)
                    || nextTrim.StartsWith('>')
                    || HorizontalRuleRegex().IsMatch(nextTrim)
                    || HeadingRegex().IsMatch(nextTrim)
                    || UnorderedListRegex().IsMatch(nextRaw)
                    || OrderedListRegex().IsMatch(nextRaw))
                {
                    break;
                }
                paraLines.Add(nextTrim);
                i++;
            }

            var para = new Paragraph
            {
                Margin = new Thickness(0, 0, 0, 6),
                LineHeight = 19.5
            };
            for (int pIdx = 0; pIdx < paraLines.Count; pIdx++)
            {
                if (pIdx > 0)
                    para.Inlines.Add(new LineBreak());
                AddInlines(para.Inlines, paraLines[pIdx], palette);
            }
            doc.Blocks.Add(para);
        }

        return doc;
    }

    private static void AddInlines(InlineCollection inlines, string text, MarkdownPalette palette)
    {
        int pos = 0;
        foreach (Match m in InlineTokenRegex().Matches(text))
        {
            if (m.Index > pos)
                inlines.Add(new Run(text[pos..m.Index]));

            if (m.Groups["linkText"].Success && m.Groups["linkUrl"].Success)
            {
                string label = m.Groups["linkText"].Value;
                string url = m.Groups["linkUrl"].Value.Trim();
                if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    var link = new Hyperlink
                    {
                        NavigateUri = uri,
                        Foreground = palette.Link,
                        TextDecorations = TextDecorations.Underline,
                        ToolTip = url
                    };
                    link.RequestNavigate += (_, e) =>
                    {
                        try
                        {
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = e.Uri.AbsoluteUri,
                                UseShellExecute = true
                            });
                        }
                        catch { }
                        e.Handled = true;
                    };
                    link.Inlines.Add(new Run(label));
                    inlines.Add(link);
                }
                else
                {
                    inlines.Add(new Run(label));
                }
            }
            else if (m.Groups["code"].Success)
            {
                inlines.Add(new Run($" {m.Groups["code"].Value} ")
                {
                    FontFamily = new FontFamily("Consolas, Cascadia Mono, Courier New"),
                    FontSize = 11.5,
                    Background = palette.InlineCodeBg,
                    Foreground = palette.CodeText
                });
            }
            else if (m.Groups["boldItalic"].Success)
            {
                var b = new Bold();
                var it = new Italic();
                it.Inlines.Add(new Run(m.Groups["boldItalic"].Value));
                b.Inlines.Add(it);
                inlines.Add(b);
            }
            else if (m.Groups["bold"].Success)
            {
                var b = new Bold();
                AddInlines(b.Inlines, m.Groups["bold"].Value, palette);
                inlines.Add(b);
            }
            else if (m.Groups["strike"].Success)
            {
                inlines.Add(new Run(m.Groups["strike"].Value)
                {
                    TextDecorations = TextDecorations.Strikethrough,
                    Foreground = palette.MutedText
                });
            }
            else if (m.Groups["italic"].Success)
            {
                var it = new Italic();
                it.Inlines.Add(new Run(m.Groups["italic"].Value));
                inlines.Add(it);
            }

            pos = m.Index + m.Length;
        }

        if (pos < text.Length)
            inlines.Add(new Run(text[pos..]));
    }

    private sealed record MarkdownPalette(
        Brush Text,
        Brush Heading,
        Brush MutedText,
        Brush Link,
        Brush Accent,
        Brush Divider,
        Brush QuoteBg,
        Brush InlineCodeBg,
        Brush CodeBlockBg,
        Brush CodeText);

    private static MarkdownPalette CreatePalette(bool isLight)
    {
        static SolidColorBrush Freeze(byte a, byte r, byte g, byte b)
        {
            var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
            br.Freeze();
            return br;
        }

        return isLight
            ? new MarkdownPalette(
                Text: Freeze(255, 30, 41, 59),
                Heading: Freeze(255, 15, 23, 42),
                MutedText: Freeze(255, 71, 85, 105),
                Link: Freeze(255, 2, 132, 199),
                Accent: Freeze(255, 16, 185, 129),
                Divider: Freeze(255, 226, 232, 240),
                QuoteBg: Freeze(255, 240, 253, 244),
                InlineCodeBg: Freeze(255, 226, 232, 240),
                CodeBlockBg: Freeze(255, 241, 245, 249),
                CodeText: Freeze(255, 15, 23, 42))
            : new MarkdownPalette(
                Text: Freeze(255, 226, 232, 240),
                Heading: Freeze(255, 248, 250, 252),
                MutedText: Freeze(255, 148, 163, 184),
                Link: Freeze(255, 56, 189, 248),
                Accent: Freeze(255, 16, 185, 129),
                Divider: Freeze(255, 51, 65, 85),
                QuoteBg: Freeze(64, 6, 78, 59),
                InlineCodeBg: Freeze(255, 51, 65, 85),
                CodeBlockBg: Freeze(255, 15, 23, 42),
                CodeText: Freeze(255, 226, 232, 240));
    }

    [GeneratedRegex(@"^(#{1,6})\s+(.*)$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^(\s*)[-*+•]\s+(.*)$")]
    private static partial Regex UnorderedListRegex();

    [GeneratedRegex(@"^(\s*)\d+[.)]\s+(.*)$")]
    private static partial Regex OrderedListRegex();

    [GeneratedRegex(@"^([-*_])\s*\1\s*\1[\s\-*_]*$")]
    private static partial Regex HorizontalRuleRegex();

    [GeneratedRegex(@"\[(?<linkText>[^\]]+)\]\((?<linkUrl>[^)]+)\)|`(?<code>[^`]+)`|\*\*\*(?<boldItalic>[^*]+)\*\*\*|\*\*(?<bold>.+?)\*\*|~~(?<strike>.+?)~~|(?<!\*)\*(?<italic>[^*\n]+)\*(?!\*)")]
    private static partial Regex InlineTokenRegex();
}
