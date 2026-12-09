using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using FontFamily = System.Windows.Media.FontFamily;

namespace DevAssist.Native;

/// <summary>
/// Turns a ChatGPT reply (light Markdown) into a FlowDocument: headings, bold/italic, inline code,
/// bullet and numbered lists, quotes, code blocks with a Copy button, and a highlighted
/// "Final answer" callout. The whole document stays selectable inside one RichTextBox.
/// </summary>
internal static class ChatMarkdown
{
    // ---- Palette ----
    private static readonly Brush TextBrush     = Rgb("#FFEDEBE4");
    private static readonly Brush HeadingBrush  = Rgb("#FFF8F4E6");
    private static readonly Brush MutedBrush    = Rgb("#FF9A9CA3");
    private static readonly Brush AccentBrush   = Rgb("#FFE8C83F");
    private static readonly Brush InlineCodeFg  = Rgb("#FFF1D87A");
    private static readonly Brush InlineCodeBg  = Rgb("#2EFFFFFF");
    private static readonly Brush CodeBodyFg    = Rgb("#FFE6E3D6");
    private static readonly Brush CodeBg        = Rgb("#A6050506");
    private static readonly Brush CodeHeaderBg  = Rgb("#1AFFFFFF");
    private static readonly Brush HairlineBrush = Rgb("#33FFFFFF");
    private static readonly Brush QuoteRule     = Rgb("#66FFFFFF");
    private static readonly Brush CalloutBg     = Rgb("#26E8C83F");

    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas, Courier New");

