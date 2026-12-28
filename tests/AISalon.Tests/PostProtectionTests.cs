using AISalon.Core.Events;
using AISalon.Core.Models;
using AISalon.Core.Storage;
using Xunit;

namespace AISalon.Tests;

public sealed class PostProtectionTests
{
    [Fact]
    public void Idempotency_DuplicateClientMsgId_ReturnsOriginalWithoutNewSeqOrEvent()
    {
        using var dir = new TestTempDir();
        var bus = new SalonEventBus();
        var postedEvents = 0;
        bus.Subscribe(evt =>
        {
            if (evt is MessagePosted) Interlocked.Increment(ref postedEvents);
        });
        using var store = dir.CreateStore(bus: bus);
        var topic = store.CreateTopic("T", "", "", "tester");

        var r1 = store.PostMessageWithResult(topic.Id, "bot-a", AuthorRole.Agent, MessageKind.Statement, "内容A",
            options: new PostMessageOptions { ClientMsgId = "k1" });
        var updatedBefore = store.GetTopic(topic.Id)!.UpdatedAt;
        Thread.Sleep(15); // 确保如果误更新 updated_at 也能被分辨出来
        var r2 = store.PostMessageWithResult(topic.Id, "bot-a", AuthorRole.Agent, MessageKind.Statement, "内容A",
            options: new PostMessageOptions { ClientMsgId = "k1" });
        var r3 = store.PostMessageWithResult(topic.Id, "bot-a", AuthorRole.Agent, MessageKind.Statement, "内容A（不同正文但同键）",
            options: new PostMessageOptions { ClientMsgId = "k1" });

        Assert.False(r1.IsDuplicate);
        Assert.True(r2.IsDuplicate);
        Assert.True(r3.IsDuplicate);
        Assert.Equal(r1.Message.Id, r2.Message.Id);
        Assert.Equal(r1.Message.Seq, r3.Message.Seq);
        Assert.Equal("内容A", r3.Message.Content); // 返回首次已落库的原内容

        var current = store.GetTopic(topic.Id)!;
        Assert.Equal(1, current.LastSeq);
        Assert.Equal(1, current.MessageCount);
        Assert.Equal(updatedBefore, current.UpdatedAt);
        Assert.Equal(1, postedEvents);

        // 不同 author 可用相同 clientMsgId；不传 clientMsgId 每次正常新增
        var other = store.PostMessageWithResult(topic.Id, "bot-b", AuthorRole.Agent, MessageKind.Statement, "bot-b 的同键消息",
            options: new PostMessageOptions { ClientMsgId = "k1" });
        var noKey1 = store.PostMessage(topic.Id, "bot-a", AuthorRole.Agent, MessageKind.Statement, "无键 1");
        var noKey2 = store.PostMessage(topic.Id, "bot-a", AuthorRole.Agent, MessageKind.Statement, "无键 2");
        Assert.False(other.IsDuplicate);
        Assert.NotEqual(noKey1.Seq, noKey2.Seq);
    }

    [Fact]
    public void StaleReply_InterceptsWhenOthersPostNewerMessages_AndKeepsIdempotencyKeyFree()
    {
        using var dir = new TestTempDir();
        using var store = dir.CreateStore();
        var topic = store.CreateTopic("T", "", "", "tester");

        store.PostMessage(topic.Id, "bot-b", AuthorRole.Agent, MessageKind.Statement, "背景消息");
        var baseSeq = store.GetTopic(topic.Id)!.LastSeq;

        // bot-a 写回复期间 bot-b 连发两条新消息
        store.PostMessage(topic.Id, "bot-b", AuthorRole.Agent, MessageKind.Statement, "接口改成 POST");
        store.PostMessage(topic.Id, "bot-b", AuthorRole.Agent, MessageKind.Statement, "别忘了加鉴权");
        var seqBeforeIntercept = store.GetTopic(topic.Id)!.LastSeq;

        var ex = Assert.Throws<StaleReplyException>(() =>
            store.PostMessage(topic.Id, "bot-a", AuthorRole.Agent, MessageKind.Statement, "按旧接口 GET 回复",
                options: new PostMessageOptions { SinceSeq = baseSeq, ClientMsgId = "reply-key" }));

        Assert.Equal(seqBeforeIntercept, store.GetTopic(topic.Id)!.LastSeq);
        Assert.Contains("接口改成 POST", ex.Message);
        Assert.Contains("别忘了加鉴权", ex.Message);
        Assert.Contains("ignoreNew=true", ex.Message);
        Assert.Equal(2, ex.NewerMessages.Count);

        // 被 409 拦截不占 clientMsgId：同 clientMsgId 带 ignoreNew=true 重发成功
        var resent = store.PostMessage(topic.Id, "bot-a", AuthorRole.Agent, MessageKind.Statement, "确认无碍，照发",
            options: new PostMessageOptions { SinceSeq = baseSeq, IgnoreNew = true, ClientMsgId = "reply-key" });
        Assert.Equal("reply-key", resent.ClientMsgId);
        Assert.Equal(seqBeforeIntercept + 1, resent.Seq);
    }

    [Fact]
    public void StaleReply_OwnNewerMessagesDoNotBlock_AndMissingSinceSeqKeepsLegacyBehavior()
    {
        using var dir = new TestTempDir();
        using var store = dir.CreateStore();
        var topic = store.CreateTopic("T", "", "", "tester");

        var mine1 = store.PostMessage(topic.Id, "bot-a", AuthorRole.Agent, MessageKind.Statement, "我自己第一条");
        var mine2 = store.PostMessage(topic.Id, "bot-a", AuthorRole.Agent, MessageKind.Statement, "我自己补充第二条",
            options: new PostMessageOptions { SinceSeq = mine1.Seq });
        Assert.True(mine2.Seq > mine1.Seq);

        // 不传 sinceSeq 的老调用不做过时检查
        store.PostMessage(topic.Id, "bot-b", AuthorRole.Agent, MessageKind.Statement, "别人插一句");
        var legacy = store.PostMessage(topic.Id, "bot-a", AuthorRole.Agent, MessageKind.Statement, "照常发送");
        Assert.Equal(4, legacy.Seq);
    }

    [Fact]
    public void StaleReply_ReturnsNewerMessagesForRestPayload_AndCaseInsensitiveAuthorComparison()
    {
        using var dir = new TestTempDir();
        using var store = dir.CreateStore();
        var topic = store.CreateTopic("T", "", "", "tester");

        store.PostMessage(topic.Id, "Trae#1", AuthorRole.Agent, MessageKind.Statement, "第一条");
        var baseSeq = store.GetTopic(topic.Id)!.LastSeq;
        store.PostMessage(topic.Id, "Other", AuthorRole.Agent, MessageKind.Question, "长消息内容" + new string('字', 300));

        var ex = Assert.Throws<StaleReplyException>(() =>
            store.PostMessage(topic.Id, "trae#1", AuthorRole.Agent, MessageKind.Statement, "用相同名字不同大小写发言",
                options: new PostMessageOptions { SinceSeq = baseSeq }));

        Assert.Single(ex.NewerMessages);
        Assert.Contains("…", ex.Message); // 超长摘要被截断为单行省略形式
    }
}
