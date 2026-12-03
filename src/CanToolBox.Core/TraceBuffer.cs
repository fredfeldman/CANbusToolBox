namespace CanToolBox.Core;

/// <summary>
/// A fixed-size ring of the most recent frames. Every frame gets a sequence number,
/// so several views can each read "everything since the last time I looked" without
/// taking frames away from each other.
/// </summary>
public sealed class TraceBuffer : IFrameSink
{
    private readonly object _lock = new();
    private readonly CanFrame?[] _ring;
    private long _nextSequence;  // sequence number the next frame will get
    private long _clearedBefore; // frames below this were removed by Clear()

    public TraceBuffer(int capacity = 1_000_000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _ring = new CanFrame?[capacity];
    }

    public int Capacity => _ring.Length;

    /// <summary>How many frames have ever been added (also the sequence number the next frame will get).</summary>
    public long TotalCount
    {
        get
        {
            lock (_lock) return _nextSequence;
        }
    }

    public void OnFrame(CanFrame frame) => Add(frame);

    public void Add(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        lock (_lock)
        {
            _ring[_nextSequence % _ring.Length] = frame;
            _nextSequence++;
        }
    }

    /// <summary>
    /// Appends the frames numbered <paramref name="fromSequence"/> and later to <paramref name="destination"/>,
    /// at most <paramref name="maxCount"/> of them.
    /// </summary>
    /// <param name="nextSequence">Pass this as <paramref name="fromSequence"/> on the next call.</param>
    /// <param name="lost">Frames the ring overwrote before this reader got to them.</param>
    /// <returns>How many frames were appended.</returns>
    public int CopySince(long fromSequence, List<CanFrame> destination, out long nextSequence, out long lost, int maxCount = int.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(destination);
        lock (_lock)
        {
            long oldestHeld = Math.Max(0, _nextSequence - _ring.Length);
            long from = Math.Max(fromSequence, 0);
            lost = Math.Max(0, oldestHeld - Math.Max(from, _clearedBefore));
            long start = Math.Max(Math.Max(from, oldestHeld), _clearedBefore);
            long end = start + Math.Min(maxCount, Math.Max(0, _nextSequence - start));
            for (long seq = start; seq < end; seq++)
            {
                destination.Add(_ring[seq % _ring.Length]!);
            }

            nextSequence = end;
            return (int)(end - start);
        }
    }

    /// <summary>Forgets every frame. Sequence numbers keep counting, so readers never see old frames again.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            Array.Clear(_ring);
            _clearedBefore = _nextSequence;
        }
    }
}
