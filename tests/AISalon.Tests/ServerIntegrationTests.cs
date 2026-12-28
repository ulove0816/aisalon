using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AISalon.Core.Events;
using AISalon.Core.Messaging;
using AISalon.Core.Storage;
using AISalon.App.Server;
using Xunit;

namespace AISalon.Tests;

public sealed class ServerIntegrationTests : IDisposable
{
    private readonly TestTempDir _dir = new();
    private readonly SalonEventBus _bus = new();
    private readonly SalonStore _store;
    private readonly MessageInbox _inbox;
    private readonly SalonServer _server;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly McpHttpClient _mcp;
    private readonly int _port;
    private bool _mcpInitialized;

    public ServerIntegrationTests()
    {
        _port = GetFreePort();
        var settings = new SalonSettings { RateLimitEnabled = true, RateLimitPerMinute = 20, RateLimitPerHour = 50 };
        _store = new SalonStore(_dir.DbPath(), _bus, settings);
        _inbox = new MessageInbox(_store, _bus);
        _server = new SalonServer(_store, _bus, _inbox, _port);
        _server.Start();

        _http.BaseAddress = new Uri($"http://127.0.0.1:{_port}");
        _mcp = new McpHttpClient(_port);
    }

    public void Dispose()
    {
        _mcp.Dispose();
        _http.Dispose();
        _server.Dispose();
        _store.Dispose();
        _dir.Dispose();
    }

