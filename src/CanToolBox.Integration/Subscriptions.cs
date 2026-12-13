using System.Threading.Channels;

namespace CanToolBox.Integration;

/// <summary>A bounded queue for one subscriber: when it is full the oldest item goes, and is counted.</summary>
internal sealed class Subscription<T> : IToolBoxSubscription<T>
{
    private readonly Channel<T> _channel;
    private readonly Action<Subscription<T>> _remove;
    private long _dropped;
    private int _disposed;

    public Subscription(int capacity, Action<Subscription<T>> remove)
    {
        _remove = remove;
        _channel = Channel.CreateBounded<T>(
            new BoundedChannelOptions(Math.Clamp(capacity, 16, 1_000_000))
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            },
            _ => Interlocked.Increment(ref _dropped));
    }

    public ChannelReader<T> Reader => _channel.Reader;

    public long Dropped => Interlocked.Read(ref _dropped);

    public void Post(T item) => _channel.Writer.TryWrite(item);

    /// <summary>Ends the stream without removing it from the host (the host is closing).</summary>
    public void Complete() => _channel.Writer.TryComplete();

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _remove(this);
            _channel.Writer.TryComplete();
        }

        return ValueTask.CompletedTask;
    }
}

/// <summary>A fixed-size window that counts events a second, for the send limits.</summary>
internal sealed class RateLimit(int perSecond)
{
    private readonly object _lock = new();
    private long _windowStart = Environment.TickCount64;
    private int _used;

    public int PerSecond { get; } = perSecond;

    /// <summary>Takes <paramref name="count"/> from this second's allowance; false when that would go over.</summary>
    public bool TryTake(int count)
    {
        if (PerSecond <= 0) return true;
        lock (_lock)
        {
            long now = Environment.TickCount64;
            if (now - _windowStart >= 1000)
            {
                _windowStart = now;
                _used = 0;
            }

            if (_used + count > PerSecond) return false;
            _used += count;
            return true;
        }
    }
}
