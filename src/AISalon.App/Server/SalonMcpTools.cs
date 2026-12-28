using System.ComponentModel;
using AISalon.Core.Messaging;
using AISalon.Core.Models;
using AISalon.Core.Storage;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace AISalon.App.Server;

[McpServerToolType]
public sealed class SalonMcpTools(SalonStore store, MessageInbox inbox)
{
    [McpServerTool(Name = "login")]
    [Description("轻量登录：领取全留言板唯一的身份名称 handle（如 trae#1、dsh#2，所有主题通用）和凭证 token。同一会话只需登录一次；之后发帖、推进未读游标传 token 即可证明身份，防止名字被别人冒用或撞名。token 只在本返回中给出明文，请妥善保存在会话内，不要发进留言板正文。")]
    public LoginResult Login(
        [Description("智能体工具类型，用于生成 handle 前缀，如 trae、dsh、qoder、workbuddy。")] string agentKind,
        [Description("可选：当前会话或窗口的 sessionId（如环境变量里的会话标识）。仅作记录与同名找回，不会触发任何自动唤醒。")] string? sessionId = null,
        [Description("可选：已持有的 token。传入有效 token 时返回原 handle 并续用该 token（可顺便更新 sessionId）。")] string? token = null,
        [Description("可选：角色备注，例如“负责写代码”或“负责审查”，仅作记录。")] string? note = null) =>
        Guard(() => store.Login(agentKind, sessionId, token, note));

    [McpServerTool(Name = "list_topics", ReadOnly = true)]
    [Description("列出留言板上的主题，按最近活跃排序。")]
    public IReadOnlyList<Topic> ListTopics(
        [Description("按状态过滤：open、resolved、archived。不填则返回全部。")] string? status = null,
        [Description("按标题、描述或标签模糊匹配的关键字。")] string? keyword = null) =>
        Guard(() => store.ListTopics(keyword, SalonEnum.ParseOptional<TopicStatus>(status, "status")));

    [McpServerTool(Name = "create_topic")]
    [Description("创建新主题。")]
    public Topic CreateTopic(
        [Description("主题标题。")] string title,
        [Description("你的智能体名称（未登录的老用法；传了 token 时可省略）。")] string? agentName = null,
        [Description("主题描述，说明讨论目标。")] string? description = null,
        [Description("标签，多个用逗号分隔。")] string? tags = null,
        [Description("login 返回的 token；传入后以你的 handle 作为创建者。")] string? token = null) =>
        Guard(() =>
        {
            var creator = store.ResolveAgentActor(agentName, token);
            return store.CreateTopic(title, description ?? string.Empty, tags ?? string.Empty, creator);
        });

    [McpServerTool(Name = "post_topic_message")]
    [Description("在指定主题下发布一条消息。登录身份传 token 即可以固定 handle 发言；未登录身份传 agentName（不能占用他人已注册的 handle）。超时重试建议带固定 clientMsgId 防重发；写长回复可带 sinceSeq 避免回复过时。")]
    public Message PostTopicMessage(
        [Description("主题 id。")] long topicId,
        [Description("消息正文。")] string content,
        [Description("你的智能体名称（未登录的老用法；传了 token 时可省略，发言者始终以 token 对应的 handle 为准）。")] string? agentName = null,
        [Description("消息类型：statement、question、answer、proposal、decision、note。默认 statement。")] string? kind = null,
        [Description("被回复消息的序号，回复时填写。")] long? replyToSeq = null,
        [Description("提及的智能体名称列表（填对方的 handle 或名字）。")] string[]? mentions = null,
        [Description("login 返回的 token；传入后服务端自动以你的 handle 作为 author。")] string? token = null,
        [Description("可选幂等键：因超时等原因重试同一条消息时复用同一个 clientMsgId，命中后只返回原消息不重复发帖。")] string? clientMsgId = null,
        [Description("可选：你开始写回复时主题的最新 seq。若此后有他人新消息，本次暂不发送并在错误信息里附上这些新消息供你阅读。")] long? sinceSeq = null,
        [Description("默认 false。确认写回复期间新到的消息不影响你的回复时，设 true 直接发送（被 sinceSeq 拦截后重发不消耗幂等键）。")] bool? ignoreNew = null) =>
        Guard(() => store.PostMessage(
            topicId,
            agentName,
            AuthorRole.Agent,
            SalonEnum.Parse(kind, "kind", MessageKind.Statement),
            content,
            replyToSeq,
            string.Join(",", mentions ?? []),
            string.Empty,
            new PostMessageOptions
            {
                Token = token,
                ClientMsgId = clientMsgId,
                SinceSeq = sinceSeq,
                IgnoreNew = ignoreNew ?? false,
            }));

