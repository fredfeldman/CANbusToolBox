using CanToolBox.Core;

namespace CanToolBox.Dbc;

/// <summary>A time series of one signal's physical values, oldest dropped first once full.</summary>
public sealed class SignalSeries
{
    private const int InitialSize = 64;

    private readonly object _lock;
    private readonly Func<int> _capacity;
    private long[] _times = new long[InitialSize];
    private double[] _values = new double[InitialSize];
    private int _start;
    private int _count;

    /// <param name="capacity">The most samples to keep; asked on every sample, so it may shrink as other series appear.</param>
    internal SignalSeries(int channel, DbcMessage message, DbcSignal signal, Func<int> capacity, object sharedLock)
    {
        Channel = channel;
        Message = message;
        Signal = signal;
        _lock = sharedLock;
        _capacity = capacity;
    }

    /// <summary>The channel the frames came from: the same message on two buses makes two series.</summary>
    public int Channel { get; }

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
        int capacity = Math.Max(1, _capacity());
        if (_count >= capacity)
        {
            // Full (or the budget shrank): drop the oldest to make room, and give memory back when much is unused.
            int drop = _count - capacity + 1;
            _start = (_start + drop) % _times.Length;
            _count -= drop;
            if (_times.Length > InitialSize && _times.Length >= 2 * capacity) Resize(Math.Max(InitialSize, capacity));
        }

        if (_count == _times.Length) Resize(Math.Min(capacity, _times.Length * 2));
        int at = (_start + _count) % _times.Length;
        _times[at] = timeNs;
        _values[at] = value;
        _count++;
    }

    private void Resize(int size)
    {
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
/// <remarks>
/// Memory is bounded by <paramref name="totalSamples"/> across all series (16 bytes a sample): each series keeps
/// at most <paramref name="samplesPerSignal"/>, and fewer once so many signals are seen that the budget would be
/// exceeded (the budget shared equally, oldest samples dropped first). History is kept per channel and signal:
/// the same message arriving on two channels makes two series.
/// </remarks>
/// <param name="dbc">The databases that decode the frames.</param>
/// <param name="samplesPerSignal">The most samples one series keeps.</param>
/// <param name="totalSamples">The most samples all series keep together.</param>
public sealed class SignalHistory(DbcSet dbc, int samplesPerSignal = 50_000, int totalSamples = SignalHistory.DefaultTotalSamples) : IFrameSink
{
    /// <summary>The default budget: 5 million samples, about 80 MB.</summary>
    public const int DefaultTotalSamples = 5_000_000;

    /// <summary>However many signals there are, each keeps at least this many samples.</summary>
    public const int MinSamplesPerSignal = 100;

    private readonly object _lock = new();
    private readonly Dictionary<(int Channel, DbcSignal Signal), SignalSeries> _series = [];
    private readonly int _maxPerSeries = samplesPerSignal;
    private readonly int _totalSamples = totalSamples;
    private int _perSeries = samplesPerSignal;

    /// <summary>The samples each series may keep now, given how many series there are.</summary>
    public int SamplesPerSeries
    {
        get
        {
            lock (_lock) return _perSeries;
        }
    }

    /// <summary>The series of <paramref name="signal"/> on <paramref name="channel"/>, or null when none arrived yet.</summary>
    public SignalSeries? Get(DbcSignal signal, int channel)
    {
        lock (_lock) return _series.GetValueOrDefault((channel, signal));
    }

    /// <summary>The series of <paramref name="signal"/> on the lowest channel it arrived on, or null.</summary>
    public SignalSeries? Get(DbcSignal signal)
    {
        lock (_lock) return _series.Values.Where(s => ReferenceEquals(s.Signal, signal)).MinBy(s => s.Channel);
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
        lock (_lock)
        {
            _series.Clear();
            _perSeries = _maxPerSeries;
        }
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
                if (!_series.TryGetValue((frame.Channel, d.Signal), out SignalSeries? s))
                {
                    s = new SignalSeries(frame.Channel, message, d.Signal, () => _perSeries, _lock);
                    _series.Add((frame.Channel, d.Signal), s);
                    _perSeries = Math.Clamp(_totalSamples / _series.Count, Math.Min(MinSamplesPerSignal, _maxPerSeries), _maxPerSeries);
                }

                s.Add(frame.TimestampNs, d.Value);
            }
        }
    }
}
