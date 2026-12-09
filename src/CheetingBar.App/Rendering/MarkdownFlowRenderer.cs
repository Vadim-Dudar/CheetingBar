using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;

namespace CheetingBar.App.Rendering;

/// <summary>
/// Fast, streaming-safe Markdown to dark-theme WPF FlowDocument renderer
/// tuned for high-contrast teleprompter legibility.
/// </summary>
public static partial class MarkdownFlowRenderer
{
    private static readonly FontFamily BodyFontFamily = new("Segoe UI Variable Text, Segoe UI, Arial");
    private static readonly FontFamily CodeFontFamily = new("Cascadia Code, Consolas, Courier New");

    private static readonly SolidColorBrush TextPrimaryBrush = Freeze(Color.FromRgb(0xF1, 0xF5, 0xF9));
    private static readonly SolidColorBrush Heading1Brush = Freeze(Color.FromRgb(0x7D, 0xD3, 0xFC));
    private static readonly SolidColorBrush Heading2Brush = Freeze(Color.FromRgb(0xA5, 0xF3, 0xFC));
    private static readonly SolidColorBrush Heading3Brush = Freeze(Color.FromRgb(0xE0, 0xF2, 0xFE));
    private static readonly SolidColorBrush BoldBrush = Freeze(Color.FromRgb(0xFD, 0xE6, 0x8A));
    private static readonly SolidColorBrush ItalicBrush = Freeze(Color.FromRgb(0xCB, 0xD5, 0xE1));
    private static readonly SolidColorBrush BulletMarkerBrush = Freeze(Color.FromRgb(0x38, 0xBD, 0xF8));
    private static readonly SolidColorBrush InlineCodeBgBrush = Freeze(Color.FromArgb(0xD8, 0x1E, 0x29, 0x3B));
    private static readonly SolidColorBrush InlineCodeFgBrush = Freeze(Color.FromRgb(0x67, 0xE8, 0xF9));
    private static readonly SolidColorBrush CodeBlockBgBrush = Freeze(Color.FromRgb(0x0D, 0x11, 0x17));
    private static readonly SolidColorBrush CodeBlockBorderBrush = Freeze(Color.FromRgb(0x30, 0x36, 0x3D));
    private static readonly SolidColorBrush CodeBlockFgBrush = Freeze(Color.FromRgb(0xE2, 0xE8, 0xF0));
    private static readonly SolidColorBrush CodeLangFgBrush = Freeze(Color.FromRgb(0x64, 0x74, 0x8B));
    private static readonly SolidColorBrush QuoteBorderBrush = Freeze(Color.FromRgb(0x38, 0xBD, 0xF8));
    private static readonly SolidColorBrush QuoteBgBrush = Freeze(Color.FromArgb(0x88, 0x13, 0x1F, 0x33));
    private static readonly SolidColorBrush QuoteFgBrush = Freeze(Color.FromRgb(0xCB, 0xD5, 0xE1));
    private static readonly SolidColorBrush RuleBrush = Freeze(Color.FromRgb(0x33, 0x41, 0x55));

    [GeneratedRegex(@"^(\s*)(\d+)([.)])\s+(.*)$", RegexOptions.Compiled)]
    private static partial Regex NumberedListRegex();

    [GeneratedRegex(@"^(\s*)[-*•]\s+(.*)$", RegexOptions.Compiled)]
    private static partial Regex BulletListRegex();

