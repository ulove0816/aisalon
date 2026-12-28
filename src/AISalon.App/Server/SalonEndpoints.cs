using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using AISalon.Core.Events;
using AISalon.Core.Messaging;
using AISalon.Core.Models;
using AISalon.Core.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AISalon.App.Server;

internal static class SalonEndpoints
{
    public static void Map(WebApplication app)
    {
        // 本机服务也会被浏览器里的任意网页跨站调用：先挡住非回环的 Host 与 Origin，/api 与 /mcp 一视同仁。
        app.Use(async (context, next) =>
        {
            if (!IsLoopback(context.Request.Host.Host) || !IsAllowedOrigin(context.Request.Headers["Origin"].ToString()))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { error = "只接受来自本机回环地址的请求。" });
                return;
            }

            await next();
        });

        app.Use(async (context, next) =>
        {
            try
            {
                await next();
            }
            catch (StaleReplyException ex) when (IsApi(context))
            {
                context.Response.StatusCode = StatusCodes.Status409Conflict;
                await context.Response.WriteAsJsonAsync(
                    new { error = ex.Message, newerMessages = ex.NewerMessages, latestSeq = ex.LatestSeq },
                    SalonJson.Options);
            }
            catch (RateLimitException ex) when (IsApi(context))
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers.RetryAfter = ex.RetryAfterSeconds.ToString(CultureInfo.InvariantCulture);
                await context.Response.WriteAsJsonAsync(
                    new { error = ex.Message, retryAfterSeconds = ex.RetryAfterSeconds },
                    SalonJson.Options);
            }
            catch (UnauthorizedIdentityException ex) when (IsApi(context))
            {
                await WriteError(context, StatusCodes.Status401Unauthorized, ex.Message);
            }
            catch (ArgumentException ex) when (IsApi(context))
            {
                await WriteError(context, StatusCodes.Status400BadRequest, ex.Message);
            }
            catch (InvalidOperationException ex) when (IsApi(context))
            {
                await WriteError(context, StatusCodes.Status404NotFound, ex.Message);
            }
        });

        app.MapGet("/api/health", () => Results.Ok(new { status = "ok" }));

        app.MapGet("/api/topics", (string? status, string? q, SalonStore store) =>
            Results.Ok(store.ListTopics(q, SalonEnum.ParseOptional<TopicStatus>(status, "status"))));

        app.MapPost("/api/topics", (CreateTopicRequest request, SalonStore store) =>
        {
            var creator = !string.IsNullOrWhiteSpace(request.Token)
                ? store.ResolveAgentActor(null, request.Token)
                : request.CreatedBy ?? string.Empty;
            var topic = store.CreateTopic(request.Title, request.Description ?? string.Empty, request.Tags ?? string.Empty, creator);
            return Results.Created($"/api/topics/{topic.Id}", topic);
        });

        app.MapGet("/api/topics/{id:long}/messages", (long id, long? afterSeq, int? limit, SalonStore store) =>
        {
            if (store.GetTopic(id) is null)
            {
                throw new InvalidOperationException($"主题 {id} 不存在。");
            }

            return Results.Ok(store.ReadMessages(id, afterSeq ?? 0, limit ?? 500));
        });

        app.MapPost("/api/topics/{id:long}/messages", (long id, PostMessageRequest request, SalonStore store) =>
        {
            // 外部 REST 通道一律按智能体发言处理，role 参数不再由调用方决定；人类发言由界面进程内直写。
            var result = store.PostMessageWithResult(
                id,
                request.Author,
                AuthorRole.Agent,
                SalonEnum.Parse(request.Kind, "kind", MessageKind.Statement),
                request.Content,
                request.ReplyToSeq,
                request.Mentions ?? string.Empty,
                request.AgentKind ?? string.Empty,
                new PostMessageOptions
                {
                    Token = request.Token,
                    ClientMsgId = request.ClientMsgId,
                    SinceSeq = request.SinceSeq,
                    IgnoreNew = request.IgnoreNew ?? false,
                });

            IResult response = result.IsDuplicate
                ? Results.Ok(result.Message)
                : Results.Created($"/api/topics/{id}/messages/{result.Message.Seq}", result.Message);
            return response;
        });

        app.MapGet("/api/topics/{id:long}/inbox", (long id, string? agent, string? token, long? afterSeq, int? limit, int? contextBefore, bool? markRead, SalonStore store) =>
            Results.Ok(store.ReadInbox(id, agent, token, afterSeq, limit ?? 30, contextBefore ?? 3, markRead ?? false)));

        app.MapGet("/api/inbox", async (string agent, int? wait, string? topicIds, MessageInbox inbox, CancellationToken cancellationToken) =>
            Results.Ok(await inbox.WaitForMessagesAsync(agent, ParseTopicIds(topicIds), wait ?? 0, cancellationToken)));

        app.MapGet("/api/events", (HttpContext context, SalonEventBus bus, CancellationToken cancellationToken) =>
            StreamEvents(context, bus, cancellationToken));

        app.MapMcp("/mcp");
    }

    private static async Task StreamEvents(HttpContext context, SalonEventBus bus, CancellationToken cancellationToken)
    {
        context.Response.Headers.CacheControl = "no-cache";
        context.Response.ContentType = "text/event-stream";
        await context.Response.Body.FlushAsync(cancellationToken);

        var channel = Channel.CreateUnbounded<SalonEvent>(new UnboundedChannelOptions { SingleReader = true });
        using var subscription = bus.Subscribe(evt => channel.Writer.TryWrite(evt));

        try
        {
            await foreach (var evt in channel.Reader.ReadAllAsync(cancellationToken))
            {
                var (name, payload) = evt switch
                {
                    TopicCreated created => ("topic.created", (object)created.Topic),
                    TopicChanged changed => ("topic.changed", (object)changed.Topic),
                    MessagePosted posted => ("message.posted", (object)posted.Message),
                    _ => ("event", (object)evt),
                };

                var json = JsonSerializer.Serialize(payload, SalonJson.Options);
                await context.Response.WriteAsync($"event: {name}\ndata: {json}\n\n", cancellationToken);
                await context.Response.Body.FlushAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            // 客户端断开连接。
        }
    }

    private static IReadOnlyList<long>? ParseTopicIds(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var ids = new List<long>();
        foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!long.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                throw new ArgumentException($"topicIds 包含无效的主题 id：{part}。");
            }

            ids.Add(id);
        }

        return ids;
    }

    private static bool IsApi(HttpContext context) => context.Request.Path.StartsWithSegments("/api");

    private static bool IsAllowedOrigin(string origin) =>
        string.IsNullOrEmpty(origin)
        || (Uri.TryCreate(origin, UriKind.Absolute, out var uri) && IsLoopback(uri.Host));

    private static bool IsLoopback(string host)
    {
        if (string.IsNullOrEmpty(host))
        {
            return false;
        }

        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address);
    }

    private static async Task WriteError(HttpContext context, int statusCode, string message)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.StatusCode = statusCode;
        await context.Response.WriteAsJsonAsync(new { error = message });
    }
}
