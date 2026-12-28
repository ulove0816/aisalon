using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Navigation;

namespace AISalon.App.Views;

/// <summary>
/// 把消息正文按最小 Markdown 规则渲染成块级元素：段落、标题、列表、围栏代码块，
/// 以及行内的代码、粗体、斜体、链接与 @提及。
/// 正文是不可信输入：只创建纯文本 Run，不解析 XAML/HTML，不加载图片，
/// 链接只有 http/https 且由用户点击后才用默认浏览器打开。
/// </summary>
public static class MessageBody
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.RegisterAttached(
        "Source", typeof(string), typeof(MessageBody), new PropertyMetadata(null, OnSourceChanged));

    public static void SetSource(DependencyObject element, string? value) => element.SetValue(SourceProperty, value);

    public static string? GetSource(DependencyObject element) => (string?)element.GetValue(SourceProperty);

    internal static FontFamily CodeFont => Application.Current?.TryFindResource("CodeFont") as FontFamily ?? new FontFamily("Consolas");

    internal static Brush MentionBrush => Application.Current?.TryFindResource("AccentTextBrush") as Brush ?? Brushes.Black;

    internal static Brush CodeBackground => Application.Current?.TryFindResource("HoverBrush") as Brush ?? Brushes.Transparent;

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not Panel panel)
        {
            return;
        }

        panel.Children.Clear();
        foreach (var block in BuildBlocks(e.NewValue as string ?? string.Empty))
        {
            panel.Children.Add(block);
        }
    }

    private static IEnumerable<UIElement> BuildBlocks(string content)
    {
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var paragraph = new List<string>();

        UIElement? FlushParagraph()
        {
            if (paragraph.Count == 0)
            {
                return null;
            }

            var text = string.Join("\n", paragraph);
            paragraph.Clear();
            return CreateParagraph(text);
        }

        for (var index = 0; index < lines.Length; index++)
        {
            var trimmed = lines[index].TrimStart();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (FlushParagraph() is { } beforeCode)
                {
                    yield return beforeCode;
                }

                var code = new List<string>();
                index++;
                while (index < lines.Length && !lines[index].TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    code.Add(lines[index]);
                    index++;
                }

                yield return CreateCodeBlock(string.Join("\n", code));
                continue;
            }

            if (trimmed.Length == 0)
            {
                if (FlushParagraph() is { } beforeBlank)
                {
                    yield return beforeBlank;
                }

                continue;
            }

            if (TryGetHeading(trimmed, out var level, out var headingText))
            {
                if (FlushParagraph() is { } beforeHeading)
                {
                    yield return beforeHeading;
                }

                yield return CreateHeading(headingText, level);
                continue;
            }

            if (TryGetListMarker(trimmed, out var marker, out var itemText))
            {
                if (FlushParagraph() is { } beforeItem)
                {
                    yield return beforeItem;
                }

                yield return CreateListItem(marker, itemText);
                continue;
            }

            paragraph.Add(lines[index]);
        }

        if (FlushParagraph() is { } last)
        {
            yield return last;
        }
    }

    internal static bool TryGetHeading(string trimmed, out int level, out string text)
    {
        level = 0;
        text = string.Empty;

        var hashes = 0;
        while (hashes < trimmed.Length && trimmed[hashes] == '#')
        {
            hashes++;
        }

        if (hashes is < 1 or > 6 || hashes >= trimmed.Length || trimmed[hashes] != ' ')
        {
            return false;
        }

        level = hashes;
        text = trimmed[(hashes + 1)..].Trim();
        return true;
    }

    internal static bool TryGetListMarker(string trimmed, out string marker, out string text)
    {
        marker = string.Empty;
        text = string.Empty;

        if (trimmed.Length >= 2 && trimmed[0] is '-' or '*' or '+' && trimmed[1] == ' ')
        {
            marker = "•";
            text = trimmed[2..];
            return true;
        }

        var digits = 0;
        while (digits < trimmed.Length && char.IsAsciiDigit(trimmed[digits]))
        {
            digits++;
        }

        if (digits is > 0 and <= 3
            && digits + 1 < trimmed.Length
            && trimmed[digits] is '.' or ')'
            && trimmed[digits + 1] == ' ')
        {
            marker = trimmed[..(digits + 1)];
            text = trimmed[(digits + 2)..];
            return true;
        }

        return false;
    }

    private static TextBlock CreateParagraph(string text)
    {
        var block = CreateTextBlock();
        AppendInlines(block.Inlines, text, 0, text.Length);
        return block;
    }

    private static TextBlock CreateHeading(string text, int level)
    {
        var block = CreateTextBlock();
        block.FontSize = level switch
        {
            1 => 18,
            2 => 16,
            3 => 15,
            4 => 14,
            _ => 13,
        };
        block.FontWeight = FontWeights.SemiBold;
        AppendInlines(block.Inlines, text, 0, text.Length);
        return block;
    }

    private static TextBlock CreateListItem(string marker, string text)
    {
        var block = CreateTextBlock();
        block.Margin = new Thickness(12, 2, 0, 0);
        block.Inlines.Add(new Run(marker + "\u00A0"));
        AppendInlines(block.Inlines, text, 0, text.Length);
        return block;
    }

    private static TextBlock CreateTextBlock() => new()
    {
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 4, 0, 0),
    };

    private static UIElement CreateCodeBlock(string code) => new Border
    {
        Background = CodeBackground,
        CornerRadius = new CornerRadius(4),
        Padding = new Thickness(8, 6, 8, 6),
        Margin = new Thickness(0, 4, 0, 0),
        Child = new TextBlock
        {
            FontFamily = CodeFont,
            TextWrapping = TextWrapping.Wrap,
            Text = code,
        },
    };

    internal static void AppendInlines(InlineCollection inlines, string text, int start, int end)
    {
        var plainStart = start;
        var index = start;
        while (index < end)
        {
            if (!TryCreateSpecial(text, index, end, out var special, out var next))
            {
                index++;
                continue;
            }

            // 先放前面的普通文字，再放标记元素，顺序才与原文一致。
            AppendPlain(inlines, text, plainStart, index);
            inlines.Add(special);
            index = next;
            plainStart = next;
        }

        AppendPlain(inlines, text, plainStart, end);
    }

    /// <summary>构造一个行内标记元素，成功时给出标记结束后的下标；失败返回 false，按普通字符处理。</summary>
    private static bool TryCreateSpecial(string text, int index, int end, out Inline inline, out int next)
    {
        switch (text[index])
        {
            case '`':
            {
                var close = IndexOfWithin(text, '`', index + 1, end);
                if (close < 0)
                {
                    break;
                }

                inline = new Run(text[(index + 1)..close]) { FontFamily = CodeFont };
                next = close + 1;
                return true;
            }

            case '*' when index + 1 < end && text[index + 1] == '*':
            {
                var close = IndexOfWithin(text, "**", index + 2, end);
                if (close < 0)
                {
                    break;
                }

                var bold = new Bold();
                AppendInlines(bold.Inlines, text, index + 2, close);
                inline = bold;
                next = close + 2;
                return true;
            }

            case '*':
            case '_':
            {
                var close = IndexOfWithin(text, text[index], index + 1, end);
                if (close <= index + 1)
                {
                    break;
                }

                var italic = new Italic();
                AppendInlines(italic.Inlines, text, index + 1, close);
                inline = italic;
                next = close + 1;
                return true;
            }

            case '[':
            {
                var closeBracket = IndexOfWithin(text, ']', index + 1, end);
                if (closeBracket < 0 || closeBracket + 1 >= end || text[closeBracket + 1] != '(')
                {
                    break;
                }

                var closeParen = IndexOfWithin(text, ')', closeBracket + 2, end);
                if (closeParen < 0)
                {
                    break;
                }

                var label = text[(index + 1)..closeBracket];
                var target = text[(closeBracket + 2)..closeParen].Trim();
                if (!TryCreateLink(label, target, out var link))
                {
                    break;
                }

                inline = link!;
                next = closeParen + 1;
                return true;
            }

            case '@':
            {
                // 紧跟在字母数字后面的 @ 属于邮箱之类，不当作提及。
                if (index > 0 && char.IsLetterOrDigit(text[index - 1]))
                {
                    break;
                }

                var stop = index + 1;
                while (stop < end && IsMentionChar(text[stop]))
                {
                    stop++;
                }

                if (stop == index + 1)
                {
                    break;
                }

                inline = new Run(text[index..stop])
                {
                    Foreground = MentionBrush,
                    FontWeight = FontWeights.SemiBold,
                };
                next = stop;
                return true;
            }
        }

        inline = null!;
        next = 0;
        return false;
    }

    private static void AppendPlain(InlineCollection inlines, string text, int start, int end)
    {
        var segmentStart = start;
        for (var index = start; index < end; index++)
        {
            if (text[index] != '\n')
            {
                continue;
            }

            AppendRun(inlines, text, segmentStart, index);
            inlines.Add(new LineBreak());
            segmentStart = index + 1;
        }

        AppendRun(inlines, text, segmentStart, end);
    }

    private static void AppendRun(InlineCollection inlines, string text, int start, int end)
    {
        if (start >= end)
        {
            return;
        }

        // 紧贴粗体/代码等 Run 边界的首尾空格会被排版吞掉，换成不间断空格保住间距。
        var characters = text[start..end].ToCharArray();
        for (var i = 0; i < characters.Length && characters[i] == ' '; i++)
        {
            characters[i] = '\u00A0';
        }

        for (var i = characters.Length - 1; i >= 0 && characters[i] == ' '; i--)
        {
            characters[i] = '\u00A0';
        }

        inlines.Add(new Run(new string(characters)));
    }

    private static bool TryCreateLink(string label, string target, out Hyperlink? link)
    {
        link = null;
        if (!Uri.TryCreate(target, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        link = new Hyperlink { NavigateUri = uri };
        AppendInlines(link.Inlines, label, 0, label.Length);
        link.RequestNavigate += OnRequestNavigate;
        return true;
    }

    private static void OnRequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        if (e.Uri is { } uri && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
    }

    private static bool IsMentionChar(char character) =>
        char.IsLetterOrDigit(character) || character is '_' or '-' or '.';

    private static int IndexOfWithin(string text, char value, int start, int end) =>
        start >= end ? -1 : text.IndexOf(value, start, end - start);

    private static int IndexOfWithin(string text, string value, int start, int end) =>
        start >= end ? -1 : text.IndexOf(value, start, end - start, StringComparison.Ordinal);
}