    public static FlowDocument Render(string? markdown, double fontSize = 15.0)
    {
        var clampedFontSize = Math.Clamp(fontSize, 11.0, 28.0);
        var lineHeight = Math.Round(clampedFontSize * 1.42, 1);

        var doc = new FlowDocument
        {
            PagePadding = new Thickness(14, 10, 14, 16),
            FontFamily = BodyFontFamily,
            FontSize = clampedFontSize,
            Foreground = TextPrimaryBrush,
            Background = Brushes.Transparent,
            TextAlignment = TextAlignment.Left,
            LineHeight = lineHeight,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            IsHyphenationEnabled = false
        };

        if (string.IsNullOrWhiteSpace(markdown))
        {
            return doc;
        }

        var normalized = markdown.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');

        var inCodeFence = false;
        var codeFenceLang = string.Empty;
        var codeBuffer = new StringBuilder();
        var paragraphBuffer = new StringBuilder();

        void FlushParagraph()
        {
            if (paragraphBuffer.Length == 0)
            {
                return;
            }

            var text = paragraphBuffer.ToString().Trim();
            paragraphBuffer.Clear();
            if (text.Length == 0)
            {
                return;
            }

            var p = new Paragraph
            {
                Margin = new Thickness(0, 0, 0, 8),
                LineHeight = lineHeight,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight
            };
            AppendInlineFormatted(p.Inlines, text, clampedFontSize);
            doc.Blocks.Add(p);
        }

        void FlushCodeBlock()
        {
            var code = codeBuffer.ToString().TrimEnd('\n');
            codeBuffer.Clear();

            var panel = new StackPanel();
            if (!string.IsNullOrWhiteSpace(codeFenceLang))
            {
                panel.Children.Add(new TextBlock
                {
                    Text = codeFenceLang.Trim().ToLowerInvariant(),
                    FontFamily = CodeFontFamily,
                    FontSize = Math.Max(10.0, clampedFontSize - 3.5),
                    Foreground = CodeLangFgBrush,
                    Margin = new Thickness(0, 0, 0, 4)
                });
            }

            panel.Children.Add(new TextBlock
            {
                Text = code,
                FontFamily = CodeFontFamily,
                FontSize = Math.Max(11.0, clampedFontSize - 1.5),
                Foreground = CodeBlockFgBrush,
                TextWrapping = TextWrapping.Wrap,
                LineHeight = Math.Round(Math.Max(11.0, clampedFontSize - 1.5) * 1.38, 1)
            });

            var border = new Border
            {
                Background = CodeBlockBgBrush,
                BorderBrush = CodeBlockBorderBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(11, 8, 11, 9),
                Margin = new Thickness(0, 4, 0, 10),
                Child = panel
            };

            doc.Blocks.Add(new BlockUIContainer(border)
            {
                Margin = new Thickness(0)
            });

            codeFenceLang = string.Empty;
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var rawLine = lines[i];
            var trimmed = rawLine.Trim();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (!inCodeFence)
                {
                    FlushParagraph();
                    inCodeFence = true;
                    codeFenceLang = trimmed.Length > 3 ? trimmed[3..].Trim() : string.Empty;
                    codeBuffer.Clear();
                }
                else
                {
                    FlushCodeBlock();
                    inCodeFence = false;
                }

                continue;
            }

            if (inCodeFence)
            {
                if (codeBuffer.Length > 0)
                {
                    codeBuffer.Append('\n');
                }

                codeBuffer.Append(rawLine);
                continue;
            }

            if (string.IsNullOrWhiteSpace(trimmed))
            {
                FlushParagraph();
                continue;
            }

            // Horizontal rule
            if (trimmed is "---" or "***" or "___")
            {
                FlushParagraph();
                doc.Blocks.Add(new BlockUIContainer(new Border
                {
                    Height = 1,
                    Background = RuleBrush,
                    Margin = new Thickness(0, 6, 0, 10)
                })
                {
                    Margin = new Thickness(0)
                });
                continue;
            }

            // Headings (#, ##, ###, ####)
            if (TryParseHeading(trimmed, out var level, out var headingText))
            {
                FlushParagraph();
                var (sizeDelta, brush, topMargin) = level switch
                {
                    1 => (3.0, Heading1Brush, 4.0),
                    2 => (2.0, Heading1Brush, 6.0),
                    3 => (1.0, Heading2Brush, 6.0),
                    _ => (0.5, Heading3Brush, 4.0)
                };

                var headingSize = clampedFontSize + sizeDelta;
                var heading = new Paragraph
                {
                    FontSize = headingSize,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = brush,
                    Margin = new Thickness(0, doc.Blocks.Count == 0 ? 0 : topMargin, 0, 6),
                    LineHeight = Math.Round(headingSize * 1.32, 1),
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight
                };
                AppendInlineFormatted(heading.Inlines, headingText, headingSize);
                doc.Blocks.Add(heading);
                continue;
            }

            // Blockquote
            if (trimmed.StartsWith('>'))
            {
                FlushParagraph();
                var quoteText = trimmed[1..].TrimStart();
                var quote = new Paragraph
                {
                    Background = QuoteBgBrush,
                    BorderBrush = QuoteBorderBrush,
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Padding = new Thickness(10, 5, 8, 5),
                    Margin = new Thickness(0, 2, 0, 8),
                    Foreground = QuoteFgBrush,
                    LineHeight = lineHeight,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight
                };
                AppendInlineFormatted(quote.Inlines, quoteText, clampedFontSize);
                doc.Blocks.Add(quote);
                continue;
            }

            // Unordered bullet list
            var bulletMatch = BulletListRegex().Match(rawLine);
            if (bulletMatch.Success)
            {
                FlushParagraph();
                var indentSpaces = bulletMatch.Groups[1].Value.Length;
                var itemText = bulletMatch.Groups[2].Value;
                var extraIndent = Math.Min(indentSpaces / 2, 3) * 14.0;

                var item = new Paragraph
                {
                    Margin = new Thickness(18 + extraIndent, 0, 0, 5),
                    TextIndent = -13,
                    LineHeight = lineHeight,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight
                };

                item.Inlines.Add(new Run(extraIndent > 0 ? "◦ " : "• ")
                {
                    Foreground = BulletMarkerBrush,
                    FontWeight = FontWeights.Bold
                });

                AppendInlineFormatted(item.Inlines, itemText, clampedFontSize);
                doc.Blocks.Add(item);
                continue;
            }

            // Numbered list
            var numberMatch = NumberedListRegex().Match(rawLine);
            if (numberMatch.Success)
            {
                FlushParagraph();
                var indentSpaces = numberMatch.Groups[1].Value.Length;
                var numberStr = numberMatch.Groups[2].Value;
                var itemText = numberMatch.Groups[4].Value;
                var extraIndent = Math.Min(indentSpaces / 2, 3) * 14.0;

                var item = new Paragraph
                {
                    Margin = new Thickness(24 + extraIndent, 0, 0, 5),
                    TextIndent = -20,
                    LineHeight = lineHeight,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight
                };

                item.Inlines.Add(new Run($"{numberStr}. ")
                {
                    Foreground = BulletMarkerBrush,
                    FontWeight = FontWeights.SemiBold
                });

                AppendInlineFormatted(item.Inlines, itemText, clampedFontSize);
                doc.Blocks.Add(item);
                continue;
            }

            // Regular text line
            if (paragraphBuffer.Length > 0)
            {
                paragraphBuffer.Append(' ');
            }

            paragraphBuffer.Append(trimmed);
        }

