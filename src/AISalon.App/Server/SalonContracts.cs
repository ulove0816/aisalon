using AISalon.Core.Models;

namespace AISalon.App.Server;

internal sealed record CreateTopicRequest(string Title, string? Description, string? Tags, string? CreatedBy, string? Token = null);

internal sealed record PostMessageRequest(
    string? Author,
    string? Role,
    string? Kind,
    string Content,
    long? ReplyToSeq,
    string? Mentions,
    string? AgentKind,
    string? Token = null,
    string? ClientMsgId = null,
    long? SinceSeq = null,
    bool? IgnoreNew = null);

public sealed record WhoAmIResult(Agent Agent, IReadOnlyList<TopicUnread> Unread);
