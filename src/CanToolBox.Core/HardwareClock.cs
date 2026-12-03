namespace CanToolBox.Core;

/// <summary>
/// Turns an adapter's own timestamps into the <see cref="HostClock"/> time base, so hardware and
/// host timestamps can be mixed and compared. Thread-safe.
/// </summary>
/// <remarks>
/// The first timestamp is pinned to the host time it arrived at. After that, device time decides the
/// spacing, which is far more precise than when frames happen to reach the PC. A frame can never be
/// stamped later than it arrived; when one would be, the mapping moves earlier, so the offset settles
/// on the shortest USB delay seen. Counters that wrap (32-bit microseconds wrap every 71.6 minutes) are
/// unwrapped using the host clock to tell how many wraps have passed, so long gaps without traffic are safe.
/// </remarks>
public sealed class HardwareClock
{
    private readonly object _lock = new();
    private readonly double _nsPerTick;
    private readonly ulong _wrap; // 0 for counters that do not wrap
    private bool _anchored;
    private long _offsetNs;
    private long _lastTicks;
    private long _lastHostNs;

    /// <param name="nsPerTick">Length of one counter tick in nanoseconds (1000 for a microsecond counter).</param>
    /// <param name="counterBits">Width of the counter; 64 means it does not wrap in practice.</param>
    public HardwareClock(double nsPerTick, int counterBits = 64)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(nsPerTick);
        ArgumentOutOfRangeException.ThrowIfLessThan(counterBits, 8);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(counterBits, 64);
        _nsPerTick = nsPerTick;
        _wrap = counterBits >= 63 ? 0 : 1UL << counterBits;
    }

    /// <summary>Converts a raw device timestamp that arrived at <paramref name="hostNowNs"/>.</summary>
    public long ToHostNs(ulong raw, long hostNowNs)
    {
        lock (_lock)
        {
            long ticks;
            if (_wrap == 0 || !_anchored)
            {
                ticks = (long)(_wrap == 0 ? raw : raw % _wrap);
            }
            else
            {
                // Where the counter should be by now, judged by the host clock; pick the wrap that lands closest.
                long wrap = (long)_wrap;
                double expected = _lastTicks + (hostNowNs - _lastHostNs) / _nsPerTick;
                long baseTicks = (long)(raw % _wrap);
                long wraps = (long)Math.Round((expected - baseTicks) / wrap);
                ticks = baseTicks + wraps * wrap;
            }

            long ns = (long)(ticks * _nsPerTick);
            if (!_anchored)
            {
                _offsetNs = hostNowNs - ns;
                _anchored = true;
            }

            long t = ns + _offsetNs;
            if (t > hostNowNs)
            {
                _offsetNs -= t - hostNowNs;
                t = hostNowNs;
            }

            if (ticks >= _lastTicks)
            {
                _lastTicks = ticks;
                _lastHostNs = hostNowNs;
            }

            return t;
        }
    }

    /// <summary>Forgets the mapping, for when the device clock was reset.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _anchored = false;
            _lastTicks = 0;
            _lastHostNs = 0;
        }
    }
}