        if (inCodeFence)
        {
            // Streaming mid-block: still render cleanly so the user sees live code!
            FlushCodeBlock();
        }
        else
        {
            FlushParagraph();
        }

        return doc;
    }

    private static bool TryParseHeading(string trimmed, out int level, out string text)
    {
        level = 0;
        text = string.Empty;

        var i = 0;
        while (i < trimmed.Length && i < 6 && trimmed[i] == '#')
        {
            i++;
        }

        if (i == 0 || i >= trimmed.Length || trimmed[i] != ' ')
        {
            return false;
        }

        level = i;
        text = trimmed[(i + 1)..].Trim();
        return text.Length > 0;
    }

    private static void AppendInlineFormatted(InlineCollection inlines, string text, double fontSize)
    {
        var i = 0;
        var plain = new StringBuilder();

        void FlushPlain()
        {
            if (plain.Length == 0)
            {
                return;
            }

            inlines.Add(new Run(plain.ToString()));
            plain.Clear();
        }

        while (i < text.Length)
        {
            // Inline code: `code`
            if (text[i] == '`')
            {
                var closeIdx = text.IndexOf('`', i + 1);
                if (closeIdx > i + 1)
                {
                    FlushPlain();
                    var codeContent = text[(i + 1)..closeIdx];
                    inlines.Add(new Run($" {codeContent} ")
                    {
                        FontFamily = CodeFontFamily,
                        FontSize = Math.Max(10.5, fontSize - 1.2),
                        Foreground = InlineCodeFgBrush,
                        Background = InlineCodeBgBrush
                    });
                    i = closeIdx + 1;
                    continue;
                }
            }

            // Bold: **text** or __text__
            if (i + 1 < text.Length &&
                ((text[i] == '*' && text[i + 1] == '*') || (text[i] == '_' && text[i + 1] == '_')))
            {
                var marker = text.Substring(i, 2);
                var closeIdx = text.IndexOf(marker, i + 2, StringComparison.Ordinal);
                if (closeIdx > i + 2)
                {
                    FlushPlain();
                    var boldContent = text[(i + 2)..closeIdx];
                    inlines.Add(new Run(boldContent)
                    {
                        FontWeight = FontWeights.SemiBold,
                        Foreground = BoldBrush
                    });
                    i = closeIdx + 2;
                    continue;
                }
            }

            // Italic: *text* (avoid matching stray '*' surrounded by spaces)
            if (text[i] == '*' && i + 1 < text.Length && text[i + 1] != ' ' && text[i + 1] != '*')
            {
                var closeIdx = text.IndexOf('*', i + 1);
                if (closeIdx > i + 1 && text[closeIdx - 1] != ' ')
                {
                    FlushPlain();
                    var italicContent = text[(i + 1)..closeIdx];
                    inlines.Add(new Run(italicContent)
                    {
                        FontStyle = FontStyles.Italic,
                        Foreground = ItalicBrush
                    });
                    i = closeIdx + 1;
                    continue;
                }
            }

            plain.Append(text[i]);
            i++;
        }

        FlushPlain();
    }

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
