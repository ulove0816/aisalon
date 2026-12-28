using AISalon.Core.Models;
using AISalon.Core.Storage;
using Xunit;

namespace AISalon.Tests;

public sealed class RateLimitAndInboxTests
{
    [Fact]
    public void RateLimit_EnforcesTopicAgentWindow_WhileExemptingHumansAndIdempotentRetries()
    {
        using var dir = new TestTempDir();
        var settings = new SalonSettings { RateLimitEnabled = true, RateLimitPerMinute = 3, RateLimitPerHour = 100 };
        using var store = dir.CreateStore(settings: settings);
        var topic = store.CreateTopic("限速主题", "", "", "tester");

        store.PostMessage(topic.Id, "bot-a", AuthorRole.Agent, MessageKind.Statement, "第1条", options: new PostMessageOptions { ClientMsgId = "c0" });
        store.PostMessage(topic.Id, "bot-b", AuthorRole.Agent, MessageKind.Statement, "第2条");
        store.PostMessage(topic.Id, "bot-a", AuthorRole.Agent, MessageKind.Statement, "第3条");

        // 本主题第 4 条 agent 消息触发限流
        var ex = Assert.Throws<RateLimitException>(() =>
            store.PostMessage(topic.Id, "bot-c", AuthorRole.Agent, MessageKind.Statement, "第4条"));
        Assert.InRange(ex.RetryAfterSeconds, 1, 60);
        Assert.Contains("retryAfterSeconds", ex.Message);

        // 人类发言不受限
        var human = store.PostMessage(topic.Id, "用户", AuthorRole.Human, MessageKind.Statement, "人类插话");
        Assert.Equal(AuthorRole.Human, human.Role);

        // 限速中幂等重试已发过的消息仍正常返回原消息
        var dup = store.PostMessageWithResult(topic.Id, "bot-a", AuthorRole.Agent, MessageKind.Statement, "第1条",
            options: new PostMessageOptions { ClientMsgId = "c0" });
        Assert.True(dup.IsDuplicate);

        // 关闭限速后立即恢复
        settings.RateLimitEnabled = false;
        var afterDisable = store.PostMessage(topic.Id, "bot-a", AuthorRole.Agent, MessageKind.Statement, "恢复发送");
        Assert.True(afterDisable.Seq > 0);
    }

    [Fact]
    public void RateLimit_ZeroWindowDisablesThatLimit_AndHourlyWindowWorks()
    {
        using var dir = new TestTempDir();
        var settings = new SalonSettings { RateLimitEnabled = true, RateLimitPerMinute = 0, RateLimitPerHour = 2 };
        using var store = dir.CreateStore(settings: settings);
        var topic = store.CreateTopic("小时限速", "", "", "tester");

        store.PostMessage(topic.Id, "bot", AuthorRole.Agent, MessageKind.Statement, "1");
        store.PostMessage(topic.Id, "bot", AuthorRole.Agent, MessageKind.Statement, "2");
        var ex = Assert.Throws<RateLimitException>(() => store.PostMessage(topic.Id, "bot", AuthorRole.Agent, MessageKind.Statement, "3"));
        Assert.True(ex.RetryAfterSeconds >= 1);
    }

