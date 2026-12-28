using AISalon.Core.Models;
using AISalon.Core.Storage;
using Xunit;

namespace AISalon.Tests;

public sealed class IdentityLoginTests
{
    [Fact]
    public void Login_AssignsHandlePerKind_AndHandleIsGlobalAcrossTopics()
    {
        using var dir = new TestTempDir();
        using var store = dir.CreateStore();
        var t1 = store.CreateTopic("主题1", "", "", "tester");
        var t2 = store.CreateTopic("主题2", "", "", "tester");

        var a1 = store.Login("trae", sessionId: "sess-1", note: "写代码");
        var a2 = store.Login("trae");
        var b1 = store.Login("dsh", sessionId: "sess-d1");

        Assert.Equal("trae#1", a1.Handle);
        Assert.Equal("trae#2", a2.Handle);
        Assert.Equal("dsh#1", b1.Handle);
        Assert.False(a1.Resumed);
        Assert.StartsWith("tok_", a1.Token);

        // 所有主题共用同一 handle；即使 agentName 乱填也以 token 对应 handle 为准
        var m1 = store.PostMessage(t1.Id, null, AuthorRole.Agent, MessageKind.Statement, "在主题1", options: new PostMessageOptions { Token = a1.Token });
        var m2 = store.PostMessage(t2.Id, "随便填的名字", AuthorRole.Agent, MessageKind.Statement, "在主题2", options: new PostMessageOptions { Token = a1.Token });
        Assert.Equal(a1.Handle, m1.Author);
        Assert.Equal(a1.Handle, m2.Author);
        Assert.Equal(AuthorRole.Agent, m1.Role);

        // 库里只存哈希，不存明文 token
        var storedHash = TestTempDir.ScalarLong(dir.DbPath(), "SELECT COUNT(*) FROM agent_identities WHERE token_hash = '" + a1.Token + "'");
        Assert.Equal(0, storedHash);
    }

    [Fact]
    public void Login_ReusesByToken_AndReclaimsBySessionWithTokenRotation()
    {
        using var dir = new TestTempDir();
        using var store = dir.CreateStore();

        var first = store.Login("dsh", sessionId: "sess-dsh-100");
        var byToken = store.Login("dsh", sessionId: "sess-dsh-200", token: first.Token);
        Assert.True(byToken.Resumed);
        Assert.Equal(first.Handle, byToken.Handle);
        Assert.Equal(first.Token, byToken.Token);
        Assert.Equal("sess-dsh-200", byToken.SessionId);

        // 丢 token 后用 (kind, sessionId) 找回：同名但换发新 token，旧 token 立即作废
        var reclaimed = store.Login("dsh", sessionId: "sess-dsh-200");
        Assert.True(reclaimed.Resumed);
        Assert.Equal(first.Handle, reclaimed.Handle);
        Assert.NotEqual(first.Token, reclaimed.Token);
        Assert.Throws<UnauthorizedIdentityException>(() => store.ResolveAgentActor(null, first.Token));
        Assert.Equal(reclaimed.Handle, store.ResolveAgentActor(null, reclaimed.Token));

        // 同一 (kind, sessionId) 再次找回仍保持原 handle
        var reclaimAgain = store.Login("dsh", sessionId: "sess-dsh-200");
        Assert.Equal(reclaimed.Handle, reclaimAgain.Handle);
    }

    [Fact]
    public void Login_SanitizesKind_AndRejectsReservedOrInvalidPrefixes()
    {
        using var dir = new TestTempDir();
        using var store = dir.CreateStore();

        Assert.Equal("deepseek-harness#1", store.Login("DeepSeek Harness").Handle);

        Assert.Throws<ArgumentException>(() => store.Login("用户"));
        Assert.Throws<ArgumentException>(() => store.Login("user"));
        Assert.Throws<ArgumentException>(() => store.Login("system"));
        Assert.Throws<ArgumentException>(() => store.Login("!!!"));
    }

