using System.Globalization;
using AISalon.Core.Models;
using AISalon.Core.Storage;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AISalon.Tests;

public sealed class DatabaseMigrationTests
{
    private static readonly string IsoNow = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

    [Fact]
    public void FreshDatabase_StartsAtVersion2_AndReopensCleanly()
    {
        using var dir = new TestTempDir();
        var db = dir.DbPath();

        using (var store = dir.CreateStore())
        {
            Assert.Equal(2, TestTempDir.ReadUserVersion(db));
            var topic = store.CreateTopic("初始主题", "", "", "tester");
            store.PostMessage(topic.Id, "tester", AuthorRole.Agent, MessageKind.Statement, "第一条");
        }

        // 关闭后重开两次，确认迁移幂等、不会重复加列报错。
        using (var reopened = dir.CreateStore())
        {
            Assert.Single(reopened.ListTopics());
            Assert.Single(reopened.ReadMessages(1));
        }

        using var third = dir.CreateStore();
        Assert.Equal(2, TestTempDir.ReadUserVersion(db));
        Assert.Single(third.ListTopics());
    }

    [Fact]
    public void Migrate_FromV1_PreservesAllDataAndCursors_AndIsIdempotent()
    {
        using var dir = new TestTempDir();
        var db = dir.DbPath();
        SeedLegacySchema(db, withCheckConstraints: true, withMentionsTable: true, userVersion: 1);

        using (var store = dir.CreateStore())
        {
            Assert.Equal(2, TestTempDir.ReadUserVersion(db));
            Assert.Equal(3, store.ListTopics().Count);
            Assert.Equal(12, store.ReadMessages(1, limit: 1000).Count + store.ReadMessages(2, limit: 1000).Count + store.ReadMessages(3, limit: 1000).Count);

            // 逐主题核对原有消息内容与 seq 不变
            var topic1Messages = store.ReadMessages(1, limit: 100);
            Assert.Equal(6, topic1Messages.Count);
            for (var i = 0; i < 6; i++)
            {
                Assert.Equal(i + 1, topic1Messages[i].Seq);
                Assert.StartsWith($"v1消息-{i}-中文", topic1Messages[i].Content);
                Assert.Null(topic1Messages[i].ClientMsgId);
            }

            Assert.Equal(4, store.GetCursor("agent-a", 1));
            Assert.Equal(2, store.GetCursor("agent-b", 2));
            Assert.Equal(0, store.GetCursor("agent-c", 3));
            Assert.Empty(store.ListIdentities());

            // 迁移后新功能立即可用
            var migrated = store.PostMessage(1, "mig", AuthorRole.Agent, MessageKind.Statement, "迁移后写入", options: new PostMessageOptions { ClientMsgId = "after-mig-1" });
            Assert.Equal(7, migrated.Seq);
            Assert.Equal("after-mig-1", migrated.ClientMsgId);

            // 新表已就绪
            var login = store.Login("trae");
            Assert.Equal("trae#1", login.Handle);
        }

        using var reopened = dir.CreateStore();
        Assert.Equal(2, TestTempDir.ReadUserVersion(db));
        Assert.Equal(7, reopened.GetTopic(1)!.LastSeq);
        Assert.Equal(7, TestTempDir.ScalarLong(db, "SELECT COUNT(*) FROM messages WHERE topic_id = 1"));
    }

    [Fact]
    public void Migrate_FromV0_RebuildsWithCheckConstraints_BackfillsMentions_AndUpgradesToV2()
    {
        using var dir = new TestTempDir();
        var db = dir.DbPath();
        // v0 时代：无 CHECK 约束、无 message_mentions 关联表、user_version = 0
        SeedLegacySchema(db, withCheckConstraints: false, withMentionsTable: false, userVersion: 0);

        using var store = dir.CreateStore();
        Assert.Equal(2, TestTempDir.ReadUserVersion(db));

        // mentions 字符串应已回填进 message_mentions 关联表
        var mentionRows = TestTempDir.ScalarLong(db, "SELECT COUNT(*) FROM message_mentions");
        Assert.True(mentionRows > 0, "v0 的 mentions 字符串应回填到 message_mentions 表");

        // 重建后的表应带 CHECK 约束：非法 role 值直接被 SQLite 拒绝
        using (var connection = new SqliteConnection($"Data Source={db};Pooling=false"))
        {
            connection.Open();
            using var bad = connection.CreateCommand();
            bad.CommandText = $"INSERT INTO messages (topic_id, seq, author, role, kind, content, mentions, created_at) VALUES (1, 999, 'x', 7, 0, 'bad', '', '{IsoNow}')";
            Assert.Throws<SqliteException>(() => bad.ExecuteNonQuery());
        }

        // 数据本身一条不少（主题 1 原有 6 条，库内总计 12 条）
        Assert.Equal(6, store.GetTopic(1)!.LastSeq);
        Assert.Equal(6, store.ReadMessages(1).Count);
        Assert.Equal(12, TestTempDir.ScalarLong(db, "SELECT COUNT(*) FROM messages"));
    }

