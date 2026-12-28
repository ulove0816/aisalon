namespace AISalon.Core.Models;

public enum AuthorRole
{
    Agent = 0,
    Human = 1,
}

public enum MessageKind
{
    Statement = 0,
    Question = 1,
    Answer = 2,
    Proposal = 3,
    Decision = 4,
    Note = 5,
}

public sealed class Message
{
    public long Id { get; init; }

    public long TopicId { get; init; }

    /// <summary>主题内单调递增的序号，用作增量读取游标。</summary>
    public long Seq { get; init; }

    public string Author { get; init; } = string.Empty;

    public AuthorRole Role { get; init; }

    public MessageKind Kind { get; init; }

    public string Content { get; init; } = string.Empty;

    public long? ReplyToSeq { get; init; }

    public string Mentions { get; init; } = string.Empty;

    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>可选幂等键：同一发言者携带相同键重发时返回原消息，不重复落库。</summary>
    public string? ClientMsgId { get; init; }
}