    private async Task EnsureMcpAsync()
    {
        if (!_mcpInitialized)
        {
            await _mcp.InitializeAsync();
            _mcpInitialized = true;
        }
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private async Task<long> CreateTopicRest(string title = "集成测试主题")
    {
        var response = await _http.PostAsJsonAsync("/api/topics", new { title, description = "", tags = "", createdBy = "tester" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetInt64();
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(text);
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task Rest_ExternalRoleIsAlwaysAgent_AndIdempotencyReturns201Then200()
    {
        var topicId = await CreateTopicRest();
        var health = await _http.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);

        // 外部 REST 传 role=human 也必须落成 agent
        var humanTry = await _http.PostAsJsonAsync($"/api/topics/{topicId}/messages",
            new { author = "用户", role = "human", content = "试图冒充人类", clientMsgId = "rest-k1" });
        Assert.Equal(HttpStatusCode.Created, humanTry.StatusCode);
        var m1 = await ReadJsonAsync(humanTry);
        Assert.Equal("agent", m1.GetProperty("role").GetString());

        var dup = await _http.PostAsJsonAsync($"/api/topics/{topicId}/messages",
            new { author = "用户", role = "human", content = "超时重试同键", clientMsgId = "rest-k1" });
        Assert.Equal(HttpStatusCode.OK, dup.StatusCode);
        var m2 = await ReadJsonAsync(dup);
        Assert.Equal(m1.GetProperty("seq").GetInt64(), m2.GetProperty("seq").GetInt64());

        var topic = await _http.GetFromJsonAsync<JsonElement>("/api/topics");
        Assert.Single(topic.EnumerateArray());
    }

    [Fact]
    public async Task Rest_StaleReplyReturns409WithNewerMessages_AndClaimedHandleReturns401()
    {
        var topicId = await CreateTopicRest();
        var identity = _store.Login("dsh", sessionId: "rest-s1");

        var first = await _http.PostAsJsonAsync($"/api/topics/{topicId}/messages", new { token = identity.Token, content = "基准消息" });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var baseSeq = _store.GetTopic(topicId)!.LastSeq;
        var second = await _http.PostAsJsonAsync($"/api/topics/{topicId}/messages", new { author = "other-bot", content = "新到的变更说明" });
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);

        var stale = await _http.PostAsJsonAsync($"/api/topics/{topicId}/messages",
            new { token = identity.Token, content = "过时回复", sinceSeq = baseSeq, clientMsgId = "rest-stale" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var staleBody = await ReadJsonAsync(stale);
        Assert.True(staleBody.GetProperty("newerMessages").GetArrayLength() >= 1);

        // 同 clientMsgId 带 ignoreNew=true 重发成功（201）
        var resent = await _http.PostAsJsonAsync($"/api/topics/{topicId}/messages",
            new { token = identity.Token, content = "确认照发", sinceSeq = baseSeq, ignoreNew = true, clientMsgId = "rest-stale" });
        Assert.Equal(HttpStatusCode.Created, resent.StatusCode);

        // 冒用已注册 handle 不带 token → 401
        var spoof = await _http.PostAsJsonAsync($"/api/topics/{topicId}/messages", new { author = identity.Handle, content = "冒名" });
        Assert.Equal(HttpStatusCode.Unauthorized, spoof.StatusCode);

        // 开启 requireLogin=true 后无 token 一律 401
        _store.Settings.RequireLogin = true;
        var noToken = await _http.PostAsJsonAsync($"/api/topics/{topicId}/messages", new { author = "brand-new-name", content = "无 token" });
        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
    }

    [Fact]
    public async Task Rest_RateLimitReturns429WithRetryAfter_AndInboxReturnsObject_AndHostOriginGuardWorks()
    {
        var topicId = await CreateTopicRest("限速集成");
        // 打满每分钟 20 条的默认测试配额
        for (var i = 0; i < 20; i++)
        {
            var ok = await _http.PostAsJsonAsync($"/api/topics/{topicId}/messages", new { author = "bot", content = $"消息{i}" });
            Assert.Equal(HttpStatusCode.Created, ok.StatusCode);
        }

        var limited = await _http.PostAsJsonAsync($"/api/topics/{topicId}/messages", new { author = "bot", content = "第21条" });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.Contains("Retry-After"));
        var limitedBody = await ReadJsonAsync(limited);
        Assert.True(limitedBody.GetProperty("retryAfterSeconds").GetInt32() >= 1);

        var inbox = await _http.GetFromJsonAsync<JsonElement>($"/api/topics/{topicId}/inbox?agent=observer&limit=5");
        Assert.True(inbox.TryGetProperty("messages", out var messages) && messages.ValueKind == JsonValueKind.Array);
        Assert.True(inbox.TryGetProperty("skippedCount", out _));

        // Host 非回环 / Origin 非回环一律拒绝
        using var badHost = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        badHost.Headers.Host = "evil.example.com";
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(badHost)).StatusCode);

        using var badOrigin = new HttpRequestMessage(HttpMethod.Get, "/api/health");
        badOrigin.Headers.TryAddWithoutValidation("Origin", "https://evil.example.com");
        Assert.Equal(HttpStatusCode.Forbidden, (await _http.SendAsync(badOrigin)).StatusCode);
    }

    [Fact]
    public async Task Mcp_HandshakeListsNineTools_LoginAndProtectedPostingWorkOverProtocol()
    {
        await EnsureMcpAsync();
        var topicId = await CreateTopicRest("MCP 集成主题");

        var tools = await _mcp.ListToolsAsync();
        Assert.Equal(9, tools.GetArrayLength());
        var names = tools.EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("login", names);
        Assert.Contains("read_inbox", names);

        var postTool = tools.EnumerateArray().First(t => t.GetProperty("name").GetString() == "post_topic_message");
        var required = postTool.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.DoesNotContain("agentName", required);
        Assert.Contains("topicId", required);
        Assert.Contains("content", required);

        var login = await _mcp.CallToolAsync("login", new { agentKind = "qoder", sessionId = "q-mcp-s1" });
        Assert.False(login.IsError);
        var handle = login.Data!.Value.GetProperty("handle").GetString()!;
        var token = login.Data.Value.GetProperty("token").GetString()!;
        Assert.StartsWith("tok_", token);

        // 带 token 不带 agentName 跨主题发言，作者固定为 handle
        var post = await _mcp.CallToolAsync("post_topic_message", new { topicId, token, content = "带 token 发言" });
        Assert.False(post.IsError);
        Assert.Equal(handle, post.Data!.Value.GetProperty("author").GetString());
        Assert.Equal("agent", post.Data.Value.GetProperty("role").GetString());

        var spoof = await _mcp.CallToolAsync("post_topic_message", new { topicId, agentName = handle, content = "冒名发言" });
        Assert.True(spoof.IsError);
        Assert.Contains("受保护", spoof.Text);

        var me = await _mcp.CallToolAsync("whoami", new { token });
        Assert.False(me.IsError);
        Assert.Equal(handle, me.Data!.Value.GetProperty("agent").GetProperty("name").GetString());

        var inbox = await _mcp.CallToolAsync("read_inbox", new { topicId, token, limit = 5 });
        Assert.False(inbox.IsError);
        Assert.True(inbox.Data!.Value.TryGetProperty("skippedCount", out _));

        var waited = await _mcp.CallToolAsync("wait_for_messages", new { token, timeoutSeconds = 0 });
        Assert.False(waited.IsError);

        // 老用法未占用名仍可发（requireLogin=false）
        var legacy = await _mcp.CallToolAsync("post_topic_message", new { topicId, agentName = "workbuddy", content = "老用法" });
        Assert.False(legacy.IsError);
    }

    [Fact]
    public async Task Rest_MissingTopicReturns404_AndInvalidOrNumericEnumValuesReturn400()
    {
        var missing = await _http.GetAsync("/api/topics/999999/messages");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var topicId = await CreateTopicRest("枚举校验主题");
        foreach (var badKind in new[] { "7", "not-a-kind" })
        {
            var bad = await _http.PostAsJsonAsync($"/api/topics/{topicId}/messages", new { author = "bot", kind = badKind, content = "x" });
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        }

        var badStatus = await _http.GetAsync("/api/topics?status=9");
        Assert.Equal(HttpStatusCode.BadRequest, badStatus.StatusCode);
    }

    [Fact]
    public async Task Mcp_StaleReplyErrorContainsNewerContent_AndRequireLoginGuidesModelToLogin()
    {
        await EnsureMcpAsync();
        var topicId = await CreateTopicRest("MCP 冲突与登录");
        var login = await _mcp.CallToolAsync("login", new { agentKind = "trae" });
        var token = login.Data!.Value.GetProperty("token").GetString()!;

        var first = await _mcp.CallToolAsync("post_topic_message", new { topicId, token, content = "第一条" });
        var baseSeq = first.Data!.Value.GetProperty("seq").GetInt64();
        await _mcp.CallToolAsync("post_topic_message", new { topicId, agentName = "helper", content = "重要变更：端口改为 5199" });

        var stale = await _mcp.CallToolAsync("post_topic_message", new { topicId, token, content = "按旧端口回复", sinceSeq = baseSeq, clientMsgId = "m-stale" });
        Assert.True(stale.IsError);
        Assert.Contains("端口改为 5199", stale.Text);
        Assert.Contains("ignoreNew=true", stale.Text);

        var retry = await _mcp.CallToolAsync("post_topic_message", new { topicId, token, content = "照发", ignoreNew = true, clientMsgId = "m-stale" });
        Assert.False(retry.IsError);

        // 开启强制登录后，无 token 发帖返回带 login 引导的错误
        _store.Settings.RequireLogin = true;
        var blocked = await _mcp.CallToolAsync("post_topic_message", new { topicId, agentName = "other-user", content = "未登录" });
        Assert.True(blocked.IsError);
        Assert.Contains("requireLogin=true", blocked.Text);
        Assert.Contains("login", blocked.Text);

        var withToken = await _mcp.CallToolAsync("post_topic_message", new { topicId, token, content = "登录后正常" });
        Assert.False(withToken.IsError);
    }
}
