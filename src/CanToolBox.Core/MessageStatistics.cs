namespace CanToolBox.Core;

/// <summary>Identifies one message stream in the per-ID view.</summary>
public readonly record struct MessageKey(int Channel, uint Id, bool Extended, FrameFormat Format, FrameDirection Direction)
{
    public static MessageKey Of(CanFrame f) =>
        new(f.Channel, f.IsError ? uint.MaxValue : f.Id, f.IsExtended, f.Format, f.Direction == FrameDirection.Rx ? FrameDirection.Rx : FrameDirection.Tx);
}

/// <summary>What is known about one message stream.</summary>
/// <param name="LastCycleNs">Time between the last two frames.</param>
/// <param name="DataChangedNs">When the payload last differed from the frame before it.</param>
public sealed record MessageStats(
    MessageKey Key,
    CanFrame LastFrame,
    long Count,
    long LastCycleNs,
    long MinCycleNs,
    long MaxCycleNs,
    double AverageCycleNs,
    long DataChangedNs);

/// <summary>
/// The per-ID view: one entry per channel, ID, frame format and direction, with count,
/// last frame and cycle times. Thread-safe; frames arrive from the dispatcher's threads.
/// </summary>
public sealed class MessageStatistics : IFrameSink
{
    private readonly object _lock = new();
    private readonly Dictionary<MessageKey, Entry> _entries = [];
    private long _version;

    /// <summary>Goes up on every frame, so a view can skip refreshing when nothing changed.</summary>
    public long Version
    {
        get
        {
            lock (_lock) return _version;
        }
    }

    public int Count
    {
        get
        {
            lock (_lock) return _entries.Count;
        }
    }

    public void OnFrame(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        MessageKey key = MessageKey.Of(frame);
        lock (_lock)
        {
            _version++;
            if (!_entries.TryGetValue(key, out Entry? e))
            {
                _entries.Add(key, new Entry(frame));
                return;
            }

            long cycle = frame.TimestampNs - e.Last.TimestampNs;
            if (!frame.Data.Span.SequenceEqual(e.Last.Data.Span)) e.DataChangedNs = frame.TimestampNs;
            e.Last = frame;
            e.Count++;
            if (cycle < 0) return; // out-of-order timestamps (merged sources): keep the count, skip timing
            e.LastCycleNs = cycle;
            e.MinCycleNs = Math.Min(e.MinCycleNs, cycle);
            e.MaxCycleNs = Math.Max(e.MaxCycleNs, cycle);
            e.CycleSumNs += cycle;
            e.CycleCount++;
        }
    }

    public IReadOnlyList<MessageStats> Snapshot()
    {
        lock (_lock)
        {
            return _entries.Select(kv => kv.Value.ToStats(kv.Key)).ToList();
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            _version++;
        }
    }

    private sealed class Entry(CanFrame first)
    {
        public CanFrame Last { get; set; } = first;
        public long Count { get; set; } = 1;
        public long LastCycleNs { get; set; }
        public long MinCycleNs { get; set; } = long.MaxValue;
        public long MaxCycleNs { get; set; }
        public long CycleSumNs { get; set; }
        public long CycleCount { get; set; }
        public long DataChangedNs { get; set; } = first.TimestampNs;

        public MessageStats ToStats(MessageKey key) => new(
            key,
            Last,
            Count,
            LastCycleNs,
            CycleCount == 0 ? 0 : MinCycleNs,
            MaxCycleNs,
            CycleCount == 0 ? 0 : (double)CycleSumNs / CycleCount,
            DataChangedNs);
    }
}