    private static readonly Regex InlineRx = new(
        @"(`[^`\n]+`)|(\*\*[^*\n]+?\*\*)|(\*[^*\s][^*\n]*?\*)|(\[[^\]\n]+\]\([^)\s]+\))",
        RegexOptions.Compiled);
    private static readonly Regex HeadingRx = new(@"^(#{1,6})\s+(.*?)(?:\s+#+)?\s*$", RegexOptions.Compiled);
    private static readonly Regex RuleRx    = new(@"^\s*([-*_])(\s*\1){2,}\s*$", RegexOptions.Compiled);
    private static readonly Regex ListRx    = new(@"^(\s*)([-*•]|\d+[.)])\s+(.*)$", RegexOptions.Compiled);
    private static readonly Regex CalloutRx = new(@"^\s*(\*\*|__)?\s*final answer\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private sealed record ListLine(int Indent, bool Ordered, int Number, string Text);

    public static FlowDocument Build(string markdown, Style? copyButtonStyle)
    {
        var doc = new FlowDocument
        {
            PagePadding = new Thickness(0),
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 14.5,
            LineHeight = 23,
            Foreground = TextBrush,
            Background = System.Windows.Media.Brushes.Transparent,
            TextAlignment = TextAlignment.Left
        };

        var lines = markdown.Replace("\r\n", "\n").Split('\n');
        var paragraph = new List<string>();

        void FlushParagraph()
        {
            if (paragraph.Count == 0) return;
            doc.Blocks.Add(MakeParagraph(string.Join("\n", paragraph)));
            paragraph.Clear();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var trimmed = line.Trim();

            // ---- fenced code block ----
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                var language = trimmed.Substring(3).Trim();
                var code = new List<string>();
                i++;
                while (i < lines.Length && !lines[i].Trim().StartsWith("```", StringComparison.Ordinal))
                    code.Add(lines[i++]);
                doc.Blocks.Add(MakeCodeBlock(language, string.Join("\n", code), copyButtonStyle));
                continue;
            }

            if (trimmed.Length == 0) { FlushParagraph(); continue; }

            // ---- heading ----
            var heading = HeadingRx.Match(trimmed);
            if (heading.Success)
            {
                FlushParagraph();
                doc.Blocks.Add(MakeHeading(heading.Groups[1].Length, heading.Groups[2].Value));
                continue;
            }

            // ---- horizontal rule ----
            if (RuleRx.IsMatch(trimmed))
            {
                FlushParagraph();
                doc.Blocks.Add(new Paragraph(new Run(" ") { FontSize = 2 })
                {
                    Margin = new Thickness(0, 6, 0, 10),
                    BorderBrush = HairlineBrush,
                    BorderThickness = new Thickness(0, 0, 0, 1)
                });
                continue;
            }

            // ---- table rows: shown as an aligned monospace block ----
            if (trimmed.StartsWith("|", StringComparison.Ordinal))
            {
                FlushParagraph();
                var rows = new List<string>();
                while (i < lines.Length && lines[i].Trim().StartsWith("|", StringComparison.Ordinal))
                    rows.Add(lines[i++].TrimEnd());
                i--;
                doc.Blocks.Add(MakeCodeBlock("table", string.Join("\n", rows), copyButtonStyle));
                continue;
            }

            // ---- quote ----
            if (trimmed.StartsWith(">", StringComparison.Ordinal))
            {
                FlushParagraph();
                var quote = new List<string>();
                while (i < lines.Length && lines[i].Trim().StartsWith(">", StringComparison.Ordinal))
                    quote.Add(lines[i++].Trim().TrimStart('>').Trim());
                i--;
                var q = new Paragraph
                {
                    Margin = new Thickness(0, 2, 0, 10),
                    Padding = new Thickness(12, 2, 0, 2),
                    BorderBrush = QuoteRule,
                    BorderThickness = new Thickness(3, 0, 0, 0),
                    Foreground = MutedBrush
                };
                AddInlines(q.Inlines, string.Join("\n", quote));
                doc.Blocks.Add(q);
                continue;
            }

            // ---- list ----
            if (ListRx.IsMatch(line))
            {
                FlushParagraph();
                var items = new List<ListLine>();
                while (i < lines.Length)
                {
                    var current = lines[i];
                    var match = ListRx.Match(current);
                    if (current.Trim().StartsWith("```", StringComparison.Ordinal)) break;

                    if (match.Success)
                    {
                        var marker = match.Groups[2].Value;
                        var ordered = char.IsDigit(marker[0]);
                        var number = ordered ? int.Parse(marker.TrimEnd('.', ')')) : 0;
                        items.Add(new ListLine(match.Groups[1].Length, ordered, number, match.Groups[3].Value));
                        i++;
                        continue;
                    }

                    if (current.Trim().Length > 0 && current.StartsWith("  ", StringComparison.Ordinal) && items.Count > 0)
                    {
                        var last = items[^1];
                        items[^1] = last with { Text = last.Text + "\n" + current.Trim() };
                        i++;
                        continue;
                    }

                    if (current.Trim().Length == 0)
                    {
                        // A blank line stays inside the list when the next real line is another item or indented text.
                        var j = i + 1;
                        while (j < lines.Length && lines[j].Trim().Length == 0) j++;
                        if (j < lines.Length && !lines[j].Trim().StartsWith("```", StringComparison.Ordinal) &&
                            (ListRx.IsMatch(lines[j]) || lines[j].StartsWith("  ", StringComparison.Ordinal)))
                        {
                            i = j;
                            continue;
                        }
                    }
                    break;
                }
                i--;
                doc.Blocks.Add(MakeList(items));
                continue;
            }

            paragraph.Add(line.Trim());
        }

        FlushParagraph();

        if (doc.Blocks.FirstBlock is Block first)
            first.Margin = new Thickness(first.Margin.Left, 0, first.Margin.Right, first.Margin.Bottom);
        return doc;
    }

    // ------------------------------------------------------------------ blocks

    private static Paragraph MakeParagraph(string text)
    {
        var p = new Paragraph { Margin = new Thickness(0, 0, 0, 10), Foreground = TextBrush };
        AddInlines(p.Inlines, text);

        // The prompt asks ChatGPT to state the final answer clearly, so give that line a callout.
        if (CalloutRx.IsMatch(text))
        {
            p.Background = CalloutBg;
            p.BorderBrush = AccentBrush;
            p.BorderThickness = new Thickness(3, 0, 0, 0);
            p.Padding = new Thickness(12, 8, 12, 8);
            p.Margin = new Thickness(0, 6, 0, 12);
            p.Foreground = HeadingBrush;
        }
        return p;
    }

    private static Paragraph MakeHeading(int level, string text)
    {
        var p = new Paragraph
        {
            Margin = new Thickness(0, level <= 2 ? 14 : 10, 0, 5),
            FontSize = level switch { 1 => 19, 2 => 17, 3 => 15.5, _ => 14.5 },
            FontWeight = FontWeights.SemiBold,
            Foreground = HeadingBrush,
            LineHeight = level <= 2 ? 26 : 23
        };
        AddInlines(p.Inlines, text);
        return p;
    }

