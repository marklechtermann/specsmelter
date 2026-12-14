using System.Threading.Channels;

namespace SpecSmelter.Core.Infrastructure;

/// <summary>A message for the dashboard's live stream.</summary>
public sealed record FactoryEvent(string Kind, string Message, string? RunId, DateTimeOffset At)
{
    public string Level { get; init; } = "info";
}

/// <summary>In-memory fan-out of factory events to dashboard subscribers. Keeps the last events for late joiners.</summary>
public sealed class EventBus
{
    private const int BacklogSize = 300;
    private readonly Dictionary<Guid, Channel<FactoryEvent>> _subscribers = [];
    private readonly LinkedList<FactoryEvent> _backlog = new();
    private readonly object _gate = new();

    public void Publish(FactoryEvent factoryEvent)
    {
        lock (_gate)
        {
            _backlog.AddLast(factoryEvent);
            while (_backlog.Count > BacklogSize)
            {
                _backlog.RemoveFirst();
            }

            foreach (var channel in _subscribers.Values)
            {
                channel.Writer.TryWrite(factoryEvent);
            }
        }
    }

    public void Publish(string kind, string message, string? runId = null, string level = "info") =>
        Publish(new FactoryEvent(kind, message, runId, DateTimeOffset.UtcNow) { Level = level });

    public IReadOnlyList<FactoryEvent> Recent(int count = 100)
    {
        lock (_gate)
        {
            return _backlog.Skip(Math.Max(0, _backlog.Count - count)).ToList();
        }
    }

    /// <summary>
    /// Subscribes to new events. The backlog snapshot and the registration happen under one lock,
    /// so no event falls between the two. Dispose the subscription to leave.
    /// </summary>
    public EventSubscription Subscribe(int backlog = 80)
    {
        var channel = Channel.CreateBounded<FactoryEvent>(new BoundedChannelOptions(500) { FullMode = BoundedChannelFullMode.DropOldest });
        var id = Guid.NewGuid();
        lock (_gate)
        {
            var recent = _backlog.Skip(Math.Max(0, _backlog.Count - backlog)).ToList();
            _subscribers[id] = channel;
            return new EventSubscription(recent, channel.Reader, () =>
            {
                lock (_gate)
                {
                    _subscribers.Remove(id);
                }

                channel.Writer.TryComplete();
            });
        }
    }

    public int SubscriberCount
    {
        get
        {
            lock (_gate)
            {
                return _subscribers.Count;
            }
        }
    }
}

public sealed class EventSubscription(IReadOnlyList<FactoryEvent> backlog, ChannelReader<FactoryEvent> reader, Action leave) : IDisposable
{
    private int _disposed;

    public IReadOnlyList<FactoryEvent> Backlog { get; } = backlog;

    public ChannelReader<FactoryEvent> Reader { get; } = reader;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            leave();
        }
    }
}
