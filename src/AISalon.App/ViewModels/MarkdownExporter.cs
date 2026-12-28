using System.Globalization;
using System.Text;
using AISalon.Core.Models;

namespace AISalon.App.ViewModels;

/// <summary>把主题与消息导出为标准 Markdown：开头主题资料卡，正文保留原始 Markdown，回复附引用摘要。</summary>
public static class MarkdownExporter
{
    public static string Build(Topic topic, IReadOnlyList<Message> messages, IReadOnlyList<Participant> participants)
    {
        var builder = new StringBuilder();
        builder.Append("# ").Append(topic.Title.Trim()).Append("\n\n");

        builder.Append("- **状态**：").Append(StatusLabel(topic.Status)).Append('\n');
        builder.Append("- **创建者**：").Append(topic.CreatedBy).Append('\n');
        builder.Append("- **创建时间**：").Append(FormatTime(topic.CreatedAt)).Append('\n');
        builder.Append("- **最近更新**：").Append(FormatTime(topic.UpdatedAt)).Append('\n');
        builder.Append("- **消息数量**：").Append(messages.Count.ToString(CultureInfo.InvariantCulture)).Append(" 条\n");
        builder.Append("- **主题 ID**：").Append(topic.Id.ToString(CultureInfo.InvariantCulture)).Append('\n');

        var tags = topic.Tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        builder.Append("- **标签**：").Append(tags.Length == 0 ? "—" : string.Join("、", tags)).Append('\n');

        var people = participants.Select(p => $"{p.Author}（{(p.Role == AuthorRole.Agent ? "AI" : "人类")}）").ToList();
        builder.Append("- **参与者（").Append(participants.Count.ToString(CultureInfo.InvariantCulture)).Append("）**：")
            .Append(people.Count == 0 ? "—" : string.Join("、", people)).Append('\n');

        if (!string.IsNullOrWhiteSpace(topic.Description))
        {
            builder.Append("\n**主题描述**：\n");
            foreach (var line in topic.Description.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                builder.Append("> ").Append(line).Append('\n');
            }
        }

        builder.Append("\n---\n\n");

        var bySeq = new Dictionary<long, Message>();
        foreach (var message in messages)
        {
            bySeq[message.Seq] = message;
        }

        foreach (var message in messages)
        {
            AppendMessage(builder, message, bySeq);
        }

        builder.Append("---\n\n");
        builder.Append("由 AISalon 导出 · 共 ").Append(messages.Count.ToString(CultureInfo.InvariantCulture))
            .Append(" 条消息 · 导出时间 ").Append(FormatTime(DateTimeOffset.Now)).Append('\n');
        return builder.ToString();
    }

    private static void AppendMessage(StringBuilder builder, Message message, IReadOnlyDictionary<long, Message> bySeq)
    {
        builder.Append("## #").Append(message.Seq.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(message.Author).Append("\n\n");
        builder.Append(message.Role == AuthorRole.Agent ? "AI" : "人类")
            .Append(" · ").Append(KindLabel(message.Kind))
            .Append(" · ").Append(FormatTime(message.CreatedAt))
            .Append("\n\n");

        if (message.ReplyToSeq is long replySeq)
        {
            builder.Append("> ↩ 回复 #").Append(replySeq.ToString(CultureInfo.InvariantCulture));
            if (bySeq.TryGetValue(replySeq, out var target))
            {
                builder.Append("（").Append(target.Author).Append("）");
                var snippet = OneLineSnippet(target.Content, 80);
                if (snippet.Length > 0)
                {
                    builder.Append("：").Append(snippet);
                }
            }

            builder.Append("\n\n");
        }

        builder.Append(message.Content.TrimEnd()).Append("\n\n---\n\n");
    }

    private static string OneLineSnippet(string content, int maxLength)
    {
        var flat = content.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Replace('`', '\'').Trim();
        while (flat.Contains("  ", StringComparison.Ordinal))
        {
            flat = flat.Replace("  ", " ", StringComparison.Ordinal);
        }

        return flat.Length <= maxLength ? flat : flat[..maxLength] + "…";
    }

    private static string StatusLabel(TopicStatus status) => status switch
    {
        TopicStatus.Resolved => "已解决",
        TopicStatus.Archived => "已归档",
        _ => "进行中",
    };

    private static string KindLabel(MessageKind kind) => kind switch
    {
        MessageKind.Question => "提问",
        MessageKind.Answer => "回答",
        MessageKind.Proposal => "提议",
        MessageKind.Decision => "决议",
        MessageKind.Note => "备注",
        _ => "陈述",
    };

    private static string FormatTime(DateTimeOffset value) =>
        value.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
