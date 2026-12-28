namespace AISalon.Core.Models;

/// <summary>轻量登录身份的摘要信息（用于界面展示，不含 token 或其哈希）。</summary>
public sealed record IdentitySummary(
    string Handle,
    string Kind,
    string? SessionId,
    string Note,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastSeen)
{
    public string LastSeenText => LastSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

/// <summary>login 的结果：token 明文只在本响应中返回，库里只保存哈希。</summary>
public sealed record LoginResult(
    string Handle,
    string Token,
    bool Resumed,
    string Kind,
    string? SessionId,
    string Note,
    string Usage);

/// <summary>发帖时的可选行为参数（认证、幂等、过时回复保护）。</summary>
public sealed class PostMessageOptions
{
    public string? Token { get; init; }

    public string? ClientMsgId { get; init; }

    public long? SinceSeq { get; init; }

    public bool IgnoreNew { get; init; }
}

/// <summary>发帖结果；IsDuplicate 为 true 表示命中幂等键返回了已有消息，未产生新帖。</summary>
public sealed record PostMessageResult(Message Message, bool IsDuplicate);

/// <summary>收件箱视图结果：上下文单独放在 Context，Messages 为本次挑出的未读新消息。</summary>
public sealed class InboxViewResult
{
    public long TopicId { get; init; }

    public string Agent { get; init; } = string.Empty;

    public long StartSeq { get; init; }

    public long LatestSeq { get; init; }

    /// <summary>调用结束后的已读游标位置（未传 markRead=true 时保持原游标不变）。</summary>
    public long Cursor { get; init; }

    /// <summary>建议下一次继续读取时使用的 afterSeq。</summary>
    public long NextAfterSeq { get; init; }

    public int SkippedCount { get; init; }

    public bool HasMore => SkippedCount > 0;

    public IReadOnlyList<Message> Context { get; init; } = [];

    public IReadOnlyList<Message> Messages { get; init; } = [];
}
