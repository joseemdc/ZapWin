using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Windows.UI.Text;

namespace ZapWin.Helpers;

public static partial class WhatsAppTextFormatter
{
    public static event Func<Uri, Task<bool>>? CustomLinkClicked;

    public static readonly DependencyProperty TextProperty =
        DependencyProperty.RegisterAttached(
            "Text",
            typeof(string),
            typeof(WhatsAppTextFormatter),
            new PropertyMetadata(string.Empty, OnTextChanged));

    public static string GetText(DependencyObject obj) => (string)obj.GetValue(TextProperty);
    public static void SetText(DependencyObject obj, string value) => obj.SetValue(TextProperty, value);

    public static readonly DependencyProperty InlineTextProperty =
        DependencyProperty.RegisterAttached(
            "InlineText",
            typeof(string),
            typeof(WhatsAppTextFormatter),
            new PropertyMetadata(string.Empty, OnInlineTextChanged));

    public static string GetInlineText(DependencyObject obj) => (string)obj.GetValue(InlineTextProperty);
    public static void SetInlineText(DependencyObject obj, string value) => obj.SetValue(InlineTextProperty, value);

    private static void OnInlineTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock tb) return;
        var raw = e.NewValue as string ?? string.Empty;
        tb.Inlines.Clear();
        if (string.IsNullOrEmpty(raw)) return;

        var singleLine = raw.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');

        // Highlight "Borrador: " / "Draft: " prefix in brand emerald green
        if (singleLine.StartsWith("Borrador: ", StringComparison.Ordinal) ||
            singleLine.StartsWith("Draft: ", StringComparison.Ordinal))
        {
            int colonEnd = singleLine.IndexOf(':') + 2;
            tb.Inlines.Add(new Run
            {
                Text = singleLine[..colonEnd],
                FontWeight = FontWeights.SemiBold,
                Foreground = tb.ActualTheme == ElementTheme.Light ? QuoteBarLightBrush : QuoteBarDarkBrush
            });
            singleLine = singleLine[colonEnd..];
        }

        // Strip mention isolate markers and localize @all
        singleLine = singleLine.Replace("\u2068", string.Empty).Replace("\u2069", string.Empty);
        if (singleLine.Contains("@all", StringComparison.OrdinalIgnoreCase))
        {
            var localizedAll = Services.Loc.IsEnglish ? "@Everyone" : "@Todos";
            singleLine = Regex.Replace(singleLine, @"(?<![\p{L}\p{N}_])@all(?![\p{L}\p{N}_])", localizedAll, RegexOptions.IgnoreCase);
        }

        // Strip leading blockquote syntax "> " for compact chat-list preview
        if (singleLine.StartsWith("> ", StringComparison.Ordinal))
        {
            singleLine = singleLine[2..];
        }

        AppendMarkdownSpan(tb.Inlines, singleLine);
    }

    private static readonly FontFamily MonoFont = new("Consolas");
    private static readonly FontFamily WhatsAppEmojiFont = new("ms-appx:///Assets/Fonts/WhatsAppEmoji.ttf#Apple Color Emoji, Segoe UI Emoji");
    private static readonly SolidColorBrush MentionDarkBrush = new(Windows.UI.Color.FromArgb(255, 0x53, 0xBD, 0xEB));
    private static readonly SolidColorBrush MentionLightBrush = new(Windows.UI.Color.FromArgb(255, 0x02, 0x7E, 0xB5));
    private static readonly SolidColorBrush QuoteBarDarkBrush = new(Windows.UI.Color.FromArgb(255, 0x25, 0xD3, 0x66));
    private static readonly SolidColorBrush QuoteBarLightBrush = new(Windows.UI.Color.FromArgb(255, 0x00, 0xA8, 0x84));
    private static readonly SolidColorBrush QuoteTextDarkBrush = new(Windows.UI.Color.FromArgb(200, 0xE2, 0xE8, 0xEC));
    private static readonly SolidColorBrush QuoteTextLightBrush = new(Windows.UI.Color.FromArgb(200, 0x3B, 0x4A, 0x54));

    [GeneratedRegex(@"^(\d+)\.\s+(.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex NumberedListRegex();

    [GeneratedRegex(@"(https?://[^\s<>]+|www\.[^\s<>]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"\u2068(@[^\u2069\r\n]+)\u2069|(?<![\p{L}\p{N}._-])(@[+\p{L}\p{N}_][\p{L}\p{N}_.-]{0,30})", RegexOptions.CultureInvariant)]
    private static partial Regex MentionRegex();

    // Matches SMP emojis (surrogate pairs + ZWJ/VS16/skin-tone sequences) and common BMP emoji symbols (❤✨⭐☀✌✅❌⚠❗❓)
    [GeneratedRegex(@"(?:[\uD83C-\uDBFF][\uDC00-\uDFFF][\uFE0E\uFE0F]?(?:\u200D(?:[\uD83C-\uDBFF][\uDC00-\uDFFF]|[\u2600-\u27BF])[\uFE0E\uFE0F]?)*|(?:[\u2600-\u27BF\u231A-\u23FA\u2B50\u2B55]\uFE0F?|[\u2764\u2728\u2705\u274C\u2753\u2757\u26A0\u2600\u270C]\uFE0F?)(?:\u200D(?:[\uD83C-\uDBFF][\uDC00-\uDFFF]|[\u2600-\u27BF])[\uFE0E\uFE0F]?)*)+", RegexOptions.CultureInvariant)]
    private static partial Regex EmojiRunRegex();

    private static bool MayContainEmoji(string segment)
    {
        foreach (char c in segment)
        {
            if (c >= '\u2000') return true;
        }
        return false;
    }

    private static void AddPlainWithWhatsAppEmoji(InlineCollection inlines, string segment)
    {
        if (string.IsNullOrEmpty(segment)) return;
        if (!MayContainEmoji(segment))
        {
            inlines.Add(new Run { Text = segment });
            return;
        }

        int pos = 0;
        foreach (Match m in EmojiRunRegex().Matches(segment))
        {
            if (m.Index > pos)
            {
                inlines.Add(new Run { Text = segment[pos..m.Index] });
            }
            inlines.Add(new Run
            {
                Text = m.Value,
                FontFamily = WhatsAppEmojiFont
            });
            pos = m.Index + m.Length;
        }
        if (pos < segment.Length)
        {
            inlines.Add(new Run { Text = segment[pos..] });
        }
    }

    private static Brush GetMentionBrush(RichTextBlock rtb)
    {
        return rtb.ActualTheme == ElementTheme.Light ? MentionLightBrush : MentionDarkBrush;
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not RichTextBlock rtb) return;

        var raw = e.NewValue as string ?? string.Empty;
        if (e.OldValue is string oldRaw && string.Equals(oldRaw, raw, StringComparison.Ordinal) && rtb.Blocks.Count > 0)
        {
            return;
        }

        rtb.Blocks.Clear();
        var paragraph = new Paragraph();
        var mentionBrush = GetMentionBrush(rtb);
        bool isLight = rtb.ActualTheme == ElementTheme.Light;
        var quoteBarBrush = isLight ? QuoteBarLightBrush : QuoteBarDarkBrush;
        var quoteTextBrush = isLight ? QuoteTextLightBrush : QuoteTextDarkBrush;

        if (!string.IsNullOrEmpty(raw))
        {
            var normalized = raw.Replace("\r\n", "\n").Replace('\r', '\n');
            var lines = normalized.Split('\n');
            bool inCodeFence = false;

            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    paragraph.Inlines.Add(new LineBreak());
                }

                var line = lines[i];

                // Multi-line ``` fenced monospace block
                if (line.Trim() == "```")
                {
                    inCodeFence = !inCodeFence;
                    continue;
                }
                if (inCodeFence)
                {
                    paragraph.Inlines.Add(new Run { Text = line, FontFamily = MonoFont });
                    continue;
                }

                // WhatsApp Block Quote: "> text"
                if (line.StartsWith("> ", StringComparison.Ordinal))
                {
                    paragraph.Inlines.Add(new Run
                    {
                        Text = "┃ ",
                        Foreground = quoteBarBrush,
                        FontWeight = FontWeights.Bold
                    });
                    var quoteSpan = new Span
                    {
                        Foreground = quoteTextBrush,
                        FontStyle = FontStyle.Italic
                    };
                    AppendFormattedLine(quoteSpan.Inlines, line[2..], mentionBrush);
                    paragraph.Inlines.Add(quoteSpan);
                    continue;
                }

                // WhatsApp Bullet List: "- item" or "* item"
                if ((line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal)) && line.Length > 2)
                {
                    paragraph.Inlines.Add(new Run
                    {
                        Text = "  •  ",
                        Foreground = quoteBarBrush,
                        FontWeight = FontWeights.SemiBold
                    });
                    AppendFormattedLine(paragraph.Inlines, line[2..], mentionBrush);
                    continue;
                }

                // WhatsApp Numbered List: "1. item"
                var numMatch = NumberedListRegex().Match(line);
                if (numMatch.Success)
                {
                    paragraph.Inlines.Add(new Run
                    {
                        Text = $"  {numMatch.Groups[1].Value}. ",
                        Foreground = quoteBarBrush,
                        FontWeight = FontWeights.SemiBold
                    });
                    AppendFormattedLine(paragraph.Inlines, numMatch.Groups[2].Value, mentionBrush);
                    continue;
                }

                AppendFormattedLine(paragraph.Inlines, line, mentionBrush);
            }
        }

        rtb.Blocks.Add(paragraph);
    }

    private static void AppendFormattedLine(InlineCollection inlines, string line, Brush mentionBrush)
    {
        if (string.IsNullOrEmpty(line)) return;

        if (!line.Contains("http", StringComparison.OrdinalIgnoreCase) &&
            !line.Contains("www.", StringComparison.OrdinalIgnoreCase))
        {
            AppendMentionsAndMarkdown(inlines, line, mentionBrush);
            return;
        }

        int pos = 0;
        foreach (Match match in UrlRegex().Matches(line))
        {
            if (match.Index > pos)
            {
                AppendMentionsAndMarkdown(inlines, line[pos..match.Index], mentionBrush);
            }

            var rawUrl = match.Value;
            var trimmedUrl = rawUrl.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']', '"', '\'');
            var trailing = rawUrl[trimmedUrl.Length..];

            var href = trimmedUrl.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
                ? "https://" + trimmedUrl
                : trimmedUrl;

            if (Uri.TryCreate(href, UriKind.Absolute, out var uri))
            {
                var link = new Hyperlink();
                link.Inlines.Add(new Run { Text = trimmedUrl });
                link.Click += async (_, _) =>
                {
                    try
                    {
                        var handler = CustomLinkClicked;
                        if (handler is not null && await handler(uri))
                        {
                            return;
                        }
                        await Launcher.LaunchUriAsync(uri);
                    }
                    catch { }
                };
                inlines.Add(link);
            }
            else
            {
                inlines.Add(new Run { Text = trimmedUrl });
            }

            if (!string.IsNullOrEmpty(trailing))
            {
                AppendMentionsAndMarkdown(inlines, trailing, mentionBrush);
            }

            pos = match.Index + match.Length;
        }

        if (pos < line.Length)
        {
            AppendMentionsAndMarkdown(inlines, line[pos..], mentionBrush);
        }
    }

    private static void AppendMentionsAndMarkdown(InlineCollection inlines, string text, Brush mentionBrush)
    {
        if (string.IsNullOrEmpty(text)) return;

        if (!text.Contains('@'))
        {
            AppendMarkdownSpan(inlines, text);
            return;
        }

        int pos = 0;
        foreach (Match match in MentionRegex().Matches(text))
        {
            if (match.Index > pos)
            {
                AppendMarkdownSpan(inlines, text[pos..match.Index]);
            }

            // Group 1 is explicit resolved mention (\u2068@Display Name\u2069); Group 2 is standalone @token
            var mentionText = match.Groups[1].Success
                ? match.Groups[1].Value
                : match.Groups[2].Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', ']');
            var trailing = match.Groups[1].Success
                ? string.Empty
                : match.Groups[2].Value[mentionText.Length..];

            var displayMention = string.Equals(mentionText, "@all", StringComparison.OrdinalIgnoreCase)
                ? (Services.Loc.IsEnglish ? "@Everyone" : "@Todos")
                : mentionText;

            inlines.Add(new Run
            {
                Text = displayMention,
                FontWeight = FontWeights.SemiBold,
                Foreground = mentionBrush
            });

            if (!string.IsNullOrEmpty(trailing))
            {
                AppendMarkdownSpan(inlines, trailing);
            }

            pos = match.Index + match.Length;
        }

        if (pos < text.Length)
        {
            AppendMarkdownSpan(inlines, text[pos..]);
        }
    }

    private static readonly char[] MarkdownDelimiters = ['*', '_', '~', '`'];

    private static void AppendMarkdownSpan(InlineCollection inlines, string text)
    {
        if (text.IndexOfAny(MarkdownDelimiters) < 0)
        {
            AddPlainWithWhatsAppEmoji(inlines, text);
            return;
        }

        int i = 0;
        int plainStart = 0;

        void FlushPlain(int end)
        {
            if (end > plainStart)
            {
                AddPlainWithWhatsAppEmoji(inlines, text[plainStart..end]);
            }
        }

        while (i < text.Length)
        {
            // Triple backtick monospace ```code```
            if (i + 2 < text.Length && text[i] == '`' && text[i + 1] == '`' && text[i + 2] == '`')
            {
                int close = text.IndexOf("```", i + 3, StringComparison.Ordinal);
                if (close > i + 3)
                {
                    FlushPlain(i);
                    inlines.Add(new Run
                    {
                        Text = text[(i + 3)..close],
                        FontFamily = MonoFont
                    });
                    i = close + 3;
                    plainStart = i;
                    continue;
                }
            }

            char ch = text[i];
            if (ch is '*' or '_' or '~' or '`')
            {
                bool validStart = i == 0 || char.IsWhiteSpace(text[i - 1]) || "([{\"'¿¡".Contains(text[i - 1]);
                if (validStart && i + 1 < text.Length && !char.IsWhiteSpace(text[i + 1]))
                {
                    int close = FindClosingDelimiter(text, i + 1, ch);
                    if (close > i + 1)
                    {
                        FlushPlain(i);
                        var inner = text[(i + 1)..close];
                        var run = new Run { Text = inner };
                        switch (ch)
                        {
                            case '*':
                                run.FontWeight = FontWeights.Bold;
                                break;
                            case '_':
                                run.FontStyle = FontStyle.Italic;
                                break;
                            case '~':
                                run.TextDecorations = TextDecorations.Strikethrough;
                                break;
                            case '`':
                                run.FontFamily = MonoFont;
                                break;
                        }
                        inlines.Add(run);
                        i = close + 1;
                        plainStart = i;
                        continue;
                    }
                }
            }

            i++;
        }

        FlushPlain(text.Length);
    }

    private static int FindClosingDelimiter(string text, int start, char ch)
    {
        for (int j = start; j < text.Length; j++)
        {
            if (text[j] == ch && !char.IsWhiteSpace(text[j - 1]))
            {
                bool validEnd = j + 1 == text.Length || char.IsWhiteSpace(text[j + 1]) || ".,;:!?)]}\"'".Contains(text[j + 1]);
                if (validEnd) return j;
            }
        }
        return -1;
    }
}
