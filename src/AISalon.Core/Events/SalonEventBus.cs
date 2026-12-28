namespace AISalon.Core.Events;

/// <summary>进程内事件总线：存储写入后广播，界面与后续的阻塞等待都订阅它。</summary>
public sealed class SalonEventBus
{
    private readonly object _gate = new();
    private readonly List<Action<SalonEvent>> _handlers = [];

    /// <summary>订阅者抛异常时的回报入口；宿主接上日志，异常不再冒泡给发帖方。</summary>
    public Action<Exception, SalonEvent>? HandlerFailed { get; set; }

    public IDisposable Subscribe(Action<SalonEvent> handler)
    {
        lock (_gate)
        {
            _handlers.Add(handler);
        }

        return new Subscription(this, handler);
    }

    public void Publish(SalonEvent evt)
    {
        Action<SalonEvent>[] snapshot;
        lock (_gate)
        {
            snapshot = _handlers.ToArray();
        }

        foreach (var handler in snapshot)
        {
            try
            {
                handler(evt);
            }
            catch (Exception ex)
            {
                HandlerFailed?.Invoke(ex, evt);
            }
        }
    }

    private void Unsubscribe(Action<SalonEvent> handler)
    {
        lock (_gate)
        {
            _handlers.Remove(handler);
        }
    }

    private sealed class Subscription(SalonEventBus bus, Action<SalonEvent> handler) : IDisposable
    {
        public void Dispose() => bus.Unsubscribe(handler);
    }
}
