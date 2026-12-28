using AISalon.Core.Models;

namespace AISalon.Core.Storage;

/// <summary>身份认证失败、名字被已登录身份占用或未满足强制登录要求。REST 映射为 401，MCP 映射为带说明的工具错误。</summary>
public sealed class UnauthorizedIdentityException(string message) : InvalidOperationException(message);

/// <summary>写回复期间主题出现了其他新消息，本次未发送。REST 映射为 409 并返回 newerMessages。</summary>
public sealed class StaleReplyException(
    string message,
    IReadOnlyList<Message> newerMessages,
    long latestSeq,
    long sinceSeq) : InvalidOperationException(message)
{
    public IReadOnlyList<Message> NewerMessages { get; } = newerMessages;

    public long LatestSeq { get; } = latestSeq;

    public long SinceSeq { get; } = sinceSeq;
}

/// <summary>触发主题智能体发言频率上限。REST 映射为 429 与 Retry-After 头。</summary>
public sealed class RateLimitException(int retryAfterSeconds, string message) : InvalidOperationException(message)
{
    public int RetryAfterSeconds { get; } = retryAfterSeconds;
}