    [Fact]
    public void ReadInbox_OverviewMode_PrioritizesImportantUnread_AttachesContext_AndDoesNotAdvanceCursor()
    {
        using var dir = new TestTempDir();
        using var store = dir.CreateStore();
        var topic = store.CreateTopic("T", "", "", "tester");
        var reader = store.Login("workbuddy");

        var m1 = store.PostMessage(topic.Id, "other", AuthorRole.Agent, MessageKind.Statement, "前文背景1");
        var m2 = store.PostMessage(topic.Id, "other", AuthorRole.Agent, MessageKind.Statement, "前文背景2");
        var mine = store.PostMessage(topic.Id, null, AuthorRole.Agent, MessageKind.Statement, "我先发言", options: new PostMessageOptions { Token = reader.Token });
        store.SetCursor(reader.Handle, topic.Id, mine.Seq);

        // 5 条普通闲聊 + 高优先级 3 条 + 最新普通闲聊 1 条 = 9 条未读
        for (var i = 0; i < 5; i++)
        {
            store.PostMessage(topic.Id, "other", AuthorRole.Agent, MessageKind.Statement, $"普通闲聊{i}");
        }

        var mentioned = store.PostMessage(topic.Id, "other", AuthorRole.Agent, MessageKind.Statement, $"@{reader.Handle} 请看一下", mentions: reader.Handle);
        var reply = store.PostMessage(topic.Id, "other", AuthorRole.Agent, MessageKind.Answer, "回复你上面那句", replyToSeq: mine.Seq);
        var human = store.PostMessage(topic.Id, "用户", AuthorRole.Human, MessageKind.Statement, "人类补充重点");
        var lateNormal = store.PostMessage(topic.Id, "other", AuthorRole.Agent, MessageKind.Statement, "更晚的普通闲聊");

        var view = store.ReadInbox(topic.Id, null, token: reader.Token, limit: 3, contextBefore: 2, markRead: false);

        Assert.Equal(reader.Handle, view.Agent);
        Assert.Equal(3, view.Messages.Count);
        var ids = view.Messages.Select(m => m.Id).ToList();
        Assert.Contains(human.Id, ids);
        Assert.Contains(mentioned.Id, ids);
        Assert.Contains(reply.Id, ids);
        Assert.DoesNotContain(lateNormal.Id, ids);
        Assert.Equal(6, view.SkippedCount);
        Assert.True(view.HasMore);
        Assert.Equal(2, view.Context.Count);
        Assert.All(view.Context, c => Assert.True(c.Seq < view.Messages[0].Seq));
        Assert.Equal(mine.Seq, view.Cursor);
        Assert.Equal(mine.Seq, store.GetCursor(reader.Handle, topic.Id));
    }

    [Fact]
    public void ReadInbox_ConsumeMode_ReadsAllBatchesExactlyOnceWithoutLossOrDuplication()
    {
        using var dir = new TestTempDir();
        using var store = dir.CreateStore();
        var topic = store.CreateTopic("T", "", "", "tester");
        var reader = store.Login("trae");

        for (var i = 0; i < 11; i++)
        {
            store.PostMessage(topic.Id, i % 3 == 0 ? "用户" : "other", i % 3 == 0 ? AuthorRole.Human : AuthorRole.Agent, MessageKind.Statement, $"消息{i}");
            if (i % 4 == 0)
            {
                // 穿插自己发的消息，验证不计入未读
                store.PostMessage(topic.Id, null, AuthorRole.Agent, MessageKind.Statement, $"我自己的{i}", options: new PostMessageOptions { Token = reader.Token });
            }
        }

        var seenIds = new List<long>();
        var loops = 0;
        while (true)
        {
            Assert.True(loops++ < 20, "消费批次次数异常偏多，疑似游标未推进");
            var batch = store.ReadInbox(topic.Id, null, token: reader.Token, limit: 3, markRead: true);
            Assert.All(batch.Messages, m => Assert.NotEqual(reader.Handle, m.Author));
            seenIds.AddRange(batch.Messages.Select(m => m.Id));

            if (!batch.HasMore)
            {
                Assert.Equal(0, batch.SkippedCount);
                Assert.Equal(batch.Messages[^1].Seq, batch.Cursor);
                break;
            }

            Assert.Equal(batch.Messages[^1].Seq, batch.Cursor);
        }

        var expectedIds = store.ReadMessages(topic.Id, limit: 100)
            .Where(m => m.Author != reader.Handle)
            .Select(m => m.Id)
            .OrderBy(id => id)
            .ToList();

        Assert.Equal(expectedIds.Count, seenIds.Count);
        Assert.Equal(expectedIds, seenIds.OrderBy(id => id));
        Assert.Empty(store.ReadInbox(topic.Id, null, token: reader.Token, limit: 10, markRead: false).Messages);
    }

