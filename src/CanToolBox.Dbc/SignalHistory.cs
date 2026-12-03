using CanToolBox.Core;

namespace CanToolBox.Dbc;

/// <summary>A time series of one signal's physical values, oldest dropped first once full.</summary>
public sealed class SignalSeries
{
    private readonly object _lock;
    private readonly int _capacity;
    private long[] _times = new long[64];
    private double[] _values = new double[64];
    private int _start;
    private int _count;

    internal SignalSeries(DbcMessage message, DbcSignal signal, int capacity, object sharedLock)
    {
        Message = message;
        Signal = signal;
        _lock = sharedLock;
        _capacity = capacity;
    }

    public DbcMessage Message { get; }

    public DbcSignal Signal { get; }

    public int Count
    {
        get
        {
            lock (_lock) return _count;
        }
    }

    /// <summary>The oldest sample kept, or null when there is none yet.</summary>
    public (long TimeNs, double Value)? First
    {
        get
        {
            lock (_lock) return _count == 0 ? null : (_times[_start], _values[_start]);
        }
    }

    /// <summary>The newest sample, or null when there is none yet.</summary>
    public (long TimeNs, double Value)? Last
    {
        get
        {
            lock (_lock)
            {
                if (_count == 0) return null;
                int i = (_start + _count - 1) % _times.Length;
                return (_times[i], _values[i]);
            }
        }
    }

    /// <summary>
    /// Copies the samples from <paramref name="fromNs"/> to <paramref name="toNs"/>, plus the one
    /// before <paramref name="fromNs"/>, so a stepped line can start at the left edge.
    /// </summary>
    public void CopyRange(long fromNs, long toNs, List<(long TimeNs, double Value)> into)
    {
        ArgumentNullException.ThrowIfNull(into);
        into.Clear();
        lock (_lock)
        {
            if (_count == 0) return;
            int first = LowerBound(fromNs);
            if (first > 0) first--;
            for (int k = first; k < _count; k++)
            {
                int i = (_start + k) % _times.Length;
                if (_times[i] > toNs) break;
                into.Add((_times[i], _values[i]));
            }
        }
    }

    internal void Reset()
    {
        _count = 0;
        _start = 0;
    }

    internal void Add(long timeNs, double value)
    {
        // Samples normally come in time order; one that does not is dropped rather than sorted in.
        if (_count > 0 && timeNs < _times[(_start + _count - 1) % _times.Length]) return;
        if (_count == _times.Length && _count < _capacity) Grow();
        int capacity = _times.Length;
        if (_count == capacity)
        {
            _times[_start] = timeNs;
            _values[_start] = value;
            _start = (_start + 1) % capacity;
            return;
        }

        int at = (_start + _count) % capacity;
        _times[at] = timeNs;
        _values[at] = value;
        _count++;
    }

    private void Grow()
    {
        int size = Math.Min(_capacity, _times.Length * 2);
        var times = new long[size];
        var values = new double[size];
        for (int k = 0; k < _count; k++)
        {
            int i = (_start + k) % _times.Length;
            times[k] = _times[i];
            values[k] = _values[i];
        }

        _times = times;
        _values = values;
        _start = 0;
    }

    /// <summary>Index (from the oldest) of the first sample at or after <paramref name="timeNs"/>.</summary>
    private int LowerBound(long timeNs)
    {
        int lo = 0;
        int hi = _count;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (_times[(_start + mid) % _times.Length] < timeNs) lo = mid + 1;
            else hi = mid;
        }

        return lo;
    }
}

/// <summary>
/// Decodes every frame a DBC knows and keeps a history of each signal's values, for plotting.
/// Frames arrive from the dispatcher's threads; the UI reads at its own pace.
/// </summary>
public sealed class SignalHistory(DbcSet dbc, int samplesPerSignal = 50_000) : IFrameSink
{
    private readonly object _lock = new();
    private readonly Dictionary<DbcSignal, SignalSeries> _series = [];

    public SignalSeries? Get(DbcSignal signal)
    {
        lock (_lock) return _series.GetValueOrDefault(signal);
    }

    /// <summary>Every signal seen so far.</summary>
    public IReadOnlyList<SignalSeries> All()
    {
        lock (_lock) return [.. _series.Values];
    }

    /// <summary>Drops every sample but keeps the series, so views that hold them carry on.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            foreach (SignalSeries s in _series.Values) s.Reset();
        }
    }

    /// <summary>Drops the series too; use it when the DBC files change.</summary>
    public void Forget()
    {
        lock (_lock) _series.Clear();
    }

    public void OnFrame(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.IsRemote || dbc.Find(frame) is not { } message) return;
        List<DecodedSignal> decoded = message.Decode(frame.Data.Span);
        if (decoded.Count == 0) return;
        lock (_lock)
        {
            foreach (DecodedSignal d in decoded)
            {
                if (!_series.TryGetValue(d.Signal, out SignalSeries? s))
                {
                    s = new SignalSeries(message, d.Signal, samplesPerSignal, _lock);
                    _series.Add(d.Signal, s);
                }

                s.Add(frame.TimestampNs, d.Value);
            }
        }
    }
}
