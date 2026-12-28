using AISalon.Core.Events;
using AISalon.Core.Models;
using AISalon.Core.Storage;

namespace AISalon.Core.Messaging;

/// <summary>智能体收件箱：按游标取未读消息，没有未读时阻塞等待新消息。</summary>
public sealed class MessageInbox(SalonStore store, SalonEventBus bus)
{
    public const int MaxBatch = 200;

    public IReadOnlyList<Message> TakeUnread(string agent, IReadOnlyList<long>? topicIds = null)
    {
        var collected = new List<Message>();

        foreach (var topicId in ResolveTopicIds(topicIds))
        {
            collected.AddRange(store.ReadMessages(topicId, store.GetCursor(agent, topicId), MaxBatch));
        }

        collected.Sort(CompareMessages);

        if (collected.Count > MaxBatch)
        {
            collected.RemoveRange(MaxBatch, collected.Count - MaxBatch);
        }

        foreach (var group in collected.GroupBy(message => message.TopicId))
        {
            store.SetCursor(agent, group.Key, group.Max(message => message.Seq));
        }

        // 自己发的消息不算未读，否则发帖后立刻等待会唤醒自己。
        return collected
            .Where(message => !string.Equals(message.Author, agent, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public async Task<IReadOnlyList<Message>> WaitForMessagesAsync(
        string agent,
        IReadOnlyList<long>? topicIds,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        timeoutSeconds = Math.Clamp(timeoutSeconds, 0, 300);

        // 先订阅再读取，避免两者之间到达的消息被漏掉。
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = bus.Subscribe(evt =>
        {
            if (evt is MessagePosted posted && Matches(posted.Message.TopicId, topicIds))
            {
                signal.TrySetResult();
            }
        });

        var messages = TakeUnread(agent, topicIds);
        if (messages.Count > 0 || timeoutSeconds == 0)
        {
            return messages;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            await signal.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return [];
        }

        return TakeUnread(agent, topicIds);
    }

    private IReadOnlyList<long> ResolveTopicIds(IReadOnlyList<long>? topicIds) =>
        topicIds is { Count: > 0 } ? topicIds : store.ListTopics().Select(topic => topic.Id).ToList();

    private static bool Matches(long topicId, IReadOnlyList<long>? topicIds) =>
        topicIds is not { Count: > 0 } || topicIds.Contains(topicId);

    private static int CompareMessages(Message left, Message right)
    {
        var byTime = left.CreatedAt.CompareTo(right.CreatedAt);
        return byTime != 0 ? byTime : left.Id.CompareTo(right.Id);
    }
}