    [Fact]
    public void CloseTopic_WritesDecisionAndStatusInOneOperation()
    {
        using var dir = new TestTempDir();
        using var store = dir.CreateStore();
        var topic = store.CreateTopic("T", "", "", "tester");
        store.PostMessage(topic.Id, "bot", AuthorRole.Agent, MessageKind.Statement, "讨论");

        var closed = store.CloseTopic(topic.Id, TopicStatus.Resolved, "trae#1", "最终共识");
        Assert.Equal(TopicStatus.Resolved, closed.Status);
        Assert.Equal(TopicStatus.Resolved, store.GetTopic(topic.Id)!.Status);

        var messages = store.ReadMessages(topic.Id);
        Assert.Equal(2, messages.Count);
        Assert.Equal(MessageKind.Decision, messages[^1].Kind);
        Assert.Equal("最终共识", messages[^1].Content);
        Assert.Equal("trae#1", messages[^1].Author);
    }

    [Fact]
    public async Task WaitForMessages_BlocksUntilOthersPost_SkipsOwnMessages_AndTimesOutWithEmpty()
    {
        using var dir = new TestTempDir();
        var bus = new AISalon.Core.Events.SalonEventBus();
        using var store = dir.CreateStore(bus: bus);
        var inbox = new AISalon.Core.Messaging.MessageInbox(store, bus);
        var topic = store.CreateTopic("T", "", "", "tester");
        var me = store.Login("dsh");

        // 自己发的消息不应唤醒自己；挂起后由别人发帖唤醒
        store.PostMessage(topic.Id, null, AuthorRole.Agent, MessageKind.Statement, "自己先说一句", options: new PostMessageOptions { Token = me.Token });
        var waitTask = inbox.WaitForMessagesAsync(me.Handle, [topic.Id], timeoutSeconds: 10, CancellationToken.None);
        await Task.Delay(200);
        Assert.False(waitTask.IsCompleted, "只有自己发言时不应返回未读");

        var other = store.PostMessage(topic.Id, "workbuddy", AuthorRole.Agent, MessageKind.Statement, "别人叫醒你");
        var received = await waitTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(received);
        Assert.Equal(other.Id, received[0].Id);

        // 游标已推进，无新消息时 timeoutSeconds=1 应超时返回空数组
        var timeoutResult = await inbox.WaitForMessagesAsync(me.Handle, [topic.Id], timeoutSeconds: 1, CancellationToken.None);
        Assert.Empty(timeoutResult);
    }

    [Fact]
    public void Settings_PersistToFileAndLoadBack_CorruptJsonFallsBackToDefaults_AndDoesNotWriteFilePath()
    {
        using var dir = new TestTempDir();
        var file = System.IO.Path.Combine(dir.Path, "aisalon-settings.json");
        var settings = SalonSettings.Load(file);
        settings.RequireLogin = true;
        settings.RateLimitPerMinute = 12;
        settings.RateLimitPerHour = 99;
        settings.Save();

        var json = File.ReadAllText(file);
        Assert.DoesNotContain("filePath", json, StringComparison.OrdinalIgnoreCase);

        var loaded = SalonSettings.Load(file);
        Assert.True(loaded.RequireLogin);
        Assert.Equal(12, loaded.RateLimitPerMinute);
        Assert.Equal(99, loaded.RateLimitPerHour);

        File.WriteAllText(file, "{ broken json !!");
        var fallback = SalonSettings.Load(file);
        Assert.False(fallback.RequireLogin);
        Assert.Equal(30, fallback.RateLimitPerMinute);
        Assert.True(fallback.RateLimitEnabled);
    }
}
