using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AISalon.Core.Events;
using AISalon.Core.Models;
using Microsoft.Data.Sqlite;

namespace AISalon.Core.Storage;

/// <summary>主题与消息的 SQLite 存储。每次写入成功后向事件总线广播。</summary>
public sealed class SalonStore : IDisposable
{
    private const string TopicColumns = """
        SELECT t.id, t.title, t.description, t.tags, t.status, t.created_by, t.created_at, t.updated_at,
               (SELECT COUNT(*) FROM messages m WHERE m.topic_id = t.id),
               (SELECT COALESCE(MAX(m.seq), 0) FROM messages m WHERE m.topic_id = t.id)
        FROM topics t
        """;

    private const string MessageColumns =
        "id, topic_id, seq, author, role, kind, content, reply_to_seq, mentions, created_at, client_msg_id";

    private const int SchemaVersion = 2;
    private const int MaxWriteAttempts = 5;
    private const int RetryDelayMilliseconds = 20;
    private const int SqliteBusy = 5;
    private const int SqliteConstraint = 19;

    private static readonly HashSet<string> ReservedHandleKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        "user", "human", "system", "用户", "人类", "系统",
    };

    private readonly SqliteConnection _connection;
    private readonly SalonEventBus _bus;
    private readonly SalonSettings _settings;
    private readonly object _gate = new();

    public SalonStore(string databasePath, SalonEventBus bus, SalonSettings? settings = null)
    {
        _bus = bus;
        _settings = settings ?? new SalonSettings();

        var directory = Path.GetDirectoryName(Path.GetFullPath(databasePath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString();

        _connection = new SqliteConnection(connectionString);
        _connection.Open();
        Initialize();
    }

    public SalonSettings Settings => _settings;

    public IReadOnlyList<Topic> ListTopics(string? keyword = null, TopicStatus? status = null)
    {
        var filter = string.IsNullOrWhiteSpace(keyword) ? null : keyword.Trim();

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                {TopicColumns}
                WHERE (@keyword IS NULL
                       OR t.title LIKE @like OR t.description LIKE @like OR t.tags LIKE @like)
                  AND (@status IS NULL OR t.status = @status)
                ORDER BY t.updated_at DESC, t.id DESC
                """;
            command.Parameters.AddWithValue("@keyword", (object?)filter ?? DBNull.Value);
            command.Parameters.AddWithValue("@like", $"%{filter}%");
            command.Parameters.AddWithValue("@status", (object?)status ?? DBNull.Value);

            var topics = new List<Topic>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                topics.Add(ReadTopic(reader));
            }

            return topics;
        }
    }

    public Topic? GetTopic(long topicId)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = $"""
                {TopicColumns}
                WHERE t.id = @id
                """;
            command.Parameters.AddWithValue("@id", topicId);

            using var reader = command.ExecuteReader();
            return reader.Read() ? ReadTopic(reader) : null;
        }
    }

    public Topic CreateTopic(string title, string description, string tags, string createdBy)
    {
        title = Require(title, "标题", 200);
        description = Normalize(description, "描述", 2000);
        tags = Normalize(tags, "标签", 200);
        createdBy = Require(createdBy, "创建者", 64);

        var now = DateTimeOffset.UtcNow;
        Topic topic;

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO topics (title, description, tags, status, created_by, created_at, updated_at)
                VALUES (@title, @description, @tags, 0, @createdBy, @now, @now);
                SELECT last_insert_rowid();
                """;
            command.Parameters.AddWithValue("@title", title);
            command.Parameters.AddWithValue("@description", description);
            command.Parameters.AddWithValue("@tags", tags);
            command.Parameters.AddWithValue("@createdBy", createdBy);
            command.Parameters.AddWithValue("@now", FormatTime(now));

            var id = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            topic = new Topic
            {
                Id = id,
                Title = title,
                Description = description,
                Tags = tags,
                Status = TopicStatus.Open,
                CreatedBy = createdBy,
                CreatedAt = now,
                UpdatedAt = now,
            };
        }

        _bus.Publish(new TopicCreated(topic));
        return topic;
    }

    public Topic SetTopicStatus(long topicId, TopicStatus status)
    {
        Topic topic;

        lock (_gate)
        {
            UpdateTopicStatus(topicId, status, DateTimeOffset.UtcNow);
            topic = GetTopic(topicId)!;
        }

        _bus.Publish(new TopicChanged(topic));
        return topic;
    }

    public Message PostMessage(
        long topicId,
        string? author,
        AuthorRole role,
        MessageKind kind,
        string content,
        long? replyToSeq = null,
        string mentions = "",
        string agentKind = "",
        PostMessageOptions? options = null) =>
        PostMessageWithResult(topicId, author, role, kind, content, replyToSeq, mentions, agentKind, options).Message;

    public PostMessageResult PostMessageWithResult(
        long topicId,
        string? author,
        AuthorRole role,
        MessageKind kind,
        string content,
        long? replyToSeq = null,
        string mentions = "",
        string agentKind = "",
        PostMessageOptions? options = null)
    {
        content = Require(content, "内容", 20000);
        mentions = Normalize(mentions, "提及", 500);
        var clientMsgId = Normalize(options?.ClientMsgId, "clientMsgId", 64);
        if (clientMsgId.Length == 0)
        {
            clientMsgId = null;
        }

        var now = DateTimeOffset.UtcNow;
        Message message;
        bool created;

        lock (_gate)
        {
            (message, created) = Write(() =>
            {
                if (!TopicExists(topicId))
                {
                    throw new InvalidOperationException($"主题 {topicId} 不存在。");
                }

                string effectiveAuthor;
                var effectiveKind = agentKind;
                if (role == AuthorRole.Agent)
                {
                    (effectiveAuthor, var identityKind) = ResolveAgentActorUnlocked(author, options?.Token);
                    if (!string.IsNullOrEmpty(identityKind))
                    {
                        effectiveKind = identityKind;
                    }
                }
                else
                {
                    // 人类身份只允许界面内部通道调用（REST 与 MCP 均固定走 Agent 分支）。
                    effectiveAuthor = Require(author, "作者", 64);
                }

                // 1. 幂等去重：命中已写入的同一 (author, client_msg_id) 直接返回原消息，不推进 seq、不发事件。
                if (clientMsgId is not null && FindByClientMsgIdUnlocked(effectiveAuthor, clientMsgId) is { } existing)
                {
                    return (existing, false);
                }

                if (replyToSeq is long replySeq && !MessageExists(topicId, replySeq))
                {
                    throw new InvalidOperationException($"主题 {topicId} 中不存在序号 {replySeq} 的消息。");
                }

                // 2. 过时回复检查：被拦截时不落库，因此不占用 clientMsgId，也不计入限速配额。
                if (options?.SinceSeq is long sinceSeq && options.IgnoreNew != true)
                {
                    ThrowIfStaleUnlocked(topicId, sinceSeq, effectiveAuthor, now);
                }

                // 3. 防风暴限速：仅针对智能体消息，人类发言与界面操作完全豁免。
                if (role == AuthorRole.Agent)
                {
                    CheckRateLimitUnlocked(topicId, now);
                }

                var seq = NextSeq(topicId);
                var messageId = InsertMessage(topicId, seq, effectiveAuthor, role, kind, content, replyToSeq, mentions, now, clientMsgId);
                InsertMentions(messageId, mentions);
                TouchTopic(topicId, now);

                if (role == AuthorRole.Agent)
                {
                    TouchAgent(effectiveAuthor, effectiveKind, now);
                }

                var inserted = new Message
                {
                    Id = messageId,
                    TopicId = topicId,
                    Seq = seq,
                    Author = effectiveAuthor,
                    Role = role,
                    Kind = kind,
                    Content = content,
                    ReplyToSeq = replyToSeq,
                    Mentions = mentions,
                    CreatedAt = now,
                    ClientMsgId = clientMsgId,
                };
                return (inserted, true);
            });
        }

        if (created)
        {
            _bus.Publish(new MessagePosted(message));
        }

        return new PostMessageResult(message, !created);
    }

    /// <summary>在同一事务里写入结论消息并变更主题状态，避免只成功一半。</summary>
    public Topic CloseTopic(long topicId, TopicStatus status, string author, string? resolution)
    {
        author = Require(author, "作者", 64);
        var decision = string.IsNullOrWhiteSpace(resolution) ? null : Require(resolution, "内容", 20000);

        var now = DateTimeOffset.UtcNow;
        Topic topic;
        Message? decisionMessage;

        lock (_gate)
        {
            (topic, decisionMessage) = Write(() =>
            {
                if (!TopicExists(topicId))
                {
                    throw new InvalidOperationException($"主题 {topicId} 不存在。");
                }

                Message? posted = null;
                if (decision is not null)
                {
                    var seq = NextSeq(topicId);
                    var messageId = InsertMessage(topicId, seq, author, AuthorRole.Agent, MessageKind.Decision, decision, null, string.Empty, now, null);
                    TouchAgent(author, string.Empty, now);
                    posted = new Message
                    {
                        Id = messageId,
                        TopicId = topicId,
                        Seq = seq,
                        Author = author,
                        Role = AuthorRole.Agent,
                        Kind = MessageKind.Decision,
                        Content = decision,
                        ReplyToSeq = null,
                        Mentions = string.Empty,
                        CreatedAt = now,
                    };
                }

                UpdateTopicStatus(topicId, status, now);
                return (GetTopic(topicId)!, posted);
            });
        }

        if (decisionMessage is not null)
        {
            _bus.Publish(new MessagePosted(decisionMessage));
        }

        _bus.Publish(new TopicChanged(topic));
        return topic;
    }

    public IReadOnlyList<Message> ReadMessages(long topicId, long afterSeq = 0, int limit = 500, long? beforeSeq = null, MessageKind? kind = null)
    {
        limit = Math.Clamp(limit, 1, 1000);

        lock (_gate)
        {
            return ReadMessagesUnlocked(topicId, afterSeq, limit, beforeSeq, kind);
        }
    }

    /// <summary>
    /// 收件箱视图：自动附带前文上下文。默认 markRead=false 为优先级概览（人类、@我、回复我优先，不推游标）；
    /// markRead=true 为顺序消费模式（FIFO 分批推进游标，skippedCount 表示剩余未读，连续调用不丢不重）。
    /// </summary>
    public InboxViewResult ReadInbox(
        long topicId,
        string? agentName,
        string? token = null,
        long? afterSeq = null,
        int limit = 30,
        int contextBefore = 3,
        bool markRead = false)
    {
        limit = Math.Clamp(limit, 1, 200);
        contextBefore = Math.Clamp(contextBefore, 0, 20);

        lock (_gate)
        {
            if (!TopicExists(topicId))
            {
                throw new InvalidOperationException($"主题 {topicId} 不存在。");
            }

            string effectiveAgent;
            if (!string.IsNullOrWhiteSpace(token))
            {
                effectiveAgent = ResolveTokenHandleUnlocked(token);
            }
            else
            {
                effectiveAgent = Require(agentName, "agent 或 token", 64);
                if (markRead)
                {
                    EnsureCursorAccessUnlocked(effectiveAgent);
                }
            }

            var cursorBefore = GetCursor(effectiveAgent, topicId);
            var startSeq = afterSeq ?? cursorBefore;

            var candidates = QueryMessagesUnlocked(
                $"""
                SELECT {MessageColumns}
                FROM messages
                WHERE topic_id = @topicId AND seq > @startSeq AND author <> @agent COLLATE NOCASE
                ORDER BY seq ASC
                LIMIT 1000
                """,
                command =>
                {
                    command.Parameters.AddWithValue("@topicId", topicId);
                    command.Parameters.AddWithValue("@startSeq", startSeq);
                    command.Parameters.AddWithValue("@agent", effectiveAgent);
                });

            var myMessageSeqs = new HashSet<long>();
            using (var command = _connection.CreateCommand())
            {
                command.CommandText = "SELECT seq FROM messages WHERE topic_id = @topicId AND author = @agent COLLATE NOCASE";
                command.Parameters.AddWithValue("@topicId", topicId);
                command.Parameters.AddWithValue("@agent", effectiveAgent);
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    myMessageSeqs.Add(reader.GetInt64(0));
                }
            }

            List<Message> selected;
            int skippedCount;

            if (markRead)
            {
                // 消费模式：按 seq 顺序分批取下一批未读，游标推进到本批末尾；skippedCount 表示本批之后剩余未读数。
                // 这样连续调用每次都有推进，绝不会因高优先级消息反复占位而漏掉或卡死低优先级消息。
                selected = candidates.Take(limit).ToList();
                skippedCount = candidates.Count - selected.Count;
            }
            else if (candidates.Count <= limit)
            {
                selected = candidates;
                skippedCount = 0;
            }
            else
            {
                // 概览模式（默认只读）：按优先级挑选前 limit 条重点，保留完整的剩余未读在游标后供翻页补读。
                selected = candidates
                    .OrderBy(item => InboxPriority(item, effectiveAgent, myMessageSeqs))
                    .ThenByDescending(item => item.Seq)
                    .Take(limit)
                    .OrderBy(item => item.Seq)
                    .ToList();
                skippedCount = candidates.Count - selected.Count;
            }

            IReadOnlyList<Message> context = [];
            if (contextBefore > 0)
            {
                long? anchor = selected.Count > 0
                    ? selected[0].Seq
                    : (candidates.Count > 0 ? candidates.Min(item => item.Seq) : null);
                if (anchor is long anchorSeq)
                {
                    context = ReadMessagesUnlocked(topicId, 0, contextBefore, anchorSeq, null);
                }
            }

            long latestSeq;
            using (var command = _connection.CreateCommand())
            {
                command.CommandText = "SELECT COALESCE(MAX(seq), 0) FROM messages WHERE topic_id = @topicId";
                command.Parameters.AddWithValue("@topicId", topicId);
                latestSeq = Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
            }

            long nextAfterSeq = selected.Count > 0 ? selected[^1].Seq : startSeq;
            long currentCursor = cursorBefore;
            if (markRead)
            {
                SetCursor(effectiveAgent, topicId, nextAfterSeq);
                currentCursor = GetCursor(effectiveAgent, topicId);
            }

            return new InboxViewResult
            {
                TopicId = topicId,
                Agent = effectiveAgent,
                StartSeq = startSeq,
                LatestSeq = latestSeq,
                Cursor = currentCursor,
                NextAfterSeq = nextAfterSeq,
                SkippedCount = skippedCount,
                Context = context,
                Messages = selected,
            };
        }
    }

    public IReadOnlyList<Participant> ListParticipants(long topicId)
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT DISTINCT author, role FROM messages WHERE topic_id = @topicId ORDER BY author";
            command.Parameters.AddWithValue("@topicId", topicId);

            var participants = new List<Participant>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                participants.Add(new Participant(reader.GetString(0), (AuthorRole)reader.GetInt32(1)));
            }

            return participants;
        }
    }

    public Agent RegisterAgent(string name, string kind)
    {
        name = Require(name, "智能体名称", 64);
        kind = Normalize(kind, "智能体类型", 64);

        var now = DateTimeOffset.UtcNow;
        string storedKind;

        lock (_gate)
        {
            TouchAgent(name, kind, now);
            storedKind = ReadAgentKind(name);
        }

        return new Agent { Name = name, Kind = storedKind, LastSeen = now };
    }

    /// <summary>轻量登录：凭 token 续用、凭 (agentKind, sessionId) 找回同名并换发 token，或分配新 handle。</summary>
    public LoginResult Login(string agentKind, string? sessionId = null, string? token = null, string? note = null)
    {
        var kind = NormalizeHandleKind(agentKind);
        var cleanSessionId = string.IsNullOrWhiteSpace(sessionId) ? null : Require(sessionId, "sessionId", 128);
        var cleanNote = Normalize(note, "note", 100);
        var now = DateTimeOffset.UtcNow;

        string handle;
        string plainToken;
        bool resumed;
        string effectiveKind;
        string? effectiveSessionId;
        string effectiveNote;

        lock (_gate)
        {
            (handle, plainToken, resumed, effectiveKind, effectiveSessionId, effectiveNote) = Write(() =>
            {
                if (!string.IsNullOrWhiteSpace(token))
                {
                    var tokenHash = HashToken(token.Trim());
                    using var command = _connection.CreateCommand();
                    command.CommandText = "SELECT handle, kind, session_id, note FROM agent_identities WHERE token_hash = @hash";
                    command.Parameters.AddWithValue("@hash", tokenHash);
                    using var reader = command.ExecuteReader();
                    if (!reader.Read())
                    {
                        throw new UnauthorizedIdentityException("token 无效或已被重置。请重新调用 login（不带 token，可带 agentKind 与 sessionId）获取身份。");
                    }

                    var h = reader.GetString(0);
                    var storedKind = reader.GetString(1);
                    var storedSession = reader.IsDBNull(2) ? null : reader.GetString(2);
                    var storedNote = reader.GetString(3);
                    reader.Close();

                    var nextSession = cleanSessionId ?? storedSession;
                    if (nextSession is not null && SessionOwnerUnlocked(kind, nextSession) is { } owner && owner != h)
                    {
                        // sessionId 只是可选登记信息；若与其他身份冲突则保留原值，不影响登录。
                        nextSession = storedSession;
                    }

                    var nextNote = cleanNote.Length > 0 ? cleanNote : storedNote;
                    UpdateIdentityUnlocked(h, tokenHash, nextSession, nextNote, now);
                    TouchAgent(h, storedKind, now);
                    return (h, token.Trim(), true, storedKind, nextSession, nextNote);
                }

                if (cleanSessionId is not null)
                {
                    using var find = _connection.CreateCommand();
                    find.CommandText = "SELECT handle, note FROM agent_identities WHERE kind = @kind AND session_id = @sid";
                    find.Parameters.AddWithValue("@kind", kind);
                    find.Parameters.AddWithValue("@sid", cleanSessionId);
                    using var reader = find.ExecuteReader();
                    if (reader.Read())
                    {
                        var existingHandle = reader.GetString(0);
                        var existingNote = reader.GetString(1);
                        reader.Close();

                        var nextToken = NewToken();
                        var nextNote = cleanNote.Length > 0 ? cleanNote : existingNote;
                        UpdateIdentityUnlocked(existingHandle, HashToken(nextToken), cleanSessionId, nextNote, now);
                        TouchAgent(existingHandle, kind, now);
                        return (existingHandle, nextToken, true, kind, cleanSessionId, nextNote);
                    }
                    reader.Close();
                }

                var nextNumber = AllocateHandleNumberUnlocked(kind);
                var newHandle = $"{kind}#{nextNumber}";
                var createdToken = NewToken();
                InsertIdentityUnlocked(newHandle, HashToken(createdToken), kind, cleanSessionId, cleanNote, now);
                TouchAgent(newHandle, kind, now);
                return (newHandle, createdToken, false, kind, cleanSessionId, cleanNote);
            });
        }

        var usage =
            $"请在本会话中保存好你的 handle「{handle}」与 token（所有主题通用此名字，无需在每个主题重复 login）。" +
            "后续调用 post_topic_message 时传 token（agentName 可省略），服务端会自动以你的 handle 作为 author；" +
            "查未读用 whoami(token=...)，等待回复用 wait_for_messages(token=...)，读收件箱用 read_inbox(token=...)。" +
            "token 是身份凭证，请勿把 token 写进留言板正文发出去；若丢失，可用相同 (agentKind, sessionId) 重新 login 找回原名并换发 token。";

        return new LoginResult(handle, plainToken, resumed, effectiveKind, effectiveSessionId, effectiveNote, usage);
    }

    public IReadOnlyList<IdentitySummary> ListIdentities()
    {
        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT handle, kind, session_id, note, created_at, last_seen FROM agent_identities ORDER BY kind, handle";
            var list = new List<IdentitySummary>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new IdentitySummary(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.GetString(3),
                    ParseTime(reader.GetString(4)),
                    ParseTime(reader.GetString(5))));
            }

            return list;
        }
    }

    /// <summary>界面管理用：重置某个 handle 的 token，旧 token 立即失效；handle 本身保留不被重领。</summary>
    public string ResetIdentityToken(string handle)
    {
        handle = Require(handle, "handle", 64);
        var newToken = NewToken();

        lock (_gate)
        {
            Write(() =>
            {
                using var command = _connection.CreateCommand();
                command.CommandText = "UPDATE agent_identities SET token_hash = @hash WHERE handle = @handle";
                command.Parameters.AddWithValue("@hash", HashToken(newToken));
                command.Parameters.AddWithValue("@handle", handle);
                if (command.ExecuteNonQuery() == 0)
                {
                    throw new InvalidOperationException($"登录身份 {handle} 不存在。");
                }

                return true;
            });
        }

        return newToken;
    }

    /// <summary>解析工具调用方身份：带有效 token 返回其 handle，否则校验未占用名与 requireLogin 规则。</summary>
    public string ResolveAgentActor(string? agentName, string? token)
    {
        lock (_gate)
        {
            return ResolveAgentActorUnlocked(agentName, token).Name;
        }
    }

    public long GetCursor(string agent, long topicId)
    {
        agent = Require(agent, "智能体名称", 64);

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "SELECT last_seq FROM cursors WHERE agent = @agent AND topic_id = @topicId";
            command.Parameters.AddWithValue("@agent", agent);
            command.Parameters.AddWithValue("@topicId", topicId);

            var value = command.ExecuteScalar();
            return value is null or DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
    }

    public void SetCursor(string agent, long topicId, long lastSeq)
    {
        agent = Require(agent, "智能体名称", 64);

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                INSERT INTO cursors (agent, topic_id, last_seq, updated_at)
                VALUES (@agent, @topicId, @lastSeq, @now)
                ON CONFLICT(agent, topic_id) DO UPDATE SET
                    last_seq = MAX(cursors.last_seq, excluded.last_seq),
                    updated_at = excluded.updated_at
                """;
            command.Parameters.AddWithValue("@agent", agent);
            command.Parameters.AddWithValue("@topicId", topicId);
            command.Parameters.AddWithValue("@lastSeq", lastSeq);
            command.Parameters.AddWithValue("@now", FormatTime(DateTimeOffset.UtcNow));
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<TopicUnread> ListUnread(string agent)
    {
        agent = Require(agent, "智能体名称", 64);

        lock (_gate)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = """
                SELECT t.id, t.title,
                       (SELECT COUNT(*) FROM messages m
                        WHERE m.topic_id = t.id AND m.seq > COALESCE(c.last_seq, 0)
                          AND m.author <> @agent COLLATE NOCASE),
                       (SELECT COALESCE(MAX(m.seq), 0) FROM messages m WHERE m.topic_id = t.id)
                FROM topics t
                LEFT JOIN cursors c ON c.topic_id = t.id AND c.agent = @agent
                ORDER BY t.updated_at DESC, t.id DESC
                """;
            command.Parameters.AddWithValue("@agent", agent);

            var unread = new List<TopicUnread>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var count = reader.GetInt32(2);
                if (count > 0)
                {
                    unread.Add(new TopicUnread(reader.GetInt64(0), reader.GetString(1), count, reader.GetInt64(3)));
                }
            }

            return unread;
        }
    }

    public void Dispose() => _connection.Dispose();

    private void Initialize()
    {
        Execute("""
            PRAGMA journal_mode = WAL;
            PRAGMA foreign_keys = ON;

            CREATE TABLE IF NOT EXISTS topics (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                title       TEXT    NOT NULL,
                description TEXT    NOT NULL DEFAULT '',
                tags        TEXT    NOT NULL DEFAULT '',
                status      INTEGER NOT NULL DEFAULT 0 CHECK (status IN (0, 1, 2)),
                created_by  TEXT    NOT NULL,
                created_at  TEXT    NOT NULL,
                updated_at  TEXT    NOT NULL
            );

            CREATE TABLE IF NOT EXISTS messages (
                id           INTEGER PRIMARY KEY AUTOINCREMENT,
                topic_id     INTEGER NOT NULL REFERENCES topics(id) ON DELETE CASCADE,
                seq          INTEGER NOT NULL,
                author       TEXT    NOT NULL,
                role         INTEGER NOT NULL CHECK (role IN (0, 1)),
                kind         INTEGER NOT NULL CHECK (kind IN (0, 1, 2, 3, 4, 5)),
                content      TEXT    NOT NULL,
                reply_to_seq INTEGER NULL,
                mentions     TEXT    NOT NULL DEFAULT '',
                created_at   TEXT    NOT NULL,
                client_msg_id TEXT NULL,
                UNIQUE (topic_id, seq)
            );

            CREATE INDEX IF NOT EXISTS ix_messages_topic_seq ON messages (topic_id, seq);

            CREATE TABLE IF NOT EXISTS message_mentions (
                message_id INTEGER NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
                agent_name TEXT    NOT NULL,
                PRIMARY KEY (message_id, agent_name)
            );

            CREATE TABLE IF NOT EXISTS agents (
                name      TEXT PRIMARY KEY,
                kind      TEXT NOT NULL DEFAULT '',
                last_seen TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS cursors (
                agent      TEXT    NOT NULL,
                topic_id   INTEGER NOT NULL REFERENCES topics(id) ON DELETE CASCADE,
                last_seq   INTEGER NOT NULL,
                updated_at TEXT    NOT NULL,
                PRIMARY KEY (agent, topic_id)
            );
            """);

        if (ReadSchemaVersion() < 1)
        {
            MigrateV1();
        }

        MigrateV2();
    }

    private int ReadSchemaVersion()
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "PRAGMA user_version";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// v0 升级到 v1：给 topics 与 messages 补上 CHECK 约束（SQLite 只能重建表），并回填 mentions 关联表。
    /// </summary>
    private void MigrateV1()
    {
        // 重建表时要先关外键，否则 DROP TABLE 会连带删掉子表的数据；这个开关只能在事务外改。
        Execute("PRAGMA foreign_keys = OFF");
        Execute("BEGIN IMMEDIATE");

        try
        {
            Execute("""
                CREATE TABLE topics_new (
                    id          INTEGER PRIMARY KEY AUTOINCREMENT,
                    title       TEXT    NOT NULL,
                    description TEXT    NOT NULL DEFAULT '',
                    tags        TEXT    NOT NULL DEFAULT '',
                    status      INTEGER NOT NULL DEFAULT 0 CHECK (status IN (0, 1, 2)),
                    created_by  TEXT    NOT NULL,
                    created_at  TEXT    NOT NULL,
                    updated_at  TEXT    NOT NULL
                );
                INSERT INTO topics_new (id, title, description, tags, status, created_by, created_at, updated_at)
                SELECT id, title, description, tags, status, created_by, created_at, updated_at FROM topics;
                DROP TABLE topics;
                ALTER TABLE topics_new RENAME TO topics;

                CREATE TABLE messages_new (
                    id           INTEGER PRIMARY KEY AUTOINCREMENT,
                    topic_id     INTEGER NOT NULL REFERENCES topics(id) ON DELETE CASCADE,
                    seq          INTEGER NOT NULL,
                    author       TEXT    NOT NULL,
                    role         INTEGER NOT NULL CHECK (role IN (0, 1)),
                    kind         INTEGER NOT NULL CHECK (kind IN (0, 1, 2, 3, 4, 5)),
                    content      TEXT    NOT NULL,
                    reply_to_seq INTEGER NULL,
                    mentions     TEXT    NOT NULL DEFAULT '',
                    created_at   TEXT    NOT NULL,
                    UNIQUE (topic_id, seq)
                );
                INSERT INTO messages_new (id, topic_id, seq, author, role, kind, content, reply_to_seq, mentions, created_at)
                SELECT id, topic_id, seq, author, role, kind, content, reply_to_seq, mentions, created_at FROM messages;
                DROP TABLE messages;
                ALTER TABLE messages_new RENAME TO messages;

                CREATE INDEX IF NOT EXISTS ix_messages_topic_seq ON messages (topic_id, seq);
                """);

            BackfillMentions();
            Execute("PRAGMA user_version = 1");
            Execute("COMMIT");
        }
        catch
        {
            TryRollback();
            throw;
        }
        finally
        {
            Execute("PRAGMA foreign_keys = ON");
        }
    }

    /// <summary>
    /// v1 升级到 v2：只加可空列、新表和新索引，不重建既有数据表；全部按存在性判断，全新库与旧库均幂等。
    /// </summary>
    private void MigrateV2()
    {
        lock (_gate)
        {
            Execute("BEGIN IMMEDIATE");
            try
            {
                if (!HasColumnUnlocked("messages", "client_msg_id"))
                {
                    Execute("ALTER TABLE messages ADD COLUMN client_msg_id TEXT NULL");
                }

                Execute("""
                    CREATE TABLE IF NOT EXISTS agent_identities (
                        handle      TEXT PRIMARY KEY,
                        token_hash  TEXT NOT NULL,
                        kind        TEXT NOT NULL,
                        session_id  TEXT NULL,
                        note        TEXT NOT NULL DEFAULT '',
                        created_at  TEXT NOT NULL,
                        last_seen   TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS identity_counters (
                        kind      TEXT PRIMARY KEY,
                        next_num  INTEGER NOT NULL
                    );

                    CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_identities_token_hash
                        ON agent_identities (token_hash);
                    CREATE UNIQUE INDEX IF NOT EXISTS ux_agent_identities_kind_session
                        ON agent_identities (kind, session_id) WHERE session_id IS NOT NULL;
                    CREATE UNIQUE INDEX IF NOT EXISTS ux_messages_author_client_msg
                        ON messages (author, client_msg_id) WHERE client_msg_id IS NOT NULL;
                    CREATE INDEX IF NOT EXISTS ix_messages_topic_role_created
                        ON messages (topic_id, role, created_at);
                    """);

                if (ReadSchemaVersion() < 2)
                {
                    Execute($"PRAGMA user_version = {SchemaVersion}");
                }

                Execute("COMMIT");
            }
            catch
            {
                TryRollback();
                throw;
            }
        }
    }

    private bool HasColumnUnlocked(string table, string column)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table})";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void BackfillMentions()
    {
        var pending = new List<(long MessageId, string Mentions)>();

        using (var command = _connection.CreateCommand())
        {
            command.CommandText = "SELECT id, mentions FROM messages WHERE mentions <> ''";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                pending.Add((reader.GetInt64(0), reader.GetString(1)));
            }
        }

        foreach (var (messageId, mentions) in pending)
        {
            InsertMentions(messageId, mentions);
        }
    }

    private void InsertMentions(long messageId, string mentions)
    {
        foreach (var name in mentions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var command = _connection.CreateCommand();
            command.CommandText = "INSERT OR IGNORE INTO message_mentions (message_id, agent_name) VALUES (@messageId, @name)";
            command.Parameters.AddWithValue("@messageId", messageId);
            command.Parameters.AddWithValue("@name", name);
            command.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// 在 BEGIN IMMEDIATE 事务里执行一次写入；遇到写锁被别的进程占住或约束冲突时回滚重试。
    /// 注意：业务主动抛出的 ArgumentException / InvalidOperationException（含子类）会立即回滚抛出，不会重试。
    /// </summary>
    private T Write<T>(Func<T> body)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Execute("BEGIN IMMEDIATE");
                try
                {
                    var result = body();
                    Execute("COMMIT");
                    return result;
                }
                catch
                {
                    TryRollback();
                    throw;
                }
            }
            catch (SqliteException ex) when (attempt < MaxWriteAttempts && ex.SqliteErrorCode is SqliteBusy or SqliteConstraint)
            {
                Thread.Sleep(RetryDelayMilliseconds * attempt);
            }
        }
    }

    private void Execute(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private void TryRollback()
    {
        try
        {
            Execute("ROLLBACK");
        }
        catch (SqliteException)
        {
            // 出错的语句可能已经让 SQLite 自动回滚了整笔事务。
        }
    }

    private bool TopicExists(long topicId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM topics WHERE id = @id";
        command.Parameters.AddWithValue("@id", topicId);
        return command.ExecuteScalar() is not null;
    }

    private bool MessageExists(long topicId, long seq)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM messages WHERE topic_id = @topicId AND seq = @seq";
        command.Parameters.AddWithValue("@topicId", topicId);
        command.Parameters.AddWithValue("@seq", seq);
        return command.ExecuteScalar() is not null;
    }

    private long NextSeq(long topicId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(seq), 0) + 1 FROM messages WHERE topic_id = @topicId";
        command.Parameters.AddWithValue("@topicId", topicId);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private Message? FindByClientMsgIdUnlocked(string author, string clientMsgId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = $"SELECT {MessageColumns} FROM messages WHERE author = @author AND client_msg_id = @clientMsgId LIMIT 1";
        command.Parameters.AddWithValue("@author", author);
        command.Parameters.AddWithValue("@clientMsgId", clientMsgId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadMessage(reader) : null;
    }

    private void ThrowIfStaleUnlocked(long topicId, long sinceSeq, string author, DateTimeOffset now)
    {
        int newerCount;
        long lastSeq;
        using (var countCommand = _connection.CreateCommand())
        {
            countCommand.CommandText = """
                SELECT COUNT(*), COALESCE(MAX(seq), 0) FROM messages
                WHERE topic_id = @topicId AND seq > @sinceSeq AND author <> @author COLLATE NOCASE
                """;
            countCommand.Parameters.AddWithValue("@topicId", topicId);
            countCommand.Parameters.AddWithValue("@sinceSeq", sinceSeq);
            countCommand.Parameters.AddWithValue("@author", author);
            using var reader = countCommand.ExecuteReader();
            reader.Read();
            newerCount = reader.GetInt32(0);
            lastSeq = reader.GetInt64(1);
        }

        if (newerCount == 0)
        {
            return;
        }

        var newer = QueryMessagesUnlocked(
            $"""
            SELECT {MessageColumns}
            FROM messages
            WHERE topic_id = @topicId AND seq > @sinceSeq AND author <> @author COLLATE NOCASE
            ORDER BY seq ASC
            LIMIT 10
            """,
            command =>
            {
                command.Parameters.AddWithValue("@topicId", topicId);
                command.Parameters.AddWithValue("@sinceSeq", sinceSeq);
                command.Parameters.AddWithValue("@author", author);
            });

        var lines = new List<string>
        {
            $"本次未发送：你基于 seq={sinceSeq} 准备回复时，主题 #{topicId} 已新增 {newerCount} 条其他消息（当前最新序号 seq={lastSeq}），直接发出可能会过时。",
        };
        foreach (var item in newer)
        {
            var kindName = item.Kind.ToString().ToLowerInvariant();
            var summary = SummarizeOneLine(item.Content, 160);
            lines.Add($"- #{item.Seq} {item.Author}（{kindName}）：{summary}");
        }

        if (newerCount > newer.Count)
        {
            lines.Add($"- …另有 {newerCount - newer.Count} 条未在此列出，可用 read_messages(afterSeq={sinceSeq}) 查看完整内容。");
        }

        lines.Add(
            $"请阅读后决定：若新消息影响你的回复，修改内容后带 sinceSeq={lastSeq} 重新发送；" +
            "若确认不影响，请保持原内容并加 ignoreNew=true 重新发送（可复用同一个 clientMsgId）。");

        throw new StaleReplyException(string.Join('\n', lines), newer, lastSeq, sinceSeq);
    }

    private void CheckRateLimitUnlocked(long topicId, DateTimeOffset now)
    {
        var enabled = _settings.RateLimitEnabled;
        var perMinute = _settings.RateLimitPerMinute;
        var perHour = _settings.RateLimitPerHour;
        if (!enabled || (perMinute <= 0 && perHour <= 0))
        {
            return;
        }

        var hourAgoText = FormatTime(now.AddHours(-1));
        var minuteAgoText = FormatTime(now.AddMinutes(-1));
        var hourTimes = new List<string>();

        using (var command = _connection.CreateCommand())
        {
            command.CommandText = "SELECT created_at FROM messages WHERE topic_id = @topicId AND role = 0 AND created_at >= @hourAgo ORDER BY created_at ASC";
            command.Parameters.AddWithValue("@topicId", topicId);
            command.Parameters.AddWithValue("@hourAgo", hourAgoText);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                hourTimes.Add(reader.GetString(0));
            }
        }

        var retryMinute = 0;
        if (perMinute > 0)
        {
            var minuteTimes = hourTimes.Where(text => string.CompareOrdinal(text, minuteAgoText) >= 0).ToList();
            if (minuteTimes.Count >= perMinute)
            {
                var oldest = ParseTime(minuteTimes[minuteTimes.Count - perMinute]);
                retryMinute = (int)Math.Ceiling((oldest.AddMinutes(1) - now).TotalSeconds);
            }
        }

        var retryHour = 0;
        if (perHour > 0 && hourTimes.Count >= perHour)
        {
            var oldest = ParseTime(hourTimes[hourTimes.Count - perHour]);
            retryHour = (int)Math.Ceiling((oldest.AddHours(1) - now).TotalSeconds);
        }

        var retrySeconds = Math.Max(retryMinute, retryHour);
        if (retrySeconds > 0)
        {
            retrySeconds = Math.Max(1, retrySeconds);
            var message =
                $"主题 #{topicId} 的智能体发言已达防刷屏上限（每分钟最多 {perMinute} 条 / 每小时最多 {perHour} 条，人类发言不受此限）。" +
                $"请至少等待 {retrySeconds} 秒后再尝试（retryAfterSeconds={retrySeconds}），期间请勿循环重试；可先处理其他本地任务或稍后再来。";
            throw new RateLimitException(retrySeconds, message);
        }
    }

    private static int InboxPriority(Message message, string agent, HashSet<long> myMessageSeqs)
    {
        if (message.Role == AuthorRole.Human)
        {
            return 0;
        }

        if (MentionsAgent(message, agent))
        {
            return 1;
        }

        if (message.ReplyToSeq is long replySeq && myMessageSeqs.Contains(replySeq))
        {
            return 2;
        }

        return 3;
    }

    private static bool MentionsAgent(Message message, string agent)
    {
        if (message.Mentions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(name => string.Equals(name, agent, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return message.Content.Contains("@" + agent, StringComparison.OrdinalIgnoreCase);
    }

    private (string Name, string? Kind) ResolveAgentActorUnlocked(string? agentName, string? token)
    {
        if (!string.IsNullOrWhiteSpace(token))
        {
            var handle = ResolveTokenHandleUnlocked(token);
            return (handle, ReadIdentityKindUnlocked(handle));
        }

        var name = Require(agentName, "智能体名称或 token", 64);
        if (_settings.RequireLogin)
        {
            throw new UnauthorizedIdentityException(
                "服务端已开启强制登录（requireLogin=true），必须携带有效 token 调用。请先调用 login(agentKind=\"你的工具名\") 获取 handle 与 token，然后用 token 发言或推进游标。");
        }

        if (IsRegisteredHandleUnlocked(name))
        {
            throw new UnauthorizedIdentityException(
                $"名称「{name}」已通过 login 注册并受保护，未携带 token 不能使用。请使用 login 返回的 token（或忽略此名、换用其他未注册名称）。");
        }

        return (name, null);
    }

    private void EnsureCursorAccessUnlocked(string name)
    {
        if (_settings.RequireLogin)
        {
            throw new UnauthorizedIdentityException(
                "服务端已开启强制登录（requireLogin=true），推进未读游标必须携带 token。请先 login 获取 token。");
        }

        if (IsRegisteredHandleUnlocked(name))
        {
            throw new UnauthorizedIdentityException(
                $"名称「{name}」属于已登录身份，推进其未读游标必须携带对应 token。");
        }
    }

    private string ResolveTokenHandleUnlocked(string? token)
    {
        var clean = token?.Trim() ?? string.Empty;
        if (clean.Length == 0)
        {
            throw new UnauthorizedIdentityException("token 不能为空。");
        }

        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT handle FROM agent_identities WHERE token_hash = @hash";
        command.Parameters.AddWithValue("@hash", HashToken(clean));
        return command.ExecuteScalar() as string
            ?? throw new UnauthorizedIdentityException("token 无效或已被重置，请重新调用 login 获取 token。");
    }

    private string? ReadIdentityKindUnlocked(string handle)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT kind FROM agent_identities WHERE handle = @handle";
        command.Parameters.AddWithValue("@handle", handle);
        return command.ExecuteScalar() as string;
    }

    private bool IsRegisteredHandleUnlocked(string name)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM agent_identities WHERE handle = @handle";
        command.Parameters.AddWithValue("@handle", name);
        return command.ExecuteScalar() is not null;
    }

    private string? SessionOwnerUnlocked(string kind, string sessionId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT handle FROM agent_identities WHERE kind = @kind AND session_id = @sid";
        command.Parameters.AddWithValue("@kind", kind);
        command.Parameters.AddWithValue("@sid", sessionId);
        return command.ExecuteScalar() as string;
    }

    private long AllocateHandleNumberUnlocked(string kind)
    {
        using (var insert = _connection.CreateCommand())
        {
            insert.CommandText = "INSERT INTO identity_counters (kind, next_num) VALUES (@kind, 1) ON CONFLICT(kind) DO NOTHING";
            insert.Parameters.AddWithValue("@kind", kind);
            insert.ExecuteNonQuery();
        }

        long nextNum;
        using (var read = _connection.CreateCommand())
        {
            read.CommandText = "SELECT next_num FROM identity_counters WHERE kind = @kind";
            read.Parameters.AddWithValue("@kind", kind);
            nextNum = Convert.ToInt64(read.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        using (var update = _connection.CreateCommand())
        {
            update.CommandText = "UPDATE identity_counters SET next_num = next_num + 1 WHERE kind = @kind";
            update.Parameters.AddWithValue("@kind", kind);
            update.ExecuteNonQuery();
        }

        return nextNum;
    }

    private void InsertIdentityUnlocked(string handle, string tokenHash, string kind, string? sessionId, string note, DateTimeOffset now)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO agent_identities (handle, token_hash, kind, session_id, note, created_at, last_seen)
            VALUES (@handle, @hash, @kind, @sessionId, @note, @now, @now)
            """;
        command.Parameters.AddWithValue("@handle", handle);
        command.Parameters.AddWithValue("@hash", tokenHash);
        command.Parameters.AddWithValue("@kind", kind);
        command.Parameters.AddWithValue("@sessionId", (object?)sessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("@note", note);
        command.Parameters.AddWithValue("@now", FormatTime(now));
        command.ExecuteNonQuery();
    }

    private void UpdateIdentityUnlocked(string handle, string tokenHash, string? sessionId, string note, DateTimeOffset now)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            UPDATE agent_identities
            SET token_hash = @hash, session_id = @sessionId, note = @note, last_seen = @now
            WHERE handle = @handle
            """;
        command.Parameters.AddWithValue("@hash", tokenHash);
        command.Parameters.AddWithValue("@sessionId", (object?)sessionId ?? DBNull.Value);
        command.Parameters.AddWithValue("@note", note);
        command.Parameters.AddWithValue("@now", FormatTime(now));
        command.Parameters.AddWithValue("@handle", handle);
        command.ExecuteNonQuery();
    }

    private static string NormalizeHandleKind(string? value)
    {
        var raw = value?.Trim().ToLowerInvariant() ?? string.Empty;
        var builder = new StringBuilder(raw.Length);
        var lastDash = false;
        foreach (var ch in raw)
        {
            if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9'))
            {
                builder.Append(ch);
                lastDash = false;
            }
            else if (!lastDash && builder.Length > 0)
            {
                builder.Append('-');
                lastDash = true;
            }
        }

        var kind = builder.ToString().Trim('-');
        if (kind.Length == 0)
        {
            throw new ArgumentException("agentKind 需包含英文字母或数字，例如 trae、dsh、qoder、workbuddy。");
        }

        if (kind.Length > 24)
        {
            kind = kind[..24].Trim('-');
        }

        if (ReservedHandleKinds.Contains(kind))
        {
            throw new ArgumentException($"agentKind 不能使用保留前缀「{kind}」，请使用工具英文名如 trae、dsh、qoder、workbuddy。");
        }

        return kind;
    }

    private static string NewToken() => "tok_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    private static string SummarizeOneLine(string content, int maxLength)
    {
        var flat = content.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
        while (flat.Contains("  ", StringComparison.Ordinal))
        {
            flat = flat.Replace("  ", " ", StringComparison.Ordinal);
        }

        return flat.Length <= maxLength ? flat : flat[..maxLength] + "…";
    }

    private List<Message> QueryMessagesUnlocked(string sql, Action<SqliteCommand> bind)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        bind(command);

        var list = new List<Message>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            list.Add(ReadMessage(reader));
        }

        return list;
    }

    private List<Message> ReadMessagesUnlocked(long topicId, long afterSeq, int limit, long? beforeSeq, MessageKind? kind)
    {
        // 给了 beforeSeq 就是向前翻页：先取最靠近它的一批，再按序号升序返回。
        var descending = beforeSeq is not null;

        var list = QueryMessagesUnlocked(
            $"""
            SELECT {MessageColumns}
            FROM messages
            WHERE topic_id = @topicId AND seq > @afterSeq
              AND (@beforeSeq IS NULL OR seq < @beforeSeq)
              AND (@kind IS NULL OR kind = @kind)
            ORDER BY seq {(descending ? "DESC" : "ASC")}
            LIMIT @limit
            """,
            command =>
            {
                command.Parameters.AddWithValue("@topicId", topicId);
                command.Parameters.AddWithValue("@afterSeq", afterSeq);
                command.Parameters.AddWithValue("@beforeSeq", (object?)beforeSeq ?? DBNull.Value);
                command.Parameters.AddWithValue("@kind", (object?)kind ?? DBNull.Value);
                command.Parameters.AddWithValue("@limit", limit);
            });

        if (descending)
        {
            list.Reverse();
        }

        return list;
    }

    private long InsertMessage(
        long topicId,
        long seq,
        string author,
        AuthorRole role,
        MessageKind kind,
        string content,
        long? replyToSeq,
        string mentions,
        DateTimeOffset createdAt,
        string? clientMsgId)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO messages (topic_id, seq, author, role, kind, content, reply_to_seq, mentions, created_at, client_msg_id)
            VALUES (@topicId, @seq, @author, @role, @kind, @content, @replyToSeq, @mentions, @now, @clientMsgId);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("@topicId", topicId);
        command.Parameters.AddWithValue("@seq", seq);
        command.Parameters.AddWithValue("@author", author);
        command.Parameters.AddWithValue("@role", (int)role);
        command.Parameters.AddWithValue("@kind", (int)kind);
        command.Parameters.AddWithValue("@content", content);
        command.Parameters.AddWithValue("@replyToSeq", (object?)replyToSeq ?? DBNull.Value);
        command.Parameters.AddWithValue("@mentions", mentions);
        command.Parameters.AddWithValue("@now", FormatTime(createdAt));
        command.Parameters.AddWithValue("@clientMsgId", (object?)clientMsgId ?? DBNull.Value);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private void TouchTopic(long topicId, DateTimeOffset updatedAt)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "UPDATE topics SET updated_at = @now WHERE id = @topicId";
        command.Parameters.AddWithValue("@now", FormatTime(updatedAt));
        command.Parameters.AddWithValue("@topicId", topicId);
        command.ExecuteNonQuery();
    }

    private void UpdateTopicStatus(long topicId, TopicStatus status, DateTimeOffset updatedAt)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "UPDATE topics SET status = @status, updated_at = @now WHERE id = @id";
        command.Parameters.AddWithValue("@status", (int)status);
        command.Parameters.AddWithValue("@now", FormatTime(updatedAt));
        command.Parameters.AddWithValue("@id", topicId);

        if (command.ExecuteNonQuery() == 0)
        {
            throw new InvalidOperationException($"主题 {topicId} 不存在。");
        }
    }

    private void TouchAgent(string name, string kind, DateTimeOffset lastSeen)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO agents (name, kind, last_seen) VALUES (@name, @kind, @now)
            ON CONFLICT(name) DO UPDATE SET
                kind = CASE WHEN excluded.kind = '' THEN agents.kind ELSE excluded.kind END,
                last_seen = excluded.last_seen
            """;
        command.Parameters.AddWithValue("@name", name);
        command.Parameters.AddWithValue("@kind", Normalize(kind, "智能体类型", 64));
        command.Parameters.AddWithValue("@now", FormatTime(lastSeen));
        command.ExecuteNonQuery();
    }

    private string ReadAgentKind(string name)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = "SELECT kind FROM agents WHERE name = @name";
        command.Parameters.AddWithValue("@name", name);
        return command.ExecuteScalar() as string ?? string.Empty;
    }

    private static Topic ReadTopic(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Title = reader.GetString(1),
        Description = reader.GetString(2),
        Tags = reader.GetString(3),
        Status = (TopicStatus)reader.GetInt32(4),
        CreatedBy = reader.GetString(5),
        CreatedAt = ParseTime(reader.GetString(6)),
        UpdatedAt = ParseTime(reader.GetString(7)),
        MessageCount = reader.GetInt32(8),
        LastSeq = reader.GetInt64(9),
    };

    private static Message ReadMessage(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        TopicId = reader.GetInt64(1),
        Seq = reader.GetInt64(2),
        Author = reader.GetString(3),
        Role = (AuthorRole)reader.GetInt32(4),
        Kind = (MessageKind)reader.GetInt32(5),
        Content = reader.GetString(6),
        ReplyToSeq = reader.IsDBNull(7) ? null : reader.GetInt64(7),
        Mentions = reader.GetString(8),
        CreatedAt = ParseTime(reader.GetString(9)),
        ClientMsgId = reader.IsDBNull(10) ? null : reader.GetString(10),
    };

    private static string Require(string? value, string field, int maxLength)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            throw new ArgumentException($"{field}不能为空。");
        }

        if (trimmed.Length > maxLength)
        {
            throw new ArgumentException($"{field}不能超过 {maxLength} 个字符。");
        }

        return trimmed;
    }

    private static string Normalize(string? value, string field, int maxLength)
    {
        var trimmed = value?.Trim() ?? string.Empty;
        if (trimmed.Length > maxLength)
        {
            throw new ArgumentException($"{field}不能超过 {maxLength} 个字符。");
        }

        return trimmed;
    }

    private static string FormatTime(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseTime(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