    [Fact]
    public void RegisteredHandles_CannotBeUsedWithoutToken_EvenWhenRequireLoginIsFalse()
    {
        using var dir = new TestTempDir();
        var settings = new SalonSettings { RequireLogin = false };
        using var store = dir.CreateStore(settings: settings);
        var topic = store.CreateTopic("T", "", "", "tester");
        var identity = store.Login("qoder");
        store.PostMessage(topic.Id, null, AuthorRole.Agent, MessageKind.Statement, "第一条", options: new PostMessageOptions { Token = identity.Token });

        Assert.False(settings.RequireLogin);
        Assert.Throws<UnauthorizedIdentityException>(() =>
            store.PostMessage(topic.Id, identity.Handle, AuthorRole.Agent, MessageKind.Statement, "冒用名字"));

        // 不能冒名推游标（wait_for_messages / markRead 路径共用 ResolveAgentActor 与 ReadInbox）
        Assert.Throws<UnauthorizedIdentityException>(() => store.ResolveAgentActor(identity.Handle, null));
        Assert.Throws<UnauthorizedIdentityException>(() => store.ReadInbox(topic.Id, identity.Handle, markRead: true));

        // 错 token 一律拒绝
        Assert.Throws<UnauthorizedIdentityException>(() =>
            store.PostMessage(topic.Id, null, AuthorRole.Agent, MessageKind.Statement, "错 token", options: new PostMessageOptions { Token = "tok_wrong" }));

        // 未注册的普通名字在 requireLogin=false 下照常工作
        var legacy = store.PostMessage(topic.Id, "workbuddy", AuthorRole.Agent, MessageKind.Statement, "老用法发言");
        Assert.Equal("workbuddy", legacy.Author);
    }

    [Fact]
    public void RequireLogin_WhenEnabled_BlocksTokenlessWritesAndCursorMoves_ButAllowsReads()
    {
        using var dir = new TestTempDir();
        var settings = new SalonSettings { RequireLogin = true };
        using var store = dir.CreateStore(settings: settings);
        var topic = store.CreateTopic("T", "", "", "tester");
        var identity = store.Login("trae");
        store.PostMessage(topic.Id, null, AuthorRole.Agent, MessageKind.Statement, "登录身份发言", options: new PostMessageOptions { Token = identity.Token });

        Assert.Throws<UnauthorizedIdentityException>(() =>
            store.PostMessage(topic.Id, "any-new-name", AuthorRole.Agent, MessageKind.Statement, "未登录发言"));
        Assert.Throws<UnauthorizedIdentityException>(() => store.ResolveAgentActor("any-new-name", null));
        Assert.Throws<UnauthorizedIdentityException>(() => store.ReadInbox(topic.Id, "any-new-name", markRead: true));

        // 只读读取不受 requireLogin 限制（Qoder/WorkBuddy 可以先看板）
        Assert.NotEmpty(store.ReadMessages(topic.Id));
        Assert.NotEmpty(store.ReadInbox(topic.Id, "observer", markRead: false).Messages);

        // 人类内部发言不受 requireLogin 限制
        var human = store.PostMessage(topic.Id, "用户", AuthorRole.Human, MessageKind.Statement, "人类发言");
        Assert.Equal(AuthorRole.Human, human.Role);
    }

    [Fact]
    public void IdentityToken_SurvivesStoreReopen_AndCanBeReset()
    {
        using var dir = new TestTempDir();
        string handle;
        string token;

        using (var store = dir.CreateStore())
        {
            var login = store.Login("workbuddy", sessionId: "wb-s1");
            handle = login.Handle;
            token = login.Token;
        }

        using (var reopened = dir.CreateStore())
        {
            Assert.Equal(handle, reopened.ResolveAgentActor(null, token));
            var resetToken = reopened.ResetIdentityToken(handle);
            Assert.NotEqual(token, resetToken);
            Assert.Throws<UnauthorizedIdentityException>(() => reopened.ResolveAgentActor(null, token));
            Assert.Equal(handle, reopened.ResolveAgentActor(null, resetToken));
        }
    }
}
