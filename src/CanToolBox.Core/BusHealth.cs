using System.Globalization;

namespace CanToolBox.Core;

/// <summary>One second of one channel's history.</summary>
/// <param name="TimeNs">Start of the second, on the frames' time base.</param>
/// <param name="Load">Share of the second the bus was busy (0–1); null when the bitrate is not known.</param>
/// <param name="Frames">Frames seen, error frames not included.</param>
/// <param name="Errors">Error frames seen (CAN and LIN).</param>
/// <param name="TransmitErrorCounter">The highest TEC reported in the second, or the last one known.</param>
/// <param name="ReceiveErrorCounter">The highest REC reported in the second, or the last one known.</param>
/// <param name="State">The worst bus state reported in the second.</param>
public readonly record struct HealthSample(
    long TimeNs,
    double? Load,
    int Frames,
    int Errors,
    int? TransmitErrorCounter,
    int? ReceiveErrorCounter,
    BusState State);

/// <summary>An error frame and what it says; <see cref="Info"/> is null for LIN errors.</summary>
public sealed record ErrorEvent(CanFrame Frame, CanErrorInfo? Info);

/// <summary>What a <see cref="BusHealthMonitor"/> knows about one channel.</summary>
public sealed record ChannelHealth
{
    public required int Channel { get; init; }

    /// <summary>Frames seen, error frames not included.</summary>
    public long Frames { get; init; }

    public long ErrorFrames { get; init; }

    public long LinErrors { get; init; }

    public required IReadOnlyDictionary<CanErrorType, long> ByType { get; init; }

    public required IReadOnlyDictionary<CanFrameField, long> ByField { get; init; }

    public long WhileSending { get; init; }

    public long WhileReceiving { get; init; }

    /// <summary>Completed seconds, oldest first; the monitor keeps a limited number.</summary>
    public required IReadOnlyList<HealthSample> History { get; init; }

    /// <summary>Highest one-second load since the start; null when the bitrate is not known.</summary>
    public double? PeakLoad { get; init; }

    /// <summary>Average of every completed second since the start, not only those still in <see cref="History"/>.</summary>
    public double? AverageLoad { get; init; }

    public int PeakErrorsPerSecond { get; init; }

    public int? MaxTransmitErrorCounter { get; init; }

    public int? MaxReceiveErrorCounter { get; init; }

    public int? TransmitErrorCounter { get; init; }

    public int? ReceiveErrorCounter { get; init; }

    public BusState State { get; init; }

    public BusState WorstState { get; init; }

    /// <summary>Times the channel went bus-off.</summary>
    public int BusOffCount { get; init; }

    /// <summary>Times the channel went error-passive (from a better state).</summary>
    public int ErrorPassiveCount { get; init; }

    public long CompletedSeconds { get; init; }

    /// <summary>Error frames as a share of everything seen.</summary>
    public double ErrorRate => Frames + ErrorFrames == 0 ? 0 : (double)ErrorFrames / (Frames + ErrorFrames);
}

/// <summary>
/// Collects bus health per channel: error frames by type, frame field and direction, the error counters and
/// bus state, and a one-second history of load, frames and errors. Thread-safe.
/// </summary>
/// <remarks>
/// <para>Frames are put into seconds by their own timestamps, so the same monitor works live and on a log
/// file. Live, call <see cref="Tick"/> about once a second so quiet seconds are closed too; for a file, call
/// <see cref="Finish"/> after the last frame.</para>
/// <para>Load needs the channel's bitrates (<see cref="SetBitrates"/>); without them the load is null.</para>
/// </remarks>
public sealed class BusHealthMonitor : IFrameSink
{
    /// <summary>How long after a second ends live frames for it may still arrive.</summary>
    public const long GraceNs = 300_000_000;

    private const long SecondNs = 1_000_000_000;
    private readonly object _lock = new();
    private readonly Dictionary<int, ChannelState> _channels = [];
    private readonly Queue<ErrorEvent> _recent = new();
    private readonly int _historyLength;
    private readonly int _recentLength;
    private long _version;

