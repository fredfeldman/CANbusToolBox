namespace CanToolBox.Core;

/// <summary>
/// Turns an adapter's own timestamps into the <see cref="HostClock"/> time base, so hardware and
/// host timestamps can be mixed and compared. Thread-safe.
/// </summary>
/// <remarks>
/// The first timestamp is pinned to the host time it arrived at. After that, device time decides the
/// spacing, which is far more precise than when frames happen to reach the PC. A frame can never be
/// stamped later than it arrived; when one would be, the mapping moves earlier, so the offset settles
/// on the shortest USB delay seen. A device crystal that runs slow would make the mapping fall further
/// and further behind, so the shortest delay seen in each <see cref="DriftWindow"/> is also watched: when
/// even that frame arrived later than it was stamped, the mapping creeps forward by half the gap. Both
/// corrections keep timestamps in order. Counters that wrap (32-bit microseconds wrap every 71.6 minutes)
/// are unwrapped using the host clock to tell how many wraps have passed, so long gaps without traffic are safe.
/// </remarks>
public sealed class HardwareClock
{
    /// <summary>How long the shortest arrival delay is gathered before the mapping may creep forward.</summary>
    public static readonly TimeSpan DriftWindow = TimeSpan.FromSeconds(10);

    /// <summary>Frames a window needs before its shortest delay is trusted.</summary>
    private const int MinWindowSamples = 4;

    /// <summary>The largest forward step per window, as a share of the window (500 ppm, far beyond any crystal).</summary>
    private const double MaxCreepPerWindow = 500e-6;

    private readonly object _lock = new();
    private readonly double _nsPerTick;
    private readonly ulong _wrap; // 0 for counters that do not wrap
    private readonly long _windowNs = DriftWindow.Ticks * 100;
    private bool _anchored;
    private long _offsetNs;
    private long _lastTicks;
    private long _lastHostNs;
    private long _lastResult = long.MinValue;
    private long _windowStartNs;
    private long _windowMinDelayNs = long.MaxValue;
    private int _windowSamples;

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
                _windowStartNs = hostNowNs;
                _windowMinDelayNs = long.MaxValue;
                _windowSamples = 0;
            }

            long t = ns + _offsetNs;
            if (t > hostNowNs)
            {
                _offsetNs -= t - hostNowNs;
                t = hostNowNs;
            }

            TrackDrift(hostNowNs - t, hostNowNs);

            bool inOrder = ticks >= _lastTicks;
            if (inOrder)
            {
                _lastTicks = ticks;
                _lastHostNs = hostNowNs;

                // Moving the mapping never takes a frame back before the one stamped just before it.
                if (t < _lastResult) t = Math.Min(_lastResult, hostNowNs);
                _lastResult = t;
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
            _lastResult = long.MinValue;
        }
    }

    /// <summary>
    /// Keeps the shortest arrival delay of the current window. When the window ends and even its fastest
    /// frame arrived late, the device clock is running slow against the host: move the mapping forward.
    /// </summary>
    private void TrackDrift(long delayNs, long hostNowNs)
    {
        if (delayNs < _windowMinDelayNs) _windowMinDelayNs = delayNs;
        _windowSamples++;
        long elapsed = hostNowNs - _windowStartNs;
        if (elapsed < _windowNs) return;

        if (_windowSamples >= MinWindowSamples && _windowMinDelayNs > 0)
        {
            long maxStep = (long)(elapsed * MaxCreepPerWindow);
            _offsetNs += Math.Min(_windowMinDelayNs / 2, maxStep);
        }

        _windowStartNs = hostNowNs;
        _windowMinDelayNs = long.MaxValue;
        _windowSamples = 0;
    }
}
