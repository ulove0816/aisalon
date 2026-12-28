using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AISalon.Tests;

public sealed record McpToolResponse(bool IsError, string Text, JsonElement? Data);

/// <summary>轻量 MCP Streamable HTTP 测试客户端：完成 initialize 握手并维护 Mcp-Session-Id，支持解析 JSON 或 SSE 响应。</summary>
public sealed class McpHttpClient : IDisposable
{
    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly string _endpoint;
    private string? _sessionId;
    private int _nextId = 1;

    public McpHttpClient(int port)
    {
        _endpoint = $"http://127.0.0.1:{port}/mcp";
    }

    public async Task InitializeAsync()
    {
        var root = await PostRpcAsync("initialize", new
        {
            protocolVersion = "2025-06-18",
            capabilities = new { },
            clientInfo = new { name = "aisalon-dotnet-tests", version = "1.0" },
        }, isNotification: false, includeSession: false);

        if (root is null || !root.Value.TryGetProperty("result", out _))
        {
            throw new InvalidOperationException("MCP initialize 未返回 result");
        }

        await PostRpcAsync("notifications/initialized", new { }, isNotification: true, includeSession: true);
    }

    public async Task<JsonElement> ListToolsAsync()
    {
        var root = await PostRpcAsync("tools/list", new { }, isNotification: false, includeSession: true);
        return root!.Value.GetProperty("result").GetProperty("tools").Clone();
    }

    public async Task<McpToolResponse> CallToolAsync(string name, object arguments)
    {
        var root = await PostRpcAsync("tools/call", new { name, arguments }, isNotification: false, includeSession: true);
        if (root is null)
        {
            return new McpToolResponse(true, "空响应", null);
        }

        if (root.Value.TryGetProperty("error", out var rpcError))
        {
            return new McpToolResponse(true, rpcError.ToString(), null);
        }

        var result = root.Value.GetProperty("result");
        var isError = result.TryGetProperty("isError", out var errProp) && errProp.ValueKind == JsonValueKind.True;

        var texts = new List<string>();
        if (result.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in content.EnumerateArray())
            {
                if (block.TryGetProperty("type", out var type) && type.GetString() == "text" && block.TryGetProperty("text", out var text))
                {
                    texts.Add(text.GetString() ?? string.Empty);
                }
            }
        }

        var textJoined = string.Join("\n", texts);
        JsonElement? data = null;
        if (result.TryGetProperty("structuredContent", out var structured) && structured.ValueKind == JsonValueKind.Object)
        {
            data = structured.Clone();
        }
        else if (!string.IsNullOrWhiteSpace(textJoined))
        {
            try
            {
                using var doc = JsonDocument.Parse(textJoined);
                data = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                // 非 JSON 文本（如错误提示）保留在 Text 中即可
            }
        }

        return new McpToolResponse(isError, textJoined, data);
    }

    private async Task<JsonElement?> PostRpcAsync(string method, object parameters, bool isNotification, bool includeSession)
    {
        var payload = isNotification
            ? new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters }
            : new Dictionary<string, object?> { ["jsonrpc"] = "2.0", ["id"] = _nextId++, ["method"] = method, ["params"] = parameters };

        using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload, RequestJson), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        if (includeSession && !string.IsNullOrEmpty(_sessionId))
        {
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", _sessionId);
            request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", "2025-06-18");
        }

        using var response = await _http.SendAsync(request);
        if (response.Headers.TryGetValues("Mcp-Session-Id", out var sessionValues))
        {
            _sessionId = sessionValues.FirstOrDefault() ?? _sessionId;
        }

        var body = await response.Content.ReadAsStringAsync();
        response.EnsureSuccessStatusCode();

        if (isNotification || string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        if (string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var rawLine in body.Split('\n'))
            {
                var line = rawLine.TrimEnd('\r');
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var data = line[5..].Trim();
                if (data.Length == 0 || data == "[DONE]") continue;

                using var eventDoc = JsonDocument.Parse(data);
                if (eventDoc.RootElement.TryGetProperty("result", out _) || eventDoc.RootElement.TryGetProperty("error", out _))
                {
                    return eventDoc.RootElement.Clone();
                }
            }

            throw new InvalidOperationException("SSE 响应中未找到 JSON-RPC 结果帧: " + body);
        }

        using var doc = JsonDocument.Parse(body);
        return doc.RootElement.Clone();
    }

    public void Dispose() => _http.Dispose();
}
