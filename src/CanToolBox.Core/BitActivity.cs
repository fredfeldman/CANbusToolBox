namespace CanToolBox.Core;

/// <summary>One frame identifier on one channel, whatever the direction or frame format.</summary>
public readonly record struct FrameIdKey(int Channel, uint Id, bool Extended, bool Lin)
{
    public static FrameIdKey Of(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return new FrameIdKey(frame.Channel, frame.Id, frame.IsExtended, frame.IsLin);
    }

    /// <summary>"123", "18FEF100" or "LIN 21".</summary>
    public string IdText => Lin
        ? "LIN " + Id.ToString("X2", System.Globalization.CultureInfo.InvariantCulture)
        : Id.ToString(Extended ? "X8" : "X3", System.Globalization.CultureInfo.InvariantCulture);

    public static int Compare(FrameIdKey a, FrameIdKey b)
    {
        int c = a.Channel.CompareTo(b.Channel);
        if (c == 0) c = a.Lin.CompareTo(b.Lin);
        if (c == 0) c = a.Extended.CompareTo(b.Extended);
        if (c == 0) c = a.Id.CompareTo(b.Id);
        return c;
    }
}

/// <summary>What is known about the bits of one identifier, at one moment.</summary>
/// <param name="Data">The latest payload (at most <see cref="BitActivity.MaxBytes"/> bytes).</param>
/// <param name="Toggles">Per bit (DBC numbering: byte × 8 + bit), how often it changed from one frame to the next.</param>
/// <param name="LastChangeNs">Per bit, the time it last changed; 0 when it never has.</param>
/// <param name="Notched">Per bit, whether it is ignored as noise (see <see cref="BitActivity.Notch"/>).</param>
public sealed record BitSnapshot(
    FrameIdKey Key,
    byte[] Data,
    long Frames,
    long LastFrameNs,
    long[] Toggles,
    long[] LastChangeNs,
    bool[] Notched)
{
    /// <summary>The time a bit that is not notched last changed; 0 when none has.</summary>
    public long LastUnnotchedChangeNs
    {
        get
        {
            long last = 0;
            for (int i = 0; i < LastChangeNs.Length; i++)
            {
                if (!Notched[i] && LastChangeNs[i] > last) last = LastChangeNs[i];
            }

            return last;
        }
    }

    /// <summary>Whether byte <paramref name="index"/> has a bit that is not notched and changed at or after <paramref name="sinceNs"/>.</summary>
    public bool ByteChangedSince(int index, long sinceNs)
    {
        for (int b = index * 8; b < index * 8 + 8 && b < LastChangeNs.Length; b++)
        {
            if (!Notched[b] && LastChangeNs[b] != 0 && LastChangeNs[b] >= sinceNs) return true;
        }

        return false;
    }
}

/// <summary>
/// The reverse-engineering view of the bus: for each identifier, how often each payload bit changes and when
/// it last did. <see cref="Notch"/> marks every bit that has changed so far as noise (counters, checksums,
/// sensor jitter), so that what changes afterwards — when a button is pressed — stands out.
/// Thread-safe; frames arrive from the dispatcher's threads.
/// </summary>
public sealed class BitActivity : IFrameSink
{
    /// <summary>Bytes followed per identifier: a CAN FD payload. Longer CAN XL payloads are cut.</summary>
    public const int MaxBytes = 64;

    private readonly object _lock = new();
    private readonly Dictionary<FrameIdKey, Entry> _entries = [];
    private long _version;

    /// <summary>Goes up on every change, so a view can skip refreshing when nothing happened.</summary>
    public long Version
    {
        get
        {
            lock (_lock) return _version;
        }
    }

    public void OnFrame(CanFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.IsError || frame.IsRemote) return;
        ReadOnlySpan<byte> data = frame.Data.Span;
        if (data.Length > MaxBytes) data = data[..MaxBytes];
        FrameIdKey key = FrameIdKey.Of(frame);
        lock (_lock)
        {
            _version++;
            if (!_entries.TryGetValue(key, out Entry? e))
            {
                _entries.Add(key, new Entry(data.ToArray(), frame.TimestampNs));
                return;
            }

            e.Frames++;
            e.LastFrameNs = frame.TimestampNs;
            int common = Math.Min(e.Length, data.Length);
            for (int i = 0; i < common; i++)
            {
                int changed = e.Data[i] ^ data[i];
                if (changed == 0) continue;
                for (int bit = 0; bit < 8; bit++)
                {
                    if ((changed & (1 << bit)) == 0) continue;
                    e.Toggles[(i * 8) + bit]++;
                    e.LastChangeNs[(i * 8) + bit] = frame.TimestampNs;
                }
            }

            data.CopyTo(e.Data);
            e.Length = data.Length;
        }
    }

    public IReadOnlyList<BitSnapshot> Snapshot()
    {
        lock (_lock)
        {
            return _entries.Select(kv => kv.Value.ToSnapshot(kv.Key)).ToList();
        }
    }

    public BitSnapshot? Snapshot(FrameIdKey key)
    {
        lock (_lock)
        {
            return _entries.TryGetValue(key, out Entry? e) ? e.ToSnapshot(key) : null;
        }
    }

    /// <summary>Marks every bit that has changed so far as noise; bits that change later still show.</summary>
    public void Notch()
    {
        lock (_lock)
        {
            _version++;
            foreach (Entry e in _entries.Values)
            {
                for (int i = 0; i < e.Toggles.Length; i++)
                {
                    if (e.Toggles[i] > 0) e.Notched[i] = true;
                }
            }
        }
    }

    /// <summary>Shows every bit again.</summary>
    public void ClearNotch()
    {
        lock (_lock)
        {
            _version++;
            foreach (Entry e in _entries.Values) Array.Clear(e.Notched);
        }
    }

    /// <summary>Forgets the change counts, keeping each identifier's latest payload and the notch.</summary>
    public void ResetCounts()
    {
        lock (_lock)
        {
            _version++;
            foreach (Entry e in _entries.Values)
            {
                Array.Clear(e.Toggles);
                Array.Clear(e.LastChangeNs);
            }
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _version++;
            _entries.Clear();
        }
    }

    private sealed class Entry
    {
        public Entry(byte[] data, long timestampNs)
        {
            data.CopyTo(Data, 0);
            Length = data.Length;
            LastFrameNs = timestampNs;
        }

        public byte[] Data { get; } = new byte[MaxBytes];

        public int Length { get; set; }

        public long Frames { get; set; } = 1;

        public long LastFrameNs { get; set; }

        public long[] Toggles { get; } = new long[MaxBytes * 8];

        public long[] LastChangeNs { get; } = new long[MaxBytes * 8];

        public bool[] Notched { get; } = new bool[MaxBytes * 8];

        public BitSnapshot ToSnapshot(FrameIdKey key) => new(
            key,
            Data[..Length],
            Frames,
            LastFrameNs,
            Toggles[..(Length * 8)],
            LastChangeNs[..(Length * 8)],
            Notched[..(Length * 8)]);
    }
}