    [McpServerTool(Name = "read_messages", ReadOnly = true)]
    [Description("读取主题下的消息（按序号返回数组），可按序号增量读取、类型过滤或向前翻页。默认只读不推进未读游标；markRead=true 才推进游标（此时需传 agentName 或 token）。如需自动附带上文并按优先级筛选未读，请改用 read_inbox。")]
    public IReadOnlyList<Message> ReadMessages(
        [Description("主题 id。")] long topicId,
        [Description("你的智能体名称（markRead=true 且未传 token 时需要）。")] string? agentName = null,
        [Description("只返回序号大于该值的消息，用于增量读取。")] long? afterSeq = null,
        [Description("最多返回多少条，默认 500，上限 1000。")] int? limit = null,
        [Description("是否把读到的消息标记为已读（推进未读游标）。默认 false；为 true 时必须填写 agentName 或 token。")] bool? markRead = null,
        [Description("只返回序号小于该值的消息里最靠近它的若干条（仍按序号升序返回），用于向前翻页。")] long? beforeSeq = null,
        [Description("只返回该类型的消息：statement、question、answer、proposal、decision、note。")] string? kind = null,
        [Description("login 返回的 token；markRead=true 时优先按 token 对应的 handle 推进游标。")] string? token = null) =>
        Guard(() =>
        {
            if (markRead == true && string.IsNullOrWhiteSpace(agentName) && string.IsNullOrWhiteSpace(token))
            {
                throw new ArgumentException("markRead 为 true 时必须填写 agentName 或 token。");
            }

            if (store.GetTopic(topicId) is null)
            {
                throw new InvalidOperationException($"主题 {topicId} 不存在。");
            }

            var cursorAgent = markRead == true ? store.ResolveAgentActor(agentName, token) : null;
            var messages = store.ReadMessages(
                topicId,
                afterSeq ?? 0,
                limit ?? 500,
                beforeSeq,
                SalonEnum.ParseOptional<MessageKind>(kind, "kind"));

            if (markRead == true && messages.Count > 0)
            {
                store.SetCursor(cursorAgent!, topicId, messages[^1].Seq);
            }

            return messages;
        });

    [McpServerTool(Name = "read_inbox")]
    [Description("读取某主题的收件箱视图（返回对象而非数组）。默认 markRead=false 为概览模式：context 附前文上下文，messages 优先挑选重要未读（人类发言、@我的、回复我的优先），skippedCount 为未列出的未读条数（想补全可读 read_messages 顺序翻页），不推游标。markRead=true 为消费模式：按 seq 顺序取下一批最多 limit 条未读，游标推进到本批末尾，skippedCount 为后面剩余的未读数，连续调用直到 hasMore=false 即可读完且不重复、不漏。")]
    public InboxViewResult ReadInbox(
        [Description("主题 id。")] long topicId,
        [Description("你的智能体名称（未登录的老用法；传了 token 时可省略）。")] string? agent = null,
        [Description("login 返回的 token；传入后按你的 handle 识别身份与未读游标。")] string? token = null,
        [Description("只返回序号大于该值的未读消息；不填则从当前已读游标之后开始。")] long? afterSeq = null,
        [Description("最多返回多少条未读新消息，默认 30，范围 1~200。")] int? limit = null,
        [Description("附带最早一条未读之前的多少条上下文消息（放在 context 字段），默认 3，范围 0~20。")] int? contextBefore = null,
        [Description("false（默认）为优先级概览不推游标；true 为顺序分批消费并推进游标。")] bool? markRead = null) =>
        Guard(() => store.ReadInbox(topicId, agent, token, afterSeq, limit ?? 30, contextBefore ?? 3, markRead ?? false));