    /// <param name="historySeconds">Seconds of history kept per channel.</param>
    /// <param name="recentErrors">Error frames kept for <see cref="RecentErrors"/>, over all channels.</param>
    public BusHealthMonitor(int historySeconds = 3600, int recentErrors = 1000)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(historySeconds);
        ArgumentOutOfRangeException.ThrowIfNegative(recentErrors);
        _historyLength = historySeconds;
        _recentLength = recentErrors;
    }

    /// <summary>Goes up whenever anything changes, so a view can tell when to redraw.</summary>
    public long Version => Interlocked.Read(ref _version);

    public IReadOnlyList<int> Channels
    {
        get
        {
            lock (_lock) return [.. _channels.Keys.Order()];
        }
    }

    /// <summary>Tells the monitor a channel's bitrates, so it can work out the load.</summary>
    public void SetBitrates(int channel, int nominalBitrate, int dataBitrate)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(nominalBitrate);
        lock (_lock)
        {
            ChannelState s = Get(channel);
            s.NominalBitrate = nominalBitrate;
            s.DataBitrate = dataBitrate > 0 ? dataBitrate : nominalBitrate;
            s.Ended = false;
        }

        Changed();
    }

    /// <summary>The channel was closed: its current second is completed and no more are added. Its figures stay.</summary>
    public void EndChannel(int channel)
    {
        lock (_lock)
        {
            if (!_channels.TryGetValue(channel, out ChannelState? s) || s.Ended) return;
            if (s.Current is not null) Close(s);
            s.Current = null;
            s.Ended = true;
        }

        Changed();
    }

    public void OnFrame(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Direction == FrameDirection.Tx) return; // not on the bus yet; the echo is
        FrameBits bits = FrameBitCounter.Count(frame);
        CanErrorInfo? info = CanErrorInfo.FromFrame(frame);
        lock (_lock)
        {
            ChannelState s = Get(frame.Channel);
            long second = SecondOf(frame.TimestampNs);
            if (s.Current is not long current) s.Current = second;
            else if (second > current) Advance(s, second);

            if (s.NominalBitrate > 0) s.Busy += bits.Seconds(s.NominalBitrate, s.DataBitrate);
            if (frame.IsError)
            {
                s.Errors++;
                if (frame.IsLin)
                {
                    s.LinErrors++;
                }
                else if (info is { } e)
                {
                    s.ErrorFrames++;
                    s.ByType[e.Type] = s.ByType.GetValueOrDefault(e.Type) + 1;
                    s.ByField[e.Field] = s.ByField.GetValueOrDefault(e.Field) + 1;
                    if (e.Transmitting == true) s.WhileSending++;
                    else if (e.Transmitting == false) s.WhileReceiving++;
                    Counters(s, e.TransmitErrorCounter, e.ReceiveErrorCounter);
                }

                _recent.Enqueue(new ErrorEvent(frame, info));
                while (_recent.Count > _recentLength) _recent.Dequeue();
            }
            else
            {
                s.Frames++;
                s.TotalFrames++;
            }
        }

        Changed();
    }

    /// <summary>Records a channel's status: state changes and error counters.</summary>
    public void UpdateStatus(int channel, BusStatus status)
    {
        lock (_lock)
        {
            ChannelState s = Get(channel);
            if (status.State == BusState.BusOff && s.State != BusState.BusOff) s.BusOffCount++;
            if (status.State == BusState.ErrorPassive && Severity(s.State) < Severity(BusState.ErrorPassive)) s.ErrorPassiveCount++;
            if (Severity(status.State) > Severity(s.WorstInSecond)) s.WorstInSecond = status.State;
            if (Severity(status.State) > Severity(s.WorstState)) s.WorstState = status.State;
            s.State = status.State;
            Counters(s, status.TransmitErrorCounter, status.ReceiveErrorCounter);
        }

        Changed();
    }

    /// <summary>Completes every second that ended at least <see cref="GraceNs"/> before <paramref name="nowNs"/>.</summary>
    public void Tick(long nowNs)
    {
        long target = SecondOf(nowNs - GraceNs);
        bool changed = false;
        lock (_lock)
        {
            foreach (ChannelState s in _channels.Values)
            {
                if (s.Ended) continue;
                if (s.Current is not long current)
                {
                    s.Current = target;
                    continue;
                }

                if (target > current)
                {
                    Advance(s, target);
                    changed = true;
                }
            }
        }

        if (changed) Changed();
    }

    /// <summary>Completes the current second of every channel: call it after the last frame of a file.</summary>
    public void Finish()
    {
        foreach (int channel in Channels) EndChannel(channel);
    }

    public ChannelHealth? Report(int channel)
    {
        lock (_lock)
        {
            if (!_channels.TryGetValue(channel, out ChannelState? s)) return null;
            return new ChannelHealth
            {
                Channel = channel,
                Frames = s.TotalFrames,
                ErrorFrames = s.ErrorFrames,
                LinErrors = s.LinErrors,
                ByType = new Dictionary<CanErrorType, long>(s.ByType),
                ByField = new Dictionary<CanFrameField, long>(s.ByField),
                WhileSending = s.WhileSending,
                WhileReceiving = s.WhileReceiving,
                History = [.. s.History],
                PeakLoad = s.LoadSeconds > 0 ? s.PeakLoad : null,
                AverageLoad = s.LoadSeconds > 0 ? s.LoadSum / s.LoadSeconds : null,
                PeakErrorsPerSecond = s.PeakErrors,
                MaxTransmitErrorCounter = s.MaxTec,
                MaxReceiveErrorCounter = s.MaxRec,
                TransmitErrorCounter = s.Tec,
                ReceiveErrorCounter = s.Rec,
                State = s.State,
                WorstState = s.WorstState,
                BusOffCount = s.BusOffCount,
                ErrorPassiveCount = s.ErrorPassiveCount,
                CompletedSeconds = s.CompletedSeconds,
            };
        }
    }

    /// <summary>The newest error frames, oldest first; all channels, or one.</summary>
    public IReadOnlyList<ErrorEvent> RecentErrors(int? channel = null)
    {
        lock (_lock)
        {
            return channel is int c ? [.. _recent.Where(e => e.Frame.Channel == c)] : [.. _recent];
        }
    }

    /// <summary>Forgets everything except which channels exist and their bitrates.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            foreach ((int channel, ChannelState old) in _channels.ToList())
            {
                if (old.Ended)
                {
                    _channels.Remove(channel);
                    continue;
                }

                _channels[channel] = new ChannelState
                {
                    NominalBitrate = old.NominalBitrate,
                    DataBitrate = old.DataBitrate,
                    State = old.State,
                    WorstState = old.State,
                    WorstInSecond = old.State,
                    Tec = old.Tec,
                    Rec = old.Rec,
                };
            }

            _recent.Clear();
        }

        Changed();
    }

    private void Changed() => Interlocked.Increment(ref _version);

    private ChannelState Get(int channel)
    {
        if (!_channels.TryGetValue(channel, out ChannelState? s))
        {
            s = new ChannelState();
            _channels.Add(channel, s);
        }

        return s;
    }

    private static long SecondOf(long ns) => ns >= 0 ? ns / SecondNs : ((ns + 1) / SecondNs) - 1;

    private static void Counters(ChannelState s, int? tec, int? rec)
    {
        if (tec is int t)
        {
            s.Tec = t;
            s.MaxTec = Math.Max(s.MaxTec ?? 0, t);
            s.MaxTecInSecond = Math.Max(s.MaxTecInSecond ?? 0, t);
        }

        if (rec is int r)
        {
            s.Rec = r;
            s.MaxRec = Math.Max(s.MaxRec ?? 0, r);
            s.MaxRecInSecond = Math.Max(s.MaxRecInSecond ?? 0, r);
        }
    }

    /// <summary>Completes the current second, adds empty seconds for any gap, and starts <paramref name="target"/>.</summary>
    private void Advance(ChannelState s, long target)
    {
        Close(s);
        long current = s.Current!.Value;
        long firstEmpty = Math.Max(current + 1, target - _historyLength);
        for (long second = firstEmpty; second < target; second++)
        {
            s.Current = second;
            Close(s);
        }

        s.Current = target;
    }

    private void Close(ChannelState s)
    {
        double? load = s.NominalBitrate > 0 ? Math.Min(1.0, s.Busy) : null;
        var sample = new HealthSample(s.Current!.Value * SecondNs, load, s.Frames, s.Errors,
            s.MaxTecInSecond ?? s.Tec, s.MaxRecInSecond ?? s.Rec, Severity(s.WorstInSecond) >= Severity(s.State) ? s.WorstInSecond : s.State);
        s.History.Enqueue(sample);
        while (s.History.Count > _historyLength) s.History.Dequeue();
        s.CompletedSeconds++;
        if (load is double l)
        {
            s.LoadSum += l;
            s.LoadSeconds++;
            s.PeakLoad = Math.Max(s.PeakLoad, l);
        }

        s.PeakErrors = Math.Max(s.PeakErrors, s.Errors);
        s.Busy = 0;
        s.Frames = 0;
        s.Errors = 0;
        s.MaxTecInSecond = null;
        s.MaxRecInSecond = null;
        s.WorstInSecond = s.State;
    }

    /// <summary>Orders states from harmless to worst.</summary>
    public static int Severity(BusState state) => state switch
    {
        BusState.ErrorActive => 1,
        BusState.ErrorWarning => 2,
        BusState.ErrorPassive => 3,
        BusState.BusOff => 4,
        _ => 0,
    };

    private sealed class ChannelState
    {
        public int NominalBitrate { get; set; }
        public int DataBitrate { get; set; }
        public bool Ended { get; set; }
        public long? Current { get; set; }
        public double Busy { get; set; }
        public int Frames { get; set; }
        public int Errors { get; set; }
        public int? MaxTecInSecond { get; set; }
        public int? MaxRecInSecond { get; set; }
        public BusState WorstInSecond { get; set; }
        public Queue<HealthSample> History { get; } = new();
        public long CompletedSeconds { get; set; }
        public double LoadSum { get; set; }
        public long LoadSeconds { get; set; }
        public double PeakLoad { get; set; }
        public int PeakErrors { get; set; }
        public long TotalFrames { get; set; }
        public long ErrorFrames { get; set; }
        public long LinErrors { get; set; }
        public Dictionary<CanErrorType, long> ByType { get; } = [];
        public Dictionary<CanFrameField, long> ByField { get; } = [];
        public long WhileSending { get; set; }
        public long WhileReceiving { get; set; }
        public int? Tec { get; set; }
        public int? Rec { get; set; }
        public int? MaxTec { get; set; }
        public int? MaxRec { get; set; }
        public BusState State { get; set; }
        public BusState WorstState { get; set; }
        public int BusOffCount { get; set; }
        public int ErrorPassiveCount { get; set; }
    }
}