    private static List MakeList(List<ListLine> items)
    {
        var list = NewList(items[0].Ordered, items[0].Number);
        ListItem? lastItem = null;
        List? nested = null;

        void AttachNested()
        {
            if (nested is not null && lastItem is not null) lastItem.Blocks.Add(nested);
            nested = null;
        }

        foreach (var item in items)
        {
            if (item.Indent >= 2 && lastItem is not null)
            {
                nested ??= NewList(item.Ordered, item.Number);
                nested.ListItems.Add(MakeListItem(item.Text));
            }
            else
            {
                AttachNested();
                lastItem = MakeListItem(item.Text);
                list.ListItems.Add(lastItem);
            }
        }
        AttachNested();
        return list;
    }

    private static List NewList(bool ordered, int startNumber) => new()
    {
        MarkerStyle = ordered ? TextMarkerStyle.Decimal : TextMarkerStyle.Disc,
        StartIndex = ordered ? Math.Max(1, startNumber) : 1,
        MarkerOffset = 6,
        Margin = new Thickness(0, 0, 0, 8),
        Padding = new Thickness(24, 0, 0, 0),
        Foreground = AccentBrush           // gold markers; the item text sets its own colour below
    };

    private static ListItem MakeListItem(string text)
    {
        var p = new Paragraph { Margin = new Thickness(0, 0, 0, 4), Foreground = TextBrush };
        AddInlines(p.Inlines, text);
        return new ListItem(p);
    }

    private static BlockUIContainer MakeCodeBlock(string language, string code, Style? copyButtonStyle)
    {
        var copy = new Button { Content = "Copy" };
        if (copyButtonStyle is not null) copy.Style = copyButtonStyle;
        copy.Click += async (_, _) =>
        {
            try { System.Windows.Clipboard.SetText(code); }
            catch { return; }
            copy.Content = "Copied";
            await Task.Delay(1400);
            copy.Content = "Copy";
        };

        var header = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(copy, Dock.Right);
        header.Children.Add(copy);
        header.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(language) ? "code" : language,
            Foreground = MutedBrush,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        });

        var body = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Margin = new Thickness(14, 11, 14, 8),
            Content = new TextBlock
            {
                Text = code.TrimEnd('\n', '\r'),
                FontFamily = Mono,
                FontSize = 13,
                LineHeight = 20,
                Foreground = CodeBodyFg,
                TextWrapping = TextWrapping.NoWrap
            }
        };

        var stack = new StackPanel();
        stack.Children.Add(new Border
        {
            Background = CodeHeaderBg,
            CornerRadius = new CornerRadius(11, 11, 0, 0),
            Padding = new Thickness(14, 4, 6, 4),
            Child = header
        });
        stack.Children.Add(body);

        return new BlockUIContainer(new Border
        {
            Background = CodeBg,
            BorderBrush = HairlineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Margin = new Thickness(0, 2, 0, 12),
            Child = stack
        });
    }

    // ------------------------------------------------------------------ inline text

    private static void AddInlines(InlineCollection inlines, string text)
    {
        var lines = text.Split('\n');
        for (var li = 0; li < lines.Length; li++)
        {
            if (li > 0) inlines.Add(new LineBreak());
            var line = lines[li];
            var pos = 0;

            foreach (Match m in InlineRx.Matches(line))
            {
                if (m.Index > pos) inlines.Add(new Run(line.Substring(pos, m.Index - pos)));

                if (m.Groups[1].Success)
                {
                    inlines.Add(new Run(Inner(m.Value, 1))
                    {
                        FontFamily = Mono,
                        FontSize = 13.5,
                        Foreground = InlineCodeFg,
                        Background = InlineCodeBg
                    });
                }
                else if (m.Groups[2].Success)
                {
                    inlines.Add(new Run(Inner(m.Value, 2)) { FontWeight = FontWeights.SemiBold, Foreground = HeadingBrush });
                }
                else if (m.Groups[3].Success)
                {
                    inlines.Add(new Run(Inner(m.Value, 1)) { FontStyle = FontStyles.Italic });
                }
                else
                {
                    var close = m.Value.IndexOf("](", StringComparison.Ordinal);
                    inlines.Add(new Run(m.Value.Substring(1, close - 1))
                    {
                        Foreground = AccentBrush,
                        TextDecorations = TextDecorations.Underline
                    });
                }
                pos = m.Index + m.Length;
            }

            if (pos < line.Length) inlines.Add(new Run(line.Substring(pos)));
        }
    }

    private static string Inner(string value, int fence) => value.Substring(fence, value.Length - fence * 2);

    private static SolidColorBrush Rgb(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