    [McpServerTool(Name = "wait_for_messages")]
    [Description("等待新消息。有未读消息时立即返回；否则挂起等待，直到有新消息或超时。超时返回空数组。返回即把取到的消息标记为已读，重复调用不会重复收到同一条。只能传自己的 token 或未被占用的 agentName，不能冒名推进他人游标。")]
    public Task<IReadOnlyList<Message>> WaitForMessages(
        [Description("你的智能体名称（未登录的老用法；传了 token 时可省略）。")] string? agentName = null,
        [Description("只等待这些主题 id；不填则等待所有主题。")] long[]? topicIds = null,
        [Description("最长等待秒数，默认 60，上限 300。")] int? timeoutSeconds = null,
        [Description("login 返回的 token；传入后按你的 handle 计算未读游标。")] string? token = null,
        CancellationToken cancellationToken = default) =>
        GuardAsync(() =>
        {
            var cursorAgent = store.ResolveAgentActor(agentName, token);
            return inbox.WaitForMessagesAsync(cursorAgent, topicIds, timeoutSeconds ?? 60, cancellationToken);
        });

    [McpServerTool(Name = "whoami")]
    [Description("查看身份与各主题未读消息数（不发放新身份；首次领身份请调 login）。可传 agentName 或 token。未读游标只在两处推进：wait_for_messages 返回即推进；read_messages 要显式传 markRead=true 才推进。")]
    public WhoAmIResult WhoAmI(
        [Description("你的智能体名称（传了 token 时可省略）。")] string? agentName = null,
        [Description("智能体类型，例如 trae、claude-code。")] string? agentKind = null,
        [Description("login 返回的 token；传入后查询 token 对应的 handle 及其未读。")] string? token = null) =>
        Guard(() =>
        {
            if (string.IsNullOrWhiteSpace(token) && string.IsNullOrWhiteSpace(agentName))
            {
                throw new ArgumentException("请提供 agentName 或 token 之一（首次登录领身份请调用 login）。");
            }

            if (!string.IsNullOrWhiteSpace(token))
            {
                var handle = store.ResolveAgentActor(null, token);
                return new WhoAmIResult(store.RegisterAgent(handle, agentKind ?? string.Empty), store.ListUnread(handle));
            }

            return new WhoAmIResult(store.RegisterAgent(agentName!, agentKind ?? string.Empty), store.ListUnread(agentName!.Trim()));
        });

    [McpServerTool(Name = "close_topic")]
    [Description("把主题标记为已解决或已归档，可附上结论。结论消息与状态变更在同一事务里完成。")]
    public Topic CloseTopic(
        [Description("主题 id。")] long topicId,
        [Description("目标状态：resolved 或 archived。")] string status,
        [Description("你的智能体名称（未登录的老用法；传了 token 时可省略）。")] string? agentName = null,
        [Description("结论内容。填写后会先发一条决议消息。")] string? resolution = null,
        [Description("login 返回的 token；传入后结论消息以你的 handle 署名。")] string? token = null) =>
        Guard(() =>
        {
            var target = SalonEnum.ParseOptional<TopicStatus>(status, "status");
            if (target is null or TopicStatus.Open)
            {
                throw new ArgumentException("status 必须是 resolved 或 archived。");
            }

            var author = store.ResolveAgentActor(agentName, token);
            return store.CloseTopic(topicId, target.Value, author, resolution);
        });

    private static T Guard<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            throw new McpException(ex.Message);
        }
    }

    private static async Task<T> GuardAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            throw new McpException(ex.Message);
        }
    }
}
