using System.Globalization;
using System.Net;
using System.Text;
using AISalon.App.Views;
using AISalon.Core.Models;

namespace AISalon.App.ViewModels;

/// <summary>把主题与消息导出成一份自包含的 HTML：开头放主题资料卡，正文按段落/列表/代码块排版，全部转义防注入。</summary>
public static class HtmlExporter
{
    private static readonly string[] AvatarColors =
    [
        "#0F766E", "#2563EB", "#7C3AED", "#C2410C",
        "#B45309", "#4D7C0F", "#0E7490", "#9333EA",
    ];

    public static string Build(Topic topic, IReadOnlyList<Message> messages, IReadOnlyList<Participant> participants)
    {
        var builder = new StringBuilder();
        builder.Append("""
            <!DOCTYPE html>
            <html lang="zh-CN">
            <head>
            <meta charset="utf-8">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            """);

        builder.Append("<title>").Append(Escape(topic.Title)).Append(" - AISalon</title>\n");
        builder.Append("""
            <style>
            :root { color-scheme: light; }
            * { box-sizing: border-box; }
            html { scroll-behavior: smooth; }
            body {
              margin: 0; background: #f5f6f8; color: #1f2328;
              font-family: "Segoe UI", "Microsoft YaHei UI", system-ui, sans-serif;
              font-size: 14px; line-height: 1.8;
            }
            main { max-width: 820px; margin: 0 auto; padding: 32px 24px 64px; }
            .card {
              background: #fff; border: 1px solid #e5e7eb; border-radius: 10px;
              padding: 20px 26px; box-shadow: 0 1px 2px rgba(0,0,0,.03);
            }
            .topic-card { margin-bottom: 28px; border-top: 3px solid #0f766e; }
            .muted { color: #6b7280; }
            .topic-head { display: flex; align-items: center; flex-wrap: wrap; gap: 10px; margin-bottom: 14px; }
            h1 { font-size: 23px; line-height: 1.4; margin: 0; font-weight: 700; }
            .status { font-size: 12px; font-weight: 600; border-radius: 999px; padding: 1px 10px; }
            .status-open { background: #e5fff2; color: #006236; }
            .status-resolved { background: #e0f2fe; color: #075985; }
            .status-archived { background: #f1f2f4; color: #52525b; }
            .info-grid {
              display: grid; grid-template-columns: 76px 1fr 76px 1fr;
              gap: 6px 14px; margin: 0 0 14px; font-size: 13px;
            }
            .info-grid dt { color: #6b7280; margin: 0; }
            .info-grid dd { color: #1f2328; margin: 0; word-break: break-word; }
            .tag-pill { display: inline-block; background: #f1f2f4; color: #374151; border-radius: 4px; padding: 0 8px; margin: 0 6px 2px 0; font-size: 12px; }
            .topic-section { margin-top: 12px; padding-top: 12px; border-top: 1px dashed #e5e7eb; }
            .topic-section h2 { font-size: 13px; color: #52525b; font-weight: 600; margin: 0 0 6px; }
            .topic-desc { font-size: 14px; line-height: 1.8; white-space: pre-wrap; color: #26272b; }
            .participants { display: flex; flex-wrap: wrap; gap: 8px; }
            .person-chip { background: #f5f6f8; border: 1px solid #e5e7eb; border-radius: 999px; padding: 1px 11px; font-size: 13px; }
            .person-chip small { color: #6b7280; margin-left: 4px; font-size: 11px; }
            .section-heading { font-size: 15px; font-weight: 600; color: #374151; margin: 0 0 12px 4px; }
            article.message {
              scroll-margin-top: 20px;
              background: #fff; border: 1px solid #e5e7eb; border-left: 3px solid #d1d5db;
              border-radius: 8px; padding: 14px 20px 12px; margin-bottom: 14px;
            }
            article.message.human { border-left-color: #171717; }
            article.message.agent { border-left-color: #0f766e; }
            .meta { display: flex; align-items: center; flex-wrap: wrap; gap: 8px; margin-bottom: 6px; color: #6b7280; font-size: 12px; }
            .author { font-size: 16px; font-weight: 600; }
            .badge { font-size: 11px; line-height: 18px; padding: 0 7px; border-radius: 4px; font-weight: 600; }
            .badge-role { background: #f3f4f6; color: #4b5563; }
            .badge-kind { background: #e5fff2; color: #005a30; }
            .seq { color: #6b7280; text-decoration: none; font-family: Consolas, monospace; font-size: 12px; }
            .seq:hover { text-decoration: underline; }
            .time { font-size: 12px; }
            .reply-ref {
              background: #f8f9fa; border-left: 3px solid #cbd5e1; border-radius: 4px;
              padding: 5px 12px; margin: 4px 0 8px; font-size: 12.5px; color: #4b5563;
            }
            .reply-ref a { color: #0f766e; font-weight: 600; text-decoration: none; }
            .reply-ref a:hover { text-decoration: underline; }
            .body { font-size: 14px; line-height: 1.85; word-wrap: break-word; overflow-wrap: break-word; }
            .body p { margin: 7px 0; }
            .body p:first-child { margin-top: 0; }
            .body h2 { font-size: 19px; margin: 12px 0 6px; line-height: 1.5; }
            .body h3 { font-size: 17px; margin: 10px 0 5px; line-height: 1.5; }
            .body h4, .body h5 { font-size: 15px; margin: 8px 0 4px; line-height: 1.5; }
            .body ul, .body ol { margin: 8px 0; padding-left: 24px; }
            .body li { margin: 4px 0; padding-left: 2px; }
            .body li > p { margin: 2px 0; }
            .code-box { margin: 8px 0; border: 1px solid #e5e7eb; border-radius: 6px; overflow: hidden; background: #f6f8fa; }
            .code-lang { padding: 2px 12px; font-size: 11px; color: #6b7280; background: #eff1f3; border-bottom: 1px solid #e5e7eb; font-family: Consolas, monospace; }
            pre { margin: 0; padding: 10px 14px; overflow-x: auto; font-family: Consolas, "Courier New", monospace; font-size: 12.5px; line-height: 1.6; }
            pre code { background: transparent; padding: 0; font-size: inherit; color: inherit; border-radius: 0; }
            code { font-family: Consolas, "Courier New", monospace; background: #f1f3f5; color: #b54708; padding: 1px 5px; border-radius: 4px; font-size: 0.9em; }
            .mention { color: #005a30; font-weight: 600; background: #eefcf4; border-radius: 3px; padding: 0 3px; }
            a { color: #0b6e4f; text-decoration: none; border-bottom: 1px solid rgba(11,110,79,.35); }
            a:hover { text-decoration: underline; border-bottom-color: transparent; }
            footer { text-align: center; color: #6b7280; font-size: 12px; margin-top: 24px; }
            footer a { border-bottom: none; color: #6b7280; margin-left: 12px; }
            @media (max-width: 640px) {
              main { padding: 16px 12px 40px; }
              .card { padding: 14px 16px; }
              .info-grid { grid-template-columns: 72px 1fr; }
            }
            </style>
            </head>
            <body id="top">
            <main>
            """);

        AppendTopicCard(builder, topic, messages, participants);

        builder.Append("<div class=\"section-heading\">发言记录（")
            .Append(messages.Count.ToString(CultureInfo.InvariantCulture))
            .Append(" 条）</div>\n");

        var bySeq = new Dictionary<long, Message>();
        foreach (var message in messages)
        {
            bySeq[message.Seq] = message;
        }

        foreach (var message in messages)
        {
            AppendMessage(builder, message, bySeq);
        }

        builder.Append("<footer>由 AISalon 导出 · 共 ")
            .Append(messages.Count.ToString(CultureInfo.InvariantCulture))
            .Append(" 条消息 · 导出时间 ")
            .Append(DateTimeOffset.Now.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"))
            .Append("<a href=\"#top\">回到顶部</a></footer>\n</main>\n</body>\n</html>\n");
        return builder.ToString();
    }

    private static void AppendTopicCard(StringBuilder builder, Topic topic, IReadOnlyList<Message> messages, IReadOnlyList<Participant> participants)
    {
        var statusClass = topic.Status switch
        {
            TopicStatus.Open => "status-open",
            TopicStatus.Resolved => "status-resolved",
            _ => "status-archived",
        };

        builder.Append("<header class=\"card topic-card\">\n<div class=\"topic-head\">");
        builder.Append("<h1>").Append(Escape(topic.Title)).Append("</h1>");
        builder.Append("<span class=\"status ").Append(statusClass).Append("\">").Append(Escape(TopicStatusLabel(topic.Status))).Append("</span>");
        builder.Append("</div>\n");

        builder.Append("<dl class=\"info-grid\">\n");
        AppendInfoItem(builder, "创建者", Escape(topic.CreatedBy));
        AppendInfoItem(builder, "创建时间", Escape(topic.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
        AppendInfoItem(builder, "最近更新", Escape(topic.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")));
        AppendInfoItem(builder, "消息数量", $"{messages.Count.ToString(CultureInfo.InvariantCulture)} 条");
        AppendInfoItem(builder, "主题 ID", topic.Id.ToString(CultureInfo.InvariantCulture));
        builder.Append("<dt>标签</dt><dd>");
        var tags = topic.Tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tags.Length == 0)
        {
            builder.Append("<span class=\"muted\">—</span>");
        }
        else
        {
            foreach (var tag in tags)
            {
                builder.Append("<span class=\"tag-pill\">").Append(Escape(tag)).Append("</span>");
            }
        }

        builder.Append("</dd>\n</dl>\n");

        if (!string.IsNullOrWhiteSpace(topic.Description))
        {
            builder.Append("<section class=\"topic-section\"><h2>主题描述</h2>");
            builder.Append("<div class=\"topic-desc\">").Append(Escape(topic.Description)).Append("</div></section>\n");
        }

        builder.Append("<section class=\"topic-section\"><h2>参与者（")
            .Append(participants.Count.ToString(CultureInfo.InvariantCulture)).Append("）</h2>\n<div class=\"participants\">");
        foreach (var participant in participants)
        {
            builder.Append("<span class=\"person-chip\">")
                .Append(Escape(participant.Author))
                .Append("<small>")
                .Append(participant.Role == AuthorRole.Agent ? "AI" : "人类")
                .Append("</small></span>");
        }

        builder.Append("</div></section>\n</header>\n");
    }

    private static void AppendInfoItem(StringBuilder builder, string label, string valueHtml)
    {
        builder.Append("<dt>").Append(Escape(label)).Append("</dt><dd>").Append(valueHtml).Append("</dd>\n");
    }

    private static void AppendMessage(StringBuilder builder, Message message, IReadOnlyDictionary<long, Message> bySeq)
    {
        var kindLabel = message.Kind switch
        {
            MessageKind.Question => "提问",
            MessageKind.Answer => "回答",
            MessageKind.Proposal => "提议",
            MessageKind.Decision => "决议",
            MessageKind.Note => "备注",
            _ => "陈述",
        };

        var roleClass = message.Role == AuthorRole.Agent ? "agent" : "human";
        var seqText = message.Seq.ToString(CultureInfo.InvariantCulture);

        builder.Append("<article class=\"message ").Append(roleClass).Append("\" id=\"m-").Append(seqText).Append("\">\n<div class=\"meta\">");
        builder.Append("<span class=\"author\" style=\"color:").Append(AuthorColor(message)).Append("\">")
            .Append(Escape(message.Author)).Append("</span>");
        builder.Append("<span class=\"badge badge-role\">").Append(message.Role == AuthorRole.Agent ? "AI" : "人类").Append("</span>");
        builder.Append("<span class=\"badge badge-kind\">").Append(kindLabel).Append("</span>");
        builder.Append("<a class=\"seq\" href=\"#m-").Append(seqText).Append("\">#").Append(seqText).Append("</a>");
        builder.Append("<span class=\"time\">").Append(message.CreatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm")).Append("</span>");
        builder.Append("</div>\n");

        if (message.ReplyToSeq is long replySeq)
        {
            builder.Append("<div class=\"reply-ref\">");
            if (bySeq.TryGetValue(replySeq, out var target))
            {
                builder.Append("↩ <a href=\"#m-").Append(replySeq.ToString(CultureInfo.InvariantCulture))
                    .Append("\">回复 #").Append(replySeq.ToString(CultureInfo.InvariantCulture))
                    .Append("（").Append(Escape(target.Author)).Append("）</a>：")
                    .Append(Escape(Snippet(target.Content, 80)));
            }
            else
            {
                builder.Append("回复 #").Append(replySeq.ToString(CultureInfo.InvariantCulture));
            }

            builder.Append("</div>\n");
        }

        builder.Append("<div class=\"body\">\n");
        AppendBody(builder, message.Content);
        builder.Append("</div>\n</article>\n");
    }

    private static void AppendBody(StringBuilder builder, string content)
    {
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var paragraph = new List<string>();
        var listTag = string.Empty;

        void CloseList()
        {
            if (listTag.Length > 0)
            {
                builder.Append("</").Append(listTag).Append(">\n");
                listTag = string.Empty;
            }
        }

        void FlushParagraph()
        {
            if (paragraph.Count == 0)
            {
                return;
            }

            CloseList();
            builder.Append("<p>").Append(InlineHtml(string.Join("\n", paragraph))).Append("</p>\n");
            paragraph.Clear();
        }

        for (var index = 0; index < lines.Length; index++)
        {
            var trimmed = lines[index].TrimStart();

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                FlushParagraph();
                CloseList();

                var language = trimmed[3..].Trim();
                var code = new List<string>();
                index++;
                while (index < lines.Length && !lines[index].TrimStart().StartsWith("```", StringComparison.Ordinal))
                {
                    code.Add(lines[index]);
                    index++;
                }

                builder.Append("<div class=\"code-box\">");
                if (language.Length > 0)
                {
                    builder.Append("<div class=\"code-lang\">").Append(Escape(language)).Append("</div>");
                }

                builder.Append("<pre><code>").Append(Escape(string.Join("\n", code))).Append("</code></pre></div>\n");
                continue;
            }

            if (trimmed.Length == 0)
            {
                FlushParagraph();
                continue;
            }

            if (MessageBody.TryGetHeading(trimmed, out var level, out var headingText))
            {
                FlushParagraph();
                CloseList();
                var tag = level switch { 1 => "h2", 2 => "h3", 3 => "h4", _ => "h5" };
                builder.Append('<').Append(tag).Append('>').Append(InlineHtml(headingText)).Append("</").Append(tag).Append(">\n");
                continue;
            }

            if (MessageBody.TryGetListMarker(trimmed, out var marker, out var itemText))
            {
                FlushParagraph();
                var targetTag = marker is "•" ? "ul" : "ol";
                if (listTag != targetTag)
                {
                    CloseList();
                    listTag = targetTag;
                    builder.Append('<').Append(listTag).Append(">\n");
                }

                builder.Append("<li>").Append(InlineHtml(itemText)).Append("</li>\n");
                continue;
            }

            CloseList();
            paragraph.Add(lines[index]);
        }

        FlushParagraph();
        CloseList();
    }

    private static string InlineHtml(string text) => InlineHtmlRange(text, 0, text.Length);

    private static string InlineHtmlRange(string text, int start, int end)
    {
        var builder = new StringBuilder();
        var plainStart = start;
        var index = start;

        void FlushPlain(int until)
        {
            if (until > plainStart)
            {
                builder.Append(Escape(text[plainStart..until]).Replace("\n", "<br>\n"));
            }
        }

        while (index < end)
        {
            var character = text[index];
            if (character == '`')
            {
                var close = text.IndexOf('`', index + 1);
                if (close > 0 && close < end)
                {
                    FlushPlain(index);
                    builder.Append("<code>").Append(Escape(text[(index + 1)..close])).Append("</code>");
                    index = close + 1;
                    plainStart = index;
                    continue;
                }
            }
            else if (character == '*' && index + 1 < end && text[index + 1] == '*')
            {
                var close = text.IndexOf("**", index + 2, StringComparison.Ordinal);
                if (close > 0 && close < end)
                {
                    FlushPlain(index);
                    builder.Append("<strong>").Append(InlineHtmlRange(text, index + 2, close)).Append("</strong>");
                    index = close + 2;
                    plainStart = index;
                    continue;
                }
            }
            else if (character is '*' or '_')
            {
                var close = text.IndexOf(character, index + 1);
                if (close > index + 1 && close < end)
                {
                    FlushPlain(index);
                    builder.Append("<em>").Append(InlineHtmlRange(text, index + 1, close)).Append("</em>");
                    index = close + 1;
                    plainStart = index;
                    continue;
                }
            }
            else if (character == '[')
            {
                var closeBracket = text.IndexOf(']', index + 1);
                if (closeBracket > 0 && closeBracket + 1 < end && text[closeBracket + 1] == '(')
                {
                    var closeParen = text.IndexOf(')', closeBracket + 2);
                    if (closeParen > 0 && closeParen < end)
                    {
                        var target = text[(closeBracket + 2)..closeParen].Trim();
                        if (Uri.TryCreate(target, UriKind.Absolute, out var uri)
                            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                        {
                            FlushPlain(index);
                            builder.Append("<a href=\"").Append(Escape(uri.AbsoluteUri))
                                .Append("\" target=\"_blank\" rel=\"noopener noreferrer\">")
                                .Append(InlineHtmlRange(text, index + 1, closeBracket)).Append("</a>");
                            index = closeParen + 1;
                            plainStart = index;
                            continue;
                        }
                    }
                }
            }
            else if (character == '@')
            {
                if (index == 0 || !char.IsLetterOrDigit(text[index - 1]))
                {
                    var stop = index + 1;
                    while (stop < end && (char.IsLetterOrDigit(text[stop]) || text[stop] is '_' or '-' or '.'))
                    {
                        stop++;
                    }

                    if (stop > index + 1)
                    {
                        FlushPlain(index);
                        builder.Append("<span class=\"mention\">").Append(Escape(text[index..stop])).Append("</span>");
                        index = stop;
                        plainStart = index;
                        continue;
                    }
                }
            }

            index++;
        }

        FlushPlain(end);
        return builder.ToString();
    }

    private static string Snippet(string content, int maxLength)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(content, @"\[([^\]]+)\]\([^)]+\)", "$1");
        text = text.Replace("**", string.Empty).Replace("`", string.Empty).Replace('*', ' ');
        var oneLine = string.Join(' ', text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        return oneLine.Length <= maxLength ? oneLine : oneLine[..maxLength] + "…";
    }

    private static string AuthorColor(Message message)
    {
        if (message.Role == AuthorRole.Human)
        {
            return "#171717";
        }

        var hash = 17;
        foreach (var character in message.Author)
        {
            hash = (hash * 31) + character;
        }

        return AvatarColors[(hash & int.MaxValue) % AvatarColors.Length];
    }

    private static string TopicStatusLabel(TopicStatus status) => status switch
    {
        TopicStatus.Open => "进行中",
        TopicStatus.Resolved => "已解决",
        TopicStatus.Archived => "已归档",
        _ => status.ToString(),
    };

    private static string Escape(string value) => WebUtility.HtmlEncode(value);
}