    [Fact]
    public void Migrate_FromV1_PartialUniqueIndex_PreventsDuplicateClientMsgIdsInRawSql()
    {
        using var dir = new TestTempDir();
        var db = dir.DbPath();
        SeedLegacySchema(db, withCheckConstraints: true, withMentionsTable: true, userVersion: 1);

        using (dir.CreateStore())
        {
        }

        TestTempDir.ScalarLong(db,
            "INSERT INTO messages (topic_id, seq, author, role, kind, content, mentions, created_at, client_msg_id) VALUES (1, 100, 'raw', 0, 0, 'a', '', '" + IsoNow + "', 'dup-key'); SELECT 0;");

        using var connection = new SqliteConnection($"Data Source={db};Pooling=false");
        connection.Open();
        using var dup = connection.CreateCommand();
        dup.CommandText = "INSERT INTO messages (topic_id, seq, author, role, kind, content, mentions, created_at, client_msg_id) VALUES (1, 101, 'raw', 0, 0, 'b', '', '" + IsoNow + "', 'dup-key')";
        Assert.Throws<SqliteException>(() => dup.ExecuteNonQuery());
    }

    private static void SeedLegacySchema(string dbPath, bool withCheckConstraints, bool withMentionsTable, int userVersion)
    {
        var roleCheck = withCheckConstraints ? " CHECK (role IN (0, 1))" : "";
        var kindCheck = withCheckConstraints ? " CHECK (kind IN (0, 1, 2, 3, 4, 5))" : "";
        var statusCheck = withCheckConstraints ? " CHECK (status IN (0, 1, 2))" : "";

        var mentionsTableSql = withMentionsTable
            ? """
              CREATE TABLE message_mentions (
                  message_id INTEGER NOT NULL REFERENCES messages(id) ON DELETE CASCADE,
                  agent_name TEXT NOT NULL,
                  PRIMARY KEY (message_id, agent_name)
              );
              """
            : "";

        using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=false");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"""
            PRAGMA journal_mode = DELETE;
            CREATE TABLE topics (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                title TEXT NOT NULL,
                description TEXT NOT NULL DEFAULT '',
                tags TEXT NOT NULL DEFAULT '',
                status INTEGER NOT NULL DEFAULT 0 {statusCheck},
                created_by TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );
            CREATE TABLE messages (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                topic_id INTEGER NOT NULL REFERENCES topics(id) ON DELETE CASCADE,
                seq INTEGER NOT NULL,
                author TEXT NOT NULL,
                role INTEGER NOT NULL {roleCheck},
                kind INTEGER NOT NULL {kindCheck},
                content TEXT NOT NULL,
                reply_to_seq INTEGER NULL,
                mentions TEXT NOT NULL DEFAULT '',
                created_at TEXT NOT NULL,
                UNIQUE (topic_id, seq)
            );
            CREATE INDEX ix_messages_topic_seq ON messages (topic_id, seq);
            {mentionsTableSql}
            CREATE TABLE agents (
                name TEXT PRIMARY KEY,
                kind TEXT NOT NULL DEFAULT '',
                last_seen TEXT NOT NULL
            );
            CREATE TABLE cursors (
                agent TEXT NOT NULL,
                topic_id INTEGER NOT NULL REFERENCES topics(id) ON DELETE CASCADE,
                last_seq INTEGER NOT NULL,
                updated_at TEXT NOT NULL,
                PRIMARY KEY (agent, topic_id)
            );

            INSERT INTO topics (id, title, description, tags, status, created_by, created_at, updated_at) VALUES
                (1, '主题一', '描述一', 'a,b', 0, '用户', '{IsoNow}', '{IsoNow}'),
                (2, '主题二', '', '', 1, 'tester', '{IsoNow}', '{IsoNow}'),
                (3, '主题三', '', '', 2, 'tester', '{IsoNow}', '{IsoNow}');
            """;

        // 主题 1：6 条；主题 2：4 条；主题 3：2 条，共 12 条
        for (var topicId = 1; topicId <= 3; topicId++)
        {
            var count = topicId == 1 ? 6 : topicId == 2 ? 4 : 2;
            for (var seq = 1; seq <= count; seq++)
            {
                var globalIndex = topicId == 1 ? seq - 1 : seq + 5;
                var role = globalIndex % 4 == 0 ? 1 : 0;
                var kind = globalIndex % 6;
                var mentions = seq % 2 == 0 ? "agent-a,agent-b" : "agent-a";
                command.CommandText += $"""
                    INSERT INTO messages (topic_id, seq, author, role, kind, content, reply_to_seq, mentions, created_at)
                    VALUES ({topicId}, {seq}, 'author-{globalIndex}', {role}, {kind}, 'v1消息-{globalIndex}-中文内容', {(seq > 1 ? seq - 1 : (object)"NULL")}, '{mentions}', '{IsoNow}');
                    """;
                if (withMentionsTable)
                {
                    command.CommandText += $"""
                        INSERT OR IGNORE INTO message_mentions (message_id, agent_name)
                        SELECT id, 'agent-a' FROM messages WHERE topic_id = {topicId} AND seq = {seq};
                        """;
                }
            }
        }

        command.CommandText += $"""
            INSERT INTO agents (name, kind, last_seen) VALUES ('agent-a', 'trae', '{IsoNow}'), ('agent-b', 'qoder', '{IsoNow}');
            INSERT INTO cursors (agent, topic_id, last_seq, updated_at) VALUES
                ('agent-a', 1, 4, '{IsoNow}'), ('agent-b', 2, 2, '{IsoNow}');
            PRAGMA user_version = {userVersion};
            """;
        command.ExecuteNonQuery();
    }
}