/// <summary>Text and CSV forms of <see cref="ChannelHealth"/>.</summary>
public static class HealthReport
{
    /// <summary>A plain-text summary of one channel, a few lines long.</summary>
    public static string Summary(ChannelHealth h)
    {
        ArgumentNullException.ThrowIfNull(h);
        var c = CultureInfo.InvariantCulture;
        var lines = new List<string>
        {
            string.Create(c, $"Channel {h.Channel}: {h.Frames:N0} frames, {h.ErrorFrames + h.LinErrors:N0} error frames ({h.ErrorRate:P2}) over {h.CompletedSeconds:N0} s"),
        };
        if (h.PeakLoad is double peak)
        {
            lines.Add(string.Create(c, $"  Load: average {h.AverageLoad:P1}, peak {peak:P1}"));
        }

        if (h.ErrorFrames > 0)
        {
            lines.Add("  Error types: " + string.Join(", ", h.ByType.OrderByDescending(p => p.Value)
                .Select(p => string.Create(c, $"{CanErrorInfo.TypeName(p.Key)} {p.Value:N0}"))));
            lines.Add("  Where: " + string.Join(", ", h.ByField.OrderByDescending(p => p.Value)
                .Select(p => string.Create(c, $"{CanErrorInfo.FieldName(p.Key)} {p.Value:N0}"))));
            if (h.WhileSending + h.WhileReceiving > 0)
            {
                lines.Add(string.Create(c, $"  While sending {h.WhileSending:N0}, while receiving {h.WhileReceiving:N0}"));
            }

            lines.Add(string.Create(c, $"  Peak {h.PeakErrorsPerSecond:N0} errors/s"));
        }

        if (h.LinErrors > 0) lines.Add(string.Create(c, $"  LIN errors: {h.LinErrors:N0}"));
        if (h.MaxTransmitErrorCounter is not null || h.MaxReceiveErrorCounter is not null)
        {
            lines.Add(string.Create(c, $"  Highest TEC {h.MaxTransmitErrorCounter?.ToString(c) ?? "-"}, REC {h.MaxReceiveErrorCounter?.ToString(c) ?? "-"}"));
        }

        if (h.WorstState != BusState.Unknown)
        {
            string state = $"  State: {h.State}, worst {h.WorstState}";
            if (h.ErrorPassiveCount > 0) state += string.Create(c, $", error-passive {h.ErrorPassiveCount}×");
            if (h.BusOffCount > 0) state += string.Create(c, $", bus-off {h.BusOffCount}×");
            lines.Add(state);
        }

        return string.Join(Environment.NewLine, lines);
    }

    public const string CsvHeader = "channel,time_s,load_percent,frames,errors,tec,rec,state";

    /// <summary>Writes the one-second history of the channels as CSV, time in seconds from <paramref name="timeBaseNs"/>.</summary>
    public static void WriteHistoryCsv(TextWriter writer, IEnumerable<ChannelHealth> channels, long timeBaseNs = 0)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(channels);
        var c = CultureInfo.InvariantCulture;
        writer.WriteLine(CsvHeader);
        foreach (ChannelHealth h in channels)
        {
            foreach (HealthSample s in h.History)
            {
                writer.WriteLine(string.Create(c,
                    $"{h.Channel},{(s.TimeNs - timeBaseNs) / 1e9:0.###},{(s.Load is double l ? (l * 100).ToString("0.##", c) : string.Empty)},{s.Frames},{s.Errors},{s.TransmitErrorCounter?.ToString(c)},{s.ReceiveErrorCounter?.ToString(c)},{s.State}"));
            }
        }
    }
}
